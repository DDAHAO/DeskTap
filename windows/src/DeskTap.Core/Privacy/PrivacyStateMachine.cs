using DeskTap.Core.Audio;
using DeskTap.Core.Brightness;
using DeskTap.Core.Desktop;
using DeskTap.Core.Dim;
using DeskTap.Core.Logging;
using DeskTap.Core.Monitors;
using DeskTap.Core.Settings;
using DeskTap.Core.State;

namespace DeskTap.Core.Privacy;

/// <summary>
/// 隐私模式状态机（V1.0.2 重设计）：
///   Idle →(enter)→ Entering → Active →(exit)→ Exiting → Idle
/// 核心规则：
///   - Enter 前置吸收残留记录（privacy 持久化残留 + 亮度快照，含离线显示器），
///     绝不把当前（已调暗）亮度当作新的原始值（N-07）。
///   - 先持久化快照，后执行修改；持久化失败 → 中止全部调暗（I-03）。
///   - 读不到原始亮度的显示器拒绝硬件调暗，结果如实 FAILED（I-03/N-05）。
///   - Exit = 恢复现场：逐台恢复亮度 → 未恢复项移交亮度快照通道（唯一事实来源）→
///     恢复 DeskTap 管理的窗口（以待恢复记录为准，不再依赖 DesktopWasVisible 布尔，N-01）。
///   - Exit 异常：保留持久化 active（可重试），状态机回到 Active，不虚报已恢复（N-07）。
///   - 崩溃自愈：窗口恢复条件独立于亮度快照数量（N-14）；移交失败不删除记录（N-06）。
/// 注意：隐私模式组合「显示桌面 + 最低亮度」，不是系统锁屏，不提供安全访问控制。
/// </summary>
public sealed class PrivacyStateMachine
{
    private readonly IMonitorService _monitors;
    private readonly IDesktopService _desktop;
    private readonly ISnapshotStore _brightnessSnapshots; // 待恢复亮度唯一事实来源
    private readonly IDimManager _dim;
    private readonly AppSettings _settings;
    private readonly AudioService? _audio;
    private readonly object _gate = new();
    private readonly string _path;
    private readonly SemaphoreSlim _busy = new(1, 1);

    private PrivacyState _state = PrivacyState.Idle;
    private DateTime? _enteredAtUtc;

    public PrivacyStateMachine(
        IMonitorService monitors,
        IDesktopService desktop,
        ISnapshotStore brightnessSnapshots,
        IDimManager dim,
        AppSettings settings,
        string dataDir,
        AudioService? audio = null)
    {
        _monitors = monitors;
        _desktop = desktop;
        _brightnessSnapshots = brightnessSnapshots;
        _dim = dim;
        _settings = settings;
        _audio = audio;
        _path = Path.Combine(dataDir, "privacy-state.json");

        // 热插拔时若处于 Active，自动把新显示器纳入快照并调暗
        _monitors.MonitorsChanged += OnMonitorsChanged;
    }

    public PrivacyState State
    {
        get { lock (_gate) return _state; }
    }

    public PrivacyStatusInfo Status
    {
        get
        {
            lock (_gate)
                return new PrivacyStatusInfo(
                    ToWire(_state),
                    _state == PrivacyState.Active ? _enteredAtUtc : null);
        }
    }

    public event Action? StateChanged;

    private void SetState(PrivacyState state)
    {
        lock (_gate) _state = state;
        StateChanged?.Invoke();
    }

    // ============ 进入 ============

