using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DeskTap.App.Ui;

/// <summary>
/// 主题管理：system / light / dark。
/// 通过替换合并资源字典中的颜色令牌实现即时切换（所有画刷均为 DynamicResource），
/// 并同步 Windows 原生标题栏的深色模式；Windows 10 不支持 Mica 时自动退回纯色背景。
/// </summary>
public static class ThemeManager
{
    public static string CurrentMode { get; private set; } = "system";
    public static bool IsDark { get; private set; }

    public static void Apply(string mode)
    {
        CurrentMode = Normalize(mode);
        IsDark = CurrentMode switch
        {
            "dark" => true,
            "light" => false,
            _ => !IsSystemLightTheme(),
        };

        var dict = new ResourceDictionary { Source = new Uri("Ui/Theme.xaml", UriKind.Relative) };
        if (IsDark) ApplyDarkTokens(dict);

        var app = Application.Current;
        if (app is null) return;
        if (app.Resources.MergedDictionaries.Count == 0)
            app.Resources.MergedDictionaries.Add(dict);
        else
            app.Resources.MergedDictionaries[0] = dict;

        foreach (Window window in app.Windows) ApplyChrome(window, IsDark, refresh: true);
    }

    /// <summary>窗口创建后调用一次，让新建窗口继承当前标题栏深浅色（不重建帧）。</summary>
    public static void Attach(Window window) => ApplyChrome(window, IsDark, refresh: false);

    /// <summary>首帧渲染完成后调用：Win10 需要一次隐藏/显示才能让深色标题栏真正生效。</summary>
    public static void RefreshChrome(Window window, bool onlyIfDark = false)
    {
        if (onlyIfDark && !IsDark) return;
        ApplyChrome(window, IsDark, refresh: true);
    }

    public static string Normalize(string? mode) => mode switch
    {
        "light" => "light",
        "dark" => "dark",
        _ => "system",
    };

    public static bool IsSystemLightTheme()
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

    private static void ApplyDarkTokens(ResourceDictionary d)
    {
        d["C.Bg"] = ColorFrom("#0E1013");
        d["C.Surface"] = ColorFrom("#17191E");
        d["C.SurfaceElevated"] = ColorFrom("#1E2127");
        d["C.SurfaceSunken"] = ColorFrom("#121418");
        d["C.Text"] = ColorFrom("#F0F2F5");
        d["C.TextSecondary"] = ColorFrom("#A6ADBA");
        d["C.TextTertiary"] = ColorFrom("#8A93A3");
        d["C.Accent"] = ColorFrom("#8FB0FF");
        d["C.AccentSoft"] = ColorFrom("#1B2740");
        d["C.OnAccent"] = ColorFrom("#0A1B3D");
        d["C.Separator"] = ColorFrom("#262A31");
        d["C.Border"] = ColorFrom("#30353D");
        d["C.ControlBorder"] = ColorFrom("#4A515C");
        d["C.Success"] = ColorFrom("#4BC08A");
        d["C.SuccessSoft"] = ColorFrom("#14261D");
        d["C.Warning"] = ColorFrom("#E0A64A");
        d["C.WarningSoft"] = ColorFrom("#2A2115");
        d["C.Danger"] = ColorFrom("#F0756B");
        d["C.DangerSoft"] = ColorFrom("#2C1817");
        d["C.Hover"] = ColorFrom("#22262D");
        d["C.Pressed"] = ColorFrom("#2A2F37");
    }

    private static Color ColorFrom(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    // ===== Win32：原生标题栏深浅色（Win10 1809+ / Win11）=====
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private static readonly HashSet<DispatcherTimer> ChromeTimers = new();

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    private static void ApplyChrome(Window window, bool dark, bool refresh)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var value = dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref value, sizeof(int));

            // Win10 上 DWM 属性只在下一次非客户区重建时生效。用 Win32 隐藏，
            // 等待 300ms 再显示（SW_SHOW 会激活窗口），DWM 才会真正重绘深色标题栏。
            if (refresh && window.IsVisible)
            {
                ShowWindow(hwnd, SW_HIDE);
                var timer = new DispatcherTimer(DispatcherPriority.Normal, window.Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(300),
                };
                ChromeTimers.Add(timer);
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    ChromeTimers.Remove(timer);
                    if (!window.IsLoaded) return;
                    ShowWindow(hwnd, SW_SHOW);
                    SetForegroundWindow(hwnd);
                };
                timer.Start();
            }
        }
        catch { /* 旧系统不支持时静默降级为系统默认标题栏 */ }
    }
}
