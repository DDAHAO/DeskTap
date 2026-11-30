using DeskTap.Core.Brightness;
using DeskTap.Core.Dim;
using DeskTap.Core.Desktop;
using DeskTap.Core.Logging;
using DeskTap.Core.Monitors;
using DeskTap.Core.Settings;
using DeskTap.Core.Threading;

namespace DeskTap.HwProbe;

/// <summary>
/// 硬件兼容性探测工具（只读模式安全；写测试会短暂改变亮度并自动恢复）。
/// 用法：
///   dotnet run --project src/DeskTap.HwProbe                只读探测（枚举 + 亮度读取）
///   dotnet run --project src/DeskTap.HwProbe -- --writetest  写入往返验证（保存→最低→恢复）
///   dotnet run --project src/DeskTap.HwProbe -- --desktop   桌面指令往返验证（show→restore）
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        Log.Init(Path.Combine(Path.GetTempPath(), "DeskTap-HwProbe"));

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("==== DeskTap 硬件兼容性探测 ====");
        Console.WriteLine($"系统: {Environment.OSVersion.VersionString}");
        Console.WriteLine();

        var monitors = new MonitorService();
        var list = monitors.GetMonitors();

        Console.WriteLine($"显示器数量: {list.Count}");
        foreach (var m in list)
        {
            var reading = m.Supported ? monitors.ReadBrightness(m.Id) : null;
            Console.WriteLine($"  - {m.Name}");
            Console.WriteLine($"      id       : {m.Id}");
            Console.WriteLine($"      internal : {m.Internal}  primary: {m.Primary}  bounds: {m.Bounds}");
            Console.WriteLine($"      method   : {m.Method}  supported: {m.Supported}  range: {m.Min}-{m.Max}");
            if (reading is not null)
                Console.WriteLine($"      current  : {reading.Current}");
        }
        Console.WriteLine();

        var exitCode = 0;

        if (args.Contains("--writetest"))
        {
            exitCode = WriteRoundTrip(monitors, list);
        }

        if (args.Contains("--desktop"))
        {
            exitCode |= DesktopRoundTrip();
        }

        Console.WriteLine();
        Console.WriteLine(exitCode == 0 ? "==== 探测完成 ====" : "==== 探测发现失败项（见上） ====");
        return exitCode;
    }

    /// <summary>写入往返：保存原始 → 降到最低 → 恢复原始 → 校验一致。</summary>
    private static int WriteRoundTrip(MonitorService monitors, IReadOnlyList<MonitorInfo> list)
    {
        Console.WriteLine("-- 亮度写入往返验证 --");
        var supported = list.Where(m => m.Supported).ToList();
        if (supported.Count == 0)
        {
            Console.WriteLine("  本机没有支持硬件亮度调节的显示器，跳过写测试（真实结论：仅支持软件调暗降级）");
            return 0;
        }

        var failures = 0;
        foreach (var m in supported)
        {
            var before = monitors.ReadBrightness(m.Id);
            if (before is null)
            {
                Console.WriteLine($"  [失败] {m.Name}: 原始亮度读取失败");
                failures++;
                continue;
            }

            Console.WriteLine($"  [{m.Name}] 原始亮度 = {before.Current}，测试目标 = {m.Min}");
            var setOk = monitors.WriteBrightness(m.Id, m.Min, out var setErr);
            Thread.Sleep(1500); // DDC/CI 应用需要时间
            var afterMin = monitors.ReadBrightness(m.Id);

            var restoreOk = monitors.WriteBrightness(m.Id, before.Current, out var restoreErr);
            Thread.Sleep(1500);
            var afterRestore = monitors.ReadBrightness(m.Id);

            Console.WriteLine($"      set→{m.Min}: {(setOk ? "OK" : "失败: " + setErr)}  实读: {afterMin?.Current}");
            Console.WriteLine($"      restore→{before.Current}: {(restoreOk ? "OK" : "失败: " + restoreErr)}  实读: {afterRestore?.Current}");

            if (!setOk || afterMin?.Current != m.Min)
            {
                Console.WriteLine("  [失败] 最低亮度未生效");
                failures++;
            }
            if (!restoreOk || afterRestore?.Current != before.Current)
            {
                Console.WriteLine($"  [失败] 恢复后亮度不一致（期望 {before.Current}）");
                failures++;
            }
        }
        return failures;
    }

    /// <summary>桌面指令往返：show → restore，校验内部跟踪状态。</summary>
    private static int DesktopRoundTrip()
    {
        Console.WriteLine("-- 桌面指令往返验证 --");
        using var desktop = new ShellDesktopService();

        var show = desktop.Show();
        Console.WriteLine($"  show   : success={show.Success} visible={show.DesktopVisible} err={show.Error}");
        Thread.Sleep(1200);

        var restore = desktop.Restore();
        Console.WriteLine($"  restore: success={restore.Success} visible={restore.DesktopVisible} err={restore.Error}");
        Thread.Sleep(1200);

        var toggle = desktop.Toggle();
        Console.WriteLine($"  toggle : success={toggle.Success} visible={toggle.DesktopVisible} err={toggle.Error}");
        Thread.Sleep(1200);

        var toggle2 = desktop.Toggle();
        Console.WriteLine($"  toggle2: success={toggle2.Success} visible={toggle2.DesktopVisible} err={toggle2.Error}");

        var failures = 0;
        if (!show.Success || !show.DesktopVisible) failures++;
        if (!restore.Success || restore.DesktopVisible) failures++;
        if (!toggle.Success || !toggle2.Success) failures++;
        return failures;
    }
}
