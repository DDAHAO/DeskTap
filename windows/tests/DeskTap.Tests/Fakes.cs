using DeskTap.Core.Brightness;
using DeskTap.Core.Desktop;
using DeskTap.Core.Dim;
using DeskTap.Core.Monitors;

namespace DeskTap.Tests;

/// <summary>测试替身：可编程的显示器/桌面/快照/调暗服务。</summary>
public sealed class FakeMonitorService : IMonitorService
{
    private readonly object _valueGate = new();
    public List<MonitorInfo> Monitors { get; set; } = new();
    public Dictionary<string, int> Values { get; } = new();
    public HashSet<string> FailWrite { get; } = new();
    public HashSet<string> FailRead { get; } = new();
    public int WriteCallCount;

    /// <summary>V1.0.2 故障注入：GetMonitors 抛异常（模拟枚举瞬时失败，N-07 路径）</summary>
    public bool ThrowOnGetMonitors;

    public event Action? MonitorsChanged;

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        if (ThrowOnGetMonitors)
            throw new InvalidOperationException("模拟显示器枚举瞬时失败");
        return Monitors;
    }

    public BrightnessReading? ReadBrightness(string monitorId) => ReadBrightness(monitorId, bypassCache: false);

    public BrightnessReading? ReadBrightness(string monitorId, bool bypassCache)
    {
        if (FailRead.Contains(monitorId)) return null;
        var m = Monitors.FirstOrDefault(x => x.Id == monitorId);
        if (m is null || !m.Supported) return null;
        lock (_valueGate)
        {
            return Values.TryGetValue(monitorId, out var v)
                ? new BrightnessReading(v, m.Min, m.Max, m.Method)
                : null;
        }
    }

    public bool WriteBrightness(string monitorId, int value, out string? error)
    {
        Interlocked.Increment(ref WriteCallCount);
        error = null;
        var m = Monitors.FirstOrDefault(x => x.Id == monitorId);
        if (m is null || FailWrite.Contains(monitorId))
        {
            error = "模拟写入失败";
            return false;
        }
        lock (_valueGate)
        {
            Values[monitorId] = Math.Clamp(value, m.Min, m.Max);
        }
        return true;
    }

    public void Invalidate() { }

    public void Dispose() { }

    public void SimulateHotplug(List<MonitorInfo> newList)
    {
        Monitors = newList;
        MonitorsChanged?.Invoke();
    }
}

public sealed class FakeDesktopService : IDesktopService
{
    public bool Shown;
    public bool ThrowOnShow;

    /// <summary>模拟 Shell COM 静默失败（不抛异常但 Success=false，覆盖 P2-12 路径）</summary>
    public bool ShowFailsWithResult;
    public int ShowCount, RestoreCount, RestoreAllCount;
    public bool FailRestoreAll;
    public bool DesktopVisible => Shown;
    public int PendingRestoreCount => Shown ? 1 : 0;
    public int MinBright = 5;

    public DesktopActionResult Show()
    {
        if (ThrowOnShow) throw new InvalidOperationException("模拟桌面指令失败");
        if (ShowFailsWithResult)
            return DesktopActionResult.Fail("show", "模拟 Shell 静默失败", false);
        Shown = true;
        ShowCount++;
        return DesktopActionResult.Ok("show", true);
    }

    public DesktopActionResult Restore()
    {
        Shown = false;
        RestoreCount++;
        return DesktopActionResult.Ok("restore", false);
    }

    public DesktopActionResult RestoreAllIconic()
    {
        RestoreAllCount++;
        Shown = false;
        if (FailRestoreAll)
            return DesktopActionResult.Fail("restore-all", "模拟恢复失败", false);
        return DesktopActionResult.Ok("restore-all", false);
    }

    public DesktopActionResult Toggle()
    {
        Shown = !Shown;
        return DesktopActionResult.Ok("toggle", Shown);
    }
}
