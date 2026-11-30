namespace DeskTap.Core.Brightness;

/// <summary>
/// 单条亮度快照值。
/// Signature 为记录时的硬件签名：恢复时用它校验「这条原始值确实属于这块屏」，
/// 防止热插拔/桌面重排后把 A 屏的原值写给 B 屏（快照归属，B-02 同源要求）。
/// </summary>
public sealed record SnapshotValue(string MonitorId, int Value, string? Signature = null);

/// <summary>「最低亮度/隐私模式」执行前的原始亮度快照</summary>
public sealed record BrightnessSnapshot
{
    public DateTime SavedAtUtc { get; init; } = DateTime.UtcNow;

    /// <summary>来源：minimum（最低亮度指令）/ privacy（隐私模式吸收）</summary>
    public string Source { get; init; } = "minimum";

    public List<SnapshotValue> Values { get; init; } = new();
}

/// <summary>亮度快照存储（保证「最低亮度」幂等：记录存在时不覆盖）</summary>
public interface ISnapshotStore
{
    BrightnessSnapshot? Load();

    /// <summary>
    /// 带状态加载（V1.2.0-rc.2，AUD-01 同源）：严格区分「不存在 / 有效 / 损坏 / 不可读 /
    /// 版本不兼容 / 备份不可信」。快照异常时最低亮度必须拒绝创建新快照。
    /// </summary>
    State.StateLoadResult<BrightnessSnapshot> LoadWithStatus();

    void Save(BrightnessSnapshot snapshot);
    void Clear();

    /// <summary>快照存储异常说明；null = 正常。</summary>
    string? FaultMessage { get; }

    /// <summary>
    /// 人工处置路径（AUD-01 同源）：仅在存储异常时隔离损坏文件（内容保留为诊断证据）。
    /// 返回处置结果说明；存储正常时返回 null。
    /// </summary>
    string? ResetFaultedState();
}

/// <summary>基于 JSON 文件的快照存储</summary>
public sealed class JsonSnapshotStore : ISnapshotStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private string? _faultMessage;

    public JsonSnapshotStore(string dataDir) => _path = Path.Combine(dataDir, "brightness-snapshot.json");

    public string? FaultMessage
    {
        get { lock (_gate) return _faultMessage; }
    }

    public BrightnessSnapshot? Load()
    {
        lock (_gate) return LoadCore().Value;
    }

    public State.StateLoadResult<BrightnessSnapshot> LoadWithStatus()
    {
        lock (_gate) return LoadCore();
    }

    private State.StateLoadResult<BrightnessSnapshot> LoadCore()
    {
        var result = State.JsonFile.LoadWithStatus<BrightnessSnapshot>(_path, IsUsable, s => s.Values.Count == 0);
        _faultMessage = result.Faulted ? "原始亮度记录文件异常（" + (result.Detail ?? result.Status.ToString()) + "）" : null;
        if (result.Faulted)
            Logging.Log.Error("亮度快照存储异常：" + _faultMessage);
        return result;
    }

    /// <summary>记录有效性：来源合法、每条记录的显示器 ID 非空且亮度值在 0-100 范围内。</summary>
    private static bool IsUsable(BrightnessSnapshot snapshot) =>
        snapshot.Source is "minimum" or "privacy" &&
        snapshot.Values.All(v => !string.IsNullOrWhiteSpace(v.MonitorId) && v.Value is >= 0 and <= 100);

    public void Save(BrightnessSnapshot snapshot)
    {
        lock (_gate)
        {
            State.JsonFile.Save(_path, snapshot);
            _faultMessage = null;
        }
        Logging.Log.Info($"亮度快照已保存（{snapshot.Values.Count} 台，来源 {snapshot.Source}）");
    }

    public void Clear()
    {
        lock (_gate)
        {
            // N-27：删除失败必须留痕——记录仍在磁盘上，下次恢复可重试，绝不静默丢失
            if (!State.JsonFile.Delete(_path))
                Logging.Log.Error($"亮度快照清除未完成（{_path}），原始亮度记录仍保留");
            else
                _faultMessage = null;
        }
    }

    public string? ResetFaultedState()
    {
        lock (_gate)
        {
            var current = State.JsonFile.LoadWithStatus<BrightnessSnapshot>(_path, IsUsable, s => s.Values.Count == 0);
            if (!current.Faulted)
                return null; // 存储正常：不做任何改动（禁止借机删除正常记录）

            if (!State.JsonFile.Quarantine(_path))
                return "隔离失败：异常文件仍在原位，请查看电脑端日志并手动处理（文件不会被自动删除）";

            _faultMessage = null;
            Logging.Log.Warn("亮度快照异常文件已按人工处置隔离（内容保留为诊断证据），存储恢复为无记录状态");
            return "已隔离异常亮度快照文件（内容保留，可在数据目录查看 .corrupt 文件）；" +
                   "注意：其中若存在真实原始亮度记录，将无法再自动恢复";
        }
    }
}
