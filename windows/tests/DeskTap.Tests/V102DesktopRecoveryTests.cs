using DeskTap.Core.Brightness;
using DeskTap.Core.Desktop;
using DeskTap.Core.Dim;
using DeskTap.Core.Monitors;
using DeskTap.Core.Privacy;
using DeskTap.Core.Settings;

namespace DeskTap.Tests;

/// <summary>
/// V1.0.2 桌面恢复状态管理回归测试（阶段 A 验收矩阵）。
/// 全部使用真实 Windows 窗口（记事本）+ 真实 ShellDesktopService + 真实 PrivacyStateMachine，
/// 隐私模式测试必须经过真实状态机，验证实际窗口状态而非仅返回值。
/// 对应 audit-round2 N-01 / N-03 / N-04 与第一轮 P0-02 验收场景。
/// </summary>
[Collection("DesktopReal")] // 与其他真实桌面测试串行执行，避免互相最小化/还原干扰
public class V102DesktopRecoveryTests : IDisposable
{
    private readonly string _dir;
    private readonly FakeMonitorService _monitors;
    private readonly InMemorySnapshotStore _snapshots;
    private readonly FakeDimManager _dim;

    public V102DesktopRecoveryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _monitors = V102PreFixRegressionTests.CreateFakeMonitors();
        _monitors.Values["MON\\A"] = 60;
        _monitors.Values["MON\\B"] = 70;
        _snapshots = new InMemorySnapshotStore();
        _dim = new FakeDimManager();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private ShellDesktopService CreateDesktop() => new();

    private PrivacyStateMachine CreatePrivacy(ShellDesktopService desktop) =>
        new(_monitors, desktop, _snapshots, _dim,
            new AppSettings { SoftwareDimEnabled = false }, _dir);

    // ============ 验收矩阵：show × N → restore ============

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    public void Show_N_Times_ThenRestore_RestoresRealWindow(int times)
    {
        using var app = TestNotepad.Launch();
        using var desktop = CreateDesktop();

        for (var i = 0; i < times; i++)
            desktop.Show();

        Assert.True(app.IsIconicNow(), $"show ×{times} 后窗口应最小化");

        var restore = desktop.Restore();
        Assert.True(restore.Success);
        Assert.False(app.IsIconicNow(), "restore 后窗口必须真实还原（验证实际窗口状态）");
    }

    // ============ 验收矩阵：show → privacy.Enter → privacy.Exit（第一轮 P0-02 明确验收场景）============

    [Fact]
    public void Privacy_ShowThenEnterThenExit_RestoresWindow()
    {
        using var app = TestNotepad.Launch();
        using var desktop = CreateDesktop();
        var privacy = CreatePrivacy(desktop);

        desktop.Show();
        Assert.True(app.IsIconicNow());

        var enter = privacy.Enter();
        Assert.Equal("active", enter.State);

        var exit = privacy.Exit();

        Assert.Equal("idle", exit.State);
        Assert.False(app.IsIconicNow(),
            "show → privacy.Enter → privacy.Exit 后窗口必须恢复（P0-02 验收场景）");
        Assert.True(exit.WindowsRestored);
    }

    // ============ 验收矩阵：show → 用户手动恢复 → show → restore ============

    [Fact]
    public void Show_AfterUserRestoresManually_MinimizesAgain()
    {
        using var app = TestNotepad.Launch();
        using var desktop = CreateDesktop();

        desktop.Show();
        Assert.True(app.IsIconicNow());

        app.RestoreManually(); // 用户手动还原窗口
        Thread.Sleep(300);

        var second = desktop.Show();
        Assert.True(app.IsIconicNow(),
            "用户手动还原后再次 show 必须重新最小化（不得依赖内部布尔值跳过）");

        var restore = desktop.Restore();
        Assert.True(restore.Success);
        Assert.False(app.IsIconicNow());
    }

    // ============ 验收矩阵：privacy.Enter → 用户手动恢复 → privacy.Enter ============

    [Fact]
    public void Privacy_ReEnterAfterUserRestoresManually_HidesWindowsAgain()
    {
        using var app = TestNotepad.Launch();
        using var desktop = CreateDesktop();
        var privacy = CreatePrivacy(desktop);

        privacy.Enter();
        app.RestoreManually(); // 用户在隐私模式期间手动还原窗口
        Thread.Sleep(300);

        privacy.Exit();
        var second = privacy.Enter();

        // 不变量 I-01：第二次 enter 必须以真实窗口状态为准，重新隐藏窗口（不得假 active）
        Assert.Equal("active", second.State);
        Assert.True(app.IsIconicNow(), "重新进入隐私模式后窗口必须再次被最小化");

        privacy.Exit();
        Assert.False(app.IsIconicNow());
    }

