using DeskTap.Core.Logging;

namespace DeskTap.Core.Audio;

/// <summary>
/// 系统音量业务层（V1.2.0）。
///
/// 事务与恢复纪律（与亮度的核心不变量同源，但不复用显示器硬件逻辑）：
///   - 最低音量 / 隐私静音：先读取可信原始状态 → 持久化并回读校验 → 才修改系统；
///     读取失败或落盘失败时拒绝修改硬件。
///   - 恢复只对**同一 endpointId** 的记录生效；默认设备切换后拒绝把旧记录应用到新设备，
///     记录保留可重试。
///   - 只有写入成功且读回音量/静音一致，才从记录中移除该条；删除失败 = 未清除。
///   - 普通滑块调节与静音/取消静音不产生长期恢复记录。
///   - 重复最低音量不覆盖更早的原始值；重复静音/取消静音是幂等目标状态。
/// </summary>
public sealed class AudioService : IDisposable
{
    private const string UnavailableMessage = "未检测到可用的音频输出设备（或系统音频服务不可用）";

    /// <summary>
    /// 音量写后读回允许的偏差：0-100 整数百分比由 float 标量取整而来，最多相差 1。
    /// 只用于安全序列「是否可继续」的判断；最终确认仍是精确相等，不放宽成功口径。
    /// </summary>
    private const int VolumeReadbackTolerance = 1;

    private readonly IAudioBackend _backend;
    private readonly IAudioRecoveryStore _store;
    private readonly object _gate = new();
    private bool _disposed;

    public AudioService(IAudioBackend backend, IAudioRecoveryStore store)
    {
        _backend = backend;
        _store = store;
        _backend.Changed += OnBackendChanged;
    }

    /// <summary>设备/音量/静音发生变化（事件驱动；UI 刷新用，不承载业务判断）。</summary>
    public event Action? Changed;

    private void OnBackendChanged()
    {
        if (!_disposed) Changed?.Invoke();
    }

    // ============ 查询 ============

    public AudioOperationResult Get()
    {
        lock (_gate)
        {
            var storeFault = RefreshStoreFault();
            var state = _backend.Read();
            if (state is null)
            {
                var unavailable = AudioOperationResult.Unavailable("get", UnavailableMessage);
                return unavailable with { StoreFault = storeFault };
            }
            return new AudioOperationResult
            {
                Action = "get",
                EndpointId = state.EndpointId,
                EndpointName = state.EndpointName,
                Available = state.Available,
                Success = state.Available,
                Verified = true,
                Volume = state.Available ? state.Volume : null,
                Muted = state.Available ? state.Muted : null,
                RestoreAvailable = IsRestoreAvailableCore(),
                Message = state.Available
                    ? null
                    : "当前默认音频端点已不可用（设备已断开或音频服务异常）",
                StoreFault = storeFault,
            };
        }
    }

    /// <summary>
    /// 恢复记录存储异常说明（AUD-01）：非 null 时最低音量/隐私静音/恢复均被拒绝，
    /// /status 与托盘必须提示用户，并提供电脑端人工处置入口。
    /// </summary>
    public string? StoreFault
    {
        get { lock (_gate) return RefreshStoreFault(); }
    }