    /// <summary>进入隐私模式：吸收残留 → 持久化快照 → 显示桌面 → 全部显示器最低亮度。</summary>
    public PrivacyEnterResult Enter()
    {
        _busy.Wait();
        try
        {
            lock (_gate)
            {
                if (_state != PrivacyState.Idle)
                {
                    // 幂等：已在隐私模式（或正在切换）中，不覆盖快照
                    Log.Info("隐私模式 enter 请求但已处于 " + _state);
                    return new PrivacyEnterResult
                    {
                        State = ToWire(_state),
                        BrightnessSaved = false,
                        DesktopShown = _desktop.DesktopVisible,
                        DesktopFullyHidden = _desktop.DesktopVisible,
                        Results = Array.Empty<MonitorBrightnessResult>(),
                    };
                }
            }

            // AUD-01 同源：privacy-state 或亮度快照异常时无法确认残留原始值——
            // 拒绝进入（绝不把已调暗值当新原值，也不覆盖异常文件）。
            var residualLoad = LoadPersistedWithStatus();
            var pendingLoad = _brightnessSnapshots.LoadWithStatus();
            if (residualLoad.Faulted || pendingLoad.Faulted)
            {
                var fault = (residualLoad.Faulted ? residualLoad.Detail : pendingLoad.Detail) ?? "记录文件异常";
                Log.Error("隐私模式进入中止：恢复记录存储异常（无法确认残留原始亮度）：" + fault);
                var mons = _monitors.GetMonitors();
                return new PrivacyEnterResult
                {
                    State = "idle",
                    BrightnessSaved = false,
                    DesktopShown = false,
                    Results = mons.Where(m => m.Supported).Select(m => new MonitorBrightnessResult
                    {
                        Id = m.Id,
                        Name = m.Name,
                        Success = false,
                        Method = MethodName(m),
                        Message = "恢复记录文件异常，已拒绝进入隐私模式以保护原始亮度（请在电脑端处理异常记录）",
                    }).ToList(),
                };
            }

            SetState(PrivacyState.Entering);

            // 1) 收集原始亮度。优先级（真值优先，N-07/I-04）：
            //    a. privacy 持久化残留（上次异常退出遗留的真值）
            //    b. 亮度快照记录（最低亮度未恢复，含已离线显示器的记录）
            //    c. 实时读取（bypassCache；读不到 → 该显示器拒绝调暗）
            var monitors = _monitors.GetMonitors();
            var snapshot = new List<PrivacySnapshotValue>();
            var unreadable = new List<MonitorInfo>();
            var absorbedMonitorIds = new HashSet<string>();
            var residual = residualLoad.Value;
            if (residual is not null && residual.Snapshot.Count > 0)
                Log.Warn($"发现上次异常退出残留的隐私状态（{residual.Snapshot.Count} 台原始亮度记录），已吸收为真值");

            foreach (var m in monitors.Where(m => m.Supported))
            {
                var residualValue = residual?.Snapshot.FirstOrDefault(s => s.MonitorId == m.Id);
                if (residualValue is not null)
                {
                    snapshot.Add(residualValue);
                    absorbedMonitorIds.Add(m.Id);
                    continue;
                }

                var pending = pendingLoad.Value?.Values.FirstOrDefault(v => v.MonitorId == m.Id);
                if (pending is not null)
                {
                    snapshot.Add(new PrivacySnapshotValue(
                        m.Id, m.Name, pending.Value, MethodName(m), pending.Signature));
                    absorbedMonitorIds.Add(m.Id);
                    continue;
                }

                // P3-12：原始亮度快照必须记录实时值（绕过 2s 读缓存）
                var reading = _monitors.ReadBrightness(m.Id, bypassCache: true);
                if (reading is not null)
                    snapshot.Add(new PrivacySnapshotValue(m.Id, m.Name, reading.Current,
                        MethodName(m), BrightnessService.SignatureOf(_monitors, m.Id)));
                else
                    unreadable.Add(m); // I-03：读不到原始值 → 拒绝调暗该显示器
            }

            // 离线显示器的待恢复记录（b 类补充）：显示器当前不在枚举结果中，也必须吸收保留
            var pendingStore = pendingLoad.Value;
            if (pendingStore is not null)
            {
                foreach (var v in pendingStore.Values)
                {
                    if (snapshot.Any(s => s.MonitorId == v.MonitorId)) continue;
                    snapshot.Add(new PrivacySnapshotValue(v.MonitorId, "（已断开）", v.Value,
                        "unknown", v.Signature));
                    absorbedMonitorIds.Add(v.MonitorId);
                }
            }

            // 2) 先持久化（任何修改发生之前，I-03）；失败 → 中止全部调暗
            var desktopWasVisible = _desktop.DesktopVisible;
            if (!TrySavePersisted(new PrivacyPersistedState
                {
                    State = "active",
                    Snapshot = snapshot,
                    DesktopWasVisible = desktopWasVisible,
                }))
            {
                // I-03：快照未能落盘 → 不隐藏桌面、不调暗任何显示器，
                // 绝不制造「已调暗但无原始值记录」的不可逆状态
                Log.Error("隐私模式进入中止：原始亮度快照持久化失败（未执行任何修改）");
                SetState(PrivacyState.Idle);
                return new PrivacyEnterResult
                {
                    State = "idle",
                    BrightnessSaved = false,
                    DesktopShown = false,
                    Results = monitors.Where(m => m.Supported).Select(m => new MonitorBrightnessResult
                    {
                        Id = m.Id,
                        Name = m.Name,
                        Success = false,
                        Method = MethodName(m),
                        Message = "原始亮度记录写入失败，已取消隐私模式以保护恢复能力",
                    }).ToList(),
                };
            }

            // 3) 吸收提交：清除已纳入快照的亮度快照记录（此刻记录已安全落盘）
            if (absorbedMonitorIds.Count > 0 && pendingStore is not null)
            {
                _brightnessSnapshots.Clear();
                Log.Info($"隐私模式吸收了 {absorbedMonitorIds.Count} 条待恢复亮度记录（含离线显示器）");
            }

            // 4) 显示桌面（硬失败 → 回滚，不虚报已隐藏；部分窗口不响应 MinimizeAll 属可如实降级）
            var shown = _desktop.Show();
            if (!shown.Success)
            {
                RollbackAfterShowFailure(snapshot, absorbedMonitorIds);
                throw new InvalidOperationException(shown.Error ?? "显示桌面失败");
            }

            // 5) 全部显示器降至最低亮度（单台失败不阻塞其他显示器）
            var results = new List<MonitorBrightnessResult>();
            foreach (var m in monitors.Where(m => m.Supported))
            {
                if (unreadable.Contains(m))
                {
                    // I-03：无可信原始值 → 拒绝硬件调暗，绝不出现「无快照也调暗」
                    results.Add(new MonitorBrightnessResult
                    {
                        Id = m.Id,
                        Name = m.Name,
                        Success = false,
                        Method = MethodName(m),
                        Message = "无法读取原始亮度，已拒绝调暗以保护恢复能力",
                    });
                    continue;
                }

                var (ok, verified) = BrightnessService.Write(_monitors, m.Id, m.Min, out var error);
                results.Add(new MonitorBrightnessResult
                {
                    Id = m.Id,
                    Name = m.Name,
                    Success = ok,
                    Verified = verified,
                    Current = ok && verified ? m.Min : null,
                    Method = MethodName(m),
                    Message = ok && !verified ? "已调暗但未能读回确认" : error,
                });
            }

            // 6) 软件调暗降级（仅在用户显式开启时；创建失败如实上报，不虚报已调暗）
            if (_settings.SoftwareDimEnabled)
            {
                foreach (var m in monitors.Where(m => !m.Supported && m.Bounds.Width > 0))
                {
                    var dimOk = _dim.SetLevel(m.Id, 0);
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

            // 6.5) 隐私联动静音（v1.2.0，逐台电脑独立开关，默认关闭）。
            // AudioService 内部遵守「先读取 → 落盘并回读 → 才静音」；失败只降级整体结论，
            // 不掩盖窗口/亮度的真实结果。
            AudioOperationResult? audioResult = null;
            if (_settings.PrivacyMuteAudio && _audio is not null)
            {
                audioResult = _audio.MuteForPrivacy();
                if (!audioResult.Success || !audioResult.Verified)
                    Log.Warn($"隐私联动静音未完全成功：{audioResult.Message ?? audioResult.Outcome}");
                else
                    Log.Info($"隐私联动静音完成（端点 {audioResult.EndpointName}，音量保持 {audioResult.Volume}%）");
            }

            SetState(PrivacyState.Active);
            lock (_gate) _enteredAtUtc = DateTime.UtcNow;
            Log.Info($"隐私模式已激活（亮度 {snapshot.Count} 台，桌面隐藏完整={shown.DesktopVisible}，" +
                     $"调暗 {results.Count(r => r.Success && r.Verified)}/{results.Count}，" +
                     $"静音 {(audioResult is null ? "未启用" : audioResult.Outcome)}）");

            return new PrivacyEnterResult
            {
                State = "active",
                BrightnessSaved = snapshot.Count > 0,
                DesktopShown = shown.Success,
                // I-01：桌面「完全隐藏」以真实枚举结果为准，不用内部布尔冒充
                DesktopFullyHidden = shown.DesktopVisible,
                Results = results,
                Audio = audioResult,
            };
        }
        catch (Exception ex)
        {
            Log.Error("进入隐私模式失败", ex);
            // 持久化残留已由 RollbackAfterShowFailure 处理（或本就未落盘成功）
            RollbackToIdle();
            return new PrivacyEnterResult
            {
                State = "idle",
                BrightnessSaved = false,
                DesktopShown = false,
                Results = Array.Empty<MonitorBrightnessResult>(),
            };
        }
        finally
        {
            _busy.Release();
        }
    }

    // ============ 退出（恢复现场）============

    /// <summary>退出隐私模式：恢复亮度 → 移交未恢复项 → 恢复 DeskTap 管理的窗口。</summary>
    public PrivacyExitResult Exit()
    {
        _busy.Wait();
        try
        {
            var persistedLoad = LoadPersistedWithStatus();
            // AUD-01 同源：privacy-state 异常时无法确认原始记录——拒绝退出（不触碰硬件、不清除文件）
            if (persistedLoad.Faulted)
            {
                var fault = persistedLoad.Detail ?? "隐私状态文件异常";
                Log.Error("隐私模式退出中止：privacy-state 异常（无法确认原始亮度记录）：" + fault);
                return new PrivacyExitResult
                {
                    State = ToWire(_state),
                    BrightnessRestored = false,
                    WindowsRestored = false,
                    Results = new List<MonitorBrightnessResult>
                    {
                        new()
                        {
                            Id = "", Name = "隐私恢复", Success = false,
                            Message = "隐私状态文件异常，已拒绝退出以保护原始亮度（请在电脑端处理异常记录）",
                        },
                    },
                };
            }
            var persisted = persistedLoad.Value;
            lock (_gate)
            {
                if (_state == PrivacyState.Idle && persisted is null)
                {
                    // 幂等：本来就没在隐私模式，也无待恢复记录
                    return new PrivacyExitResult
                    {
                        State = "idle",
                        BrightnessRestored = false,
                        WindowsRestored = false,
                        Results = Array.Empty<MonitorBrightnessResult>(),
                    };
                }
            }

            SetState(PrivacyState.Exiting);
            var snapshot = persisted?.Snapshot ?? new List<PrivacySnapshotValue>();
            var results = new List<MonitorBrightnessResult>();
            var anyRestored = false;
            var unrestored = new List<PrivacySnapshotValue>();

            var monitors = _monitors.GetMonitors();
            foreach (var v in snapshot)
            {
                var m = monitors.FirstOrDefault(x => x.Id == v.MonitorId);
                if (m is null)
                {
                    // 离线显示器：记录移交亮度恢复通道，绝不丢弃原始值
                    results.Add(new MonitorBrightnessResult
                    {
                        Id = v.MonitorId,
                        Name = v.MonitorName,
                        Success = false,
                        Method = v.Method,
                        Message = "显示器当前不在线，原始亮度记录已保留",
                    });
                    unrestored.Add(v);
                    continue;
                }

                // 快照归属校验：ID 相同但硬件签名已变 → 拒绝回写，避免误调另一块屏
                if (!BrightnessService.OwnershipMatches(_monitors,
                        new Brightness.SnapshotValue(v.MonitorId, v.Value, v.Signature)))
                {
                    results.Add(new MonitorBrightnessResult
                    {
                        Id = m.Id,
                        Name = m.Name,
                        Success = false,
                        Verified = false,
                        Method = MethodName(m),
                        Message = "显示器硬件身份已变化，已停止回写以免误调其他屏；记录已保留",
                    });
                    unrestored.Add(v);
                    continue;
                }

                // B-02：只有「写入成功且读回确认」才算恢复完成，未确认一律保留记录
                var (ok, verified) = BrightnessService.Write(_monitors, v.MonitorId, v.Value, out var error);
                var done = ok && verified;
                anyRestored |= done;
                if (!done) unrestored.Add(v);
                results.Add(new MonitorBrightnessResult
                {
                    Id = m.Id,
                    Name = m.Name,
                    Success = done,
                    Verified = verified,
                    Current = done ? v.Value : null,
                    Method = MethodName(m),
                    Message = done
                        ? null
                        : (ok ? "已下发但读回失败，无法确认已恢复" : (error ?? "写入失败")) + "；原始亮度记录已保留",
                });
            }

            _dim.ClearAll();

            // 移交未恢复项到亮度快照通道（单一事实来源，I-04）。
            // 移交成功 → privacy-state 可清除（记录已安全存在于 brightness-snapshot.json，
            // 由 /brightness restore 与托盘紧急恢复继续重试）；移交失败 → 保留 privacy-state（N-06）。
            var transferOk = unrestored.Count == 0 || TransferSnapshot(unrestored);

            // 恢复 DeskTap 管理的窗口（N-01：以待恢复记录/真实状态为准，不依赖 DesktopWasVisible）。
            // 窗口所有权已持久化在 window-ownership.json（由 ShellDesktopService 唯一持有），
            // 因此本文件清除后，未恢复窗口仍然可以在「恢复窗口 / 恢复现场 / 启动自愈」中重试（B-01）。
            var windowsRestored = true;
            var windowsPending = 0;
            if (persisted is null || !persisted.PendingBrightnessOnly || _desktop.PendingRestoreCount > 0)
            {
                var r = _desktop.Restore();
                windowsRestored = r.Success;
                windowsPending = r.Pending;
            }

            // 隐私联动静音恢复：只恢复 privacy 来源的记录，最低音量记录继续保留。
            // 音频失败不改变窗口/亮度的结果，只让整体结论降级为部分完成。
            AudioOperationResult? audioResult = null;
            if (_audio is not null && (_settings.PrivacyMuteAudio || _audio.HasPrivacyPending))
            {
                audioResult = _audio.RestorePrivacy();
                if (!audioResult.Success || !audioResult.Verified)
                    Log.Warn($"隐私退出：系统音量未完全恢复（{audioResult.Message ?? audioResult.Outcome}），记录保留");
            }

            if (transferOk)
            {
                // I-04：删除失败 = 记录仍在，必须如实保留可恢复状态（不得静默当作已清除）
                if (!ClearPersisted() && unrestored.Count > 0)
                    Log.Warn("privacy-state 清除失败：记录仍在磁盘，下次退出/启动自愈会继续核对");
                if (unrestored.Count > 0)
                    Log.Warn($"隐私模式退出但 {unrestored.Count} 台显示器未恢复亮度，" +
                             "记录已移交亮度快照通道（可经恢复亮度重试）");
                if (windowsPending > 0)
                    Log.Warn($"隐私模式退出后仍有 {windowsPending} 个窗口未恢复（记录已保留，可单独重试）");
            }
            else
            {
                // I-04/N-06：移交失败 → 记录必须保留在本文件，绝不删除原始亮度
                SavePersisted(new PrivacyPersistedState
                {
                    State = "idle",
                    Snapshot = unrestored.Count > 0 ? unrestored : snapshot,
                    DesktopWasVisible = persisted?.DesktopWasVisible ?? true,
                    PendingBrightnessOnly = true,
                });
                Log.Warn($"隐私模式退出且亮度记录移交失败，{unrestored.Count} 台记录保留待重试");
            }

            SetState(PrivacyState.Idle);
            lock (_gate) _enteredAtUtc = null;
            Log.Info($"隐私模式已退出（亮度确认恢复 {results.Count(r => r.Success && r.Verified)}/{results.Count}，" +
                     $"窗口恢复 {windowsRestored}，仍待恢复窗口 {windowsPending}）");

            return new PrivacyExitResult
            {
                State = "idle",
                BrightnessRestored = anyRestored || results.Count == 0,
                WindowsRestored = windowsRestored,
                WindowsPending = windowsPending,
                Results = results,
                Audio = audioResult,
            };
        }
        catch (Exception ex)
        {
            Log.Error("退出隐私模式失败", ex);
            // N-07：exit 异常不得丢失/伪造完成——保留持久化 active 状态（可重试），
            // 状态机回到 Active，如实上报失败，绝不 SetState(Idle) 装作已恢复。
            lock (_gate)
            {
                var persisted = LoadPersisted();
                if (persisted is not null && persisted.State == "active")
                    SetState(PrivacyState.Active);
                else
                    SetState(PrivacyState.Idle);
            }
            return new PrivacyExitResult
            {
                State = ToWire(State),
                BrightnessRestored = false,
                WindowsRestored = false,
                Results = Array.Empty<MonitorBrightnessResult>(),
            };
        }
        finally
        {
            _busy.Release();
        }
    }

    // ============ 启动自愈 ============

    /// <summary>
    /// 进程启动时调用：若上次运行遗留未完成的恢复（entering/active/exiting，
    /// 或退出时部分显示器失败留下的待恢复记录），自动恢复亮度（及窗口）。
    /// 窗口恢复条件独立于亮度快照数量（N-14）。
    /// </summary>
    public bool RecoverIfNeeded()
    {
        var persistedLoad = LoadPersistedWithStatus();
        // AUD-01 同源：异常文件不得解释为「无残留」后静默跳过——如实报错并保留文件待人工处置
        if (persistedLoad.Faulted)
        {
            Log.Error("启动自愈：privacy-state 异常，无法确认残留原始亮度，保留文件待人工处置：" +
                      persistedLoad.Detail);
            return false;
        }
        var persisted = persistedLoad.Value;
        if (persisted is null)
            return false;

        Log.Warn($"检测到上次异常退出（状态 {persisted.State}，亮度记录 {persisted.Snapshot.Count} 条），执行自动恢复");
        _busy.Wait();
        try
        {
            var monitors = _monitors.GetMonitors();
            var restored = 0;
            var unrestored = new List<PrivacySnapshotValue>();
            foreach (var v in persisted.Snapshot)
            {
                var m = monitors.FirstOrDefault(x => x.Id == v.MonitorId);
                if (m is null)
                {
                    unrestored.Add(v); // 离线：保留记录
                    continue;
                }
                if (!BrightnessService.OwnershipMatches(_monitors,
                        new Brightness.SnapshotValue(v.MonitorId, v.Value, v.Signature)))
                {
                    Log.Warn($"启动自愈跳过 {m.Name}：快照签名与当前显示器签名不一致（拒绝误调其他屏）");
                    unrestored.Add(v);
                    continue;
                }
                // B-02：自愈同样要求读回确认，未确认保留记录待重试
                var (ok, verified) = BrightnessService.Write(_monitors, v.MonitorId, v.Value, out _);
                if (ok && verified) restored++;
                else unrestored.Add(v);
            }
            _dim.ClearAll();

            var transferOk = unrestored.Count == 0 || TransferSnapshot(unrestored);
            if (unrestored.Count > 0)
                Log.Warn($"崩溃自愈后仍有 {unrestored.Count} 台显示器亮度未恢复" +
                         (transferOk ? "，已移交亮度快照通道待重试" : "，移交失败：privacy-state 保留待重试"));

            // 窗口恢复（B-01）：
            //   1) 有持久化所有权记录 → 按记录逐个恢复并复核真实状态（生产同款路径，最准确）；
            //   2) 无记录但进入前桌面不可见（老版本遗留/记录写入前崩溃）→ 退回尽力恢复全部最小化窗口。
            // 条件独立于亮度快照数量（N-14），不再受 DesktopWasVisible 单一布尔支配。
            var windowsPending = 0;
            if (_desktop.PendingRestoreCount > 0)
            {
                var r = _desktop.Restore();
                windowsPending = r.Pending;
                if (!r.Success)
                    Log.Warn("启动自愈：按持久窗口记录恢复不完整（记录已保留）: " + (r.Error ?? r.Outcome));
            }
            else if (!persisted.DesktopWasVisible && !persisted.PendingBrightnessOnly)
            {
                var r = _desktop.RestoreAllIconic();
                windowsPending = r.Pending;
                if (!r.Success)
                    Log.Warn("启动自愈：窗口尽力恢复不完整（记录已保留）: " + (r.Error ?? r.Outcome));
            }

            if (transferOk)
            {
                // 记录已安全移交亮度快照通道 → privacy-state 可清除（单一事实来源）
                if (!ClearPersisted())
                    Log.Warn("启动自愈：privacy-state 清除失败，记录仍在磁盘");
                if (unrestored.Count > 0)
                    Log.Warn($"启动自愈后仍有 {unrestored.Count} 台显示器亮度未恢复，" +
                             "记录已移交亮度快照通道（可经恢复亮度重试）");
                if (windowsPending > 0)
                    Log.Warn($"启动自愈后仍有 {windowsPending} 个窗口未恢复，可经「恢复窗口」重试");
            }
            else
            {
                // I-04/N-06：移交失败时必须保留 privacy-state.json（不得删除原始亮度记录）
                SavePersisted(new PrivacyPersistedState
                {
                    State = "idle",
                    Snapshot = unrestored.Count > 0 ? unrestored : persisted.Snapshot,
                    DesktopWasVisible = persisted.DesktopWasVisible,
                    PendingBrightnessOnly = true,
                });
            }

            // 隐私联动静音的崩溃自愈：只恢复 privacy 来源记录，失败保留记录。
            if (_audio is not null && _audio.HasPrivacyPending)
            {
                var audio = _audio.RecoverOnStartup();
                if (!audio.Success || !audio.Verified)
                    Log.Warn($"启动自愈：隐私静音未完全恢复（{audio.Message ?? audio.Outcome}）");
            }

            SetState(PrivacyState.Idle);
            Log.Info($"异常退出恢复完成（亮度 {restored}/{persisted.Snapshot.Count}）");
            return true;
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>
    /// 把未恢复的亮度值移交亮度快照通道（合并已有记录，按显示器 id 去重）。
    /// 返回是否保存成功——失败时调用方必须保留源记录（I-04/N-06）。
    /// </summary>
    private bool TransferSnapshot(List<PrivacySnapshotValue> values)
    {
        try
        {
            // AUD-01 同源：快照文件异常时无法确认既有记录——拒绝移交（不覆盖异常文件），
            // 源记录保留，等待人工处理快照异常后重试。
            var existingLoad = _brightnessSnapshots.LoadWithStatus();
            if (existingLoad.Faulted)
            {
                Log.Error("亮度快照存储异常，拒绝移交未恢复亮度记录（避免覆盖无法确认的既有记录）：" +
                          (_brightnessSnapshots.FaultMessage ?? existingLoad.Detail));
                return false;
            }
            var existing = existingLoad.Value;
            var merged = existing is null
                ? new List<SnapshotValue>()
                : new List<SnapshotValue>(existing.Values);
            foreach (var v in values)
            {
                // 同显示器已有记录时保留更早的原始值（更早值才是「真正的原始」）
                if (merged.All(s => s.MonitorId != v.MonitorId))
                    merged.Add(new SnapshotValue(v.MonitorId, v.Value, v.Signature));
            }
            if (merged.Count > 0)
            {
                _brightnessSnapshots.Save(new BrightnessSnapshot
                {
                    Source = existing?.Source == "minimum" ? "minimum" : "privacy",
                    Values = merged,
                });
                // 回读确认（I-04）：亮度快照通道是未恢复项的唯一事实来源，
                // 未确认落盘就删除 privacy-state 会造成原始亮度永久丢失
                return _brightnessSnapshots.Load() is not null;
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("移交未恢复亮度记录失败", ex);
            return false;
        }
    }

    /// <summary>show 失败回滚：尚未调暗任何显示器，只需把吸收的记录写回亮度快照通道。</summary>
    private void RollbackAfterShowFailure(
        List<PrivacySnapshotValue> snapshot,
        HashSet<string> absorbedMonitorIds)
    {
        try
        {
            // 吸收的记录写回亮度快照通道（尽力而为；失败则保留 privacy-state 为 pending）
            var toWriteBack = snapshot
                .Where(s => absorbedMonitorIds.Contains(s.MonitorId))
                .Select(s => new SnapshotValue(s.MonitorId, s.Value, s.Signature))
                .ToList();
            var writeBackOk = toWriteBack.Count == 0;
            if (!writeBackOk)
            {
                try
                {
                    // AUD-01 同源：快照异常时不覆盖——写回按失败处理，保留 privacy-state 待重试
                    var existingLoad = _brightnessSnapshots.LoadWithStatus();
                    if (existingLoad.Faulted)
                    {
                        Log.Error("回滚：亮度快照存储异常，拒绝写回吸收记录：" +
                                  (_brightnessSnapshots.FaultMessage ?? existingLoad.Detail));
                    }
                    else
                    {
                        var existing = existingLoad.Value;
                        var merged = existing is null
                            ? new List<SnapshotValue>()
                            : new List<SnapshotValue>(existing.Values);
                        foreach (var v in toWriteBack)
                            if (merged.All(s => s.MonitorId != v.MonitorId))
                                merged.Add(v);
                        _brightnessSnapshots.Save(new BrightnessSnapshot
                        {
                            Source = existing?.Source == "minimum" ? "minimum" : "privacy",
                            Values = merged,
                        });
                        // 回读确认（I-04）：没落盘的写回不能当作安全
                        writeBackOk = merged.Count == 0 || _brightnessSnapshots.Load() is not null;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("回滚：吸收记录写回亮度快照通道失败", ex);
                }
            }

            if (writeBackOk && !ClearPersisted())
                Log.Warn("回滚：privacy-state 清除失败，记录仍在磁盘（下次启动会继续核对）");
            else if (!writeBackOk)
                SavePersisted(new PrivacyPersistedState
                {
                    State = "idle",
                    Snapshot = snapshot,
                    DesktopWasVisible = true,
                    PendingBrightnessOnly = true,
                });
        }
        catch (Exception ex)
        {
            Log.Error("show 失败回滚异常（保留记录）", ex);
        }
    }

    private void RollbackToIdle()
    {
        // Enter 失败路径：此刻可能尚未调暗任何显示器（show 失败先于调暗）。
        // 残留持久化仅含吸收来的原始值（无修改发生）→ 写回亮度快照通道后清除。
        try
        {
            var persisted = LoadPersisted();
            if (persisted is not null)
            {
                var writeBackOk = persisted.Snapshot.Count == 0;
                if (!writeBackOk)
                {
                    try
                    {
                        // AUD-01 同源：快照异常时不覆盖——写回按失败处理，保留 privacy-state 待重试
                        var existingLoad = _brightnessSnapshots.LoadWithStatus();
                        if (existingLoad.Faulted)
                        {
                            Log.Error("回滚：亮度快照存储异常，拒绝写回原始值：" +
                                      (_brightnessSnapshots.FaultMessage ?? existingLoad.Detail));
                        }
                        else
                        {
                            var existing = existingLoad.Value;
                            var merged = existing is null
                                ? new List<SnapshotValue>()
                                : new List<SnapshotValue>(existing.Values);
                            foreach (var v in persisted.Snapshot)
                                if (merged.All(s => s.MonitorId != v.MonitorId))
                                    merged.Add(new SnapshotValue(v.MonitorId, v.Value, v.Signature));
                            _brightnessSnapshots.Save(new BrightnessSnapshot
                            {
                                Source = existing?.Source == "minimum" ? "minimum" : "privacy",
                                Values = merged,
                            });
                            writeBackOk = merged.Count == 0 || _brightnessSnapshots.Load() is not null;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error("回滚：原始值写回亮度快照通道失败", ex);
                    }
                }
                if (writeBackOk && !ClearPersisted())
                    Log.Warn("回滚：privacy-state 清除失败，记录仍在磁盘");
                else if (!writeBackOk)
                    SavePersisted(persisted with { State = "idle", PendingBrightnessOnly = true });
            }
            _dim.ClearAll();
        }
        catch (Exception ex)
        {
            Log.Error("回滚失败", ex);
        }
        finally
        {
            SetState(PrivacyState.Idle);
        }
    }

    // ============ 热插拔联动 ============

    /// <summary>
    /// 隐私模式进行中接入新显示器（B-02 严格事务顺序）：
    ///   读取原始值 → 落盘成功 → 才允许调暗该屏。
    /// 读不到原始值或持久化失败时：该屏保持原亮度不动（宁可少暗一块，绝不丢失可恢复性）。
    /// </summary>
    private void OnMonitorsChanged()
    {
        PrivacyState state;
        lock (_gate) state = _state;
        if (state != PrivacyState.Active) return;

        _busy.Wait();
        try
        {
            var persisted = LoadPersisted();
            if (persisted is null || persisted.State != "active") return;

            var monitors = _monitors.GetMonitors();
            var dimQueue = new List<(MonitorInfo M, int Min)>();

            foreach (var m in monitors.Where(m => m.Supported))
            {
                if (persisted.Snapshot.Any(s => s.MonitorId == m.Id)) continue;

                // 1) 读原值
                var reading = _monitors.ReadBrightness(m.Id, bypassCache: true);
                if (reading is null)
                {
                    Log.Warn($"热插拔：新显示器 {m.Name} 原始亮度读取失败，已拒绝调暗（I-03）");
                    continue;
                }

                // 2) 先落盘
                var candidate = persisted with
                {
                    Snapshot = persisted.Snapshot.Append(new PrivacySnapshotValue(
                        m.Id, m.Name, reading.Current, MethodName(m),
                        BrightnessService.SignatureOf(_monitors, m.Id))).ToList(),
                };
                if (!TrySavePersisted(candidate))
                {
                    Log.Error($"热插拔：新显示器 {m.Name} 原始值持久化失败，已拒绝调暗（I-03）");
                    continue;
                }
                persisted = candidate;

                // 3) 落盘成功后才允许修改硬件
                dimQueue.Add((m, m.Min));
            }

            foreach (var (m, min) in dimQueue)
            {
                var (ok, verified) = BrightnessService.Write(_monitors, m.Id, min, out var error);
                if (!ok) Log.Warn($"热插拔调暗失败 {m.Name}: {error}");
                else if (!verified) Log.Warn($"热插拔调暗未确认 {m.Name}：{error ?? "读回失败"}");
            }

            if (_settings.SoftwareDimEnabled && dimQueue.Count > 0)
            {
                foreach (var m in monitors.Where(m => !m.Supported && m.Bounds.Width > 0 &&
                                                      persisted.Snapshot.All(s => s.MonitorId != m.Id)))
                {
                    _dim.SetLevel(m.Id, 0);
                }
            }

            if (dimQueue.Count > 0)
                Log.Info($"隐私模式下热插拔：{dimQueue.Count} 台新显示器已先保存原始值再调暗");
        }
        finally
        {
            _busy.Release();
        }
    }

    // ============ 持久化 ============

    private PrivacyPersistedState? LoadPersisted()
    {
        lock (_gate) return JsonFile.Load<PrivacyPersistedState>(_path);
    }

    /// <summary>
    /// 带状态加载（AUD-01 同源）：privacy-state 损坏/不可读/备份不可信时绝不解释为「无残留」——
    /// 否则 enter 会把当前（可能已调暗）亮度当作新原始值，exit/自愈会清除损坏文件丢失真值。
    /// </summary>
    private StateLoadResult<PrivacyPersistedState> LoadPersistedWithStatus()
    {
        lock (_gate) return JsonFile.LoadWithStatus<PrivacyPersistedState>(
            _path, null, s => s.Snapshot.Count == 0);
    }

    /// <summary>隐私状态文件异常说明（AUD-01 同源）；null = 正常。供托盘与待恢复状态展示。</summary>
    public string? StoreFaultMessage
    {
        get
        {
            var r = LoadPersistedWithStatus();
            return r.Faulted ? "隐私状态文件异常（" + (r.Detail ?? r.Status.ToString()) + "）" : null;
        }
    }

    /// <summary>人工处置隐私状态文件异常：隔离损坏文件（内容保留为诊断证据），仅限电脑端本地调用。</summary>
    public string? ResetStoreFault()
    {
        lock (_gate)
        {
            var current = JsonFile.LoadWithStatus<PrivacyPersistedState>(_path, null, s => s.Snapshot.Count == 0);
            if (!current.Faulted) return null;
            if (!JsonFile.Quarantine(_path))
                return "隔离失败：异常文件仍在原位，请查看电脑端日志并手动处理（文件不会被自动删除）";
            Log.Warn("隐私状态异常文件已按人工处置隔离（内容保留为诊断证据）");
            return "已隔离异常隐私状态文件（内容保留，可在数据目录查看 .corrupt 文件）；" +
                   "注意：其中若存在真实原始亮度记录，将无法再自动恢复";
        }
    }

    /// <summary>
    /// 写入并**回读校验**（B-02/I-03）：只有确认磁盘上确实是这批原始值，才允许后续修改硬件。
    /// 返回 false 表示「未落盘成功」，调用方必须放弃调暗/保留记录。
    /// </summary>
    private bool TrySavePersisted(PrivacyPersistedState state)
    {
        try
        {
            lock (_gate) JsonFile.Save(_path, state);
            var back = LoadPersisted();
            if (back is null || back.Snapshot.Count != state.Snapshot.Count)
            {
                Log.Error("privacy-state 回读校验不一致（按写入失败处理）");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("privacy-state 写入失败", ex);
            return false;
        }
    }

    private void SavePersisted(PrivacyPersistedState state) => _ = TrySavePersisted(state);

    /// <summary>清除持久状态；返回是否真正清除（false = 记录仍在，不得视为已清除，I-04）。</summary>
    private bool ClearPersisted()
    {
        lock (_gate)
        {
            // AUD-01 同源：异常文件绝不借清除之机删除（保留为诊断证据，等待人工处置）
            var current = JsonFile.LoadWithStatus<PrivacyPersistedState>(_path, null, s => s.Snapshot.Count == 0);
            if (current.Faulted)
            {
                Log.Error("privacy-state 异常，拒绝清除（保留为诊断证据）：" + current.Detail);
                return false;
            }
            return JsonFile.Delete(_path);
        }
    }

    private static string ToWire(PrivacyState s) => s switch
    {
        PrivacyState.Active => "active",
        PrivacyState.Entering => "entering",
        PrivacyState.Exiting => "exiting",
        _ => "idle",
    };

    private static string MethodName(MonitorInfo m) => m.Method switch
    {
        BrightnessMethod.Ddc => "ddc",
        BrightnessMethod.Wmi => "wmi",
        BrightnessMethod.Software => "software",
        _ => "none",
    };
}
