using DeskTap.Core.Audio;
using DeskTap.Core.Monitors;
using DeskTap.Core.Privacy;
using DeskTap.Core.Settings;

namespace DeskTap.Tests;

/// <summary>
/// 隐私模式联动静音（V1.2.0）：原始静音状态的精确恢复、音频失败不掩盖窗口/亮度结果。
/// </summary>
public class PrivacyAudioTests : IDisposable
{
    private readonly string _dir;
    private readonly FakeMonitorService _monitors;
    private readonly FakeDesktopService _desktop;
    private readonly InMemorySnapshotStore _snapshots;
    private readonly FakeDimManager _dim;
    private readonly FakeAudioBackend _audioBackend = new();
    private readonly InMemoryAudioStore _audioStore = new();
    private readonly AudioService _audio;
    private AppSettings _settings;
    private PrivacyStateMachine _privacy;

    public PrivacyAudioTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _monitors = new FakeMonitorService
        {
            Monitors = new List<MonitorInfo>
            {
                new()
                {
                    Id = "MON\\A", Name = "显示器A", Primary = true,
                    Method = DeskTap.Core.Monitors.BrightnessMethod.Ddc,
                    Min = 0, Max = 100, Bounds = (0, 0, 1920, 1080),
                },
            },
        };
        _monitors.Values["MON\\A"] = 60;
        _desktop = new FakeDesktopService();
        _snapshots = new InMemorySnapshotStore();
        _dim = new FakeDimManager();
        _settings = new AppSettings { PrivacyMuteAudio = true };
        _audio = new AudioService(_audioBackend, _audioStore);
        _privacy = new PrivacyStateMachine(
            _monitors, _desktop, _snapshots, _dim, _settings, _dir, _audio);
    }

    public void Dispose()
    {
        _audio.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Enter_MutesAudio_KeepsVolume_ExitRestoresUnmuted()
    {
        _audioBackend.State = new AudioDeviceState("ep-1", "扬声器", 65, false, true);

        var enter = _privacy.Enter();

        Assert.Equal("active", enter.State);
        Assert.NotNull(enter.Audio);
        Assert.True(enter.Audio!.Success);
        Assert.True(_audioBackend.State.Muted);
        Assert.Equal(65, _audioBackend.State.Volume);

        var exit = _privacy.Exit();

        Assert.Equal("idle", exit.State);
        Assert.Equal(65, _audioBackend.State.Volume);
        Assert.False(_audioBackend.State.Muted);
        Assert.Null(_audioStore.State);
    }

    [Fact]
    public void Enter_WhenOriginallyMuted_ExitStaysMuted()
    {
        _audioBackend.State = new AudioDeviceState("ep-1", "扬声器", 65, true, true);

        var enter = _privacy.Enter();
        Assert.True(enter.Audio!.Success);

        var exit = _privacy.Exit();

        Assert.Equal(65, _audioBackend.State.Volume);
        Assert.True(_audioBackend.State.Muted); // 65% + 静音，绝不被强制取消静音
        Assert.Null(_audioStore.State);
    }

    [Fact]
    public void Enter_WhenAudioFails_StillActivatesAndReportsPartial()
    {
        _audioBackend.ReadFails = true;

        var enter = _privacy.Enter();

        Assert.Equal("active", enter.State); // 音频失败不得掩盖窗口/亮度
        Assert.True(_desktop.Shown);
        Assert.Equal(0, _monitors.Values["MON\\A"]);
        Assert.NotNull(enter.Audio);
        Assert.False(enter.Audio!.Success);
        Assert.Equal("partial_success", enter.Outcome);
        Assert.True(enter.PartialFailure);
    }

    [Fact]
    public void Exit_WhenAudioRestoreFails_ReportsPartialAndKeepsRecord()
    {
        _audioBackend.State = new AudioDeviceState("ep-1", "扬声器", 65, false, true);
        _privacy.Enter();
        _audioBackend.WriteMuteFails = true;

        var exit = _privacy.Exit();

        Assert.Contains(exit.Outcome, new[] { "partial_success", "failed" });
        Assert.NotNull(exit.Audio);
        Assert.False(exit.Audio!.Success);
        Assert.NotNull(_audioStore.State);
        Assert.True(_audio.IsRestoreAvailable);
        // 窗口与亮度仍必须真实恢复
        Assert.Equal(60, _monitors.Values["MON\\A"]);
        Assert.Equal(1, _desktop.RestoreCount);
    }

    [Fact]
    public void PrivacyMuteDisabled_DoesNotTouchAudio()
    {
        _settings = new AppSettings { PrivacyMuteAudio = false };
        _privacy = new PrivacyStateMachine(
            _monitors, _desktop, _snapshots, _dim, _settings, _dir, _audio);
        _audioBackend.State = new AudioDeviceState("ep-1", "扬声器", 65, false, true);

        var enter = _privacy.Enter();
        var exit = _privacy.Exit();

        Assert.Null(enter.Audio);
        Assert.Null(exit.Audio);
        Assert.False(_audioBackend.State.Muted);
        Assert.Null(_audioStore.State);
    }

    [Fact]
    public void CrashRecovery_RestoresPrivacyAudio()
    {
        _audioBackend.State = new AudioDeviceState("ep-1", "扬声器", 65, false, true);
        _privacy.Enter(); // 写入 privacy 记录并静音
        Assert.True(_audioBackend.State.Muted);

        // 模拟崩溃重启：新状态机 + 同一音频存储
        _privacy = new PrivacyStateMachine(
            _monitors, _desktop, _snapshots, _dim, _settings, _dir, _audio);
        var recovered = _privacy.RecoverIfNeeded();

        Assert.True(recovered);
        Assert.Equal(65, _audioBackend.State.Volume);
        Assert.False(_audioBackend.State.Muted);
        Assert.Null(_audioStore.State);
    }
}
