using DeskTap.Core.Dim;
using DeskTap.Core.Logging;
using DeskTap.Core.Monitors;
using DeskTap.Core.Settings;

namespace DeskTap.Core.Brightness;

/// <summary>单台显示器亮度操作结果（协议 brightness results 项）</summary>
public sealed record MonitorBrightnessResult
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool Success { get; init; }

    /// <summary>操作后的当前亮度（失败时为 null）</summary>
    public int? Current { get; init; }

    /// <summary>调节方式：ddc / wmi / software / none（software 为降级方案，明确区分）</summary>
    public string Method { get; init; } = "none";

    /// <summary>调节前的亮度（可读到时提供）</summary>
    public int? Previous { get; init; }

    public string? Message { get; init; }

    /// <summary>
    /// 写入后是否经真实读回确认（B-02）。
    /// false = 驱动接受写入但读回失败/无法核对——绝不呈现为「已确认成功」。
    /// </summary>
    public bool Verified { get; init; } = true;
}

/// <summary>统一操作结果语义（协议 outcome 字段，I-05）</summary>
public static class OperationOutcomes
{
    public const string Success = "success";
    public const string PartialSuccess = "partial_success";
    public const string Failed = "failed";
    public const string NoOp = "no_op";

    /// <summary>
    /// 按逐项结果计算 outcome：空 → no_op；全部成功且全部读回确认 → success；
    /// 有成功有失败（含「已下发未确认」）→ partial_success；全失败 → failed。
    /// 未确认项不得计入「成功」（B-02：读回失败不能报已确认成功）。
    /// </summary>
    public static string Compute(IReadOnlyList<MonitorBrightnessResult> results) =>
        results.Count == 0 ? NoOp :
        results.All(r => !r.Success) ? Failed :
        results.All(r => r.Success && r.Verified) ? Success : PartialSuccess;
}

/// <summary>批量亮度操作结果</summary>
public sealed record BrightnessBatchResult
{
    public required IReadOnlyList<MonitorBrightnessResult> Results { get; init; }

    /// <summary>本次操作是否新保存了原始亮度记录（false = 已有记录未被覆盖，或无需保存）</summary>
    public bool OriginalSaved { get; init; }

    /// <summary>当前是否存在可用的原始亮度记录</summary>
    public bool RestoreAvailable { get; init; }

    /// <summary>语义收紧（N-08）：存在任一失败项即为 true（此前全部失败时错误地为 false）</summary>
    public bool PartialFailure => Results.Any(r => !r.Success);

    public bool AllFailed => Results.Count > 0 && Results.All(r => !r.Success);

    /// <summary>统一操作结果（I-05）：success / partial_success / failed / no_op</summary>
    public string Outcome => OperationOutcomes.Compute(Results);
}

/// <summary>
/// 亮度业务层：查询 / 设置 / 最低亮度 / 恢复原始。
/// V1.0.2 事务语义（I-02/I-03）：
///   - 先记录后修改：原始亮度持久化失败 → 中止全部硬件写入。
///   - 读不到原始亮度的显示器拒绝硬件调暗（绝不出现「无快照也调暗」）。
///   - 已有快照时只对快照覆盖的显示器调暗（新接入无记录的显示器拒绝）。
///   - 隐私模式进行中最低亮度为 NO_OP（防止把已调暗值当新原始值）。
/// 幂等保证：已有原始亮度记录时不覆盖记录。
/// </summary>
public sealed class BrightnessService
{
    private readonly IMonitorService _monitors;
    private readonly ISnapshotStore _snapshots;
    private readonly IDimManager _dim;
    private readonly AppSettings _settings;

    /// <summary>隐私模式是否进行中（由宿主注入，防止最低亮度在隐私期间污染原始值）</summary>
    private readonly Func<bool> _privacyActive;

    private readonly object _gate = new();

    public BrightnessService(
        IMonitorService monitors,
        ISnapshotStore snapshots,
        IDimManager dim,
        AppSettings settings,
        Func<bool>? privacyActiveCheck = null)
    {
        _monitors = monitors;
        _snapshots = snapshots;
        _dim = dim;
        _settings = settings;
        _privacyActive = privacyActiveCheck ?? (() => false);
    }

