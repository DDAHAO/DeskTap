using DeskTap.Core.Brightness;
using DeskTap.Core.Monitors;
using DeskTap.Core.Settings;

namespace DeskTap.Tests;

public class BrightnessServiceTests
{
    private static FakeMonitorService MakeMonitors() => new()
    {
        Monitors = new List<MonitorInfo>
        {
            new()
            {
                Id = "MON\\A", Name = "显示器A", Primary = true,
                Method = BrightnessMethod.Ddc, Min = 0, Max = 100, Bounds = (0, 0, 1920, 1080),
            },
            new()
            {
                Id = "MON\\B", Name = "显示器B",
                Method = BrightnessMethod.Wmi, Min = 0, Max = 100, Bounds = (1920, 0, 1080, 1920),
            },
        },
    };

    private static (BrightnessService Svc, FakeMonitorService Mon, InMemorySnapshotStore Store, FakeDimManager Dim)
        MakeService(bool softwareDim = false)
    {
        var mon = MakeMonitors();
        mon.Values["MON\\A"] = 60;
        mon.Values["MON\\B"] = 70;
        var store = new InMemorySnapshotStore();
        var dim = new FakeDimManager();
        var settings = new AppSettings { SoftwareDimEnabled = softwareDim };
        var svc = new BrightnessService(mon, store, dim, settings);
        return (svc, mon, store, dim);
    }

    [Fact]
    public void SetMinimum_Twice_DoesNotOverwriteOriginal()
    {
        var (svc, mon, store, _) = MakeService();

        var first = svc.SetMinimum();
        Assert.True(first.OriginalSaved);
        Assert.Equal(60, store.Snapshot!.Values.Single(v => v.MonitorId == "MON\\A").Value);

        // 用户又把亮度调到别的值
        mon.Values["MON\\A"] = 25;

        var second = svc.SetMinimum();
        Assert.False(second.OriginalSaved); // 关键幂等约束
        // 记录仍是第一次的原始值
        Assert.Equal(60, store.Snapshot!.Values.Single(v => v.MonitorId == "MON\\A").Value);

        // 恢复 → 回到真正原始值
        svc.RestoreOriginal();
        Assert.Equal(60, mon.Values["MON\\A"]);
        Assert.Equal(70, mon.Values["MON\\B"]);
    }

    [Fact]
    public void RestoreOriginal_AvailableFlagLifecycle()
    {
        var (svc, _, _, _) = MakeService();

        Assert.False(svc.RestoreOriginal().RestoreAvailable); // 无记录时恢复 = 无操作

        var min = svc.SetMinimum();
        Assert.True(min.RestoreAvailable);

        var restore = svc.RestoreOriginal();
        Assert.True(restore.Results.Count > 0);
        Assert.False(restore.RestoreAvailable);

        // 再次恢复 → 空结果（幂等）
        var restore2 = svc.RestoreOriginal();
        Assert.Empty(restore2.Results);
    }

    [Fact]
    public void Set_All_And_Single_Target()
    {
        var (svc, mon, _, _) = MakeService();

        var all = svc.Set("all", 30);
        Assert.All(all.Results, r => Assert.True(r.Success));
        Assert.Equal(30, mon.Values["MON\\A"]);
        Assert.Equal(30, mon.Values["MON\\B"]);

        var single = svc.Set("MON\\A", 85);
        Assert.Equal(85, mon.Values["MON\\A"]);
        Assert.Equal(30, mon.Values["MON\\B"]); // B 不受影响
    }

    [Fact]
    public void Set_UnknownMonitor_Throws()
    {
        var (svc, _, _, _) = MakeService();
        Assert.Throws<KeyNotFoundException>(() => svc.Set("MON\\NOT_EXIST", 50));
    }

    [Fact]
    public void Set_OutOfRangeValue_Throws()
    {
        var (svc, _, _, _) = MakeService();
        Assert.Throws<ArgumentOutOfRangeException>(() => svc.Set("all", 150));
        Assert.Throws<ArgumentOutOfRangeException>(() => svc.Set("all", -5));
    }

    [Fact]
    public void Set_OnUnsupportedMonitor_FailsWithoutBlockingOthers()
    {
        var (svc, mon, _, _) = MakeService();
        mon.Monitors.Add(new MonitorInfo
        {
            Id = "MON\\C", Name = "显示器C", Method = BrightnessMethod.None,
            Min = 0, Max = 100, Bounds = (3000, 0, 1920, 1080),
        });

        var result = svc.Set("all", 50);

        var c = result.Results.Single(r => r.Id == "MON\\C");
        Assert.False(c.Success);
        Assert.Equal("none", c.Method);
        Assert.Contains("不支持", c.Message);
        // 其他显示器不受影响
        Assert.True(result.Results.Single(r => r.Id == "MON\\A").Success);
        Assert.True(result.Results.Single(r => r.Id == "MON\\B").Success);
    }

    [Fact]
    public void Set_OnUnsupportedMonitor_WithSoftwareDimEnabled_UsesSoftware()
    {
        var (svc, mon, _, dim) = MakeService(softwareDim: true);
        mon.Monitors.Add(new MonitorInfo
        {
            Id = "MON\\C", Name = "显示器C", Method = BrightnessMethod.None,
            Min = 0, Max = 100, Bounds = (3000, 0, 1920, 1080),
        });

        var result = svc.Set("MON\\C", 20);

        Assert.True(result.Results.Single().Success);
        Assert.Equal("software", result.Results.Single().Method);
        Assert.Equal(20, dim.Levels["MON\\C"]);
        Assert.Contains("非硬件", result.Results.Single().Message);
    }

    [Fact]
    public void SetMinimum_WithPartialWriteFailure_StillSavesSnapshot()
    {
        var (svc3, mon3, store3, _) = MakeService();
        mon3.FailWrite.Add("MON\\B"); // B 写入失败，但快照应已保存

        var result = svc3.SetMinimum();
        Assert.True(result.OriginalSaved);
        Assert.Equal(60, store3.Snapshot!.Values.Single(v => v.MonitorId == "MON\\A").Value);
        Assert.Equal(70, store3.Snapshot!.Values.Single(v => v.MonitorId == "MON\\B").Value);
        Assert.True(result.PartialFailure);
    }

    [Fact]
    public void SetMinimum_OnReadFailure_SavesOnlyReadableMonitors()
    {
        var (svc, mon, store, _) = MakeService();
        mon.FailRead.Add("MON\\B");

        var result = svc.SetMinimum();

        Assert.True(result.OriginalSaved);
        // B 读取失败 → 快照只有 A
        Assert.Single(store.Snapshot!.Values);
        Assert.Equal("MON\\A", store.Snapshot!.Values[0].MonitorId);
        var restore = svc.RestoreOriginal();
        Assert.True(restore.Results.All(r => r.Id == "MON\\A"));
    }
}