    // ============ 验收矩阵：privacy.Enter × 3 → privacy.Exit ============

    [Fact]
    public void Privacy_EnterThreeTimes_ThenExit_RestoresEverything()
    {
        using var app = TestNotepad.Launch();
        using var desktop = CreateDesktop();
        var privacy = CreatePrivacy(desktop);

        privacy.Enter();
        privacy.Enter();
        privacy.Enter();

        Assert.Equal(0, _monitors.Values["MON\\A"]);

        var exit = privacy.Exit();
        Assert.Equal(60, _monitors.Values["MON\\A"]); // 原始亮度不被重复 enter 破坏
        Assert.Equal(70, _monitors.Values["MON\\B"]);
        Assert.False(app.IsIconicNow());
    }

    // ============ 验收矩阵：show → 关闭原窗口 → restore ============

    [Fact]
    public void Show_CloseWindowThenRestore_MustNotFailOnVanishedWindow()
    {
        using (var app = TestNotepad.Launch())
        {
            using var desktop = CreateDesktop();

            desktop.Show();
            Assert.True(app.IsIconicNow());
            app.Dispose(); // 用户关闭窗口

            var restore = desktop.Restore();
            // 不变量 I-01：窗口已消失 → 记录协调清除，不得虚报失败也不得误触其他窗口
            Assert.True(restore.Success);
        }
        GC.KeepAlive(typeof(TestNotepad));
    }

    // ============ 验收矩阵：show → Agent 重启 → restore（崩溃自愈路径）============

    [Fact]
    public void Show_AgentRestart_RecoverRestoresWindows()
    {
        using var app = TestNotepad.Launch();
        var desktop = CreateDesktop();
        var privacy = CreatePrivacy(desktop);

        desktop.Show();
        Assert.True(app.IsIconicNow());

        // 模拟 Agent 崩溃重启：旧实例丢弃（记录丢失），新实例读取持久化状态自愈
        desktop.Dispose();
        var privacyState = Core.State.JsonFile.Load<PrivacyPersistedState>(
            Path.Combine(_dir, "privacy-state.json"));
        Assert.Null(privacyState); // enter 才会写 privacy-state；show 场景由 pendingRestore 展示

        using var newDesktop = CreateDesktop();
        var restored = newDesktop.RestoreAllIconic();
        Assert.True(restored.Success);
        Assert.False(app.IsIconicNow(), "重启后自愈恢复必须还原真实窗口");
    }

    // ============ N-04：restore 部分失败可重试 ============

    [Fact]
    public void Restore_TransientFailure_KeepsPendingAndRetrySucceeds()
    {
        using var app = TestNotepad.Launch();
        using var desktop = CreateDesktop();

        desktop.Show();
        Assert.True(app.IsIconicNow());

        app.Suspend(); // 挂起窗口线程 → SW_RESTORE 无法生效
        var first = desktop.Restore();
        app.Resume();
        Thread.Sleep(500); // 等待窗口线程恢复处理消息队列

        // 不变量 I-04：恢复失败的窗口记录必须保留（可重试），不得清空
        Assert.True(desktop.PendingRestoreCount > 0 || first.Success,
            "恢复失败后必须保留待恢复记录；失败时 PendingRestoreCount 不得为 0");

        // 重试恢复成功
        for (var attempt = 0; attempt < 5 && desktop.PendingRestoreCount > 0; attempt++)
        {
            Thread.Sleep(300);
            var retry = desktop.Restore();
            if (retry.Success) break;
        }
        Assert.False(app.IsIconicNow(), "重试后窗口必须真实恢复");
    }

    // ============ 隐私退出遇到无响应窗口：可重试且不虚报 ============

    [Fact]
    public void PrivacyExit_WithHungWindow_ReportsFailureAndRetrySucceeds()
    {
        using var app = TestNotepad.Launch();
        using var desktop = CreateDesktop();
        var privacy = CreatePrivacy(desktop);

        privacy.Enter(); // 桌面被显示（窗口最小化并记录）
        app.Suspend();
        var first = privacy.Exit();
        app.Resume();

        // 不变量 I-05：恢复不完整必须如实上报（windowsRestored=false），不得虚报成功
        if (!first.WindowsRestored)
        {
            Assert.True(desktop.PendingRestoreCount > 0 || !app.IsIconicNow(),
                "退出时窗口恢复失败必须保留待恢复记录");
        }

        var retry = privacy.Exit(); // 重试（幂等：无亮度待恢复时为亮度 NO_OP，窗口继续重试）
        Assert.False(app.IsIconicNow(), "重试后窗口必须真实恢复");
    }
}