    /// <summary>当前全部显示器状态（协议 /status 与 /brightness get 用）。</summary>
    public IReadOnlyList<(MonitorInfo Info, BrightnessReading? Reading)> GetStatus()
    {
        var result = new List<(MonitorInfo, BrightnessReading?)>();
        foreach (var m in _monitors.GetMonitors())
        {
            BrightnessReading? reading = null;
            if (m.Supported)
                reading = _monitors.ReadBrightness(m.Id);
            result.Add((m, reading));
        }
        return result;
    }

    /// <summary>设置亮度。target 为 "all" 或显示器 Id。</summary>
    public BrightnessBatchResult Set(string target, int value)
    {
        if (value is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(value), "亮度取值范围 0-100");

        lock (_gate)
        {
            var monitors = _monitors.GetMonitors();
            var targets = target == "all"
                ? monitors
                : monitors.Where(m => m.Id == target).ToList();

            if (targets.Count == 0)
                throw new KeyNotFoundException("指定的显示器不存在");

            var results = new List<MonitorBrightnessResult>();
            foreach (var m in targets)
                results.Add(Apply(m, value));

            return new BrightnessBatchResult
            {
                Results = results,
                OriginalSaved = false,
                RestoreAvailable = _snapshots.Load() is not null,
            };
        }
    }

