using System.Diagnostics;
using System.Runtime.InteropServices;
using DeskTap.Core.Brightness;
using DeskTap.Core.Desktop;
using DeskTap.Core.Dim;
using DeskTap.Core.Interop;
using DeskTap.Core.Monitors;
using DeskTap.Core.Privacy;
using DeskTap.Core.Settings;
using DeskTap.Core.State;
using Xunit;

namespace DeskTap.Tests;

/// <summary>
/// 第二轮修复回归测试（对应 audit/FINDINGS.md P0-02 / P1-02 / P2-04 / P2-12）。
/// </summary>
public class SnapshotRecoveryTests
{
    private (FakeMonitorService, InMemorySnapshotStore, BrightnessService) Create()
    {
        var monitors = new FakeMonitorService
        {
            Monitors = new List<MonitorInfo>
            {
                new()
                {
                    Id = "MON\\A", Name = "显示器A", Internal = false, Primary = true,
                    Method = BrightnessMethod.Ddc, Min = 0, Max = 100, Bounds = (0, 0, 1920, 1080),
                },
                new()
                {
                    Id = "MON\\B", Name = "显示器B", Internal = true, Primary = false,
                    Method = BrightnessMethod.Wmi, Min = 0, Max = 100, Bounds = (1920, 0, 1080, 1920),
                },
            },
        };
        monitors.Values["MON\\A"] = 70;
        monitors.Values["MON\\B"] = 35;
        var store = new InMemorySnapshotStore();
        var dim = new FakeDimManager();
        var svc = new BrightnessService(monitors, store, dim, new AppSettings { SoftwareDimEnabled = false });
        return (monitors, store, svc);
    }

    [Fact]
    public void Restore_PartialFailure_RetainsFailedMonitorSnapshot()
    {
        var (monitors, store, svc) = Create();

        svc.SetMinimum();
        Assert.NotNull(store.Snapshot); // 70/35 已记录

        // 恢复前 B 离线（模拟拔线）
        monitors.Monitors = monitors.Monitors.Where(m => m.Id != "MON\\B").ToList();

        var result = svc.RestoreOriginal();

        // A 恢复成功；B 记录保留
        Assert.True(result.Results.First(r => r.Id == "MON\\A").Success);
        Assert.False(result.Results.First(r => r.Id == "MON\\B").Success);
        Assert.True(result.RestoreAvailable);
        Assert.NotNull(store.Snapshot);
        Assert.Equal(35, store.Snapshot.Values.Single(v => v.MonitorId == "MON\\B").Value);
        Assert.Equal(70, monitors.Values["MON\\A"]); // A 已真实恢复
    }

    [Fact]
    public void Restore_AfterMonitorReconnect_CompletesRemaining()
    {
        var (monitors, store, svc) = Create();

        svc.SetMinimum();
        monitors.Monitors = monitors.Monitors.Where(m => m.Id != "MON\\B").ToList();
        svc.RestoreOriginal(); // A 成功，B 保留

        // B 重新上线（同一显示器 Id，值仍停在最低）
        monitors.Monitors =
        [
            new()
            {
                Id = "MON\\A", Name = "显示器A", Internal = false, Primary = true,
                Method = BrightnessMethod.Ddc, Min = 0, Max = 100, Bounds = (0, 0, 1920, 1080),
            },
            new()
            {
                Id = "MON\\B", Name = "显示器B", Internal = true, Primary = false,
                Method = BrightnessMethod.Wmi, Min = 0, Max = 100, Bounds = (1920, 0, 1080, 1920),
            },
        ];

        var retry = svc.RestoreOriginal();

        Assert.All(retry.Results, r => Assert.True(r.Success));
        Assert.False(retry.RestoreAvailable);
        Assert.Null(store.Snapshot); // 全部成功后才清除
        Assert.Equal(35, monitors.Values["MON\\B"]); // B 恢复到 35，而非另一台的值
        Assert.Equal(70, monitors.Values["MON\\A"]); // A 不被错误重复恢复
    }

