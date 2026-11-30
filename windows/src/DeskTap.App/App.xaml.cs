using System.IO;
using System.Windows;
using System.Windows.Media;
using DeskTap.Core.Logging;
using DeskTap.Server;
using DeskTap.Server.Pairing;
using Microsoft.Win32;

namespace DeskTap.App;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;
    private DeskTapHost? _host;
    private TrayIcon? _tray;
    private Ui.PairingWindow? _pairingWindow;
    private Ui.ConfirmPairDialog? _confirmDialog;

    public static App Instance { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 单实例
        _singleInstanceMutex = new Mutex(true, @"Local\DeskTap-SingleInstance", out var first);
        if (!first)
        {
            MessageBox.Show("DeskTap 已在运行。", "DeskTap", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        Instance = this;
        base.OnStartup(e);

        Log.Init(DeskTap.Server.Infra.AppData.LogsDir);
        Log.Info("DeskTap App 启动");

        _host = new DeskTapHost(new PairingUiImpl(this));
        _host.Start();

        Ui.ThemeManager.Apply(_host.Settings.ThemeMode);
        Ui.ThemeWatcher.Start(() =>
        {
            // 只有「跟随系统」模式才响应系统主题变化；手动选定浅/深色时不被打断
            if (Ui.ThemeManager.CurrentMode == "system") Ui.ThemeManager.Apply("system");
        });

        _tray = new TrayIcon(_host);
        _tray.Show();

        // --console：启动即打开控制台（供快捷方式与自动化截图使用），默认仍只驻留托盘
        if (e.Args.Any(a => string.Equals(a, "--console", StringComparison.OrdinalIgnoreCase)))
            OpenMainWindow();
        // --tray-menu：在鼠标位置展开托盘菜单（自动化截图用；菜单内容与真实右键完全一致）
        if (e.Args.Any(a => string.Equals(a, "--tray-menu", StringComparison.OrdinalIgnoreCase)))
            Dispatcher.BeginInvoke(new Action(() => _tray?.ShowMenu()));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _tray?.Dispose();
            _host?.Dispose();
            Ui.ThemeWatcher.Stop();
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch { /* 退出阶段尽力而为 */ }
        base.OnExit(e);
    }

    /// <summary>IPairingUi 实现：确认弹窗 + 配对窗口刷新。</summary>
    private sealed class PairingUiImpl : IPairingUi
    {
        private readonly App _app;
        public PairingUiImpl(App app) => _app = app;

        public Task<bool> ConfirmPairingAsync(string deviceId, string deviceName)
        {
            return _app.Dispatcher.InvokeAsync(() =>
                _app.ShowConfirmDialog(deviceId, deviceName)).Task;
        }
    }

    internal bool ShowConfirmDialog(string deviceId, string deviceName)
    {
        _confirmDialog = new Ui.ConfirmPairDialog(deviceId, deviceName) { Owner = null };
        Ui.ThemeManager.Attach(_confirmDialog);
        var ok = _confirmDialog.ShowDialog() == true;
        _confirmDialog = null;
        return ok;
    }

    internal void ShowPairingWindow()
    {
        if (_pairingWindow is { IsLoaded: true })
        {
            _pairingWindow.Activate();
            return;
        }
        _pairingWindow = new Ui.PairingWindow(_host!);
        Ui.ThemeManager.Attach(_pairingWindow);
        _pairingWindow.Show();
        _pairingWindow.Activate();
    }

    internal DeskTapHost Host => _host ?? throw new InvalidOperationException("Host 未初始化");

    internal void OpenMainWindow()
    {
        if (MainWindow is Ui.MainWindow mw && mw.IsLoaded)
        {
            mw.Activate();
            mw.RefreshAll();
            return;
        }
        MainWindow = new Ui.MainWindow(_host!);
        Ui.ThemeManager.Attach(MainWindow);
        MainWindow.Show();
    }
}
