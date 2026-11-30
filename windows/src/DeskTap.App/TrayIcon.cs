using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using DeskTap.App.Ui;
using DeskTap.Core.Interop;
using DeskTap.Core.Logging;
using DeskTap.Server;

namespace DeskTap.App;

/// <summary>
/// 系统托盘图标（原生 Shell_NotifyIcon，无第三方依赖）。
/// 左键：打开控制台；右键：上下文菜单。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const uint WM_TRAY = 0x8000 + 0x0010; // WM_USER+16
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_LBUTTONDBLCLK = 0x0203;

    private const int WM_NULL = 0x0000;
    private const int WM_ACTIVATE = 0x0006;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WA_INACTIVE = 0;
    private const int VK_ESCAPE = 0x1B;

    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    // WS_POPUP 在 int 里是符号位，必须显式 unchecked；WS_EX_TOOLWINDOW 让宿主不进任务栏与 Alt+Tab
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly DeskTapHost _host;
    private HwndSource? _source;
    private IntPtr _window = IntPtr.Zero;
    private IntPtr _iconHandle = IntPtr.Zero;
    private bool _added;
    private ContextMenu? _menu;
    private FrameworkElement? _anchor;
    private IntPtr _previousForeground = IntPtr.Zero;
    private bool _closedByDeactivation;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private LowLevelProc? _mouseProc;
    private LowLevelProc? _keyboardProc;

    public TrayIcon(DeskTapHost host) => _host = host;

    public void Show()
    {
        // 宿主必须是可激活的顶层窗口：HWND_MESSAGE 无法成为前台窗口，
        // 弹层就拿不到「外部点击 → 宿主失活」这条唯一的关闭通路，菜单会一直留在屏幕上。
        // 屏幕外的 1x1 工具窗口用户不可见，也不占任务栏/Alt+Tab 位。
        _source = new HwndSource(new HwndSourceParameters("DeskTapTray")
        {
            Width = 1,
            Height = 1,
            PositionX = -32000,
            PositionY = -32000,
            WindowStyle = WS_POPUP | WS_VISIBLE,
            ExtendedWindowStyle = WS_EX_TOOLWINDOW,
        });
        _source.AddHook(WndProc);
        _window = _source.Handle;

        // Popup 需要一个连到宿主窗口的视觉目标（Placement=MousePoint 仍按鼠标位置弹出）；
        // 目标为空时 WPF 会把弹层挂到别的窗口上，失活通知就落不到本宿主。
        _anchor = new Border { Width = 1, Height = 1, Background = Brushes.Transparent };
        _source.RootVisual = _anchor;

        _iconHandle = Ui.IconFactory.CreateIconHandle();
        AddIcon();
        Application.Current.Exit += (_, _) => Dispose();
    }

    private void AddIcon()
    {
        // P1-07：启动失败时托盘提示如实反映错误状态
        var tip = string.IsNullOrEmpty(_host.StartError)
            ? "DeskTap 桌面轻控（运行中）"
            : $"DeskTap 启动失败：{_host.StartError}";
        // szTip 上限 128 个 WCHAR（含结尾 \0），且换行在气泡提示里不可读
        tip = tip.Replace('\r', ' ').Replace('\n', ' ');
        if (tip.Length > 127) tip = tip[..127];

        var data = NotifyIconInterop.Create();
        data.Hwnd = _window;
        data.UId = 1;
        data.UFlags = NotifyIconInterop.NifMessage | NotifyIconInterop.NifTip;
        data.UCallbackMessage = WM_TRAY;
        data.SzTip = tip;
        if (_iconHandle != IntPtr.Zero)
        {
            data.UFlags |= NotifyIconInterop.NifIcon;
            data.HIcon = _iconHandle;
        }
        else
        {
            // 图标句柄为空时只注册提示，不拿 NIF_ICON 向 shell 交一个 0 句柄（那会渲染成空白图标）
            Log.Warn("托盘图标句柄为空：仅注册文字提示");
        }

        _added = NotifyIconInterop.ShellNotifyIcon(NotifyIconInterop.NimAdd, ref data);
        if (!_added)
            Log.Warn($"托盘图标注册失败，Win32Error={Marshal.GetLastWin32Error()}");
        else
            Log.Info($"托盘图标注册成功（tip 长度 {tip.Length} 字符）");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == (int)WM_TRAY)
        {
            var mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            switch (mouseMsg)
            {
                case WM_LBUTTONUP or WM_LBUTTONDBLCLK:
                    handled = true;
                    OnOpenConsole();
                    break;
                case WM_RBUTTONUP:
                    handled = true;
                    ShowMenu();
                    break;
            }
        }
        else if (msg == WM_ACTIVATE && (int)(wParam.ToInt64() & 0xFFFF) == WA_INACTIVE)
        {
            // 宿主失活 = 用户点了菜单以外的任何人（桌面 / 任务栏 / 其它窗口）：立即收起菜单。
            // 这是菜单无焦点、无属主时唯一可靠的「点击外部关闭」通路。
            if (_menu is { IsOpen: true })
            {
                _closedByDeactivation = true;
                CloseMenu();
            }
        }
        else if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && (int)wParam.ToInt64() == VK_ESCAPE)
        {
            // 弹层是 WS_EX_NOACTIVATE，自己收不到按键；ESC 落在前台宿主窗口上，由这里转成关闭。
            if (_menu is { IsOpen: true })
            {
                CloseMenu();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void OnOpenConsole()
    {
        _ = Application.Current.Dispatcher.InvokeAsync(() => (Application.Current as App)?.OpenMainWindow());
    }

    /// <summary>在鼠标位置打开托盘菜单（供真实托盘点击与自动化截图共用）。</summary>
    public void ShowMenu()
    {
        _ = Application.Current.Dispatcher.InvokeAsync(() =>
        {
            // 先关旧菜单：旧实现直接覆盖字段，旧弹层会变成留在屏幕上的孤儿窗口并不断叠加
            CloseMenu();

            // 经典托盘菜单写法：先让宿主成为前台窗口，弹层才能感知失活；WM_NULL 补齐激活消息队列，
            // 避免菜单刚弹出就被 shell 的后续消息判为「已失活」。
            if (_window != IntPtr.Zero)
            {
                var foreground = GetForegroundWindow();
                if (foreground != _window) _previousForeground = foreground;
                SetForegroundWindow(_window);
                PostMessage(_window, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            }

            // 每次打开重建：服务状态、隐私状态、待恢复数量必须是最新的
            var menu = BuildMenu();
            menu.PlacementTarget = _anchor;
            menu.Placement = PlacementMode.MousePoint;
            menu.Closed += OnMenuClosed;
            _menu = menu;
            menu.IsOpen = true;

            // 前台获取可能被系统前台锁拒绝（实测：进程刚启动、没有任何用户输入时
            // SetForegroundWindow 返回失败，失活通知永远不会来）。菜单此时也必须能关，
            // 所以打开期间装低层钩子，任何「菜单外的按下」或 ESC 直接收起，不依赖前台与焦点。
            InstallMenuHooks(menu);
        });
    }

    private void CloseMenu()
    {
        if (_menu is not { IsOpen: true }) return;
        _menu.IsOpen = false;
    }

    private void OnMenuClosed(object? sender, EventArgs e)
    {
        if (sender is ContextMenu menu) menu.Closed -= OnMenuClosed;
        RemoveMenuHooks();

        // 关闭后前台若仍停在这个不可见宿主上，用户的键盘输入会被它吞掉；
        // 把焦点还给菜单打开前的窗口。由失活触发的关闭不抢回：前台已在用户点击的窗口上。
        if (_closedByDeactivation)
        {
            _closedByDeactivation = false;
            return;
        }
        if (_window != IntPtr.Zero && GetForegroundWindow() == _window
            && _previousForeground != IntPtr.Zero && _previousForeground != _window
            && IsWindow(_previousForeground))
        {
            SetForegroundWindow(_previousForeground);
        }
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        if (Application.Current.TryFindResource("TrayMenu") is Style menuStyle) menu.Style = menuStyle;

        menu.Items.Add(Item("打开 DeskTap 控制台", OnOpenConsole));
        var state = string.IsNullOrEmpty(_host.StartError)
            ? $"服务运行中 · 端口 {_host.Settings.Port}"
            : $"服务启动失败：{ServiceErrorText.Friendly(_host.StartError, _host.Settings.Port)}";
        menu.Items.Add(Item(state, () => { }, enabled: false));

        menu.Items.Add(Separator());

        menu.Items.Add(Item("配对新设备…", () =>
            _ = Application.Current.Dispatcher.InvokeAsync(() => (Application.Current as App)?.ShowPairingWindow())));

        menu.Items.Add(Separator());

        menu.Items.Add(Item("显示桌面", () => Run(() => _host.DesktopAction("show"))));
        menu.Items.Add(Item("恢复窗口", () => Run(() => _host.DesktopAction("restore"))));
        menu.Items.Add(Item("最低亮度", () => Run(() => _host.Brightness.SetMinimum())));
        menu.Items.Add(Item("恢复亮度", () => Run(() => _host.Brightness.RestoreOriginal())));

        menu.Items.Add(Separator());

        menu.Items.Add(Item("静音", () => RunWithReport("静音",
            () => AudioProblems(_host.Audio.SetMuted(true)))));
        menu.Items.Add(Item("取消静音", () => RunWithReport("取消静音",
            () => AudioProblems(_host.Audio.SetMuted(false)))));
        menu.Items.Add(Item("最低音量", () => RunWithReport("最低音量",
            () => AudioProblems(_host.Audio.SetMinimum()))));
        menu.Items.Add(Item("恢复音量", () => RunWithReport("恢复音量",
            () => AudioProblems(_host.Audio.RestoreOriginal()))));

        // AUD-01：恢复记录存储异常必须可见，并提供本地人工处置入口（不开放为远程指令）
        var audioFault = _host.Audio.StoreFault;
        var brightnessFault = _host.Brightness.StoreFaultMessage;
        var privacyFault = _host.Privacy.StoreFaultMessage;
        if (audioFault is not null || brightnessFault is not null || privacyFault is not null)
        {
            menu.Items.Add(Separator());
            menu.Items.Add(Item("⚠ 恢复记录异常", () => { }, enabled: false));
            menu.Items.Add(Item("处理异常恢复记录…", HandleStoreFaults));
        }

        menu.Items.Add(Separator());

        menu.Items.Add(Item("隐私模式", () => Run(TogglePrivacy)));
        menu.Items.Add(Item("恢复全部现场", () => RunWithReport("恢复全部现场", RestoreScene)));
        menu.Items.Add(Item("本地紧急恢复亮度", () => RunWithReport("紧急恢复亮度", EmergencyRestoreBrightness)));
        menu.Items.Add(Item("查看待恢复状态", ShowPendingStatus));

        menu.Items.Add(Separator());

        menu.Items.Add(Item("退出 DeskTap", () =>
        {
            _host.Stop();
            Application.Current.Shutdown();
        }));
        return menu;
    }

    private void TogglePrivacy()
    {
        if (_host.Privacy.State == DeskTap.Core.Privacy.PrivacyState.Active)
            _host.Privacy.Exit();
        else
            _host.Privacy.Enter();
    }

    /// <summary>
    /// 恢复全部现场 = 退出隐私（恢复亮度+窗口）+ 亮度恢复重试 + 窗口恢复重试（I-06）。
    /// 返回需要用户知晓的问题摘要；null = 全部成功（不打扰）。
    /// </summary>
    private string? RestoreScene()
    {
        var problems = new List<string>();
        var exit = _host.Privacy.Exit();
        if (!exit.WindowsRestored && _host.Desktop.PendingRestoreCount > 0)
            problems.Add($"{_host.Desktop.PendingRestoreCount} 个窗口未能恢复");
        foreach (var r in exit.Results.Where(r => !r.Success))
            problems.Add($"{r.Name}: {r.Message ?? "亮度恢复失败"}");

        var brightness = _host.Brightness.RestoreOriginal();
        foreach (var r in brightness.Results.Where(r => !r.Success))
            problems.Add($"{r.Name}: {r.Message ?? "亮度恢复失败"}");

        var audio = _host.Audio.RestoreOriginal();
        var audioProblem = AudioProblems(audio);
        if (audioProblem is not null) problems.Add(audioProblem);

        var desktop = _host.Desktop.Restore();
        if (!desktop.Success && _host.Desktop.PendingRestoreCount > 0)
            problems.Add($"{_host.Desktop.PendingRestoreCount} 个窗口未能恢复（记录保留，可重试）");

        if (_host.Audio.IsRestoreAvailable)
            problems.Add("仍有系统音量原始记录未恢复");

        return problems.Count == 0 ? null : string.Join(Environment.NewLine, problems);
    }

    /// <summary>把音频结果转成需要告知用户的问题；成功/空操作返回 null（不打扰）。</summary>
    private static string? AudioProblems(DeskTap.Core.Audio.AudioOperationResult result)
    {
        if (result.Success && result.Verified) return null;
        if (!result.Available) return "系统音频：" + (result.Message ?? "未检测到可用的音频输出设备");
        return "系统音频：" + (result.Message ?? "操作未被确认");
    }

    /// <summary>紧急恢复亮度：亮度恢复 + 隐私退出；部分失败必须明确提示（N-20/P3-15）。</summary>
    private string? EmergencyRestoreBrightness()
    {
        var problems = new List<string>();
        var brightness = _host.Brightness.RestoreOriginal();
        foreach (var r in brightness.Results.Where(r => !r.Success))
            problems.Add($"{r.Name}: {r.Message ?? "亮度恢复失败"}");
        var exit = _host.Privacy.Exit();
        foreach (var r in exit.Results.Where(r => !r.Success))
            problems.Add($"{r.Name}: {r.Message ?? "亮度恢复失败"}");
        return problems.Count == 0 ? null : string.Join(Environment.NewLine, problems);
    }

    /// <summary>展示待恢复状态（I-06：让用户知道还有哪些未恢复现场）。</summary>
    private void ShowPendingStatus()
    {
        var lines = new List<string>
        {
            $"隐私模式：{(_host.Privacy.State == DeskTap.Core.Privacy.PrivacyState.Active ? "已激活" : "未激活")}",
            $"待恢复窗口：{_host.Desktop.PendingRestoreCount} 个",
            $"亮度恢复记录：{(_host.Brightness.IsRestoreAvailable() ? "存在（可执行「恢复亮度」重试）" : "无")}",
            $"音量恢复记录：{(_host.Audio.IsRestoreAvailable ? "存在（可执行「恢复音量」重试）" : "无")}",
        };
        var audioFault = _host.Audio.StoreFault;
        var brightnessFault = _host.Brightness.StoreFaultMessage;
        var privacyFault = _host.Privacy.StoreFaultMessage;
        if (audioFault is not null) lines.Add("音量记录异常：" + audioFault);
        if (brightnessFault is not null) lines.Add("亮度记录异常：" + brightnessFault);
        if (privacyFault is not null) lines.Add("隐私状态异常：" + privacyFault);
        var titles = _host.Desktop.PendingWindowTitles.Take(8).ToList();
        if (titles.Count > 0)
            lines.Add("待恢复窗口列表：" + string.Join("、", titles));
        MessageBox.Show(string.Join(Environment.NewLine, lines),
            "DeskTap 待恢复状态", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 人工处置异常恢复记录（AUD-01）：先展示异常与后果，用户明确确认后才隔离损坏文件。
    /// 文件内容保留为诊断证据（.corrupt-*），绝不自动删除；隔离后其中若含真实原始值将无法自动恢复。
    /// </summary>
    private void HandleStoreFaults()
    {
        var audioFault = _host.Audio.StoreFault;
        var brightnessFault = _host.Brightness.StoreFaultMessage;
        var privacyFault = _host.Privacy.StoreFaultMessage;
        if (audioFault is null && brightnessFault is null && privacyFault is null)
        {
            MessageBox.Show("当前没有异常的恢复记录文件。", "DeskTap",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var detail = string.Join(Environment.NewLine,
            new[] { audioFault, brightnessFault, privacyFault }.Where(f => f is not null));
        var confirm = MessageBox.Show(
            "以下恢复记录文件异常，相关操作已被拒绝：" + Environment.NewLine + Environment.NewLine +
            detail + Environment.NewLine + Environment.NewLine +
            "处置方式：把异常文件重命名隔离（保留为 .corrupt-* 诊断证据，不删除内容），" +
            "之后音量/亮度控制可从「无记录」状态重新开始。" + Environment.NewLine + Environment.NewLine +
            "注意：异常文件中若存在真实的原始音量/亮度记录，隔离后将无法再自动恢复。" + Environment.NewLine +
            "是否继续？",
            "DeskTap 处理异常恢复记录", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var results = new List<string>();
        var audioReset = _host.Audio.ResetStoreFault();
        if (audioReset is not null) results.Add("音量：" + audioReset);
        var brightnessReset = _host.Brightness.ResetStoreFault();
        if (brightnessReset is not null) results.Add("亮度：" + brightnessReset);
        var privacyReset = _host.Privacy.ResetStoreFault();
        if (privacyReset is not null) results.Add("隐私：" + privacyReset);
        MessageBox.Show(
            results.Count == 0
                ? "异常已不存在（可能已被其他操作处理）。"
                : string.Join(Environment.NewLine, results),
            "DeskTap 处置结果", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 执行托盘菜单动作（P3-15：失败必须有可见反馈——紧急恢复类操作失败时弹窗告警，
    /// 绝不静默吞掉；恢复类操作属于逃生门，不加二次确认）。
    /// </summary>
    private void Run(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        _ = Task.Run(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error("托盘操作失败", ex);
                dispatcher?.BeginInvoke(() =>
                    MessageBox.Show(
                        $"操作失败：{ex.Message}" + Environment.NewLine + Environment.NewLine +
                        "如为亮度恢复失败，可稍后重试「恢复亮度」；未恢复的显示器记录会保留。",
                        "DeskTap", MessageBoxButton.OK, MessageBoxImage.Warning));
            }
        });
    }

    /// <summary>
    /// 执行带结果上报的托盘动作（N-20）：action 返回需用户知晓的问题摘要；
    /// 部分失败/失败必须弹窗展示真实原因，成功不打扰。绝不静默吞掉部分失败。
    /// </summary>
    private void RunWithReport(string title, Func<string?> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        _ = Task.Run(() =>
        {
            string? problems = null;
            try
            {
                problems = action();
            }
            catch (Exception ex)
            {
                Log.Error($"托盘操作失败: {title}", ex);
                problems = ex.Message;
            }
            if (problems is not null)
            {
                dispatcher?.BeginInvoke(() =>
                    MessageBox.Show(
                        $"以下内容未能完全恢复（记录已保留，可重试）：{Environment.NewLine}{problems}",
                        $"DeskTap — {title}", MessageBoxButton.OK, MessageBoxImage.Warning));
            }
        });
    }

    private static MenuItem Item(string header, Action onClick, bool enabled = true)
    {
        var mi = new MenuItem { Header = header, IsEnabled = enabled };
        if (Application.Current.TryFindResource("TrayMenuItem") is Style itemStyle) mi.Style = itemStyle;
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private static Separator Separator()
    {
        var sep = new Separator();
        if (Application.Current.TryFindResource("TraySeparator") is Style sepStyle) sep.Style = sepStyle;
        return sep;
    }

    /// <summary>
    /// 菜单打开期间安装低层鼠标/键盘钩子：菜单弹层是 WS_EX_NOACTIVATE、拿不到激活与焦点，
    /// 一旦宿主没能成为前台窗口，失活通知与 ESC 都不会到达，菜单就会留在屏幕上。
    /// 钩子只在菜单打开期间存在，回调用菜单实例做身份校验，避免误关随后重建的新菜单。
    /// </summary>
    private void InstallMenuHooks(ContextMenu menu)
    {
        RemoveMenuHooks();
        _mouseProc = (nCode, wParam, lParam) => MenuMouseHook(menu, nCode, wParam, lParam);
        _keyboardProc = (nCode, wParam, lParam) => MenuKeyboardHook(menu, nCode, wParam, lParam);
        // 低层钩子在安装线程（本 UI 线程）上被调用，钩子过程在当前进程内，hMod 传 0 即可
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, IntPtr.Zero, 0);
        if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
            Log.Warn($"托盘菜单兜底钩子安装失败（鼠标={_mouseHook}，键盘={_keyboardHook}，Win32Error={Marshal.GetLastWin32Error()}）");
    }

    private void RemoveMenuHooks()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        _mouseProc = null;
        _keyboardProc = null;
    }

    private IntPtr MenuMouseHook(ContextMenu menu, int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var message = (int)wParam.ToInt64();
            if (message is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN)
            {
                var point = Marshal.PtrToStructure<MouseHookData>(lParam).Point;
                if (!IsInsideMenu(menu, point.X, point.Y)) CloseMenuLater(menu);
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr MenuKeyboardHook(ContextMenu menu, int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var message = (int)wParam.ToInt64();
            if (message is WM_KEYDOWN or WM_SYSKEYDOWN
                && Marshal.PtrToStructure<KeyboardHookData>(lParam).VkCode == VK_ESCAPE)
            {
                CloseMenuLater(menu);
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    /// <summary>钩子回调里不能直接改 UI 状态，投递回 dispatcher；只关当初装钩子的那个菜单。</summary>
    private void CloseMenuLater(ContextMenu menu)
    {
        _ = Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_menu, menu) && menu.IsOpen) menu.IsOpen = false;
        });
    }

    private static bool IsInsideMenu(ContextMenu menu, int x, int y)
    {
        if (PresentationSource.FromVisual(menu) is not HwndSource source) return false;
        if (!GetWindowRect(source.Handle, out var rect)) return false;
        return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    public void Dispose()
    {
        CloseMenu();
        RemoveMenuHooks();
        if (_added && _window != IntPtr.Zero)
        {
            var data = NotifyIconInterop.Create();
            data.Hwnd = _window;
            data.UId = 1;
            NotifyIconInterop.ShellNotifyIcon(NotifyIconInterop.NimDelete, ref data);
            _added = false;
        }
        if (_iconHandle != IntPtr.Zero)
            Ui.IconFactory.ReleaseIcon(_iconHandle);
        if (_source is not null)
        {
            _source.RootVisual = null;
            _source.Dispose();
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookData
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookData
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
}
