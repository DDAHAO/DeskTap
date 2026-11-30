using System.Windows.Threading;
using Microsoft.Win32;

namespace DeskTap.App.Ui;

/// <summary>监听系统深浅色变化（注册表轮询，3 秒间隔，零开销）。</summary>
public static class ThemeWatcher
{
    private static DispatcherTimer? _timer;
    private static bool? _lastLight;

    public static void Start(Action onChange)
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += (_, _) =>
        {
            var light = IsLight();
            if (_lastLight.HasValue && _lastLight != light)
                onChange();
            _lastLight = light;
        };
        _lastLight = IsLight();
        _timer.Start();
    }

    public static void Stop() => _timer?.Stop();

    public static bool IsLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var v = key?.GetValue("AppsUseLightTheme");
            return v is null || (int)v == 1;
        }
        catch { return true; }
    }
}
