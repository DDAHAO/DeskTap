using DeskTap.Core.Brightness;
using DeskTap.Core.Monitors;
using DeskTap.Core.Privacy;
using DeskTap.Core.Settings;

namespace DeskTap.Tests;

public class PrivacyStateMachineTests : IDisposable
{
    private readonly string _dir;
    private readonly FakeMonitorService _monitors;
    private readonly FakeDesktopService _desktop;
    private readonly InMemorySnapshotStore _snapshots;
    private readonly FakeDimManager _desktopDim;
    private readonly AppSettings _settings;
    private readonly PrivacyStateMachine _privacy;

    public PrivacyStateMachineTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);

        _monitors = new FakeMonitorService
        {
            Monitors = new List<MonitorInfo>
            {
                new()
                {
                    Id = "MON\\A", Name = "显示器A", Internal = false, Primary = true,
                    Method = DeskTap.Core.Monitors.BrightnessMethod.Ddc,
                    Min = 0, Max = 100, Bounds = (0, 0, 1920, 1080),
                },
                new()
                {
                    Id = "MON\\B", Name = "显示器B", Internal = true, Primary = false,
                    Method = DeskTap.Core.Monitors.BrightnessMethod.Wmi,
                    Min = 0, Max = 100, Bounds = (1920, 0, 1080, 1920),
                },
            },
        };
        _monitors.Values["MON\\A"] = 60;
        _monitors.Values["MON\\B"] = 70;

        _desktop = new FakeDesktopService();
        _snapshots = new InMemorySnapshotStore();
        _desktopDim = new FakeDimManager();
        _settings = new AppSettings { SoftwareDimEnabled = false };
        _privacy = new PrivacyStateMachine(
            _monitors, _desktop, _snapshots, _desktopDim, _settings, _dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Enter_Activates_AndDimsAllMonitors()
    {
        var result = _privacy.Enter();

        Assert.Equal("active", result.State);
        Assert.True(result.BrightnessSaved);
        Assert.True(result.DesktopShown);
        Assert.True(_desktop.Shown);
        Assert.Equal(0, _monitors.Values["MON\\A"]);
        Assert.Equal(0, _monitors.Values["MON\\B"]);
        Assert.True(File.Exists(Path.Combine(_dir, "privacy-state.json")));
    }

    [Fact]
    public void Enter_WhileActive_IsIdempotent()
    {
        _privacy.Enter();
        // 模拟快照保存后外部把亮度调高（例如用户手动操作）
        _monitors.Values["MON\\A"] = 90;

        var second = _privacy.Enter();

        Assert.Equal("active", second.State);
        Assert.False(second.BrightnessSaved); // 关键：不覆盖快照
        var exit = _privacy.Exit();
        Assert.Equal(60, _monitors.Values["MON\\A"]); // 恢复到快照的原始值
        Assert.Equal(70, _monitors.Values["MON\\B"]);
    }

    [Fact]
    public void Exit_RestoresBrightness_AndClearsPersistedState()
    {
        _privacy.Enter();
        var result = _privacy.Exit();

        Assert.Equal("idle", result.State);
        Assert.True(result.BrightnessRestored);
        Assert.True(result.WindowsRestored);
        Assert.Equal(1, _desktop.RestoreCount);
        Assert.Equal(60, _monitors.Values["MON\\A"]);
        Assert.Equal(70, _monitors.Values["MON\\B"]);
        Assert.False(File.Exists(Path.Combine(_dir, "privacy-state.json")));
    }

    [Fact]
    public void Enter_WithPartialFailure_StillActivates()
    {
        _monitors.FailWrite.Add("MON\\B"); // B 屏写入失败

        var result = _privacy.Enter();

        Assert.Equal("active", result.State);
        Assert.True(result.PartialFailure);
        Assert.Equal(0, _monitors.Values["MON\\A"]); // A 屏不受 B 屏失败影响
        Assert.Equal(70, _monitors.Values["MON\\B"]); // B 屏写入失败 → 保持原值
        Assert.True(_desktop.Shown);
    }

    [Fact]
    public void Enter_WhenDesktopFails_RollsBack()
    {
        _desktop.ThrowOnShow = true;

        var result = _privacy.Enter();

        // 失败 → 状态回到 idle，亮度回滚
        Assert.Equal("idle", result.State);
        Assert.Equal(60, _monitors.Values["MON\\A"]);
        Assert.Equal(70, _monitors.Values["MON\\B"]);
        Assert.False(File.Exists(Path.Combine(_dir, "privacy-state.json")));
    }

    [Fact]
    public void CrashRecovery_RestoresBrightness()
    {
        // 模拟上次异常退出：持久化文件处于 active
        var state = new DeskTap.Core.Privacy.PrivacyPersistedState
        {
            State = "active",
            DesktopWasVisible = false,
            Snapshot =
            {
                new DeskTap.Core.Privacy.PrivacySnapshotValue("MON\\A", "显示器A", 40, "ddc"),
                new DeskTap.Core.Privacy.PrivacySnapshotValue("MON\\B", "显示器B", 50, "wmi"),
            },
        };
        DeskTap.Core.State.JsonFile.Save(Path.Combine(_dir, "privacy-state.json"), state);
        _monitors.Values["MON\\A"] = 0;
        _monitors.Values["MON\\B"] = 0;

        var recovered = new PrivacyStateMachine(
            _monitors, _desktop, _snapshots, _desktopDim, _settings, _dir);
        var recoveredOk = recovered.RecoverIfNeeded();

        Assert.True(recoveredOk);
        Assert.Equal(40, _monitors.Values["MON\\A"]);
        Assert.Equal(50, _monitors.Values["MON\\B"]);
        Assert.False(File.Exists(Path.Combine(_dir, "privacy-state.json")));
    }

    [Fact]
    public void Enter_AbsorbsUnrestoredMinimumRecord()
    {
        // 用户先执行过「最低亮度」（原始 60/70），后来亮度被进一步动过
        _snapshots.Snapshot = new DeskTap.Core.Brightness.BrightnessSnapshot
        {
            Source = "minimum",
            Values =
            {
                new DeskTap.Core.Brightness.SnapshotValue("MON\\A", 60),
                new DeskTap.Core.Brightness.SnapshotValue("MON\\B", 70),
            },
        };
        _monitors.Values["MON\\A"] = 20;

        _privacy.Enter();

        // 吸收：最低亮度记录被清空
        Assert.Null(_snapshots.Snapshot);
        var exit = _privacy.Exit();
        // 恢复到真正原始值（不是 20）
        Assert.Equal(60, _monitors.Values["MON\\A"]);
        Assert.Equal(70, _monitors.Values["MON\\B"]);
    }

    [Fact]
    public void Exit_WhenIdle_IsIdempotent()
    {
        var result = _privacy.Exit();

        Assert.Equal("idle", result.State);
        Assert.False(result.BrightnessRestored);
    }

    [Fact]
    public void Enter_WithSoftwareDimFallback_MarksSoftware()
    {
        // C 屏不支持硬件亮度，开启软件调暗
        _monitors.Monitors.Add(new MonitorInfo
        {
            Id = "MON\\C", Name = "显示器C", Internal = false, Primary = false,
            Method = DeskTap.Core.Monitors.BrightnessMethod.None,
            Min = 0, Max = 100, Bounds = (3000, 0, 1920, 1080),
        });
        _settings.SoftwareDimEnabled = true;

        var result = _privacy.Enter();

        Assert.Equal("active", result.State);
        Assert.Contains(_desktopDim.Levels, kv => kv.Key == "MON\\C" && kv.Value == 0);
        var cResult = result.Results.FirstOrDefault(r => r.Id == "MON\\C");
        Assert.NotNull(cResult);
        Assert.Equal("software", cResult.Method);
        Assert.Contains("非硬件", cResult.Message);
    }

    [Fact]
    public void RecoverWhenNothingToRecover_ReturnsFalse()
    {
        var m = new PrivacyStateMachine(_monitors, _desktop, _snapshots, _desktopDim, _settings, _dir);
        Assert.False(m.RecoverIfNeeded());
    }
}
