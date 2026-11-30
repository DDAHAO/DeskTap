using DeskTap.Core.Brightness;
using DeskTap.Core.Desktop;
using DeskTap.Core.Dim;
using DeskTap.Core.Monitors;
using DeskTap.Core.Privacy;
using DeskTap.Core.Settings;
using Xunit;
using Xunit.Abstractions;

namespace DeskTap.Tests;

/// <summary>
/// V1.0.2 核心不变量强化测试：跨服务并发 + 基于随机操作序列的状态机模型测试。
/// 随机测试使用固定种子（可复现），每轮记录种子与执行序列；持续验证 docs/CORE_INVARIANTS.md。
/// </summary>
public class V102ConcurrencyTests
{
    private static FakeMonitorService CreateMonitors()
    {
        var m = new FakeMonitorService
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
        m.Values["MON\\A"] = 70;
        m.Values["MON\\B"] = 35;
        return m;
    }

    [Fact]
    public async Task Concurrent_MinimumAndRestore_OriginalsNeverLost()
    {
        // I-07：最低亮度与恢复亮度并发——任一顺序结束都必须保留可恢复的原始值
        for (var round = 0; round < 10; round++)
        {
            var monitors = CreateMonitors();
            var store = new InMemorySnapshotStore();
            var svc = new BrightnessService(monitors, store, new FakeDimManager(),
                new AppSettings { SoftwareDimEnabled = false });

            var minTask = Task.Run(() => svc.SetMinimum());
            var restoreTask = Task.Run(() => svc.RestoreOriginal());
            await Task.WhenAll(minTask, restoreTask);

            // 不变量：无论谁先谁后，原始值（70/35）必须仍可恢复到两台显示器
            var retry = svc.RestoreOriginal();
            if (store.Snapshot is not null)
            {
                retry = svc.RestoreOriginal();
            }
            Assert.True(retry.Results.All(r => r.Success) || store.Snapshot is null,
                $"round {round}: 恢复后仍有失败项且无记录");
            if (store.Snapshot is null)
            {
                Assert.Equal(70, monitors.Values["MON\\A"]);
                Assert.Equal(35, monitors.Values["MON\\B"]);
            }
        }
    }