    /// <summary>
    /// 全部显示器降至各自硬件允许的最低亮度（不支持硬件调节的显示器走软件调暗降级）。
    /// 事务：先读原始值并持久化 → 再写入；读取失败/持久化失败的显示器拒绝调暗。
    /// 首次执行前保存原始亮度；重复执行不覆盖原始记录（幂等）。
    /// </summary>
    public BrightnessBatchResult SetMinimum()
    {
        lock (_gate)
        {
            // 隐私模式进行中：亮度已由隐私状态机管理并调暗，此时再执行最低亮度
            // 会把已调暗值读成「原始值」污染快照（N-07 同源风险）→ NO_OP。
            if (_privacyActive())
            {
                Log.Info("最低亮度请求：隐私模式进行中，NO_OP（亮度由隐私状态机管理）");
                return new BrightnessBatchResult
                {
                    Results = Array.Empty<MonitorBrightnessResult>(),
                    OriginalSaved = false,
                    RestoreAvailable = _snapshots.Load() is not null,
                };
            }

            var monitors = _monitors.GetMonitors();
            var results = new List<MonitorBrightnessResult>();
            var originalSaved = false;

            // AUD-01 同源：快照文件损坏/不可读/不兼容时绝不解释为「无快照」——
            // 否则会把当前（可能已调暗）的亮度当作新原始值固化，永久丢失真实原始亮度。
            var snapshotLoad = _snapshots.LoadWithStatus();
            if (snapshotLoad.Faulted)
            {
                var fault = _snapshots.FaultMessage ?? "原始亮度记录文件异常";
                Log.Error("亮度快照存储异常，拒绝最低亮度：" + fault);
                foreach (var m in monitors.Where(m => m.Supported))
                    results.Add(new MonitorBrightnessResult
                    {
                        Id = m.Id,
                        Name = m.Name,
                        Success = false,
                        Method = ToMethod(m),
                        Message = fault + "；已拒绝调暗以保护恢复能力（请在电脑端处理异常记录）",
                    });
                return new BrightnessBatchResult
                {
                    Results = results,
                    OriginalSaved = false,
                    RestoreAvailable = false,
                };
            }

            var snapshot = snapshotLoad.Value;
            List<SnapshotValue> newValues;
            if (snapshot is null)
            {
                // ===== 事务第一步：读取原始值（I-03）=====
                newValues = new List<SnapshotValue>();
                foreach (var m in monitors.Where(m => m.Supported))
                {
                    // P3-12：原始亮度快照必须记录实时值（绕过 2s 读缓存）
                    var reading = _monitors.ReadBrightness(m.Id, bypassCache: true);
                    if (reading is not null)
                        newValues.Add(new SnapshotValue(
                            m.Id, reading.Current, SignatureOf(_monitors, m.Id)));
                }

                // ===== 事务第二步：持久化先行；失败 → 中止全部写入（0 次写入）=====
                if (newValues.Count > 0)
                {
                    try
                    {
                        _snapshots.Save(new BrightnessSnapshot { Source = "minimum", Values = newValues });
                        originalSaved = true;
                    }
                    catch (Exception ex)
                    {
                        Log.Error("原始亮度快照保存失败，已拒绝全部调暗（I-03）", ex);
                        foreach (var m in monitors.Where(m => m.Supported))
                            results.Add(new MonitorBrightnessResult
                            {
                                Id = m.Id,
                                Name = m.Name,
                                Success = false,
                                Method = ToMethod(m),
                                Message = "原始亮度记录保存失败，已拒绝调暗以保护恢复能力",
                            });
                        return new BrightnessBatchResult
                        {
                            Results = results,
                            OriginalSaved = false,
                            RestoreAvailable = false,
                        };
                    }
                }

                snapshot = newValues.Count > 0
                    ? new BrightnessSnapshot { Source = "minimum", Values = newValues }
                    : null;
            }

            var coveredIds = snapshot?.Values.Select(v => v.MonitorId).ToHashSet() ?? new HashSet<string>();

            // ===== 事务第三步：逐台写入 =====
            foreach (var m in monitors)
            {
                if (m.Supported)
                {
                    if (!coveredIds.Contains(m.Id))
                    {
                        // I-03：无可信原始值（读取失败/新接入）→ 拒绝调暗
                        results.Add(new MonitorBrightnessResult
                        {
                            Id = m.Id,
                            Name = m.Name,
                            Success = false,
                            Method = ToMethod(m),
                            Message = "无法读取原始亮度，已拒绝调暗以保护恢复能力",
                        });
                        continue;
                    }

                    var prev = _monitors.ReadBrightness(m.Id, bypassCache: true)?.Current;
                    var (ok, verified) = Write(_monitors, m.Id, m.Min, out var error);
                    results.Add(new MonitorBrightnessResult
                    {
                        Id = m.Id,
                        Name = m.Name,
                        Success = ok,
                        Verified = verified,
                        Current = ok && verified ? m.Min : null,
                        Method = ToMethod(m),
                        Previous = prev,
                        Message = ok && !verified ? "已下发但未能读回确认（不报告为已确认成功）" : error,
                    });
                }
                else if (m.Method == BrightnessMethod.None)
                {
                    results.Add(new MonitorBrightnessResult
                    {
                        Id = m.Id,
                        Name = m.Name,
                        Success = false,
                        Method = "none",
                        Message = "显示器不支持硬件亮度调节",
                    });
                }
                // software 降级在下方统一处理
            }

            if (_settings.SoftwareDimEnabled)
            {
                foreach (var m in monitors.Where(m => !m.Supported && m.Bounds.Width > 0))
                {
                    var dimOk = _dim.SetLevel(m.Id, 0); // 覆盖层真实创建才成功（P1-03）
                    results.Add(new MonitorBrightnessResult
                    {
                        Id = m.Id,
                        Name = m.Name,
                        Success = dimOk,
                        Current = dimOk ? 0 : null,
                        Method = dimOk ? "software" : "none",
                        Message = dimOk
                            ? "软件调暗（降级方案，非硬件亮度）"
                            : "软件调暗覆盖层创建失败",
                    });
                }
            }

            return new BrightnessBatchResult
            {
                Results = results,
                OriginalSaved = originalSaved,
                RestoreAvailable = _snapshots.Load() is not null,
            };
        }
    }