    [Fact]
    public void Minimum_IsIdempotent_SnapshotNeverOverwritten()
    {
        var (monitors, store, svc) = Create();

        svc.SetMinimum();
        // 用户手动改亮度后再次 minimum（模拟快速重复点击）
        monitors.Values["MON\\A"] = 90;
        var second = svc.SetMinimum();

        Assert.False(second.OriginalSaved); // 不覆盖原始记录
        Assert.Equal(70, store.Snapshot!.Values.Single(v => v.MonitorId == "MON\\A").Value);
    }

    [Fact]
    public void PrivacyExit_PartialFailure_KeepsPendingRecord_AndRetryExitRestores()
    {
        var (monitors, store, svc) = Create();
        var dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var desktop = new FakeDesktopService();
            var dim = new FakeDimManager();
            var privacy = new PrivacyStateMachine(monitors, desktop, store, dim,
                new AppSettings(), dir);

            privacy.Enter(); // A=70/B=35 进快照并调暗
            monitors.FailWrite.Add("MON\\B"); // 退出时 B 写入失败

            var exit = privacy.Exit();

            Assert.Equal("idle", exit.State); // 状态如实上报 idle（会话已结束）
            Assert.True(exit.Results.First(r => r.Id == "MON\\A").Success);
            Assert.False(exit.Results.First(r => r.Id == "MON\\B").Success);
            // P1-02 业务不变量（V1.0.2 适配为单一事实来源）：B 的原始值绝不丢失且可重试。
            // 记录移交 brightness-snapshot.json（/brightness restore 与托盘紧急恢复可重试）；
            // privacy-state.json 依移交结果清除——所有权集中，不再双文件重复持有。
            var pendingFile = Path.Combine(dir, "privacy-state.json");
            Assert.False(File.Exists(pendingFile)); // 移交成功 → privacy-state 清除
            Assert.NotNull(store.Snapshot);          // 记录安全存在于亮度快照通道
            Assert.Equal(35, store.Snapshot.Values.Single(v => v.MonitorId == "MON\\B").Value);

            // 显示器恢复后通过「恢复亮度」独立入口重试（I-06，与 /brightness restore 同一路径）
            monitors.FailWrite.Clear();
            var retry = svc.RestoreOriginal();
            Assert.Equal(35, monitors.Values["MON\\B"]); // B 恢复到 35
            Assert.Null(store.Snapshot); // 全部成功后清除
            Assert.True(retry.Results.First(r => r.Id == "MON\\B").Success);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void PrivacyEnter_WhenShowReturnsFailure_RollsBack()
    {
        // P2-12：Show 不抛异常但 Success=false（如 Shell COM 静默失败）也必须回滚
        var (monitors, store, svc) = Create();
        var dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var desktop = new FakeDesktopService { ShowFailsWithResult = true };
            var privacy = new PrivacyStateMachine(monitors, desktop, store, new FakeDimManager(),
                new AppSettings(), dir);

            var result = privacy.Enter();

            Assert.Equal("idle", result.State);
            Assert.Equal(70, monitors.Values["MON\\A"]); // 亮度已回滚
            Assert.Equal(35, monitors.Values["MON\\B"]);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void CrashRecovery_AlsoRestoresWindows_AndRetainsFailedMonitor()
    {
        // P2-04：崩溃自愈必须恢复窗口；P1-02：自愈时离线显示器的记录移交亮度通道
        var (monitors, store, svc) = Create();
        var dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var desktop = new FakeDesktopService();
            var dim = new FakeDimManager();
            var state = new PrivacyPersistedState
            {
                State = "active",
                DesktopWasVisible = false,
                Snapshot =
                {
                    new PrivacySnapshotValue("MON\\A", "显示器A", 40, "ddc"),
                    new PrivacySnapshotValue("MON\\B", "显示器B", 50, "wmi"),
                },
            };
            JsonFile.Save(Path.Combine(dir, "privacy-state.json"), state);
            monitors.Values["MON\\A"] = 0;
            monitors.Values["MON\\B"] = 0;
            monitors.FailWrite.Add("MON\\B"); // 自愈时 B 失败

            var recovered = new PrivacyStateMachine(monitors, desktop, store, dim,
                new AppSettings(), dir);
            Assert.True(recovered.RecoverIfNeeded());

            Assert.Equal(1, desktop.RestoreAllCount); // 窗口恢复已执行
            Assert.Equal(40, monitors.Values["MON\\A"]);
            // B 的 50 移交到亮度通道，可重试恢复
            Assert.NotNull(store.Snapshot);
            Assert.Equal(50, store.Snapshot.Values.Single(v => v.MonitorId == "MON\\B").Value);
            Assert.False(File.Exists(Path.Combine(dir, "privacy-state.json")));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void PendingBrightnessRecord_SurvivesRestart_AndRecoveryRestoresIt()
    {
        // P1-02：exit 部分失败留下的待恢复记录，进程重启后启动自愈仍能恢复
        var (monitors, store, svc) = Create();
        var dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 模拟上一次退出留下 B 的待恢复记录
            JsonFile.Save(Path.Combine(dir, "privacy-state.json"), new PrivacyPersistedState
            {
                State = "idle",
                PendingBrightnessOnly = true,
                DesktopWasVisible = true,
                Snapshot = { new PrivacySnapshotValue("MON\\B", "显示器B", 35, "wmi") },
            });
            monitors.Values["MON\\B"] = 0; // B 停在最低亮度
            var before = new FakeDimManager();

            // 新进程实例：启动自愈
            var recovered = new PrivacyStateMachine(monitors, new FakeDesktopService(), store, before,
                new AppSettings(), dir);
            Assert.True(recovered.RecoverIfNeeded());
            Assert.Equal(35, monitors.Values["MON\\B"]); // 亮度恢复
            Assert.False(File.Exists(Path.Combine(dir, "privacy-state.json")));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void JsonFile_CorruptMain_FallsBackToBackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "snap.json");
            JsonFile.Save(path, new BrightnessSnapshot
            {
                Source = "minimum",
                Values = { new SnapshotValue("MON\\A", 70) },
            });
            JsonFile.Save(path, new BrightnessSnapshot
            {
                Source = "minimum",
                Values = { new SnapshotValue("MON\\B", 35) },
            });
            File.WriteAllText(path, "{ 损坏内容");

            var loaded = JsonFile.Load<BrightnessSnapshot>(path);

            Assert.NotNull(loaded); // 回退到 .bak（最近一次有效内容）
            Assert.Equal(35, loaded.Values.Single().Value);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void WndClassEx_MustMatchWin32Layout()
    {
        // P1-03 回归守卫：x64 下 WNDCLASSEXW 恰为 80 字节，多一个字段就会注册失败
        NativeMethods.WndClassEx.ValidateLayout();
        Assert.Equal(80, Marshal.SizeOf<NativeMethods.WndClassEx>());
    }

    /// <summary>
    /// P1-03 真实覆盖层冒烟测试：在主屏矩形上真实创建分层窗口，断言可见性与清理。
    /// 审计发现的「注册失败仍报成功」由此拦截：Apply 必须返回真实成功集合。
    /// </summary>
    [Fact]
    public void SoftwareDimOverlay_CreatesVisibleLayer_AndReportsServedIds()
    {
        var primary = GetPrimaryMonitorRect();
        Assert.True(primary.Width > 0); // 测试环境必须有可用显示器

        using var overlay = new SoftwareDimOverlay();
        // V1.0.2 适配：Apply 改为逐屏独立等级签名（N-12），断言语义不变
        var served = overlay.Apply(
            [("MON\\TEST", primary.X, primary.Y, primary.Width, primary.Height, 30)]);

        Assert.Contains("MON\\TEST", served); // 真实创建且可见
        overlay.Clear();
        var afterClear = overlay.Apply([]);
        Assert.Empty(afterClear);
    }

    [Fact]
    public void SoftwareDimManager_SetLevel_ReportsRealSuccess()
    {
        var monitors = new FakeMonitorService
        {
            Monitors = new List<MonitorInfo>
            {
                new()
                {
                    Id = "MON\\SW", Name = "软件调暗测试屏", Internal = false, Primary = true,
                    Method = BrightnessMethod.None, Min = 0, Max = 100,
                    Bounds = GetPrimaryMonitorRect() is { Width: > 0 } r
                        ? (r.X, r.Y, r.Width, r.Height)
                        : (0, 0, 0, 0),
                },
            },
        };
        using var dim = new SoftwareDimManager(monitors);

        var ok = dim.SetLevel("MON\\SW", 40); // 有矩形 → 真实创建覆盖层
        if (GetPrimaryMonitorRect().Width > 0)
            Assert.True(ok); // 真实可见才算成功（P1-03 曾虚报）

        dim.ClearAll();
        var failCase = new FakeMonitorService
        {
            Monitors =
            [
                new()
                {
                    Id = "MON\\NOBOUNDS", Name = "无矩形屏", Internal = false, Primary = false,
                    Method = BrightnessMethod.None, Min = 0, Max = 100, Bounds = (0, 0, 0, 0),
                },
            ],
        };
        using var dim2 = new SoftwareDimManager(failCase);
        Assert.False(dim2.SetLevel("MON\\NOBOUNDS", 0)); // 无矩形必须如实失败
    }

    private static (int X, int Y, int Width, int Height) GetPrimaryMonitorRect()
    {
        (int X, int Y, int Width, int Height) result = default;
        NativeMethods.MonitorEnumProc proc = (IntPtr hMon, IntPtr hdc, ref NativeMethods.Rect rect, IntPtr data) =>
        {
            var infoEx = new NativeMethods.MonitorInfoEx { CbSize = Marshal.SizeOf<NativeMethods.MonitorInfoEx>() };
            if (NativeMethods.GetMonitorInfo(hMon, ref infoEx) &&
                (infoEx.Flags & NativeMethods.MonitorinfofPrimary) != 0)
            {
                result = (infoEx.Monitor.Left, infoEx.Monitor.Top,
                    infoEx.Monitor.Right - infoEx.Monitor.Left,
                    infoEx.Monitor.Bottom - infoEx.Monitor.Top);
                return false;
            }
            return true;
        };
        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
        return result;
    }
}

/// <summary>
/// P0-02 真实窗口矩阵：真实 Shell COM（与产品/审计工具同一 COM 路径）+ 真实记事本窗口。
/// 断言全部基于真实窗口状态（IsIconic），绝不以 API 返回 success=true 作为通过依据。
/// </summary>
[Collection("DesktopReal")] // xUnit 同 Collection 串行执行，避免窗口测试互相干扰
public class DesktopRestoreRealTests : IDisposable
{
    private readonly ShellDesktopService _svc = new();

    private static bool IsIconic(IntPtr hwnd) => IsIconicNative(hwnd);

    [DllImport("user32.dll", EntryPoint = "IsIconic")]
    private static extern bool IsIconicNative(IntPtr hwnd);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(10)]
    public void Show_N_Times_Restore_RecoversWindow(int showTimes)
    {
        using var app = NotepadTestApp.Launch();
        try
        {
            for (var i = 0; i < showTimes; i++)
            {
                var r = _svc.Show();
                Assert.True(r.Success);
            }
            Assert.True(app.IsIconic()); // 窗口确实被最小化（真实状态）

            var restore = _svc.Restore();
            Assert.True(restore.Success);
            Assert.False(app.IsIconic()); // 关键：窗口真实恢复（P0-02 回归断言）
        }
        finally
        {
            _svc.Restore(); // 清理：确保本测试留下的最小化状态不污染下一个用例
        }
    }

    [Fact]
    public void Show_IsIdempotent_SecondShowDoesNotBreakRestore()
    {
        using var app = NotepadTestApp.Launch();
        try
        {
            _svc.Show();
            var pendingAfterFirst = _svc.PendingRestoreCount;
            var second = _svc.Show();
            Assert.True(second.Success);
            // V1.0.2 适配（I-01 实际状态优先）：show 按真实可见窗口判定，
            // 两次 show 之间新出现的真实可见窗口会被再次最小化（这正是 N-03 要求的行为）；
            // 不变量由「记录永不丢失」表达：第二次 show 后待恢复记录不得少于第一次
            Assert.True(_svc.PendingRestoreCount >= pendingAfterFirst,
                $"第二次 show 后记录数不得减少（第一次 {pendingAfterFirst}，第二次 {_svc.PendingRestoreCount}）");

            var restore = _svc.Restore();
            Assert.True(restore.Success);
            Assert.False(app.IsIconic());
        }
        finally
        {
            _svc.Restore();
        }
    }

    [Fact]
    public void Restore_WithNothingToRestore_DoesNotTouchUserMinimizedWindow()
    {
        using var app = NotepadTestApp.Launch();
        // 用户自己最小化窗口（不经 DeskTap）
        app.MinimizeManually();
        Thread.Sleep(300);
        Assert.True(app.IsIconic());

        var r = _svc.Restore(); // DeskTap 没有最小化过 → 空操作，不碰用户窗口
        Assert.True(r.Success);
        Assert.True(app.IsIconic()); // 用户自己最小化的窗口不被强行恢复
    }

    [Fact]
    public void PrivacyFlow_ShowThenEnterThenExit_RestoresWindow()
    {
        using var app = NotepadTestApp.Launch();
        _svc.Show(); // 用户先手动显示桌面
        var enter = _svc.Show(); // 隐私模式 enter（幂等 show）
        Assert.True(enter.Success);
        Assert.True(app.IsIconic());

        var exit = _svc.Restore(); // 隐私模式 exit 的窗口恢复路径
        Assert.True(exit.Success);
        Assert.False(app.IsIconic());
    }

    [Fact]
    public void UserManuallyRestoresWindow_DuringShown_RestoreSkipsIt()
    {
        using var app = NotepadTestApp.Launch();
        _svc.Show();
        Assert.True(app.IsIconic());
        app.RestoreManually(); // show 之后用户手动还原窗口
        Thread.Sleep(300);
        Assert.False(app.IsIconic());

        var r = _svc.Restore();
        Assert.True(r.Success);
        Assert.False(app.IsIconic()); // 保持还原状态
    }

    [Fact]
    public void Restore_HungWindow_FailureReportedHonestly()
    {
        // 真实失败场景：窗口线程被挂起（应用无响应）→ SW_RESTORE 无法生效。
        // 服务必须如实返回失败（timeout 或逐窗口校验失败），绝不虚报 success。
        using var app = NotepadTestApp.Launch();
        try
        {
            _svc.Show();
            Assert.True(app.IsIconic());
            app.Suspend(); // 模拟无响应

            var restore = _svc.Restore();

            Assert.False(restore.Success); // 关键：不再虚报成功
            Assert.True(app.IsIconic());   // 窗口确实未被恢复
        }
        finally
        {
            app.Resume();
            _svc.Restore();
        }
    }

    public void Dispose() => _svc.Dispose();

    // ============ 真实记事本测试辅助 ============

    /// <summary>
    /// 以 Shell.Application COM 启动真实记事本（与产品代码同一 COM 通道），
    /// 通过唯一临时文件名定位窗口。支持挂起/恢复窗口所属线程以模拟无响应。
    /// </summary>
    private sealed class NotepadTestApp : IDisposable
    {
        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int max);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);

        [DllImport("user32.dll", EntryPoint = "ShowWindow")]
        private static extern bool ShowWindowNative(IntPtr hwnd, int cmdShow);

        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenThread(uint access, bool inherit, uint tid);

        [DllImport("kernel32.dll")]
        private static extern int SuspendThread(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern int ResumeThread(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private const uint ThreadSuspendResume = 0x0002;

        private readonly string _file;
        private readonly uint _pid;
        private readonly List<IntPtr> _threadHandles = new();
        private bool _suspended;

        private NotepadTestApp(IntPtr hwnd, uint pid, string file)
        {
            Hwnd = hwnd;
            _pid = pid;
            _file = file;
        }

        public IntPtr Hwnd { get; }

        public static NotepadTestApp Launch()
        {
            var file = Path.Combine(Path.GetTempPath(), $"desktap-rectest-{Guid.NewGuid():N}.txt");
            File.WriteAllText(file, "DeskTap 回归测试临时文件\n");
            var fileName = Path.GetFileName(file); // 记事本标题只显示文件名，不含目录

            // 经 Shell.Application COM 启动（与产品 ShellDesktopService 同一 COM 通道）
            var type = Type.GetTypeFromProgID("Shell.Application")
                ?? throw new InvalidOperationException("未找到 Shell.Application COM");
            dynamic shell = Activator.CreateInstance(type)!;
            shell.ShellExecute("notepad.exe", $"\"{file}\"", null, "open", 1);

            // 轮询查找标题含该文件名的可见窗口（最多 15 秒）
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var hwnd = FindWindowByTitleFragment(fileName);
                if (hwnd is IntPtr found)
                {
                    GetWindowThreadProcessId(found, out var pid);
                    using var p = Process.GetProcessById((int)pid);
                    if (p.ProcessName == "notepad")
                        return new NotepadTestApp(found, pid, file);
                }
                Thread.Sleep(250);
            }
            throw new InvalidOperationException(
                $"记事本窗口未在时限内出现（查找标题片段: {fileName}），测试前提不成立");
        }

        private static IntPtr? FindWindowByTitleFragment(string fragment)
        {
            IntPtr? hit = null;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                var sb = new System.Text.StringBuilder(512);
                var len = GetWindowText(hwnd, sb, sb.Capacity);
                if (len > 0 && sb.ToString().Contains(fragment, StringComparison.Ordinal))
                {
                    hit = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return hit;
        }

        public bool IsIconic()
        {
            // 等待语义：轮询直至最小化生效（Shell 异步投递在负载下可能延迟 ~1-2s）
            for (var i = 0; i < 15; i++)
            {
                if (IsIconicNative(Hwnd)) return true;
                Thread.Sleep(200);
            }
            return IsIconicNative(Hwnd);
        }

        public void MinimizeManually() => ShowWindowNative(Hwnd, 6); // SW_MINIMIZE

        public void RestoreManually() => ShowWindowNative(Hwnd, 9); // SW_RESTORE

        public void Suspend()
        {
            if (_suspended) return;
            using var proc = Process.GetProcessById((int)_pid);
            foreach (ProcessThread t in proc.Threads)
            {
                var h = OpenThread(ThreadSuspendResume, false, (uint)t.Id);
                if (h == IntPtr.Zero) continue;
                SuspendThread(h);
                _threadHandles.Add(h);
            }
            _suspended = true;
            Thread.Sleep(200);
        }

        public void Resume()
        {
            if (!_suspended) return;
            foreach (var h in _threadHandles) ResumeThread(h);
            foreach (var h in _threadHandles) CloseHandle(h);
            _threadHandles.Clear();
            _suspended = false;
        }

        public void Dispose()
        {
            Resume();
            PostMessage(Hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE（文件未修改，直接退出）
            try
            {
                using var p = Process.GetProcessById((int)_pid);
                if (!p.WaitForExit(3000)) p.Kill();
            }
            catch { /* 尽力清理 */ }
            try { File.Delete(_file); } catch { }
        }
    }
}
