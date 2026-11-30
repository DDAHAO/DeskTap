using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DeskTap.Core.Brightness;
using DeskTap.Core.Interop;
using DeskTap.Core.Logging;
using DeskTap.Core.Threading;

namespace DeskTap.Core.Desktop;

/// <summary>
/// 桌面指令实现（V1.1.0 状态一致性重做，窗口恢复唯一所有权人）：
///   show      → 以「当时真实可见的应用窗口」为准最小化，并把确认被最小化的窗口
///               **合并**进待恢复记录（不清空旧记录），记录**落盘持久化**；
///               桌面已显示 → NO_OP（幂等），不破坏已有记录。
///   restore   → 逐窗口按身份（pid + 进程启动时刻 + 类名 + 标题）重新解析句柄后恢复；
///               只有「真实不再最小化 / 进程已退出 / 窗口已消失 / 用户已手动还原」才清除记录；
///               挂起或写入未生效的窗口**保留记录并如实返回失败**（I-04/I-05）。
///   restore-all → 崩溃自愈兜底：恢复当前全部最小化应用窗口，失败项继续保留记录。
/// 关键设计：所有权记录跨进程持久化，Agent 重启后生产恢复入口（/desktop restore、托盘「恢复窗口」）
/// 仍然可用——不再依赖「重启后必然为 0 的内存记录」。
/// 只恢复被 DeskTap 管理的窗口，不结束任何进程。
/// </summary>
public sealed class ShellDesktopService : IDesktopService, IDisposable
{
    private const int SW_RESTORE = 9;

    /// <summary>还原请求投递后等待真实生效的总预算（多窗口共用一轮等待，避免逐窗口累加）</summary>
    private const int RestoreWaitMs = 3000;
    private const int RestorePollMs = 150;