    /// <summary>
    /// 恢复最低亮度操作前的原始亮度（软件调暗层一并移除）。
    /// 逐显示器确认：仅成功恢复的项从快照移除；部分失败时保留未恢复记录，
    /// 显示器重新上线后可再次 restore 重试，绝不因单台失败丢弃全部原始亮度（I-04）。
    /// </summary>
    public BrightnessBatchResult RestoreOriginal()
    {
        lock (_gate)
        {
            // AUD-01 同源：快照异常时无法确认原始记录——拒绝恢复（不触碰硬件），如实提示。
            var snapshotLoad = _snapshots.LoadWithStatus();
            if (snapshotLoad.Faulted)
            {
                var fault = _snapshots.FaultMessage ?? "原始亮度记录文件异常";
                Log.Error("亮度快照存储异常，拒绝恢复亮度：" + fault);
                return new BrightnessBatchResult
                {
                    Results = new[]
                    {
                        new MonitorBrightnessResult
                        {
                            Id = "",
                            Name = "亮度恢复",
                            Success = false,
                            Message = fault + "；已拒绝执行恢复（请在电脑端处理异常记录）",
                        },
                    },
                    OriginalSaved = false,
                    RestoreAvailable = false,
                };
            }

            var snapshot = snapshotLoad.Value;
            if (snapshot is null)
            {
                return new BrightnessBatchResult
                {
                    Results = Array.Empty<MonitorBrightnessResult>(),
                    OriginalSaved = false,
                    RestoreAvailable = false,
                };
            }

            var results = new List<MonitorBrightnessResult>();
            var remaining = new List<SnapshotValue>();
            var monitors = _monitors.GetMonitors();

            foreach (var v in snapshot.Values)
            {
                var m = monitors.FirstOrDefault(x => x.Id == v.MonitorId);
                if (m is null)
                {
                    // 离线显示器：保留记录，等待重新上线后重试
                    results.Add(new MonitorBrightnessResult
                    {
                        Id = v.MonitorId,
                        Name = "（已断开）",
                        Success = false,
                        Message = "显示器当前不在线，原始亮度记录已保留",
                    });
                    remaining.Add(v);
                    continue;
                }

                // 快照归属校验：ID 相同但硬件签名已变 → 绝不回写（防跨屏误调）
                if (!OwnershipMatches(_monitors, v))
                {
                    results.Add(new MonitorBrightnessResult
                    {
                        Id = v.MonitorId,
                        Name = m.Name,
                        Success = false,
                        Verified = false,
                        Method = ToMethod(m),
                        Message = "该显示器的硬件身份已变化，为避免误调其他屏已停止回写；记录已保留",
                    });
                    remaining.Add(v);
                    Log.Warn($"亮度恢复跳过 {m.Name}：快照签名与当前显示器签名不一致");
                    continue;
                }

                // B-02：只有「写入成功且读回确认」才算恢复完成。
                // 未确认（读回失败）保留记录可重试——宁可多提示一次，绝不静默丢失原始值。
                var (ok, verified) = Write(_monitors, v.MonitorId, v.Value, out var error);
                var done = ok && verified;
                results.Add(new MonitorBrightnessResult
                {
                    Id = m.Id,
                    Name = m.Name,
                    Success = done,
                    Verified = verified,
                    Current = done ? v.Value : null,
                    Method = ToMethod(m),
                    Message = done
                        ? null
                        : (ok ? "已下发但读回失败，无法确认已恢复" : (error ?? "写入失败")) + "；原始亮度记录已保留",
                });
                if (!done) remaining.Add(v);
            }

            _dim.ClearAll();

            if (remaining.Count == 0)
            {
                _snapshots.Clear();
                Log.Info($"原始亮度恢复完成（{results.Count} 台显示器全部确认）");
            }
            else
            {
                // 仅重写剩余部分（原子写入），已成功项绝不重复回写
                _snapshots.Save(new BrightnessSnapshot { Source = snapshot.Source, Values = remaining });
                Log.Warn($"原始亮度部分恢复：{results.Count(r => r.Success)}/{results.Count} 成功，" +
                         $"{remaining.Count} 台待显示器上线后重试");
            }

            return new BrightnessBatchResult
            {
                Results = results,
                OriginalSaved = false,
                RestoreAvailable = remaining.Count > 0,
            };
        }
    }

    /// <summary>
    /// 当前是否存在可用的原始亮度记录（可执行恢复）。存储异常时按无可用记录处理。
    /// R5：只依赖快照存储自身的短锁，不参与写入 <c>_gate</c>——UI 线程调用时不会因为
    /// DDC 写入（含首次读回不符时的 300ms 重读）而卡住界面。
    /// 不做布尔缓存：快照文件由隐私状态机共用写入，缓存会在隐私进出后陈旧。
    /// </summary>
    public bool IsRestoreAvailable()
    {
        var load = _snapshots.LoadWithStatus();
        return load.Usable && load.Value is not null && load.Value.Values.Count > 0;
    }

