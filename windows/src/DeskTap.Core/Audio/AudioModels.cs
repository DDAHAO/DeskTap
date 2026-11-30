namespace DeskTap.Core.Audio;

/// <summary>
/// 当前默认多媒体输出端点的真实状态。
/// EndpointId 来自 IMMDevice.GetId，是音频身份与恢复记录归属的唯一键；
/// 设备名称只用于展示（同名设备可同时存在）。
/// </summary>
public sealed record AudioDeviceState(
    string EndpointId,
    string EndpointName,
    int Volume,
    bool Muted,
    bool Available);

/// <summary>音频操作结果（协议 /audio 与 /status.audio 共用语义）。</summary>
public sealed record AudioOperationResult
{
    public string Action { get; init; } = "get";
    public string EndpointId { get; init; } = "";
    public string EndpointName { get; init; } = "";
    public bool Available { get; init; }

    /// <summary>目标操作是否被系统接受并达到目标状态（未读回确认时仍为 true，但 Verified=false）</summary>
    public bool Success { get; init; }

    /// <summary>写入后是否经真实读回确认；false 时 Volume 必须为 null</summary>
    public bool Verified { get; init; } = true;

    public int? Volume { get; init; }
    public bool? Muted { get; init; }
    public int? PreviousVolume { get; init; }
    public bool? PreviousMuted { get; init; }
    public bool OriginalSaved { get; init; }
    public bool RestoreAvailable { get; init; }
    public string? Message { get; init; }

    /// <summary>
    /// 恢复记录存储异常说明（V1.2.0-rc.2，AUD-01）：非 null = 记录文件损坏/不可读/
    /// 版本不兼容/备份不可信。此时最低音量与隐私静音会被拒绝，客户端必须提示用户。
    /// </summary>
    public string? StoreFault { get; init; }

    /// <summary>统一四态结论（success / partial_success / failed / no_op）</summary>
    public string Outcome =>
        !Success && Volume is null && Muted is null ? "failed" :
        !Success ? "failed" :
        !Verified ? "partial_success" :
        NoOp ? "no_op" : "success";

    /// <summary>本次是否为幂等空操作（由创建方显式标记）</summary>
    public bool NoOp { get; init; }

    public static AudioOperationResult Unavailable(string action, string message) => new()
    {
        Action = action,
        Available = false,
        Success = false,
        Verified = false,
        Message = message,
    };
}

/// <summary>
/// 音频后端抽象：真实实现走 Core Audio；测试替身可注入读失败/写失败/设备切换等故障。
/// 返回值 null 表示无法读取（无设备或音频服务不可用）。
/// </summary>
public interface IAudioBackend : IDisposable
{
    /// <summary>读取当前默认多媒体输出端点的真实状态（包含音量与静音）。</summary>
    AudioDeviceState? Read();

    /// <summary>设置指定端点的主音量（0–100）。返回 false 表示系统调用被拒绝/异常。</summary>
    bool TrySetVolume(string endpointId, int volume, out string? error);

    /// <summary>设置指定端点的静音状态（不修改音量数值）。</summary>
    bool TrySetMute(string endpointId, bool muted, out string? error);

    /// <summary>默认输出设备变化、音量/静音被外部修改、设备插拔时触发（事件驱动，不作高频轮询）。</summary>
    event Action? Changed;
}