    private static readonly HashSet<string> ShellClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "DeskTapDimOverlay", // 自家软件调暗覆盖层
    };

    private readonly StaWorker _sta = new("DeskTap-Shell");
    private readonly object _gate = new();
    private readonly List<TrackedWindow> _tracked = new();
    private readonly WindowOwnershipStore? _store;

    /// <summary>还原结果分类（内部）</summary>
    private enum Verdict
    {
        /// <summary>已确认还原（真实状态不再最小化）</summary>
        Restored,

        /// <summary>进程已退出或窗口已消失 → 记录使命完成</summary>
        Gone,

        /// <summary>用户已自行还原 → 记录使命完成</summary>
        UserRestored,

        /// <summary>仍最小化（挂起/未生效）→ 记录必须保留</summary>
        Blocked,
    }

    /// <summary>
    /// dataDir 为空时不持久化（仅供无磁盘依赖的历史探针/单测使用）；
    /// 生产入口（DeskTapHost）必须传入数据目录，否则 Agent 重启后失去恢复能力。
    /// </summary>
    public ShellDesktopService(string? dataDir = null)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return;
        _store = new WindowOwnershipStore(Path.Combine(dataDir, "window-ownership.json"));
        foreach (var d in _store.Load())
        {
            // 进程重启后句柄失效：Hwnd 置 0，restore 时按身份重新解析
            _tracked.Add(new TrackedWindow
            {
                Pid = d.Pid,
                PidStartedAtUtc = d.PidStartedAtUtc,
                ClassName = d.ClassName,
                Title = d.Title,
                Origin = d.Origin,
                MinimizedAtUtc = d.MinimizedAtUtc,
                Hwnd = IntPtr.Zero,
            });
        }
        if (_tracked.Count > 0)
            Log.Warn($"检测到上次运行遗留的 { _tracked.Count} 条窗口恢复记录（Agent 重启后仍可恢复）");
    }

    /// <summary>
    /// 桌面是否可见：以真实窗口状态为准（存在可见应用窗口 = 桌面不可见）。
    /// 每次调用实时枚举（EnumWindows 开销微秒级），不使用缓存布尔（I-01）。
    /// </summary>
    public bool DesktopVisible => _sta.Invoke(() => EnumerateRestoreCandidates().Count == 0, timeoutMs: 6000);

    /// <summary>仍待恢复的窗口数（诊断/状态上报用）</summary>
    public int PendingRestoreCount
    {
        get { lock (_gate) return _tracked.Count; }
    }

    /// <summary>仍待恢复的窗口标题（状态上报详情用）</summary>
    public IReadOnlyList<string> PendingWindowTitles
    {
        get { lock (_gate) return _tracked.Select(w => w.Title).ToList(); }
    }

    /// <summary>仍待恢复的窗口明细（托盘/诊断用）</summary>
    public IReadOnlyList<PendingWindowInfo> PendingWindows
    {
        get
        {
            lock (_gate)
                return _tracked.Select(w => new PendingWindowInfo(w.Pid, w.Title, w.ClassName, w.Origin)).ToList();
        }
    }

    public DesktopActionResult Show() => Run("show", () =>
    {
        var candidates = EnumerateRestoreCandidates();
        if (candidates.Count == 0)
        {
            // 幂等 NO_OP：没有可见应用窗口 = 桌面已显示。不重复最小化，
            // 也不清空已有待恢复记录（重复 show 不得破坏恢复能力，I-02）。
            Log.Info($"桌面指令 show：当前无可见应用窗口（桌面已显示），NO_OP（待恢复 {PendingRestoreCount} 条）");
            return OpOutcome.NoOp("桌面已处于显示状态", PendingRestoreCount);
        }

        dynamic shell = CreateShell();
        shell.MinimizeAll();

        // MinimizeAll 是异步投递：轮询等待真实生效（最长 ~2s），逐窗口核对哪些真的被最小化。
        List<TrackedWindow> actuallyMinimized;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            Thread.Sleep(200);
            actuallyMinimized = candidates
                .Where(w => IsWindow(w.Hwnd) && IsIconicSafe(w.Hwnd))
                .ToList();
            MergeTracked(actuallyMinimized);
            if (actuallyMinimized.Count == candidates.Count) break;
        }
        actuallyMinimized = candidates
            .Where(w => IsWindow(w.Hwnd) && IsIconicSafe(w.Hwnd))
            .ToList();

        // 记录必须先落盘，再承认本次 show 有成果（I-03 同源要求）
        var persisted = Persist();

        // I-01：结果如实分级——
        //   全部候选被最小化 → success；部分被最小化（桌面小部件/特殊宿主窗口不响应
        //   MinimizeAll 属正常现象）→ partial_success；一个都没有 → no_op。
        var outcome = actuallyMinimized.Count == 0 ? OperationOutcomes.NoOp
            : actuallyMinimized.Count < candidates.Count ? OperationOutcomes.PartialSuccess
            : OperationOutcomes.Success;

        if (!persisted && outcome != OperationOutcomes.NoOp)
        {
            Log.Error("窗口所有权记录持久化失败：本次最小化的窗口在 Agent 重启后将无法按记录恢复");
            return OpOutcome.Partial(
                "已最小化窗口，但恢复记录写入失败（重启后可能只能按尽力恢复处理）", PendingRestoreCount);
        }

        Log.Info($"show 完成：本次最小化 {actuallyMinimized.Count}/{candidates.Count} 台，" +
                 $"待恢复记录 {PendingRestoreCount} 个，outcome={outcome}");
        return new OpOutcome(outcome, null, PendingRestoreCount);
    });

    public DesktopActionResult Restore() => Run("restore", () =>
    {
        List<TrackedWindow> targets;
        lock (_gate)
            targets = _tracked.ToList();

        if (targets.Count == 0)
        {
            Log.Info("restore 完成：没有由 DeskTap 管理的待恢复窗口（NO_OP）");
            return OpOutcome.NoOp("没有待恢复的窗口", 0);
        }

        var verdicts = RestoreTracked(targets);
        var blocked = verdicts.Count(kv => kv.Value == Verdict.Blocked);
        var restored = verdicts.Count(kv => kv.Value == Verdict.Restored);
        ApplyVerdicts(verdicts);

        if (blocked > 0)
        {
            var names = targets.Where(t => verdicts[t] == Verdict.Blocked).Select(Label).Take(3);
            var msg = $"{blocked} 个窗口未能恢复（无响应或还原未生效），记录已保留可重试：{string.Join("、", names)}";
            Log.Warn("restore：" + msg);
            return restored > 0 || verdicts.Count - blocked > 0
                ? OpOutcome.Partial(msg, blocked)
                : OpOutcome.Failed(msg, blocked);
        }

        Log.Info($"restore 完成：逐窗口核对 {verdicts.Count} 条记录，恢复 {restored} 个，其余已消失/用户已还原");
        return OpOutcome.Success($"已恢复 {restored} 个窗口", 0);
    });

    /// <summary>
    /// 崩溃自愈兜底路径：按「当前全部最小化的应用窗口」尽力恢复。
    /// 仅在明确知道 DeskTap 曾执行过 show 且所有权记录不可用时调用。
    /// 边界：可能连带恢复用户自行最小化的窗口（属可接受的「恢复现场」语义，已在文档声明）。
    /// 不变量 I-04：失败项绝不清空记录——只按真实状态移除已确认恢复/已消失的项。
    /// </summary>
    public DesktopActionResult RestoreAllIconic() => Run("restore-all", () =>
    {
        List<TrackedWindow> targets;
        lock (_gate) targets = _tracked.ToList();
        var iconic = EnumerateIconicAppWindows();

        // 记录内窗口 + 记录外的全部最小化窗口（自愈语义）统一走同一套「投递→复核」判定
        foreach (var t in iconic)
        {
            if (targets.Any(x => x.Hwnd == t.Hwnd)) continue;
            targets.Add(new TrackedWindow
            {
                Pid = t.Pid,
                PidStartedAtUtc = ProcessStartUtc(t.Pid) ?? DateTime.MinValue,
                ClassName = t.ClassName,
                Title = t.Title,
                Origin = "self-heal",
                Hwnd = t.Hwnd,
            });
        }

        if (targets.Count == 0)
            return OpOutcome.NoOp("当前没有最小化的应用窗口", 0);

        var verdicts = RestoreTracked(targets);
        var blocked = verdicts.Count(kv => kv.Value == Verdict.Blocked);
        var restored = verdicts.Count(kv => kv.Value == Verdict.Restored);

        // 只对 DeskTap own 的记录做清除；self-heal 兜底项不落盘
        ApplyVerdicts(verdicts.Where(kv => kv.Key.Origin != "self-heal")
            .ToDictionary(kv => kv.Key, kv => kv.Value));
        Persist();

        if (blocked > 0)
        {
            var msg = $"{blocked} 个最小化窗口未能恢复（无响应或还原未生效）";
            Log.Warn("restore-all：" + msg + $"（已恢复 {restored} 个）");
            return restored > 0 ? OpOutcome.Partial(msg, blocked) : OpOutcome.Failed(msg, blocked);
        }

        Log.Info($"restore-all 完成：恢复 {restored} 个最小化窗口");
        return restored > 0 ? OpOutcome.Success($"已恢复 {restored} 个窗口", 0)
            : OpOutcome.NoOp("没有需要恢复的窗口", 0);
    });

    public DesktopActionResult Toggle() => Run("toggle", () =>
    {
        dynamic shell = CreateShell();
        shell.ToggleDesktop();
        // ToggleDesktop 的实际状态由 Explorer 决定：按真实状态协调记录
        Thread.Sleep(150);
        lock (_gate)
            _tracked.RemoveAll(w => !HasLiveWindow(w));
        Persist();
        return OpOutcome.Success(null, PendingRestoreCount);
    });

    // ============ 恢复执行（投递 + 真实状态复核）============

    /// <summary>
    /// 批量恢复并逐条判定真实状态。
    /// 先按身份解析句柄并投递 SW_RESTORE，再共用一轮等待——
    /// 只有复核到「确实不再最小化」才判 Restored，挂起/未生效一律 Blocked（记录保留）。
    /// </summary>
    private Dictionary<TrackedWindow, Verdict> RestoreTracked(List<TrackedWindow> targets)
    {
        var verdicts = new Dictionary<TrackedWindow, Verdict>();
        var pending = new List<TrackedWindow>();
        var consumed = new HashSet<IntPtr>();

        foreach (var w in targets)
        {
            var hwnd = ResolveHwnd(w, consumed);
            if (hwnd == IntPtr.Zero)
            {
                w.Hwnd = IntPtr.Zero;
                verdicts[w] = Verdict.Gone;
                continue;
            }

            w.Hwnd = hwnd;
            consumed.Add(hwnd);
            if (!IsIconicSafe(hwnd))
            {
                verdicts[w] = Verdict.UserRestored;
                continue;
            }

            // ShowWindowAsync：投递还原请求且不阻塞（同步版对挂起线程窗口可阻塞 ~5s/窗口）
            NativeMethods.ShowWindowAsync(hwnd, SW_RESTORE);
            pending.Add(w);
        }

        // 共用等待：还原一旦发生立即归类，剩余到最后才判失败
        var deadline = Environment.TickCount64 + RestoreWaitMs;
        while (pending.Count > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(RestorePollMs);
            foreach (var w in pending.ToList())
            {
                if (!IsWindow(w.Hwnd))
                {
                    verdicts[w] = Verdict.Gone;
                    pending.Remove(w);
                    continue;
                }
                if (!IsIconicSafe(w.Hwnd))
                {
                    verdicts[w] = Verdict.Restored;
                    pending.Remove(w);
                }
            }
        }

        foreach (var w in pending)
        {
            // 最后再读一次真实状态（消除轮询边界误判）；仍最小化 = 未恢复，必须保留记录
            verdicts[w] = IsWindow(w.Hwnd) && IsIconicSafe(w.Hwnd) ? Verdict.Blocked : Verdict.Restored;
        }

        return verdicts;
    }

    /// <summary>按真实状态移除已完成使命的记录（Blocked 一律保留），并同步落盘。</summary>
    private void ApplyVerdicts(Dictionary<TrackedWindow, Verdict> verdicts)
    {
        lock (_gate)
        {
            foreach (var kv in verdicts)
                if (kv.Value != Verdict.Blocked)
                    _tracked.Remove(kv.Key);
        }
        Persist();
    }

    /// <summary>
    /// 按身份解析窗口句柄：优先命中缓存句柄（校验 pid + 进程启动时刻 + 类名），
    /// 其次同 pid+类名的最小化窗口（标题完全一致优先，再按标题相似度，最后按出现顺序）。
    /// 标题变化不再导致记录被误判为「已完成」——这是上一版虚假成功的根因。
    /// </summary>
    private static IntPtr ResolveHwnd(TrackedWindow w, HashSet<IntPtr> consumed)
    {
        if (w.PidStartedAtUtc != DateTime.MinValue && !ProcessMatches(w.Pid, w.PidStartedAtUtc))
            return IntPtr.Zero; // pid 已被复用 → 绝不操作他人窗口

        if (w.Hwnd != IntPtr.Zero && IsWindow(w.Hwnd) && MatchesIdentity(w.Hwnd, w) && !consumed.Contains(w.Hwnd))
            return w.Hwnd;

        var sameIdentity = EnumerateWindowsOf(w.Pid, w.ClassName)
            .Where(h => !consumed.Contains(h))
            .ToList();
        if (sameIdentity.Count == 0) return IntPtr.Zero;

        var iconic = sameIdentity.Where(IsIconicSafe).ToList();
        var pool = iconic.Count > 0 ? iconic : sameIdentity;

        var exact = pool.FirstOrDefault(h => TitleOf(h) == w.Title);
        if (exact != IntPtr.Zero) return exact;

        // 标题已变化（如未保存标记/后缀）：同 pid+类名且仍最小化 → 仍视为我们隐藏的窗口
        if (iconic.Count > 0) return iconic[0];
        return pool[0];
    }

    private static bool MatchesIdentity(IntPtr hwnd, TrackedWindow w)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != w.Pid) return false;
        var cls = GetClassNameSafe(hwnd);
        return cls is not null && string.Equals(cls, w.ClassName, StringComparison.Ordinal);
    }

    /// <summary>合并新确认的最小化窗口（按 pid+类名+标题去重，不清空既有记录，I-02/I-04）。</summary>
    private void MergeTracked(List<TrackedWindow> found)
    {
        lock (_gate)
        {
            foreach (var w in found)
            {
                var existing = _tracked.FirstOrDefault(x =>
                    x.Pid == w.Pid && x.ClassName == w.ClassName && x.Title == w.Title);
                if (existing is null) _tracked.Add(w);
                else existing.Hwnd = w.Hwnd;
            }
        }
    }

    /// <summary>
    /// 落盘当前所有权记录。记录清空时必须真正删除文件——
    /// 留下一个「空记录文件」会让下次启动误以为仍有待恢复现场。
    /// </summary>
    private bool Persist()
    {
        var store = _store;
        if (store is null) return true;
        var durable = SnapshotDurable();
        return durable.Count == 0 ? store.Clear() : store.Save(durable);
    }

    private List<DurableWindow> SnapshotDurable()
    {
        lock (_gate) return _tracked.Select(w => w.ToDurable()).ToList();
    }

    private static string Label(TrackedWindow w) =>
        string.IsNullOrWhiteSpace(w.Title) ? w.ClassName : w.Title;

    /// <summary>记录对应窗口是否仍然存在（用于 toggle 后协调记录）</summary>
    private static bool HasLiveWindow(TrackedWindow w) =>
        w.Hwnd != IntPtr.Zero && IsWindow(w.Hwnd) && IsIconicSafe(w.Hwnd);

    // ============ 进程身份（防 pid 复用）============

    private static readonly Dictionary<uint, DateTime?> StartUtcCache = new();
    private static readonly object StartUtcGate = new();

    private static DateTime? ProcessStartUtc(uint pid)
    {
        lock (StartUtcGate)
        {
            if (StartUtcCache.TryGetValue(pid, out var cached)) return cached;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                var started = p.StartTime.ToUniversalTime();
                if (StartUtcCache.Count > 256) StartUtcCache.Clear();
                StartUtcCache[pid] = started;
                return started;
            }
            catch
            {
                return null;
            }
        }
    }

    private static bool ProcessMatches(uint pid, DateTime startedAtUtc)
    {
        var now = ProcessStartUtc(pid);
        if (now is null) return false;
        return Math.Abs((now.Value - startedAtUtc).TotalSeconds) < 2;
    }

    private DesktopActionResult Run(string action, Func<OpOutcome> body)
    {
        try
        {
            var result = _sta.Invoke(body, timeoutMs: 25000);
            var visible = _sta.Invoke(() => EnumerateRestoreCandidates().Count == 0, timeoutMs: 6000);
            // Success 语义按动作区分，避免「部分完成」在不同动作下含义混淆：
            //   show / toggle    → 目标「桌面已隐藏」已尽力达成且无硬失败 = true
            //   restore / all-…  → 只有全部记录核对完成 = true；部分未恢复 = false（仍有事要做）
            var succeeded = action.StartsWith("restore", StringComparison.Ordinal)
                ? result.Outcome is OperationOutcomes.Success or OperationOutcomes.NoOp
                : result.Outcome != OperationOutcomes.Failed;
            Log.Info($"桌面指令完成: {action} (visible={visible}, outcome={result.Outcome}, " +
                     $"success={succeeded}, pending={result.Pending})");
            return new DesktopActionResult
            {
                Action = action,
                Success = succeeded,
                DesktopVisible = visible,
                Error = succeeded ? null : result.Message,
                Outcome = result.Outcome,
                Pending = result.Pending,
            };
        }
        catch (Exception ex)
        {
            Log.Error($"桌面指令失败: {action}", ex);
            var visible = false;
            try { visible = _sta.Invoke(() => EnumerateRestoreCandidates().Count == 0, timeoutMs: 3000); }
            catch { }
            var pending = PendingRestoreCount;
            // 恢复类指令异常中断时，未处理记录仍在（可重试）→ partial；
            // show 异常中断不得借既有记录伪装「部分成功」。
            var outcome = pending > 0 && action.StartsWith("restore", StringComparison.Ordinal)
                ? OperationOutcomes.PartialSuccess
                : OperationOutcomes.Failed;
            return new DesktopActionResult
            {
                Action = action,
                Success = false,
                DesktopVisible = visible,
                Error = ex.Message,
                Outcome = outcome,
                Pending = pending,
            };
        }
    }

    // ============ 窗口枚举 ============

    /// <summary>枚举当前可见、未最小化的普通应用窗口（show 的候选）。</summary>
    private static List<TrackedWindow> EnumerateRestoreCandidates()
    {
        var result = new List<TrackedWindow>();
        var visible = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (IsWindowVisible(hwnd) && !IsIconicSafe(hwnd) && !IsToolWindow(hwnd) && !IsCloaked(hwnd))
                visible.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        foreach (var hwnd in visible)
        {
            if (!IsAppWindow(hwnd)) continue;
            var tracked = Describe(hwnd);
            if (tracked is null) continue;
            tracked.Hwnd = hwnd;
            result.Add(tracked);
        }
        return result;
    }

    /// <summary>枚举当前全部最小化的普通应用窗口（崩溃自愈恢复用）。</summary>
    private static List<TrackedWindow> EnumerateIconicAppWindows()
    {
        var result = new List<TrackedWindow>();
        var iconic = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (IsWindowVisible(hwnd) && IsIconicSafe(hwnd) && !IsToolWindow(hwnd))
                iconic.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        foreach (var hwnd in iconic)
        {
            if (!IsAppWindow(hwnd)) continue;
            var tracked = Describe(hwnd);
            if (tracked is null) continue;
            tracked.Hwnd = hwnd;
            result.Add(tracked);
        }
        return result;
    }

    /// <summary>枚举指定进程+类名的顶层窗口（跨重启身份重解析用）。</summary>
    private static List<IntPtr> EnumerateWindowsOf(uint pid, string className)
    {
        var found = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindow(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var winPid);
            if (winPid != pid) return true;
            var cls = GetClassNameSafe(hwnd);
            if (cls is null || !string.Equals(cls, className, StringComparison.Ordinal)) return true;
            if (IsToolWindow(hwnd) || IsCloaked(hwnd)) return true;
            if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
            if (GetWindowTextSafe(hwnd).Length == 0 && !IsIconicSafe(hwnd)) return true;
            found.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>读取窗口身份信息；类名为 Shell 窗口的返回 null。</summary>
    private static TrackedWindow? Describe(IntPtr hwnd)
    {
        var className = GetClassNameSafe(hwnd);
        if (className is null || ShellClassNames.Contains(className)) return null;

        GetWindowThreadProcessId(hwnd, out var pid);
        var title = GetWindowTextSafe(hwnd);
        // 空标题窗口同样纳入所有权（按 pid+类名恢复），不再直接丢弃记录
        return new TrackedWindow
        {
            Pid = pid,
            PidStartedAtUtc = ProcessStartUtc(pid) ?? DateTime.MinValue,
            ClassName = className,
            Title = title,
            MinimizedAtUtc = DateTime.UtcNow,
        };
    }

    private static bool IsAppWindow(IntPtr hwnd) => GetWindow(hwnd, GW_OWNER) == IntPtr.Zero;

    private static bool IsToolWindow(IntPtr hwnd)
    {
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        return (exStyle & WS_EX_TOOLWINDOW) != 0;
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        // UWP/挂起窗口用 DWM cloaked 标记，MinimizeAll 语义下不应视为可见窗口
        try
        {
            var cloaked = 0;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, ref cloaked, sizeof(int)) == 0)
                return cloaked != 0;
        }
        catch { /* 无 DWM（老系统）按未 cloaked 处理 */ }
        return false;
    }

    private static bool IsIconicSafe(IntPtr hwnd)
    {
        try { return IsIconic(hwnd); }
        catch { return false; }
    }

    private static string TitleOf(IntPtr hwnd) => GetWindowTextSafe(hwnd);

    private static string GetWindowTextSafe(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        var len = GetWindowText(hwnd, sb, sb.Capacity);
        return len <= 0 ? "" : sb.ToString();
    }

    private static string? GetClassNameSafe(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        var len = GetClassName(hwnd, sb, sb.Capacity);
        return len <= 0 ? null : sb.ToString();
    }

    private static object CreateShell()
    {
        var type = Type.GetTypeFromProgID("Shell.Application")
            ?? throw new InvalidOperationException("未找到 Shell.Application COM 组件");
        return Activator.CreateInstance(type)!
            ?? throw new InvalidOperationException("Shell.Application COM 组件创建失败");
    }

    public void Dispose() => _sta.Dispose();

    // ============ Win32（窗口枚举/恢复）============

    private const int GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const int DWMWA_CLOAKED = 14;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

/// <summary>窗口记录的运行时载体（内部）：持久字段 + 最近确认句柄</summary>
internal sealed class TrackedWindow
{
    public uint Pid;
    public DateTime PidStartedAtUtc;
    public string ClassName = "";
    public string Title = "";
    public string Origin = "desktop";
    public DateTime MinimizedAtUtc = DateTime.UtcNow;

    /// <summary>最近一次确认有效的句柄；进程重启后为 0，恢复时按身份重新解析</summary>
    public IntPtr Hwnd;

    public DurableWindow ToDurable() => new()
    {
        Pid = Pid,
        PidStartedAtUtc = PidStartedAtUtc,
        ClassName = ClassName,
        Title = Title,
        Origin = Origin,
        MinimizedAtUtc = MinimizedAtUtc,
    };
}