    /// <summary>快照存储异常说明（AUD-01 同源）；null = 正常。</summary>
    public string? StoreFaultMessage
    {
        get { lock (_gate) { _snapshots.LoadWithStatus(); return _snapshots.FaultMessage; } }
    }

    /// <summary>人工处置快照存储异常（AUD-01 同源）：隔离损坏文件，内容保留为诊断证据。</summary>
    public string? ResetStoreFault()
    {
        lock (_gate)
        {
            var message = _snapshots.ResetFaultedState();
            if (message is not null) Log.Warn("亮度快照异常已人工处置：" + message);
            return message;
        }
    }

    /// <summary>对单台显示器执行亮度调节（硬件通道优先；明确区分软件降级）。</summary>
    private MonitorBrightnessResult Apply(MonitorInfo m, int value)
    {
        if (m.Supported)
        {
            var prev = _monitors.ReadBrightness(m.Id, bypassCache: true)?.Current;
            var (ok, verified) = Write(_monitors, m.Id, value, out var error);
            return new MonitorBrightnessResult
            {
                Id = m.Id,
                Name = m.Name,
                Success = ok,
                Verified = verified,
                Current = ok && verified ? Math.Clamp(value, m.Min, m.Max) : null,
                Method = ToMethod(m),
                Previous = prev,
                Message = ok && !verified ? "已下发但未能读回确认（不报告为已确认成功）" : error,
            };
        }

        if (_settings.SoftwareDimEnabled && m.Bounds.Width > 0)
        {
            var dimOk = _dim.SetLevel(m.Id, value); // 覆盖层真实创建才成功（P1-03）
            return new MonitorBrightnessResult
            {
                Id = m.Id,
                Name = m.Name,
                Success = dimOk,
                Current = dimOk ? value : null,
                Method = dimOk ? "software" : "none",
                Message = dimOk
                    ? "软件调暗（降级方案，非硬件亮度）"
                    : "软件调暗覆盖层创建失败",
            };
        }

        return new MonitorBrightnessResult
        {
            Id = m.Id,
            Name = m.Name,
            Success = false,
            Method = "none",
            Message = "显示器不支持硬件亮度调节",
        };
    }

    /// <summary>
    /// 写入硬件亮度并区分「已确认 / 未确认 / 被拒绝」（B-02）。
    /// 实现方未提供确认通道（测试替身/老实现）时，按返回 true 即已确认处理。
    /// </summary>
    internal static (bool Ok, bool Verified) Write(
        IMonitorService monitors, string monitorId, int value, out string? error)
    {
        if (monitors is Monitors.IMonitorWriteVerification v)
        {
            var ok = v.TryWriteBrightness(monitorId, value, out var verdict, out error);
            return (ok, verdict == Monitors.WriteVerdict.Confirmed);
        }
        var written = monitors.WriteBrightness(monitorId, value, out error);
        return (written, written);
    }

    /// <summary>
    /// 快照归属校验：待恢复记录里的硬件签名必须与当前同名显示器的实际签名一致，
    /// 否则说明该 ID 已指向另一块物理屏（登记表重建/兜底 ID 冲突）——
    /// 此时绝不回写，避免把 A 屏的原始亮度写给 B 屏。
    /// </summary>
    internal static bool OwnershipMatches(IMonitorService monitors, SnapshotValue v)
    {
        if (string.IsNullOrEmpty(v.Signature)) return true; // 旧版记录无签名信息：按原行为处理
        var now = SignatureOf(monitors, v.MonitorId);
        return now is null || string.Equals(now, v.Signature, StringComparison.Ordinal);
    }

    /// <summary>当前显示器硬件签名（快照归属校验用；无签名通道时返回 null）。</summary>
    internal static string? SignatureOf(IMonitorService monitors, string monitorId) =>
        monitors is Monitors.IMonitorIdentity id ? id.SignatureOf(monitorId) : null;

    private static string ToMethod(MonitorInfo m) => m.Method switch
    {
        BrightnessMethod.Ddc => "ddc",
        BrightnessMethod.Wmi => "wmi",
        BrightnessMethod.Software => "software",
        _ => "none",
    };
}
