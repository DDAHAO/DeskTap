using System.Windows;

namespace DeskTap.App.Ui;

public partial class ConfirmPairDialog : Window
{
    public ConfirmPairDialog(string deviceId, string deviceName)
    {
        InitializeComponent();
        DeviceNameText.Text = string.IsNullOrWhiteSpace(deviceName) ? "未命名设备" : deviceName;
        DeviceIdText.Text = deviceId;
        Loaded += (_, _) => ThemeManager.Attach(this);
        ContentRendered += (_, _) => ThemeManager.RefreshChrome(this, onlyIfDark: true);
    }

    private void OnApprove(object sender, RoutedEventArgs e) => DialogResult = true;
    private void OnDeny(object sender, RoutedEventArgs e) => DialogResult = false;
}