    private string? RefreshStoreFault()
    {
        try
        {
            _store.LoadWithStatus();
            return _store.FaultMessage;
        }
        catch (Exception ex)
        {
            Log.Warn("读取音频恢复记录状态失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 人工处置恢复记录异常（AUD-01）：隔离损坏文件（内容保留为诊断证据）。
    /// 仅限电脑端本地调用（托盘菜单），不开放为远程指令——避免远程删除恢复记录。
    /// 返回处置说明；存储正常时返回 null。
    /// </summary>
    public string? ResetStoreFault()
    {
        lock (_gate)
        {
            var message = _store.ResetFaultedState();
            if (message is not null)
            {
                Log.Warn("音频恢复记录异常已人工处置：" + message);
                Changed?.Invoke();
            }
            return message;
        }
    }

    /// <summary>当前是否存在任意待恢复音频记录（可执行恢复）。</summary>
    public bool IsRestoreAvailable
    {
        get { lock (_gate) return IsRestoreAvailableCore(); }
    }

    /// <summary>是否存在隐私模式来源的待恢复记录（隐私退出/自愈是否需要恢复音频）。</summary>
    public bool HasPrivacyPending
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return _store.Load()?.Values.Any(v => v.Source == "privacy") == true;
                }
                catch (Exception ex)
                {
                    Log.Warn("读取隐私音频恢复记录失败: " + ex.Message);
                    return false;
                }
            }
        }
    }

    private bool IsRestoreAvailableCore()
    {
        try
        {
            return (_store.Load()?.Values.Count ?? 0) > 0;
        }
        catch (Exception ex)
        {
            Log.Warn("读取音频恢复记录失败: " + ex.Message);
            return false;
        }
    }

    // ============ 直接调节（不产生恢复记录）============

    public AudioOperationResult SetVolume(int volume)
    {
        if (volume is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(volume), "音量取值范围 0-100");

        lock (_gate)
        {
            const string action = "set";
            var before = _backend.Read();
            if (before is null) return AudioOperationResult.Unavailable(action, UnavailableMessage);
            if (!before.Available)
                return StateResult(action, before, success: false, verified: true, volume: null, muted: null,
                    message: "当前音频端点不可用，无法设置音量");

            if (before.Volume == volume)
                return StateResult(action, before, success: true, verified: true,
                    volume: before.Volume, muted: before.Muted, noOp: true);

            if (!_backend.TrySetVolume(before.EndpointId, volume, out var error))
                return StateResult(action, before, success: false, verified: false, volume: null, muted: null,
                    previousVolume: before.Volume, previousMuted: before.Muted,
                    message: error ?? "系统拒绝设置音量");

            var after = _backend.Read();
            var same = after is not null &&
                       string.Equals(after.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase);
            var verified = same && after!.Volume == volume;
            return StateResult(action, before, success: true, verified: verified,
                volume: verified ? volume : null,
                muted: same ? after!.Muted : null,
                previousVolume: before.Volume, previousMuted: before.Muted,
                message: verified ? null : "已下发但未能读回确认（不报告为已确认成功）");
        }
    }

    public AudioOperationResult SetMuted(bool muted)
    {
        lock (_gate)
        {
            var action = muted ? "mute" : "unmute";
            var before = _backend.Read();
            if (before is null) return AudioOperationResult.Unavailable(action, UnavailableMessage);
            if (!before.Available)
                return StateResult(action, before, success: false, verified: true, volume: null, muted: null,
                    message: "当前音频端点不可用，无法改变静音状态");

            // 显式目标状态：重复静音仍是静音，重复取消仍是取消（绝不 toggle）
            if (before.Muted == muted)
                return StateResult(action, before, success: true, verified: true,
                    volume: before.Volume, muted: before.Muted, noOp: true);

            if (!_backend.TrySetMute(before.EndpointId, muted, out var error))
                return StateResult(action, before, success: false, verified: false, volume: null, muted: null,
                    previousVolume: before.Volume, previousMuted: before.Muted,
                    message: error ?? "系统拒绝改变静音状态");

            var after = _backend.Read();
            var same = after is not null &&
                       string.Equals(after.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase);
            var verified = same && after!.Muted == muted;
            return StateResult(action, before, success: true, verified: verified,
                volume: verified ? after!.Volume : null,
                muted: verified ? muted : null,
                previousVolume: before.Volume, previousMuted: before.Muted,
                message: verified ? null : "已下发但未能读回确认（不报告为已确认成功）");
        }
    }

    // ============ 可恢复操作 ============

    /// <summary>最低音量：保存原始音量/静音 → 把音量设为 0（不是静音）。</summary>
    public AudioOperationResult SetMinimum()
    {
        lock (_gate)
        {
            const string action = "minimum";
            var before = _backend.Read();
            if (before is null) return AudioOperationResult.Unavailable(action, UnavailableMessage);
            if (!before.Available)
                return StateResult(action, before, success: false, verified: true, volume: null, muted: null,
                    message: "当前音频端点不可用，无法设置最低音量");

            // AUD-01：恢复记录异常（损坏/不可读/不兼容/备份不可信）时拒绝创建可逆事务，
            // 绝不把异常解释为「无记录」后继续写硬件。
            if (!TryLoad(out var state, out var loadError))
                return StateResult(action, before, success: false, verified: false, volume: null, muted: null,
                    restoreAvailable: IsRestoreAvailableCore(),
                    message: loadError, storeFault: _store.FaultMessage);

            var values = state?.Values.ToList() ?? new List<AudioSnapshotValue>();
            var existing = values.FirstOrDefault(v =>
                v.Source == "minimum" &&
                string.Equals(v.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase));

            var originalSaved = false;
            if (existing is null && before.Volume > 0)
            {
                var record = new AudioSnapshotValue
                {
                    EndpointId = before.EndpointId,
                    EndpointName = before.EndpointName,
                    Volume = before.Volume,
                    Muted = before.Muted,
                    Source = "minimum",
                };
                var next = new List<AudioSnapshotValue>(values) { record };
                if (!TrySaveState(new AudioRecoveryState { Values = next }, out var saveError))
                {
                    Log.Error("原始音量记录保存失败，已拒绝调低音量（I-03 同源）");
                    return StateResult(action, before, success: false, verified: false,
                        volume: null, muted: null,
                        previousVolume: before.Volume, previousMuted: before.Muted,
                        restoreAvailable: IsRestoreAvailableCore(),
                        message: "原始音量记录保存失败，已拒绝调低音量以保护恢复能力" +
                                 (saveError is null ? "" : "：" + saveError));
                }
                values = next;
                existing = record;
                originalSaved = true;
            }

            var restoreAvailable = values.Any(v =>
                string.Equals(v.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase));

            if (before.Volume == 0)
                return StateResult(action, before, success: true, verified: true,
                    volume: before.Volume, muted: before.Muted, noOp: true,
                    originalSaved: originalSaved, restoreAvailable: restoreAvailable);

            if (!_backend.TrySetVolume(before.EndpointId, 0, out var error))
                return StateResult(action, before, success: false, verified: false, volume: null, muted: null,
                    previousVolume: before.Volume, previousMuted: before.Muted,
                    originalSaved: originalSaved, restoreAvailable: restoreAvailable,
                    message: error ?? "系统拒绝设置最低音量（原始记录已保留）");

            var after = _backend.Read();
            var same = after is not null &&
                       string.Equals(after.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase);
            var verified = same && after!.Volume == 0;
            return StateResult(action, before, success: true, verified: verified,
                volume: verified ? 0 : null,
                muted: same ? after!.Muted : null,
                previousVolume: before.Volume, previousMuted: before.Muted,
                originalSaved: originalSaved, restoreAvailable: values.Any(v =>
                    string.Equals(v.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase)),
                message: verified ? null : "已调至最低但未能读回确认（不报告为已确认成功）");
        }
    }

    /// <summary>恢复当前默认端点全部待恢复记录（最低音量 + 隐私静音）。</summary>
    public AudioOperationResult RestoreOriginal() =>
        RestoreRecords("restore", source: null, noRecordMessage: null);

    /// <summary>隐私进入：保存进入前的音量/静音 → 静音（音量数值保持不变）。</summary>
    public AudioOperationResult MuteForPrivacy()
    {
        lock (_gate)
        {
            const string action = "privacy-mute";
            var before = _backend.Read();
            if (before is null) return AudioOperationResult.Unavailable(action, UnavailableMessage);
            if (!before.Available)
                return StateResult(action, before, success: false, verified: true, volume: null, muted: null,
                    message: "当前音频端点不可用，隐私模式未能静音");

            // AUD-01：恢复记录异常时拒绝隐私联动静音（持久化先行的前提是可读可信）
            if (!TryLoad(out var state, out var loadError))
                return StateResult(action, before, success: false, verified: false, volume: null, muted: null,
                    restoreAvailable: IsRestoreAvailableCore(),
                    message: loadError, storeFault: _store.FaultMessage);

            var values = state?.Values.ToList() ?? new List<AudioSnapshotValue>();
            var existing = values.FirstOrDefault(v =>
                v.Source == "privacy" &&
                string.Equals(v.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase));

            var originalSaved = false;
            if (existing is null)
            {
                var record = new AudioSnapshotValue
                {
                    EndpointId = before.EndpointId,
                    EndpointName = before.EndpointName,
                    Volume = before.Volume,
                    Muted = before.Muted,
                    Source = "privacy",
                };
                var next = new List<AudioSnapshotValue>(values) { record };
                if (!TrySaveState(new AudioRecoveryState { Values = next }, out var saveError))
                {
                    Log.Error("隐私音量原始记录保存失败，已拒绝静音（持久化先行）");
                    return StateResult(action, before, success: false, verified: false,
                        volume: null, muted: null,
                        previousVolume: before.Volume, previousMuted: before.Muted,
                        restoreAvailable: IsRestoreAvailableCore(),
                        message: "原始音量/静音记录保存失败，隐私模式未改动系统音频" +
                                 (saveError is null ? "" : "：" + saveError));
                }
                values = next;
                originalSaved = true;
            }

            var restoreAvailable = values.Any(v =>
                string.Equals(v.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase));

            if (before.Muted)
                return StateResult(action, before, success: true, verified: true,
                    volume: before.Volume, muted: true, noOp: true,
                    originalSaved: originalSaved, restoreAvailable: restoreAvailable);

            if (!_backend.TrySetMute(before.EndpointId, true, out var error))
                return StateResult(action, before, success: false, verified: false, volume: null, muted: null,
                    previousVolume: before.Volume, previousMuted: before.Muted,
                    originalSaved: originalSaved, restoreAvailable: restoreAvailable,
                    message: error ?? "系统拒绝静音（原始记录已保留）");

            var after = _backend.Read();
            var same = after is not null &&
                       string.Equals(after.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase);
            var verified = same && after!.Muted;
            return StateResult(action, before, success: true, verified: verified,
                volume: verified ? after!.Volume : null,
                muted: verified ? true : null,
                previousVolume: before.Volume, previousMuted: before.Muted,
                originalSaved: originalSaved, restoreAvailable: restoreAvailable,
                message: verified ? null : "已静音但未能读回确认（不报告为已确认成功）");
        }
    }

    /// <summary>隐私退出/崩溃自愈：只恢复隐私模式产生的记录，不触碰「最低音量」原始记录。</summary>
    public AudioOperationResult RestorePrivacy() =>
        RestoreRecords("privacy-restore", source: "privacy", noRecordMessage: null);

    /// <summary>启动自愈：若存在隐私静音记录则尝试恢复（窗口/亮度自愈之外的独立入口）。</summary>
    public AudioOperationResult RecoverOnStartup()
    {
        var result = RestorePrivacy();
        if (result.Outcome is "partial_success" or "failed")
            Log.Warn($"启动自愈：隐私音量未完全恢复（{result.Message ?? result.Outcome}），记录已保留");
        return result;
    }

    // ============ 恢复实现 ============

    private AudioOperationResult RestoreRecords(string action, string? source, string? noRecordMessage)
    {
        lock (_gate)
        {
            var before = _backend.Read();
            if (before is null) return AudioOperationResult.Unavailable(action, UnavailableMessage);

            // AUD-01：恢复记录异常时拒绝恢复操作（无法确认记录内容，不得触碰硬件）
            if (!TryLoad(out var state, out var loadError))
                return StateResult(action, before, success: false, verified: false, volume: null, muted: null,
                    message: loadError, storeFault: _store.FaultMessage);

            var all = state?.Values.ToList() ?? new List<AudioSnapshotValue>();
            var anyRecord = all.Count > 0;
            var matching = all
                .Select((v, index) => (Value: v, Index: index))
                .Where(x => string.Equals(x.Value.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase) &&
                            (source is null || x.Value.Source == source))
                .OrderByDescending(x => x.Index)
                .Select(x => x.Value)
                .ToList();

            if (matching.Count == 0)
            {
                return StateResult(action, before, success: true, verified: true,
                    volume: before.Available ? before.Volume : null,
                    muted: before.Available ? before.Muted : null,
                    noOp: true, restoreAvailable: anyRecord,
                    message: noRecordMessage ??
                        (anyRecord
                            ? "当前默认音频设备没有待恢复记录；其他音频设备的原始记录已保留"
                            : null));
            }

            if (!before.Available)
                return StateResult(action, before, success: false, verified: true, volume: null, muted: null,
                    restoreAvailable: anyRecord,
                    message: "当前音频端点不可用，原始音量/静音记录已保留");

            var applied = new HashSet<string>(StringComparer.Ordinal);
            var unverified = new HashSet<string>(StringComparer.Ordinal);
            var failures = new Dictionary<string, string>(StringComparer.Ordinal);
            // 步骤间读回确认失败的原因单独保留：与「写入被拒绝」区分，二者都保留恢复记录。
            var confirmFaults = new Dictionary<string, string>(StringComparer.Ordinal);
            var now = DateTime.UtcNow;
            AudioDeviceState? current = before;

            foreach (var record in matching)
            {
                var order = ApplyRecordSafeOrder(record, current);

                // AUD-03：无论写入是否完全成功，都真实读回当前状态——
                // 部分写入后响应必须反映实际系统值，绝不沿用操作前的陈旧值。
                var after = _backend.Read();
                var same = after is not null &&
                           string.Equals(after.EndpointId, record.EndpointId, StringComparison.OrdinalIgnoreCase);
                var readbackMismatch = !same || after!.Volume != record.Volume || after.Muted != record.Muted;

                if (order.WriteFailure is not null)
                {
                    // 某一步写入被拒绝：中止后续步骤（安全顺序保证此时不会意外出声），
                    // 记录保留可重试；已写入的部分状态由上方读回如实反映。
                    failures[record.RecordId] = order.WriteFailure;
                }
                else if (order.ConfirmFailure is not null)
                {
                    // 驱动返回成功但步骤间读回未确认（或读不到）：按「未确认」保留记录，
                    // 绝不继续写音量/解除静音，也不报告为已确认恢复。
                    unverified.Add(record.RecordId);
                    confirmFaults[record.RecordId] = order.ConfirmFailure;
                }
                else if (readbackMismatch)
                {
                    // 系统接受了写入但读回不一致/读不到：属于「未确认」，不是硬失败；
                    // 记录保留，下一次可重试，绝不显示为已完成。
                    unverified.Add(record.RecordId);
                }
                else
                {
                    applied.Add(record.RecordId);
                }

                // 下一条记录的顺序决策只能基于真实读回；读回失败/端点变化 → 状态未知，
                // 强制完整安全序列（绝不假设失败写入已生效而跳过过渡保护）。
                current = same ? after : null;
            }

            // 仅重写未恢复记录；已确认项绝不重复回写。
            var remaining = all
                .Where(v => !applied.Contains(v.RecordId))
                .Select(v => failures.TryGetValue(v.RecordId, out var reason)
                    ? v with { LastAttemptUtc = now, LastResult = reason }
                    : confirmFaults.TryGetValue(v.RecordId, out var confirmReason)
                        ? v with { LastAttemptUtc = now, LastResult = confirmReason }
                        : unverified.Contains(v.RecordId)
                            ? v with { LastAttemptUtc = now, LastResult = "已下发但未能读回确认" }
                            : v)
                .ToList();

            var cleanupOk = true;
            string? cleanupError = null;
            if (remaining.Count == 0)
            {
                cleanupOk = _store.Clear();
                if (!cleanupOk) cleanupError = "恢复已生效，但恢复记录清除失败（记录仍保留，可再次重试）";
            }
            else if (!TrySaveState(new AudioRecoveryState { Values = remaining }, out var saveError))
            {
                cleanupOk = false;
                cleanupError = "恢复记录更新失败（未恢复项仍保留）" +
                               (saveError is null ? "" : "：" + saveError);
            }

            // AUD-03：响应携带「本次操作结束时能够确认的真实状态」。
            // 最终读回失败/端点已变化 → 返回未知（null），不以请求目标值或操作前旧值冒充。
            var finalRead = _backend.Read();
            var finalSame = finalRead is not null &&
                            string.Equals(finalRead.EndpointId, before.EndpointId, StringComparison.OrdinalIgnoreCase);

            var success = applied.Count > 0 || unverified.Count > 0;
            var fullyVerified = failures.Count == 0 && unverified.Count == 0 && cleanupOk && finalSame;
            var message = BuildRestoreMessage(failures, confirmFaults, unverified.Count, cleanupError,
                applied.Count, matching.Count, anyRecord);
            if (!finalSame)
                message = (message is null ? "" : message + "；") + "未能读回操作结束时的真实状态（显示为未知）";

            Log.Info($"音频恢复：{applied.Count}/{matching.Count} 条确认恢复，" +
                     $"未确认 {unverified.Count} 条（步骤间读回中止 {confirmFaults.Count} 条），" +
                     $"硬失败 {failures.Count} 条，" +
                     $"未恢复记录 {remaining.Count} 条，记录清除 {cleanupOk}");

            return new AudioOperationResult
            {
                Action = action,
                EndpointId = before.EndpointId,
                EndpointName = before.EndpointName,
                Available = before.Available,
                Success = success,
                Verified = fullyVerified,
                Volume = finalSame ? finalRead!.Volume : null,
                Muted = finalSame ? finalRead!.Muted : null,
                OriginalSaved = false,
                RestoreAvailable = remaining.Count > 0 || !cleanupOk,
                Message = message,
            };
        }
    }

    /// <summary>安全序列结果：写入被拒绝（硬失败） / 步骤间读回未确认（未确认，须保留记录）。</summary>
    private readonly record struct SafeOrderResult(string? WriteFailure, string? ConfirmFailure);

    /// <summary>
    /// 按安全顺序恢复单条记录（AUD-04 + 步骤间读回加固）。
    ///
    /// 目标为「静音」：先建立并读回确认静音，再恢复音量。
    /// 目标为「未静音」：需要改变音量时先静音过渡，读回确认静音后才写音量，
    ///   写后再读回确认音量落在容差内且仍静音，最后才解除静音。
    /// 任一步骤无法确认即中止，绝不继续执行可能导致意外出声的写音量/解除静音。
    ///
    /// 加固只针对一种场景：驱动返回成功（HRESULT ≥ 0）但真实状态未改变。
    /// 此时 TrySetMute/TrySetVolume 的返回值无法判别，必须读回真实 GetMute/音量。
    /// <paramref name="current"/> 为 null = 上一条记录处理后状态未知，按最坏情况执行完整序列。
    /// </summary>
    private SafeOrderResult ApplyRecordSafeOrder(AudioSnapshotValue record, AudioDeviceState? current)
    {
        var knownMuted = current?.Muted ?? false;
        var needVolume = current is null || current.Volume != record.Volume;

        // 写入被拒绝 = 系统明确拒绝；读回未确认 = 状态未知，二者都必须保留恢复记录。
        static SafeOrderResult Rejected(string? error, string fallback) => new(error ?? fallback, null);
        static SafeOrderResult Unconfirmed(string? error) =>
            new(null, error ?? "关键步骤读回确认失败（状态未知），已中止后续操作，恢复记录已保留");

        if (record.Muted)
        {
            // 目标静音：先静音（此后任何音量变化都在静音下进行），再恢复音量
            if (!knownMuted)
            {
                if (!_backend.TrySetMute(record.EndpointId, true, out var muteError))
                    return Rejected(muteError, "恢复原始静音状态失败");
                if (!TryConfirmProtection(record, null, out var confirmError))
                    return Unconfirmed(confirmError);
            }

            if (needVolume)
            {
                // 原本已静音时，写音量前也要确认静音仍生效（外部可能已改动）。
                if (knownMuted && !TryConfirmProtection(record, null, out var preError))
                    return Unconfirmed(preError);

                if (!_backend.TrySetVolume(record.EndpointId, record.Volume, out var volumeError))
                    return Rejected(volumeError, "恢复原始音量失败");
                if (!TryConfirmProtection(record, record.Volume, out var postError))
                    return Unconfirmed(postError);
            }
        }
        else
        {
            // 过渡保护：仅在「当前未静音（或未知）且需要改变音量」时需要——
            // 避免音量爬升过程中以中间值出声；已静音时音量变化本身无声。
            var protection = !knownMuted && needVolume;

            if (protection)
            {
                if (!_backend.TrySetMute(record.EndpointId, true, out var protectionError))
                    return Rejected(protectionError, "设置过渡保护静音失败，已中止以避免意外出声");
                if (!TryConfirmProtection(record, null, out var confirmError))
                    return Unconfirmed(confirmError);
            }

            if (needVolume)
            {
                // 写音量之前必须确认静音保护真实生效；已静音路径在此补一次。
                if (knownMuted && !TryConfirmProtection(record, null, out var preError))
                    return Unconfirmed(preError);

                if (!_backend.TrySetVolume(record.EndpointId, record.Volume, out var volumeError))
                    return Rejected(volumeError, "恢复原始音量失败");

                // 恢复目标音量后确认实际音量在容差内且仍静音，才允许后续解除静音。
                if (!TryConfirmProtection(record, record.Volume, out var postError))
                    return Unconfirmed(postError);
            }

            if (protection || knownMuted)
            {
                // 未改变音量而直接解除静音时，同样先确认保护条件（静音 + 音量已是目标）。
                if (!needVolume && !TryConfirmProtection(record, record.Volume, out var finalError))
                    return Unconfirmed(finalError);

                if (!_backend.TrySetMute(record.EndpointId, false, out var unmuteError))
                    return Rejected(unmuteError, "取消静音失败（音量已恢复，当前仍为静音，可重试）");
            }
        }
        return new SafeOrderResult(null, null);
    }

    /// <summary>
    /// 关键步骤后的真实状态读回：必须是同一端点、可用且确实处于静音保护状态；
    /// 指定 volumeTarget 时音量与目标偏差不得超过容差。
    /// 返回 false = 状态未知或保护条件不成立，调用方必须中止后续危险操作。
    /// </summary>
    private bool TryConfirmProtection(AudioSnapshotValue record, int? volumeTarget, out string? error)
    {
        var state = _backend.Read();
        if (state is null || !state.Available ||
            !string.Equals(state.EndpointId, record.EndpointId, StringComparison.OrdinalIgnoreCase))
        {
            error = "关键步骤后无法读回确认音频状态（状态未知），已中止后续操作以避免意外出声，恢复记录已保留";
            return false;
        }
        if (!state.Muted)
        {
            error = "读回确认失败：系统并未处于静音保护状态（驱动可能谎报成功），已中止后续操作，恢复记录已保留";
            return false;
        }
        if (volumeTarget is int target && Math.Abs(state.Volume - target) > VolumeReadbackTolerance)
        {
            error = $"读回确认失败：实际音量 {state.Volume} 与目标 {target} 偏差超过 " +
                    $"±{VolumeReadbackTolerance}，已中止解除静音，恢复记录已保留";
            return false;
        }
        error = null;
        return true;
    }

    private static string? BuildRestoreMessage(
        Dictionary<string, string> failures, Dictionary<string, string> confirmFaults,
        int unverified, string? cleanupError,
        int applied, int total, bool anyRecord)
    {
        if (failures.Count > 0)
        {
            var first = failures.Values.First();
            return $"{applied}/{total} 条音频原始状态已确认恢复；{failures.Count} 条失败：{first}（记录已保留可重试）";
        }
        if (confirmFaults.Count > 0)
        {
            var first = confirmFaults.Values.First();
            return $"{confirmFaults.Count} 条因关键步骤读回确认失败（状态未知/驱动可能谎报成功）而中止：" +
                   $"{first}；未继续任何可能导致意外出声的操作，不报告为已确认恢复";
        }
        if (unverified > 0)
            return $"已下发但 {unverified} 条未能读回确认，记录已保留可重试（不报告为已确认恢复）";
        if (cleanupError is not null) return cleanupError;
        if (applied == 0 && total == 0 && anyRecord)
            return "当前默认音频设备没有待恢复记录；其他音频设备的原始记录已保留";
        return null;
    }

    // ============ 事务辅助 ============

    /// <summary>
    /// 带状态加载恢复记录（AUD-01）：
    /// 文件不存在 / 有效（含采用有效备份）→ 放行；
    /// 损坏 / 不可读 / 版本不兼容 / 备份不可信 / 读取异常 → 拒绝（绝不解释为「无记录」）。
    /// </summary>
    private bool TryLoad(out AudioRecoveryState? state, out string? error)
    {
        error = null;
        try
        {
            var result = _store.LoadWithStatus();
            if (result.Faulted)
            {
                state = null;
                error = _store.FaultMessage ??
                        "音频恢复记录异常（" + result.Status + "），已拒绝执行以保护原始状态的可恢复性";
                Log.Error("音频恢复记录存储异常，拒绝继续：" + error);
                return false;
            }
            state = result.Value;
            return true;
        }
        catch (Exception ex)
        {
            state = null;
            error = "读取音频恢复记录失败：" + ex.Message;
            Log.Error("读取音频恢复记录失败", ex);
            return false;
        }
    }

    /// <summary>写入并回读校验：未确认落盘绝不修改硬件（与亮度 I-03 同源纪律）。</summary>
    private bool TrySaveState(AudioRecoveryState state, out string? error)
    {
        error = null;
        try
        {
            _store.Save(state);
            var back = _store.LoadWithStatus();
            if (!back.Usable || back.Value is null)
            {
                error = "音频恢复记录回读异常：" + (back.Detail ?? back.Status.ToString());
                return false;
            }
            foreach (var value in state.Values)
            {
                var found = back.Value.Values.FirstOrDefault(v => v.RecordId == value.RecordId);
                if (found is null || found.EndpointId != value.EndpointId ||
                    found.Volume != value.Volume || found.Muted != value.Muted)
                {
                    error = "音频恢复记录回读校验不一致";
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "音频恢复记录写入失败：" + ex.Message;
            Log.Error("音频恢复记录写入失败", ex);
            return false;
        }
    }

    private static AudioOperationResult StateResult(
        string action,
        AudioDeviceState state,
        bool success,
        bool verified,
        int? volume,
        bool? muted,
        int? previousVolume = null,
        bool? previousMuted = null,
        bool noOp = false,
        bool originalSaved = false,
        bool restoreAvailable = false,
        string? message = null,
        string? storeFault = null) => new()
    {
        Action = action,
        EndpointId = state.EndpointId,
        EndpointName = state.EndpointName,
        Available = state.Available,
        Success = success,
        Verified = verified,
        Volume = volume,
        Muted = muted,
        PreviousVolume = previousVolume,
        PreviousMuted = previousMuted,
        NoOp = noOp,
        OriginalSaved = originalSaved,
        RestoreAvailable = restoreAvailable,
        Message = message,
        StoreFault = storeFault,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _backend.Changed -= OnBackendChanged;
        _backend.Dispose();
    }
}
