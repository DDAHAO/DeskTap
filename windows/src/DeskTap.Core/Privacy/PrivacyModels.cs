namespace DeskTap.Core.Privacy;

/// <summary>隐私模式状态</summary>
public enum PrivacyState
{
    /// <summary>空闲（未激活）</summary>
    Idle,

    /// <summary>正在进入（执行组合操作中）</summary>
    Entering,

    /// <summary>已激活（桌面已显示 + 最低亮度）</summary>
    Active,

    /// <summary>正在退出（恢复中）</summary>
    Exiting,
}

/// <summary>持久化的隐私模式快照值</summary>
// Signature = 记录时的显示器硬件签名，恢复时用于校验快照归属（避免把 A 屏原值写给 B 屏）
public sealed record PrivacySnapshotValue(
    string MonitorId, string MonitorName, int Value, string Method, string? Signature = null);

/// <summary>隐私模式持久化状态（进程崩溃/重启后的恢复依据）</summary>
public sealed record PrivacyPersistedState
{
    public string State { get; init; } = "idle";
    public DateTime SavedAtUtc { get; init; } = DateTime.UtcNow;
    public List<PrivacySnapshotValue> Snapshot { get; init; } = new();

    /// <summary>进入隐私模式前桌面是否可见（用于退出时决定是否恢复窗口）</summary>
    public bool DesktopWasVisible { get; init; }

    /// <summary>
    /// 仅待恢复亮度记录（P1-02）：隐私会话已结束（State=idle），因部分显示器
    /// 离线/写入失败而保留的原始亮度值——重新 exit 或启动自愈会继续重试恢复。
    /// </summary>
    public bool PendingBrightnessOnly { get; init; }

    public static PrivacyPersistedState FromState(PrivacyState state) => new()
    {
        State = state switch
        {
            PrivacyState.Entering => "entering",
            PrivacyState.Active => "active",
            PrivacyState.Exiting => "exiting",
            _ => "idle",
        },
    };
}

/// <summary>进入隐私模式结果（协议 /privacy enter 响应）</summary>
public sealed record PrivacyEnterResult
{
    public required string State { get; init; }
    public required bool BrightnessSaved { get; init; }
    public required bool DesktopShown { get; init; }

    /// <summary>
    /// 桌面内容是否真的全部隐藏（枚举后的真实状态，I-01）。
    /// DesktopShown 表示「显示桌面指令已执行」，本字段表示「执行后确实看不到应用窗口」，
    /// 两者分开，避免把部分成功当完整隐私效果。
    /// </summary>
    public bool DesktopFullyHidden { get; init; }
    public required IReadOnlyList<Brightness.MonitorBrightnessResult> Results { get; init; }

    /// <summary>
    /// v1.2.0：隐私联动静音的音频结果（未启用该选项时为 null）。
    /// 音频失败不得掩盖窗口/亮度的真实结果：只把整体结论降级为部分完成。
    /// </summary>
    public Audio.AudioOperationResult? Audio { get; init; }

    /// <summary>语义收紧（N-08）：存在任一失败项即为 true（此前全部失败时错误地为 false）</summary>
    public bool PartialFailure =>
        Results.Any(r => !r.Success) || (Audio is not null && !Audio.Success);

    /// <summary>统一操作结果（I-05）：未达到 active 一律 failed</summary>
    public string Outcome
    {
        get
        {
            if (State != "active") return Brightness.OperationOutcomes.Failed;
            var brightness = Brightness.OperationOutcomes.Compute(Results);
            if (Audio is null || (Audio.Success && Audio.Verified)) return brightness;
            return brightness == Brightness.OperationOutcomes.Failed
                ? Brightness.OperationOutcomes.Failed
                : Brightness.OperationOutcomes.PartialSuccess;
        }
    }
}

/// <summary>退出隐私模式结果（协议 /privacy exit 响应）</summary>
public sealed record PrivacyExitResult
{
    public required string State { get; init; }
    public required bool BrightnessRestored { get; init; }
    public required bool WindowsRestored { get; init; }

    /// <summary>退出后仍待恢复的窗口数（记录已持久化，可单独重试；跨端语义一致）</summary>
    public int WindowsPending { get; init; }
    public required IReadOnlyList<Brightness.MonitorBrightnessResult> Results { get; init; }

    /// <summary>v1.2.0：隐私联动静音的恢复结果（本次会话未静音时为 null）。</summary>
    public Audio.AudioOperationResult? Audio { get; init; }

    /// <summary>语义收紧（N-08）：存在任一失败项即为 true</summary>
    public bool PartialFailure =>
        Results.Any(r => !r.Success) || !WindowsRestored ||
        (Audio is not null && !(Audio.Success && Audio.Verified));

    /// <summary>统一操作结果（I-05）：无任何结果且无恢复动作 → no_op（幂等）</summary>
    public string Outcome
    {
        get
        {
            if (Results.Count == 0 && !BrightnessRestored && !WindowsRestored && State == "idle" &&
                Audio is null)
                return Brightness.OperationOutcomes.NoOp;
            if (!WindowsRestored || Results.Any(r => !r.Success))
                return Results.Any(r => r.Success)
                    ? Brightness.OperationOutcomes.PartialSuccess
                    : Brightness.OperationOutcomes.Failed;
            if (Audio is not null && !(Audio.Success && Audio.Verified))
                return Brightness.OperationOutcomes.PartialSuccess;
            return Brightness.OperationOutcomes.Success;
        }
    }
}

/// <summary>隐私模式当前状态（协议 /status.privacy）</summary>
public sealed record PrivacyStatusInfo(string State, DateTime? EnteredAtUtc);
