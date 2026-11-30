using DeskTap.Core.Brightness;
using DeskTap.Core.Desktop;
using DeskTap.Core.Dim;
using DeskTap.Core.Monitors;
using DeskTap.Core.Privacy;
using DeskTap.Core.Settings;

namespace DeskTap.Tests;

/// <summary>
/// V1.0.2 核心不变量回归测试（对应 audit-round2 NEW_FINDINGS N-01/N-03~N-08/N-12/N-14）。
/// 每项测试对应 docs/CORE_INVARIANTS.md 的一条不变量；修复前这些测试必须失败
/// （证据 remediation-round2/evidence/prefix-tests-*.txt），修复后必须全部通过。
/// </summary>
public class V102PreFixRegressionTests : IDisposable
{
    private readonly string _dir;
    private readonly FakeMonitorService _monitors;
    private readonly InMemorySnapshotStore _snapshots;
    private readonly FakeDimManager _dim;
    private readonly AppSettings _settings;

    public V102PreFixRegressionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _monitors = CreateFakeMonitors();
        _snapshots = new InMemorySnapshotStore();
        _dim = new FakeDimManager();
        _settings = new AppSettings { SoftwareDimEnabled = false };
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    internal static FakeMonitorService CreateFakeMonitors() => new()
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

    private BrightnessService CreateBrightness() =>
        new(_monitors, _snapshots, _dim, _settings);

    private PrivacyStateMachine CreatePrivacy(IDesktopService? desktop = null, ISnapshotStore? store = null) =>
        new(_monitors, desktop ?? new FakeDesktopService(), store ?? _snapshots, _dim, _settings, _dir);

    // ============ I-03：先记录，后修改（N-05）============

    [Fact]
    public void Minimum_WhenReadFails_MustNotDimThatMonitor()
    {
        _monitors.Values["MON\\A"] = 70;
        _monitors.Values["MON\\B"] = 35;
        _monitors.FailRead.Add("MON\\A"); // 读不到 A 的原始亮度
        var svc = CreateBrightness();

        var result = svc.SetMinimum();

        // 不变量 I-03：读不到原始值的显示器必须拒绝调暗（而不是直接降为 0）
        Assert.Equal(70, _monitors.Values["MON\\A"]);
        Assert.False(result.Results.First(r => r.Id == "MON\\A").Success);
    }

    [Fact]
    public void Minimum_WhenSnapshotSaveFails_MustNotDimAnything()
    {
        _monitors.Values["MON\\A"] = 70;
        _monitors.Values["MON\\B"] = 35;
        var failing = new ThrowingSnapshotStore();
        var svc = new BrightnessService(_monitors, failing, _dim, _settings);

        svc.SetMinimum();

        // 不变量 I-03：快照持久化失败 → 中止全部硬件写入
        Assert.Equal(0, _monitors.WriteCallCount);
        Assert.Equal(70, _monitors.Values["MON\\A"]);
        Assert.Equal(35, _monitors.Values["MON\\B"]);
    }

    // ============ I-05：异常不得伪装成功（N-08）============

    [Fact]
    public void Minimum_AllMonitorsFail_MustIndicateFailure()
    {
        _monitors.Values["MON\\A"] = 70;
        _monitors.Values["MON\\B"] = 35;
        _monitors.FailWrite.Add("MON\\A");
        _monitors.FailWrite.Add("MON\\B");
        var svc = CreateBrightness();

        var result = svc.SetMinimum();

        // 不变量 I-05：全部失败不得呈现为「部分成功」语义（partialFailure 必须为 true）
        Assert.True(result.PartialFailure);
    }

    [Fact]
    public void PrivacyEnter_AllMonitorsFail_MustIndicateFailure()
    {
        _monitors.Values["MON\\A"] = 70;
        _monitors.Values["MON\\B"] = 35;
        _monitors.FailWrite.Add("MON\\A");
        _monitors.FailWrite.Add("MON\\B");
        var privacy = CreatePrivacy();

        var result = privacy.Enter();

        Assert.True(result.PartialFailure);
    }

    // ============ I-04：恢复记录不可提前删除（N-06 / N-07）============

    [Fact]
    public void Recover_WhenSnapshotTransferFails_MustKeepPrivacyState()
    {
        var monitors = CreateFakeMonitors();
        monitors.Values["MON\\A"] = 70;
        monitors.Values["MON\\B"] = 35;
        var store = new JsonSnapshotStore(_dir);
        var privacy = new PrivacyStateMachine(monitors, new FakeDesktopService(),
            store, new FakeDimManager(), new AppSettings(), _dir);

        privacy.Enter(); // 快照 70/35 持久化，亮度降到 0

        // 模拟崩溃后重启：B 显示器离线 → 自愈需要把 B 的原始值移交亮度快照通道；
        // 锁定目标文件使移交写入失败
        monitors.Monitors = monitors.Monitors.Where(m => m.Id != "MON\\B").ToList();
        var brightnessFile = Path.Combine(_dir, "brightness-snapshot.json");
        using (new FileLock(brightnessFile))
        {
            privacy.RecoverIfNeeded();
        }

        // 不变量 I-04：移交失败时 privacy-state.json 必须保留（原始亮度可追溯）
        Assert.True(File.Exists(Path.Combine(_dir, "privacy-state.json")),
            "移交失败后不得删除隐私状态文件（原始亮度记录丢失 = 永久不可恢复）");
    }

