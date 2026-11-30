using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskTap.Server.HttpApi;

/// <summary>协议 JSON 序列化约定：snake_case、忽略 null 字段。</summary>
public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Options);
}

// ============ 通用信封 ============

public sealed record ApiErrorDto(string Code, string Message, string? Detail = null);

public sealed record ApiEnvelope<T>(bool Ok, T? Data = default, ApiErrorDto? Error = null)
{
    public static ApiEnvelope<T> Success(T data) => new(true, Data: data);
    public static ApiEnvelope<T> Fail(string code, string message, string? detail = null) =>
        new(false, Error: new ApiErrorDto(code, message, detail));
}

// ============ 配对 ============

public sealed record CertFpResponse(
    int V, string Id, string Name, string Fp, string Os, bool Paired,
    // 电脑主机名：多台电脑使用相同自定义名称时，手机侧仍可辨识
    string? Hostname = null,
    // Agent 版本（配对前即可提示版本不兼容）
    string? AgentVersion = null);

public sealed record PairCompleteRequest(string Token, string DeviceId, string DeviceName, string? Code = null);

public sealed record PairCompleteResponse(
    string ApiKey, string PcName, string PcId, string? Hostname = null, int Protocol = 1);

// ============ 状态 ============

public sealed record BrightnessDto(
    int? Current, int Min, int Max, bool Supported, string Method);

public sealed record MonitorDto(
    string Id, string Name, bool Internal, bool Primary, BrightnessDto Brightness);

public sealed record PrivacyDto(string State, DateTime? EnteredAt);

/// <summary>待恢复状态（v1.0.2）：支撑独立恢复入口（I-06）</summary>
public sealed record PendingRestoreDto(int Windows, bool Brightness, bool Audio = false);

/// <summary>系统默认音频输出端点的真实状态（v1.2.0，可选字段）。</summary>
public sealed record AudioDto(
    string EndpointId,
    string EndpointName,
    int? Volume,
    bool Muted,
    bool Available,
    bool Verified,
    bool PendingRestore,
    // 恢复记录存储异常说明（v1.2.0-rc.2，AUD-01）；null = 存储正常
    string? StoreFault = null);

public sealed record StatusResponse(
    string PcName, string PcId, int Protocol, PrivacyDto Privacy,
    PendingRestoreDto PendingRestore, IReadOnlyList<MonitorDto> Monitors,
    // 电脑主机名（与用户自定义设备名区分；多电脑同名时用于辨识）
    string? Hostname = null,
    // Agent 稳定实例身份（= pc_id，明确语义便于客户端展示与排障）
    string? AgentId = null,
    // Agent 版本（构建溯源/兼容性诊断）
    string? AgentVersion = null,
    // 当前默认音频输出（v1.2.0；字段缺失 = 该版本不支持音量控制）
    AudioDto? Audio = null);

// ============ 桌面 ============

public sealed record DesktopRequest(string Action);

/// <summary>
/// 桌面指令响应。
/// 语义（跨端一致）：success/outcome 表达真实结果，pending 表达「仍有多少窗口待恢复」，
/// partial_success 与 failed 都必须携带可读 message——不再用 HTTP 500 抹掉部分成功语义。
/// </summary>
public sealed record DesktopResponseData(
    string Action, bool Success, bool DesktopVisible, string Outcome,
    int Pending = 0, string? Message = null);

// ============ 亮度 ============

public sealed record BrightnessRequest(string Action, string? Target = null, int? Value = null);

/// <summary>
/// 单台显示器结果。verified=false 表示「驱动已接受但读回未能确认」，
/// 客户端不得把它呈现为已确认成功（B-02）。
/// </summary>
public sealed record BrightnessResultDto(
    string Id, string Name, bool Success, int? Current, string Method,
    int? Previous = null, string? Message = null, bool Verified = true);

public sealed record BrightnessResponseData(
    IReadOnlyList<BrightnessResultDto> Results,
    bool PartialFailure,
    bool OriginalSaved,
    bool RestoreAvailable,
    string Outcome);

// ============ 音频（v1.2.0）============

public sealed record AudioRequest(string Action, int? Volume = null);

/// <summary>
/// 音频操作结果。verified=false 表示已下发但未能读回确认（不得呈现为已确认成功）；
/// muted 与 volume 独立，静音时 volume 仍为真实保存的音量。
/// StoreFault（v1.2.0-rc.2，AUD-01）：恢复记录存储异常说明；非 null 时客户端必须提示，
/// 且最低音量/隐私静音会被电脑端拒绝。
/// </summary>
public sealed record AudioResponseData(
    string Action,
    string EndpointId,
    string EndpointName,
    bool Available,
    bool Success,
    bool Verified,
    int? Volume,
    bool? Muted,
    int? PreviousVolume,
    bool? PreviousMuted,
    bool OriginalSaved,
    bool RestoreAvailable,
    string Outcome,
    string? Message = null,
    string? StoreFault = null);

// ============ 隐私模式 ============

public sealed record PrivacyRequest(string Action);

public sealed record PrivacyEnterData(
    string State, bool BrightnessSaved, bool DesktopShown,
    IReadOnlyList<BrightnessResultDto> Results, bool PartialFailure, string Outcome,
    bool DesktopFullyHidden = false,
    AudioResponseData? Audio = null);

public sealed record PrivacyExitData(
    string State, bool BrightnessRestored, bool WindowsRestored,
    IReadOnlyList<BrightnessResultDto> Results, bool PartialFailure, string Outcome,
    int WindowsPending = 0,
    AudioResponseData? Audio = null);
