using DeskTap.Core.Brightness;

namespace DeskTap.Core.Desktop;

/// <summary>桌面指令结果（协议 /desktop 响应）</summary>
public sealed record DesktopActionResult
{
    public required string Action { get; init; }     // show / restore / toggle
    public bool Success { get; init; }
    public bool DesktopVisible { get; init; }
    public string? Error { get; init; }

    /// <summary>统一操作结果（I-05）：success / partial_success / failed / no_op</summary>
    public string Outcome { get; init; } = OperationOutcomes.Success;

    /// <summary>
    /// 本次操作结束后仍待恢复的窗口数（跨端语义一致：客户端据此判定「记录已保留可重试」，
    /// 不再依赖错误文本匹配）。
    /// </summary>
    public int Pending { get; init; }

    public static DesktopActionResult Ok(string action, bool visible) =>
        new() { Action = action, Success = true, DesktopVisible = visible };

    public static DesktopActionResult Ok(string action, bool visible, string outcome) =>
        new() { Action = action, Success = true, DesktopVisible = visible, Outcome = outcome };

    public static DesktopActionResult Fail(string action, string error, bool visible) =>
        new() { Action = action, Success = false, DesktopVisible = visible, Error = error };

    public static DesktopActionResult Fail(string action, string error, bool visible, string outcome) =>
        new() { Action = action, Success = false, DesktopVisible = visible, Error = error, Outcome = outcome };
}

/// <summary>
/// 桌面指令内部结果（不带 Win32 复核/无字符串嗅探的成败判定通道，I-05）。
/// 由 <see cref="ShellDesktopService"/> 生成，映射为 <see cref="DesktopActionResult"/>。
/// </summary>
internal sealed record OpOutcome(string Outcome, string? Message, int Pending, bool? RealVisibleOverride = null)
{
    public static OpOutcome Success(string? message = null, int pending = 0) =>
        new(Brightness.OperationOutcomes.Success, message, pending);

    public static OpOutcome NoOp(string? message = null, int pending = 0) =>
        new(Brightness.OperationOutcomes.NoOp, message, pending);

    public static OpOutcome Partial(string message, int pending) =>
        new(Brightness.OperationOutcomes.PartialSuccess, message, pending);

    public static OpOutcome Failed(string message, int pending = 0) =>
        new(Brightness.OperationOutcomes.Failed, message, pending);
}

public interface IDesktopService
{
    /// <summary>显示桌面（仅最小化当时真实可见的应用窗口；幂等 NO_OP，重复执行不破坏恢复记录）</summary>
    DesktopActionResult Show();

    /// <summary>
    /// 恢复 DeskTap 管理的待恢复窗口记录（逐窗口恢复并校验）；
    /// 失败窗口记录保留可重试；无记录时为幂等成功。
    /// </summary>
    DesktopActionResult Restore();

    /// <summary>切换桌面状态（等价任务栏 Show Desktop 按钮）</summary>
    DesktopActionResult Toggle();

    /// <summary>
    /// 恢复当前全部最小化的应用窗口（崩溃自愈专用：进程重启后窗口记录已丢失）。
    /// 仅应在明确知道 DeskTap 曾最小化窗口时调用。
    /// </summary>
    DesktopActionResult RestoreAllIconic();

    /// <summary>当前桌面是否可见（以真实窗口状态为准，非缓存布尔）</summary>
    bool DesktopVisible { get; }

    /// <summary>仍待恢复的窗口数（诊断/状态上报用）</summary>
    int PendingRestoreCount { get; }
}
