using System.Windows;
using System.Windows.Threading;
using DeskTap.Core.Logging;
using DeskTap.Server;
using DeskTap.Server.Pairing;

namespace DeskTap.App.Ui;

public partial class PairingWindow : Window
{
    private readonly DeskTapHost _host;
    private readonly DispatcherTimer _timer;
    private DateTime _expiresAt;
    private PairingOffer? _offer;

    public PairingWindow(DeskTapHost host)
    {
        InitializeComponent();
        _host = host;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => UpdateCountdown();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _host.Pairing.InvalidateCurrentToken();
        };
        Loaded += (_, _) =>
        {
            ThemeManager.Attach(this);
            Refresh();
        };
        SourceInitialized += (_, _) => ThemeManager.Attach(this);
        ContentRendered += (_, _) => ThemeManager.RefreshChrome(this, onlyIfDark: true);
    }

    private void Refresh()
    {
        try
        {
            if (!_host.TryCreatePairingOffer(out var offer, out var error))
            {
                ShowAddressError(error!);
                return;
            }
            _offer = offer;
            CountdownText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            _expiresAt = _offer.ExpiresAtUtc.ToLocalTime();
            QrImage.Source = QrRenderer.Render(_offer.QrText);
            QrImage.Opacity = 1;
            FingerprintText.Text = FormatFingerprint(_offer.FingerprintHex);
            PairCodeText.Text = _offer.NumericCode;
            UpdateCountdown();
            _timer.Start();
        }
        catch (Exception ex)
        {
            Log.Error("生成配对二维码失败", ex);
            MessageBox.Show(this, "生成二维码失败：" + ex.Message, "DeskTap",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>没有可用局域网地址时清空二维码并显示原因，绝不显示回退地址。</summary>
    private void ShowAddressError(string error)
    {
        _offer = null;
        _timer.Stop();
        _host.Pairing.InvalidateCurrentToken();
        QrImage.Source = null;
        QrImage.Opacity = 0;
        FingerprintText.Text = "—";
        PairCodeText.Text = "------";
        CountdownText.Text = error;
        if (TryFindResource("B.Danger") is System.Windows.Media.Brush danger)
            CountdownText.Foreground = danger;
    }

    private static string FormatFingerprint(string hex)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < hex.Length; i += 2)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(hex[i..(i + 2)].ToUpperInvariant());
            if ((i / 2 + 1) % 8 == 0 && i + 2 < hex.Length) sb.Append('\n');
        }
        return sb.ToString();
    }

    private void UpdateCountdown()
    {
        var left = _expiresAt - DateTime.Now;
        if (left <= TimeSpan.Zero)
        {
            CountdownText.Text = "二维码已过期，请点击刷新";
            _timer.Stop();
            QrImage.Opacity = 0.25;
            return;
        }
        QrImage.Opacity = 1;
        CountdownText.Text = $"有效期剩余 {left.Minutes:0} 分 {left.Seconds:00} 秒 · 一次性凭证";
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => Refresh();
}