    [Fact]
    public async Task Concurrent_EnterAndExit_StateMachineStaysConsistent()
    {
        // I-07：隐私 enter 与 exit 并发——状态机经 _busy 串行化，不得死锁/覆盖快照
        for (var round = 0; round < 10; round++)
        {
            var monitors = CreateMonitors();
            var store = new InMemorySnapshotStore();
            var dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var privacy = new PrivacyStateMachine(monitors, new FakeDesktopService(), store,
                    new FakeDimManager(), new AppSettings(), dir);

                var enterTask = Task.Run(() => privacy.Enter());
                var exitTask = Task.Run(() => privacy.Exit());
                await Task.WhenAll(enterTask, exitTask);

                // 不变量：并发结束后状态一致——或 idle（正常退出），或 active（enter 赢得信号量）
                var state = privacy.State;
                Assert.True(state is PrivacyState.Idle or PrivacyState.Active,
                    $"round {round}: 非法终态 {state}");

                // 再走一次完整往返，必须能恢复原始亮度（记录未被并发破坏）
                if (state == PrivacyState.Active)
                {
                    var exit2 = privacy.Exit();
                    Assert.Equal(70, monitors.Values["MON\\A"]);
                }
                else
                {
                    // idle：可能已恢复或仍有待恢复记录——重试恢复必须可达原始值
                    var r = new BrightnessService(monitors, store, new FakeDimManager(),
                        new AppSettings()).RestoreOriginal();
                    if (store.Snapshot is null)
                        Assert.Equal(70, monitors.Values["MON\\A"]);
                }
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Concurrent_RepeatedMinimum_SnapshotNeverOverwritten()
    {
        // I-02：重复 minimum 并发执行，原始记录不得互相覆盖
        for (var round = 0; round < 10; round++)
        {
            var monitors = CreateMonitors();
            var store = new InMemorySnapshotStore();
            var svc = new BrightnessService(monitors, store, new FakeDimManager(),
                new AppSettings());

            var tasks = Enumerable.Range(0, 6).Select(_ =>
                Task.Run(() => svc.SetMinimum())).ToArray();
            await Task.WhenAll(tasks);

            // 不变量：快照要么为空（全部 NO_OP），要么值必为原始值（70/35），绝不出现调暗后的 0
            if (store.Snapshot is not null)
            {
                var a = store.Snapshot.Values.FirstOrDefault(v => v.MonitorId == "MON\\A");
                var b = store.Snapshot.Values.FirstOrDefault(v => v.MonitorId == "MON\\B");
                if (a is not null) Assert.Equal(70, a.Value);
                if (b is not null) Assert.Equal(35, b.Value);
            }
        }
    }
}

/// <summary>
/// 基于随机操作序列的状态机模型测试（固定种子可复现）。
/// 模型维护每台显示器的「真原始值」，序列结束后恢复到空快照，
/// 断言恢复出的亮度等于模型真值——验证 I-02/I-03/I-04 在任意操作顺序下成立。
/// </summary>
public class V102ModelTests : IDisposable
{
    private readonly ITestOutputHelper _output;

    public V102ModelTests(ITestOutputHelper output) => _output = output;

    private const int Rounds = 12;
    private const int OpsPerRound = 30;

    private static readonly int[] Seeds = { 20260101, 20260202, 20260303, 20260404, 20260505, 20260606 };

    private enum Op { Enter, Exit, Dim, RestoreBrightness }

    public void Dispose()
    {
        // 每轮独立临时目录，无共享状态
    }

    [Theory]
    [InlineData(20260101)]
    [InlineData(20260202)]
    [InlineData(20260303)]
    [InlineData(20260404)]
    [InlineData(20260505)]
    [InlineData(20260606)]
    public void RandomSequences_InvariantsHold(int seed)
    {
        var rnd = new Random(seed);
        var monitors = V102ConcurrencyTestsCreate();
        var store = new InMemorySnapshotStore();
        var dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var privacy = new PrivacyStateMachine(monitors, new FakeDesktopService(), store,
                new FakeDimManager(), new AppSettings(), dir);
            // 与宿主一致：隐私进行中禁止最低亮度另立快照（防止把已调暗值当原始值）
            var brightness = new BrightnessService(monitors, store, new FakeDimManager(),
                new AppSettings(), () => privacy.State != PrivacyState.Idle);

            // 模型真值：显示器 A=70 / B=35（快照必须永远指向它们，绝不指向调暗后的 0）
            var log = new List<string>();

            for (var i = 0; i < OpsPerRound; i++)
            {
                var op = (Op)rnd.Next(4);
                switch (op)
                {
                    case Op.Enter:
                        var s = privacy.Enter();
                        log.Add($"enter→{s.State}");
                        break;
                    case Op.Exit:
                        var e = privacy.Exit();
                        log.Add($"exit→{e.State}");
                        break;
                    case Op.Dim:
                        var d = brightness.SetMinimum();
                        log.Add($"dim({d.Outcome})");
                        break;
                    default:
                        var rb = brightness.RestoreOriginal();
                        log.Add($"restoreB({rb.Outcome})");
                        break;
                }

                // 每步不变量（I-02/I-03）：快照中的值只能是原始值（70/35），绝不出现调暗后的 0
                var snap = store.Snapshot;
                if (snap is not null)
                {
                    foreach (var v in snap.Values)
                    {
                        var expected = v.MonitorId == "MON\\A" ? 70 : 35;
                        Assert.True(v.Value == expected,
                            $"seed {seed} 第 {i} 步 ({log[^1]})：快照被污染 " +
                            $"{v.MonitorId}={v.Value}，应为 {expected}");
                    }
                }
            }

            // 终局不变量：先结束隐私会话（active 是合理调暗态），再反复恢复到无记录
            if (privacy.State != PrivacyState.Idle)
                privacy.Exit();
            for (var attempt = 0; attempt < 3 && store.Snapshot is not null; attempt++)
                brightness.RestoreOriginal();

            if (store.Snapshot is null)
            {
                Assert.True(monitors.Values["MON\\A"] == 70 && monitors.Values["MON\\B"] == 35,
                    $"seed {seed}: 终局亮度 A={monitors.Values["MON\\A"]} B={monitors.Values["MON\\B"]}（应为 70/35）" +
                    $" 最近序列: {string.Join(" → ", log.TakeLast(12))}");
            }
            else
            {
                // 本测试未注入写失败，不允许残留未恢复记录
                throw new Xunit.Sdk.XunitException(
                    $"seed {seed}: 终局仍有未恢复记录 {string.Join(";", store.Snapshot.Values)} " +
                    $"最近序列: {string.Join(" → ", log.TakeLast(12))}");
            }

            _output.WriteLine($"seed {seed}: {OpsPerRound} 步不变量全部成立");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static FakeMonitorService V102ConcurrencyTestsCreate()
    {
        var m = new FakeMonitorService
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
        m.Values["MON\\A"] = 70;
        m.Values["MON\\B"] = 35;
        return m;
    }
}
