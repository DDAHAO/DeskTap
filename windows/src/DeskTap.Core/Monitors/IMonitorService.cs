namespace DeskTap.Core.Monitors;

/// <summary>亮度调节方式（对应协议 brightness.method 字段）</summary>
public enum BrightnessMethod
{
    /// <summary>未知/未探测</summary>
    Unknown,

    /// <summary>外接显示器 DDC/CI 硬件亮度（Monitor Configuration API）</summary>
    Ddc,

    /// <summary>内置显示器 WMI 硬件亮度</summary>
    Wmi,

    /// <summary>软件调暗覆盖层（可选降级方案，非真实硬件亮度，协议中明确区分）</summary>
    Software,

    /// <summary>不支持任何亮度调节</summary>
    None,
}

/// <summary>显示器静态描述</summary>
public sealed record MonitorInfo
{
    /// <summary>稳定 ID（显示器重新枚举/重启后保持一致）</summary>
    public required string Id { get; init; }

    /// <summary>显示名称（型号或「内置显示器」）</summary>
    public required string Name { get; init; }

    /// <summary>是否笔记本内置屏</summary>
    public bool Internal { get; init; }

    /// <summary>是否主显示器</summary>
    public bool Primary { get; init; }

    /// <summary>真实硬件调节方式</summary>
    public BrightnessMethod Method { get; init; }

    /// <summary>硬件亮度支持范围（下限，通常为 0；DDC 显示器可能高于 0）</summary>
    public int Min { get; init; }

    /// <summary>硬件亮度支持范围（上限，通常为 100）</summary>
    public int Max { get; init; }

    /// <summary>显示器在虚拟桌面中的矩形（软件调暗覆盖层使用；WMI 条目可能为 0）</summary>
    public (int X, int Y, int Width, int Height) Bounds { get; init; }

    /// <summary>
    /// 硬件签名（EDID 序列号 / PnP 实例路径 / WMI 实例）。
    /// 稳定 ID 由它签发；快照同时保存签名，用于校验「这条原始值确实属于这块物理屏」。
    /// </summary>
    public string? Signature { get; init; }

    /// <summary>签名来源：edid / pnp-gdi / wmi / legacy（legacy = 未能读到硬件签名，标识稳定性下降）</summary>
    public string IdentitySource { get; init; } = "legacy";

    /// <summary>是否支持真实硬件亮度调节</summary>
    public bool Supported => Method is BrightnessMethod.Ddc or BrightnessMethod.Wmi;
}

/// <summary>一次亮度读取结果</summary>
public sealed record BrightnessReading(int Current, int Min, int Max, BrightnessMethod Method);

/// <summary>显示器服务：枚举 + 热插拔感知 + 亮度读写（真实硬件通道）</summary>
public interface IMonitorService : IDisposable
{
    /// <summary>当前显示器列表（含能力探测结果；带短缓存，热插拔自动刷新）</summary>
    IReadOnlyList<MonitorInfo> GetMonitors();

    /// <summary>读取单台显示器当前亮度（真实值，短缓存）</summary>
    BrightnessReading? ReadBrightness(string monitorId);

    /// <summary>
    /// 读取亮度；bypassCache=true 时绕过 2s 读缓存获取实时值
    /// （P3-12：快照记录「原始亮度」必须用实时值，否则刚被外部修改的亮度会记成旧值）。
    /// </summary>
    BrightnessReading? ReadBrightness(string monitorId, bool bypassCache);

    /// <summary>设置单台显示器亮度（真实硬件）。失败返回 false 并给出原因，不抛异常。</summary>
    bool WriteBrightness(string monitorId, int value, out string? error);

    /// <summary>显示器集合发生变化（热插拔/重新枚举）时触发</summary>
    event Action? MonitorsChanged;
}

/// <summary>硬件亮度写入后的真实确认状态（B-02：读回失败不得等同于成功）</summary>
public enum WriteVerdict
{
    /// <summary>已下发且读回核对一致（可信的成功）</summary>
    Confirmed,

    /// <summary>驱动/固件接受写入，但读回失败或不一致到无法判定——不得上报为已确认成功</summary>
    Unverified,

    /// <summary>写入被拒绝或读回明确不符</summary>
    Rejected,
}

/// <summary>
/// 可选能力接口：真实硬件通道（<see cref="MonitorService"/>）提供写入后的确认状态。
/// 未实现该接口的替身（测试/老实现）按「返回 true 即已确认」处理。
/// 不放进 <see cref="IMonitorService"/> 是为了不破坏既有实现方与审计探针。
/// </summary>
public interface IMonitorWriteVerification
{
    bool TryWriteBrightness(string monitorId, int value, out WriteVerdict verdict, out string? error);
}

/// <summary>显示器稳定身份（B-02/标识稳定性）：硬件签名与稳定 ID 的归属关系</summary>
public sealed record MonitorIdentity(string Id, string Signature, string Source);

/// <summary>
/// 可选能力接口：暴露显示器的硬件签名来源，供快照归属校验与诊断使用。
/// </summary>
public interface IMonitorIdentity
{
    /// <summary>当前全部显示器的稳定身份（ID → 硬件签名来源）</summary>
    IReadOnlyList<MonitorIdentity> Identities { get; }

    /// <summary>按显示器 ID 取硬件签名（未知返回 null）</summary>
    string? SignatureOf(string monitorId);
}
