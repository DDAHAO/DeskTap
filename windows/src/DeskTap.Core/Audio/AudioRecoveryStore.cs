using DeskTap.Core.State;

namespace DeskTap.Core.Audio;

/// <summary>
/// 一条待恢复的音频原始状态。
/// RecordId 仅用于本文件内去重/更新；端点是恢复归属的唯一键。
/// </summary>
public sealed record AudioSnapshotValue
{
    public string RecordId { get; init; } = Guid.NewGuid().ToString("N");
    public required string EndpointId { get; init; }
    public string EndpointName { get; init; } = "";
    public int Volume { get; init; }
    public bool Muted { get; init; }

    /// <summary>来源：minimum（最低音量）/ privacy（隐私模式联动静音）</summary>
    public string Source { get; init; } = "minimum";

    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? LastAttemptUtc { get; init; }
    public string? LastResult { get; init; }
}

public sealed record AudioRecoveryState
{
    /// <summary>
    /// 记录文件版本（V1.2.0-rc.2 起显式声明，AUD-01）。
    /// 0 = RC1 遗留文件（同一结构、无版本字段，反序列化缺省为 0，仍可按当前语义使用）；
    /// 1 = 当前版本；其他值 → 版本不兼容，拒绝使用。
    /// </summary>
    public int Version { get; init; } = JsonAudioRecoveryStore.CurrentVersion;

    public DateTime SavedAtUtc { get; init; } = DateTime.UtcNow;
    public List<AudioSnapshotValue> Values { get; init; } = new();
}

public interface IAudioRecoveryStore
{
    AudioRecoveryState? Load();

    /// <summary>
    /// 带状态加载（V1.2.0-rc.2，AUD-01）：严格区分「不存在 / 有效 / 损坏 / 不可读 /
    /// 版本不兼容 / 备份不可信」。可逆事务（最低音量、隐私静音）在 Faulted 时必须拒绝。
    /// </summary>
    StateLoadResult<AudioRecoveryState> LoadWithStatus();

    void Save(AudioRecoveryState state);

    /// <summary>删除状态文件；返回 false = 文件仍在，记录不得视为已清除（I-04 同源要求）。</summary>
    bool Clear();

    /// <summary>
    /// 当前存储是否处于异常状态（损坏/不可读/版本不兼容/备份不可信）及原因。
    /// null = 正常。用于 /status 提示与托盘人工处置入口。
    /// </summary>
    string? FaultMessage { get; }

    /// <summary>
    /// 人工处置路径（AUD-01）：仅在存储异常时可用——把损坏文件隔离保留为诊断证据
    /// （重命名，不删除内容），使后续操作可以从「无记录」状态重新开始。
    /// 返回处置结果说明；存储正常时返回 null（不做任何改动）。
    /// </summary>
    string? ResetFaultedState();
}

/// <summary>
/// 音频恢复记录存储：单一 JSON 文件、单一实例（与亮度快照同源的原子写 + .bak 回退）。
/// 写入后由 AudioService 回读校验，未确认落盘绝不修改硬件。
///
/// V1.2.0-rc.2（AUD-01）：加载不再把损坏/不可读/不兼容解释为「无记录」。
/// 异常时拒绝创建或覆盖可逆事务，保留损坏文件作为证据，并提供明确的人工处置路径。
/// </summary>
public sealed class JsonAudioRecoveryStore : IAudioRecoveryStore
{
    /// <summary>当前记录文件版本。</summary>
    public const int CurrentVersion = 1;

    private readonly string _path;
    private readonly object _gate = new();
    private string? _faultMessage;

    public JsonAudioRecoveryStore(string dataDir) =>
        _path = Path.Combine(dataDir, "audio-recovery.json");

    public string? FaultMessage
    {
        get { lock (_gate) return _faultMessage; }
    }

    public AudioRecoveryState? Load()
    {
        lock (_gate) return LoadCore().Value;
    }