    [Fact]
    public void Exit_TransientFailure_ThenReEnter_MustNotOverwriteOriginal()
    {
        _monitors.Values["MON\\A"] = 70;
        _monitors.Values["MON\\B"] = 35;
        var privacy = CreatePrivacy();

        privacy.Enter(); // 原始 70/35 → 全部降到 0
        _monitors.ThrowOnGetMonitors = true;
        privacy.Exit();  // 枚举异常 → 退出失败
        _monitors.ThrowOnGetMonitors = false;

        // 用户看到屏幕仍是黑的，再次进入隐私模式
        privacy.Enter();

        // 最终退出必须恢复真正的原始亮度（70/35），而不是把已调暗的 0 当作原始值
        var exit = privacy.Exit();
        Assert.Equal(70, _monitors.Values["MON\\A"]);
        Assert.Equal(35, _monitors.Values["MON\\B"]);
        Assert.True(exit.Results.First(r => r.Id == "MON\\A").Success);
    }

    [Fact]
    public void Enter_AbsorbsPendingRecordOfOfflineMonitor()
    {
        // B 有未恢复的最低亮度记录（35），此刻 B 离线（如热插拔瞬间）
        _monitors.Values["MON\\A"] = 60;
        _snapshots.Snapshot = new BrightnessSnapshot
        {
            Source = "minimum",
            Values = new List<SnapshotValue> { new("MON\\B", 35) },
        };
        _monitors.Monitors = _monitors.Monitors.Where(m => m.Id != "MON\\B").ToList();
        var privacy = CreatePrivacy();

        privacy.Enter();

        // 不变量 I-04：离线显示器的待恢复记录必须被吸收保留，不得因清除旧文件丢失
        var persisted = Core.State.JsonFile.Load<PrivacyPersistedState>(
            Path.Combine(_dir, "privacy-state.json"));
        Assert.NotNull(persisted);
        Assert.Contains(persisted!.Snapshot, s => s.MonitorId == "MON\\B" && s.Value == 35);
    }

    // ============ 崩溃自愈（N-14）============

    [Fact]
    public void Recover_WithEmptySnapshot_MustStillRestoreWindows()
    {
        var desktop = new FakeDesktopService();
        var privacy = CreatePrivacy(desktop);
        // 仅软件调暗/无硬件亮度屏场景：active + 空快照 + 进入前桌面不可见
        Core.State.JsonFile.Save(Path.Combine(_dir, "privacy-state.json"), new PrivacyPersistedState
        {
            State = "active",
            Snapshot = new List<PrivacySnapshotValue>(),
            DesktopWasVisible = false,
        });

        privacy.RecoverIfNeeded();

        // 不变量 I-01/I-06：窗口恢复条件独立于亮度快照数量
        Assert.Equal(1, desktop.RestoreAllCount);
    }

    // ============ 软件调暗语义（N-12）============

    [Fact]
    public void SoftwareDim_SetLevelAtFullBrightness_ShouldSucceed()
    {
        var monitors = new FakeMonitorService
        {
            Monitors = new List<MonitorInfo>
            {
                new()
                {
                    Id = "MON\\S", Name = "软件调暗屏", Internal = false, Primary = true,
                    Method = BrightnessMethod.None, Min = 0, Max = 100, Bounds = (0, 0, 800, 600),
                },
            },
        };
        var manager = new SoftwareDimManager(monitors);
        try
        {
            manager.SetLevel("MON\\S", 50);
            // 不变量 I-01：level=100 表示「无需调暗」，是成功的 NO_OP，不得报失败
            Assert.True(manager.SetLevel("MON\\S", 100));
        }
        finally
        {
            manager.Dispose();
        }
    }
}

/// <summary>Save 时抛异常的快照存储（故障注入：磁盘满/权限拒绝）。</summary>
public sealed class ThrowingSnapshotStore : ISnapshotStore
{
    public BrightnessSnapshot? Load() => null;
    public DeskTap.Core.State.StateLoadResult<BrightnessSnapshot> LoadWithStatus() =>
        new(DeskTap.Core.State.StateFileStatus.Missing, null);
    public void Save(BrightnessSnapshot snapshot) => throw new IOException("模拟快照保存失败（故障注入）");
    public void Clear() { }
    public string? FaultMessage => null;
    public string? ResetFaultedState() => null;
}

/// <summary>以独占锁占用文件，使写入失败（真实 IO 故障注入）。</summary>
public sealed class FileLock : IDisposable
{
    private readonly FileStream? _stream;

    public FileLock(string path)
    {
        // 文件可能尚不存在 → 先创建以锁定
        _stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose() => _stream?.Dispose();
}