    public StateLoadResult<AudioRecoveryState> LoadWithStatus()
    {
        lock (_gate) return LoadCore();
    }

    private StateLoadResult<AudioRecoveryState> LoadCore()
    {
        var result = State.JsonFile.LoadWithStatus<AudioRecoveryState>(_path, IsUsable, s => s.Values.Count == 0);
        _faultMessage = result.Faulted ? DescribeFault(result) : null;
        if (result.Faulted)
            Logging.Log.Error("音频恢复记录存储异常：" + _faultMessage);
        return result;
    }

    private static string DescribeFault(StateLoadResult<AudioRecoveryState> result) => result.Status switch
    {
        StateFileStatus.Corrupt =>
            "恢复记录文件损坏（" + (result.Detail ?? "内容无法确认") + "），已拒绝执行可能丢失原始状态的操作",
        StateFileStatus.Unreadable =>
            "恢复记录文件无法读取（" + (result.Detail ?? "IO 异常") + "），已拒绝执行可能丢失原始状态的操作",
        StateFileStatus.IncompatibleVersion =>
            "恢复记录版本不兼容，已拒绝执行可能丢失原始状态的操作",
        StateFileStatus.UntrustedBackup =>
            "恢复记录主文件缺失但备份携带记录，无法确认来源，已拒绝执行可能丢失原始状态的操作",
        _ => result.Detail ?? "恢复记录存储异常",
    };

    /// <summary>
    /// 记录有效性：版本兼容（0=RC1 遗留 / 1=当前），且每条记录的端点、音量、来源合法。
    /// 非法音量值（如越界）视为文件内容不可信，与损坏同等对待。
    /// </summary>
    private static bool IsUsable(AudioRecoveryState state) =>
        state.Version is 0 or CurrentVersion &&
        state.Values.All(v =>
            !string.IsNullOrWhiteSpace(v.EndpointId) &&
            v.Volume is >= 0 and <= 100 &&
            v.Source is "minimum" or "privacy");

    public void Save(AudioRecoveryState state)
    {
        lock (_gate)
        {
            State.JsonFile.Save(_path, state with { Version = CurrentVersion });
            // 保存后立即重新读取并验证完整性（原子写 + 回读，AUD-01 要求）
            var back = State.JsonFile.LoadWithStatus<AudioRecoveryState>(_path, IsUsable, s => s.Values.Count == 0);
            if (!back.Usable || back.Value is null)
                throw new IOException("音频恢复记录写入后回读验证失败（" + (back.Detail ?? back.Status.ToString()) + "）");
            if (back.Value.Values.Count != state.Values.Count)
                throw new IOException("音频恢复记录回读条数不一致");
            _faultMessage = null;
        }
        Logging.Log.Info($"音频恢复记录已保存（{state.Values.Count} 条）");
    }

    public bool Clear()
    {
        lock (_gate)
        {
            var ok = State.JsonFile.Delete(_path);
            if (!ok)
            {
                Logging.Log.Error($"音频恢复记录清除未完成（{_path}），记录仍保留");
            }
            else
            {
                _faultMessage = null;
            }
            return ok;
        }
    }

    public string? ResetFaultedState()
    {
        lock (_gate)
        {
            var current = State.JsonFile.LoadWithStatus<AudioRecoveryState>(_path, IsUsable, s => s.Values.Count == 0);
            if (!current.Faulted)
                return null; // 存储正常：不做任何改动（禁止借机删除正常记录）

            var ok = State.JsonFile.Quarantine(_path);
            if (!ok)
                return "隔离失败：异常文件仍在原位，请查看电脑端日志并手动处理（文件不会被自动删除）";

            _faultMessage = null;
            Logging.Log.Warn("音频恢复记录异常文件已按人工处置隔离（内容保留为诊断证据），存储恢复为无记录状态");
            return "已隔离异常恢复记录文件（内容保留，可在数据目录查看 .corrupt 文件）；" +
                   "注意：其中若存在真实原始音量记录，将无法再自动恢复";
        }
    }
}
