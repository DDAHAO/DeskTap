using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DeskTap.Core.Audio;
using DeskTap.Core.Brightness;
using DeskTap.Core.Logging;
using DeskTap.Server;
using DeskTap.Server.Auth;
using DeskTap.Server.HttpApi;
using DeskTap.Server.Infra;
using DeskTap.Server.Pairing;
using Microsoft.Win32;

namespace DeskTap.App.Ui;

/// <summary>
/// 控制台主窗口：左侧导航 + 概览/显示器/设备/设置四页。
/// 状态刷新仍是事件驱动（显示器变化/隐私状态变化/设备变化/用户操作），空闲零周期性硬件 I/O。
/// </summary>
public partial class MainWindow : Window
{
    private enum Page { Overview, Monitors, Devices, Settings }

    /// <summary>单台显示器的行控件（复用，不重建）。</summary>
    private sealed class MonitorRow
    {
        public required string MonitorId;
        public required Border Root;
        public required TextBlock NameText;
        public required TextBlock BadgeText;
        public required TextBlock HintText;
        public required TextBlock ValueText;
        public required Slider Slider;
        public required UIElement SliderHost;
        public bool Dragging;         // 用户正在拖动手柄
        public bool Syncing;          // 程序化回写中（不得视为用户改动）
        public bool CommitPending;    // 硬件写入在途（提交开始 → 确认/失败）
        public bool PendingChange;    // 用户已改动、尚未落地（含 350ms 去抖等待期）
        public double PendingValue;   // 在途提交的目标值
        public double LastApplied;    // 最后一次「写入成功且读回确认」的上报值（= 钳制后目标值，非硬件读回）
        public long StateEpoch;       // 本行亮度状态最近一次确定变化的代次
        public long PendingSeq;       // 最近一次在途提交的序号（与 StateEpoch 解耦）
    }

    /// <summary>概览页的紧凑显示器行（无滑块，点击进入显示器页）。</summary>
    private sealed class OverviewRow
    {
        public required string MonitorId;
        public required Border Root;
        public required TextBlock NameText;
        public required TextBlock ChannelText;
        public required TextBlock ValueText;
    }

    private readonly DeskTapHost _host;
    private readonly Dictionary<string, MonitorRow> _monitorRows = new();
    private readonly Dictionary<string, OverviewRow> _overviewRows = new();
    private readonly DispatcherTimer _pairingTimer;
    private readonly DispatcherTimer _audioDebounce;
    private string _devicesSignature = "";
    private volatile bool _refreshing;
    private bool _refreshDirty;      // 刷新合并标记：在飞时只置位，结束后补跑一次
    private long _brightnessEpoch;   // 亮度状态代次：每次提交开始/完成、每次用户改值都递增
    private long _commitSeq;         // 提交序号：只在真正发出硬件写入时递增
    private bool _loadingSettings;
    private bool _suppressTheme;
    private bool _eventsAttached;
    private bool _audioDragging;
    private bool _audioSyncing;
    private double _audioLastApplied;
    private Page _activePage = Page.Overview;
    private PairingOffer? _pairingOffer;
    private DateTime _pairingExpiresAt;

    public MainWindow(DeskTapHost host)
    {
        InitializeComponent();
        _host = host;
        _pairingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pairingTimer.Tick += (_, _) => UpdatePairingCountdown();
        _audioDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _audioDebounce.Tick += (_, _) =>
        {
            _audioDebounce.Stop();
            CommitAudio();
        };
        AttachAudioSlider();

        Loaded += (_, _) =>
        {
            RefreshAll();
            AttachHostEvents();
            Navigate(Page.Overview);
        };
        // 标题栏深色必须在首帧渲染后重建非客户区才会生效
        ContentRendered += (_, _) => ThemeManager.RefreshChrome(this, onlyIfDark: true);
        SourceInitialized += (_, _) => ThemeManager.Attach(this);
        // 窗口被重新激活（例如从最小化恢复、或手机端刚执行过指令）时刷新一次真实状态，
        // 保证「待恢复现场」入口不会因为事件未覆盖而滞后。
        Activated += (_, _) => { if (IsLoaded) RefreshLive(); };
        Unloaded += (_, _) =>
        {
            DetachHostEvents();
            _pairingTimer.Stop();
        };
    }

    // ============ 系统音量滑块 ============

    private void AttachAudioSlider()
    {
        AudioSlider.ValueChanged += (_, _) =>
        {
            if (_audioSyncing) return;
            if (_audioDragging) return;
            if (Math.Abs(AudioSlider.Value - _audioLastApplied) > 0.01)
            {
                _audioDebounce.Stop();
                _audioDebounce.Start();
            }
        };
        AudioSlider.PreviewMouseLeftButtonUp += (_, _) =>
        {
            _audioDebounce.Stop();
            CommitAudio();
        };
        AudioSlider.PreviewKeyUp += (_, _) =>
        {
            _audioDebounce.Stop();
            CommitAudio();
        };
        AudioSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) =>
        {
            _audioDragging = true;
            SetHint(AudioHintText, "正在调节…");
        }));
        AudioSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            _audioDragging = false;
            _audioDebounce.Stop();
            CommitAudio();
        }));
    }

    private void ApplyAudio(AudioDto? audio)
    {
        if (audio is null)
        {
            AudioValueText.Text = "--";
            AudioDeviceText.Text = "电脑端不支持音量";
            SetHint(AudioHintText, null);
            AudioSlider.IsEnabled = false;
            AudioMuteButton.IsEnabled = false;
            AudioRestoreButton.IsEnabled = false;
            AudioMuteBadge.Visibility = Visibility.Collapsed;
            return;
        }

        // 只显示设备名；可用性由下方状态行说明，避免同一行内重复「不可用」
        AudioDeviceText.Text = string.IsNullOrEmpty(audio.EndpointName)
            ? "未检测到音频输出设备"
            : audio.EndpointName;

        var muted = audio.Muted;
        AudioValueText.Text = audio.Volume is { } volume ? $"{volume}%" : "--";
        AudioMuteBadge.Visibility = audio.Available && muted ? Visibility.Visible : Visibility.Collapsed;
        AudioIcon.Data = (Geometry)FindResource(muted ? "GeoMute" : "GeoVolume");
        AudioMuteButton.Content = muted ? "取消静音" : "静音";
        AutomationProperties.SetName(AudioMuteButton, muted ? "取消静音" : "静音");

        AudioSlider.IsEnabled = audio.Available;
        AudioMuteButton.IsEnabled = audio.Available;
        AudioRestoreButton.IsEnabled = audio.PendingRestore;

        if (!audio.Available)
        {
            SetHint(AudioHintText, "音频设备不可用；恢复记录已保留");
            return;
        }

        if (audio.Volume is { } current)
        {
            if (!_audioDragging && Math.Abs(current - _audioLastApplied) > 0.01)
            {
                _audioLastApplied = current;
                _audioSyncing = true;
                try { AudioSlider.Value = current; }
                finally { _audioSyncing = false; }
            }
        }

        // 静音状态已由右侧百分比与「已静音」共同表达，不再重复一句说明
        SetHint(AudioHintText, audio.PendingRestore ? "原始音量待恢复" : null);
    }

    private void CommitAudio()
    {
        if (!AudioSlider.IsEnabled || _audioSyncing) return;
        var value = (int)Math.Round(AudioSlider.Value);
        _audioLastApplied = value;
        SetHint(AudioHintText, "正在写入…");
        Task.Run(() =>
        {
            try { return _host.Audio.SetVolume(value); }
            catch (Exception ex)
            {
                Log.Warn("设置系统音量失败: " + ex.Message);
                return null;
            }
        }).ContinueWith(t =>
        {
            if (t.Result is { } result)
            {
                var (ok, text) = DescribeAudio($"音量 {value}%", result);
                AudioHintText.Text = ok ? "已写入并读回确认" : "未读回确认，详见提示";
                ShowFeedback(text, !ok);
            }
            else
            {
                SetHint(AudioHintText, "写入失败");
                ShowFeedback("系统音量写入失败：无法完成系统调用。", true);
            }
            RefreshLive();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnAudioMuteToggle(object sender, RoutedEventArgs e)
    {
        // 目标状态在后台按真实读回值决定：避免 UI 线程读 COM，也避免用过期状态做 toggle
        RunAudio("静音 / 取消静音", () =>
        {
            var current = _host.Audio.Get();
            var muted = current.Muted ?? false;
            return _host.Audio.SetMuted(!muted);
        });
    }

    private void OnAudioMinimum(object sender, RoutedEventArgs e)
        => RunAudio("最低音量", () => _host.Audio.SetMinimum());

    private void OnAudioRestore(object sender, RoutedEventArgs e)
        => RunAudio("恢复音量", () => _host.Audio.RestoreOriginal());

    private void RunAudio(string label, Func<AudioOperationResult> action)
    {
        Task.Run(() =>
        {
            try
            {
                var result = action();
                return DescribeAudio(label, result);
            }
            catch (Exception ex)
            {
                Log.Error($"{label}失败", ex);
                return (false, $"{label}失败：{ex.Message}");
            }
        }).ContinueWith(t =>
        {
            var (ok, text) = t.Result;
            ShowFeedback(text, !ok);
            RefreshLive();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static (bool ok, string text) DescribeAudio(string label, AudioOperationResult r)
    {
        if (!r.Available)
            return (false, $"{label}：{r.Message ?? "音频输出不可用"}");
        return r.Outcome switch
        {
            OperationOutcomes.Success => (true, r.Muted == true
                ? $"{label}：已静音（音量仍为 {r.Volume}%）"
                : $"{label}：{r.Volume}%，未静音"),
            OperationOutcomes.NoOp => (true, $"{label}：无需操作"),
            OperationOutcomes.PartialSuccess => (false,
                $"{label}：部分完成 — {r.Message ?? "已下发但未能读回确认"}"),
            _ => (false, $"{label}失败：{r.Message ?? "系统未接受该操作"}（恢复记录如有则已保留）"),
        };
    }

    // ============ 宿主事件 ============

    private void AttachHostEvents()
    {
        if (_eventsAttached) return;
        _eventsAttached = true;
        _host.Monitors.MonitorsChanged += OnHostStateChanged;
        _host.Privacy.StateChanged += OnHostStateChanged;
        _host.Devices.Changed += OnDevicesChanged;
        _host.Audio.Changed += OnHostStateChanged;
    }

    private void DetachHostEvents()
    {
        if (!_eventsAttached) return;
        _eventsAttached = false;
        _host.Monitors.MonitorsChanged -= OnHostStateChanged;
        _host.Privacy.StateChanged -= OnHostStateChanged;
        _host.Devices.Changed -= OnDevicesChanged;
        _host.Audio.Changed -= OnHostStateChanged;
    }

    private void OnHostStateChanged() => Dispatcher.BeginInvoke(RefreshLive);

    private void OnDevicesChanged() => Dispatcher.BeginInvoke(() =>
    {
        // 配对完成/撤销后，页面上已有的二维码已被消费或对应信息已变化，必须让用户重新生成
        if (_activePage == Page.Devices && _devicesSignature.Length > 0) MarkPairingStale();
        RefreshLive();
    });

    // ============ 刷新 ============

    public void RefreshAll()
    {
        _loadingSettings = true;
        AutoStartCheck.IsChecked = AutoStart.IsEnabled();
        SoftwareDimCheck.IsChecked = _host.Settings.SoftwareDimEnabled;
        PrivacyMuteAudioCheck.IsChecked = _host.Settings.PrivacyMuteAudio;
        PortBox.Text = _host.Settings.Port.ToString();
        if (!DeviceNameBox.IsKeyboardFocused) DeviceNameBox.Text = _host.Settings.DeviceName;
        UpdateDeviceNamePlaceholder();

        var mode = ThemeManager.Normalize(_host.Settings.ThemeMode);
        _suppressTheme = true;
        ThemeSystem.IsChecked = mode == "system";
        ThemeLight.IsChecked = mode == "light";
        ThemeDark.IsChecked = mode == "dark";
        _suppressTheme = false;
        _loadingSettings = false;

        FingerprintText.Text = FormatFingerprint(_host.Certs.FingerprintHex);
        // 关于栏只给用户可读的版本与系统；完整提交号仍保留在日志与协议中供溯源
        var version = DeskTapHost.AgentVersion.Split('+')[0];
        var osName = Environment.OSVersion.Version.Build >= 22000 ? "Windows 11" : "Windows 10";
        VersionText.Text = $"版本 {version} · {osName}";
        RefreshLive();
    }

    private void RefreshLive()
    {
        if (_refreshing)
        {
            // R3：合并而不是丢弃。提交落地瞬间若还有旧刷新在飞，直接 return 会丢掉
            // 「本该读到新值」的那次刷新；这里只记 dirty，由当前刷新结束后补跑一次。
            _refreshDirty = true;
            return;
        }

        _refreshing = true;
        _refreshDirty = false;
        // R1：在请求时刻取代次（保守口径）。快照实际采集只会更晚，
        // 因此「请求代次早于本行状态代次」时，快照一定可能携带提交前的旧值，必须丢弃。
        var snapshotEpoch = _brightnessEpoch;
        Task.Run(() =>
        {
            try { return _host.BuildStatus(); }
            catch (Exception ex)
            {
                Log.Warn("刷新状态失败: " + ex.Message);
                return null;
            }
        }).ContinueWith(t =>
        {
            _refreshing = false;
            if (t.Result is { } status)
            {
                try { ApplyStatus(status, snapshotEpoch); }
                catch (Exception ex) { Log.Warn("应用状态失败: " + ex.Message); }
            }
            if (_refreshDirty) RefreshLive();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ApplyStatus(StatusResponse status, long snapshotEpoch)
    {
        // 服务状态
        if (!string.IsNullOrEmpty(_host.StartError))
        {
            OverviewSubtitle.Text = $"{status.PcName} · 服务启动失败 · " +
                                    ServiceErrorText.Friendly(_host.StartError, _host.Settings.Port);
            OverviewSubtitle.SetResourceReference(TextBlock.ForegroundProperty, "B.Danger");
            ServiceStateText.Text = "服务启动失败";
            ServiceDot.SetResourceReference(Shape.FillProperty, "B.Danger");
        }
        else
        {
            OverviewSubtitle.Text = status.PcName;
            OverviewSubtitle.SetResourceReference(TextBlock.ForegroundProperty, "B.TextSecondary");
            ServiceStateText.Text = "服务运行中";
            ServiceDot.SetResourceReference(Shape.FillProperty, "B.Success");
        }
        SidebarPcText.Text = $"端口 {_host.Settings.Port}";

        // 隐私状态
        var privacyActive = status.Privacy.State == "active";
        PrivacyActionText.Text = privacyActive ? "退出隐私模式" : "隐私模式";
        AutomationProperties.SetName(PrivacyButton, privacyActive ? "退出隐私模式" : "隐私模式");
        PrivacyButton.IsEnabled = status.Privacy.State is "idle" or "active";

        // 待恢复
        var pendingWindows = _host.Desktop.PendingRestoreCount;
        // R5：亮度待恢复状态直接取本次状态快照里的值（后台线程已经算好），
        // 不在 UI 线程同步去问 BrightnessService——它与 DDC 写入共用 _gate，
        // 写入期间（含首次读回不符时的 300ms 重读）界面会被卡住。
        var pendingBrightness = status.PendingRestore.Brightness;
        var pendingAudio = status.PendingRestore.Audio;
        var parts = new List<string>();
        if (privacyActive) parts.Add("隐私模式进行中");
        if (pendingWindows > 0) parts.Add($"{pendingWindows} 个窗口待恢复");
        if (pendingBrightness) parts.Add("原始亮度待恢复");
        if (pendingAudio) parts.Add("系统音量待恢复");
        PendingBanner.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PendingTitle.Text = "存在未恢复现场";
        PendingDetail.Text = string.Join(" · ", parts);
        // 侧栏只在确实有待恢复内容时给出查看入口，避免长期占用版面
        SidebarPendingButton.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RestoreBrightnessButton.IsEnabled = pendingBrightness;

        // 系统音量
        ApplyAudio(status.Audio);

        // 显示器
        ApplyMonitors(status.Monitors, snapshotEpoch);

        // 已授权手机
        var devices = _host.Devices.GetAll();
        var signature = string.Join("|", devices.Select(d => d.DeviceId + ":" + d.DeviceName));
        var devicesChanged = signature != _devicesSignature;
        _devicesSignature = signature;
        DevicesTitle.Text = $"已授权手机（{devices.Count}）";
        OverviewDevicesTitle.Text = $"已授权手机（{devices.Count}）";
        OverviewDevicesText.Text = devices.Count == 0
            ? "还没有已授权的手机"
            : string.Join("、", devices.Take(2).Select(d => d.DeviceName)) +
              (devices.Count > 2 ? " 等" : "");
        NoDeviceText.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (devicesChanged || DevicesPanel.Children.Count != devices.Count)
        {
            DevicesPanel.Children.Clear();
            foreach (var d in devices) DevicesPanel.Children.Add(BuildDeviceRow(d));
        }

        if (string.IsNullOrEmpty(PairFingerprintText.Text))
            PairFingerprintText.Text = "证书指纹 " + ShortFingerprint(_host.Certs.FingerprintHex);
    }

    /// <summary>提示行按需显示：没有要说明的内容时整行收起，不留在版面上占位。</summary>
    private static void SetHint(TextBlock target, string? text)
    {
        target.Text = text ?? "";
        target.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ============ 显示器 ============

    private void ApplyMonitors(IReadOnlyList<MonitorDto> monitors, long snapshotEpoch)
    {
        // 概览紧凑行
        var seen = new HashSet<string>();
        foreach (var m in monitors)
        {
            seen.Add(m.Id);
            if (!_overviewRows.TryGetValue(m.Id, out var row))
            {
                row = BuildOverviewRow(m);
                _overviewRows[m.Id] = row;
                OverviewMonitorsPanel.Children.Add(row.Root);
            }
            // 概览百分比与滑块共用同一条可信性判断：详情行还没建好时（首次渲染）按可回写处理
            var echoAllowed = true;
            if (_monitorRows.TryGetValue(m.Id, out var full)) echoAllowed = CanEcho(full, snapshotEpoch);
            UpdateOverviewRow(row, m, echoAllowed);
        }
        foreach (var id in _overviewRows.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            var row = _overviewRows[id];
            _overviewRows.Remove(id);
            OverviewMonitorsPanel.Children.Remove(row.Root);
        }
        OverviewNoMonitorText.Visibility = monitors.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // 显示器页完整行
        var seenFull = new HashSet<string>();
        foreach (var m in monitors)
        {
            seenFull.Add(m.Id);
            if (!_monitorRows.TryGetValue(m.Id, out var row))
            {
                row = BuildMonitorRow(m);
                _monitorRows[m.Id] = row;
                MonitorsPanel.Children.Add(row.Root);
            }
            UpdateMonitorRow(row, m, snapshotEpoch);
        }
        foreach (var id in _monitorRows.Keys.Where(id => !seenFull.Contains(id)).ToList())
        {
            var row = _monitorRows[id];
            _monitorRows.Remove(id);
            MonitorsPanel.Children.Remove(row.Root);
        }
        NoMonitorText.Visibility = monitors.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private OverviewRow BuildOverviewRow(MonitorDto m)
    {
        var root = new Border
        {
            Padding = new Thickness(0, 7, 0, 7),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        root.SetResourceReference(Border.BorderBrushProperty, "B.Separator");
        root.MouseLeftButtonUp += (_, _) => Navigate(Page.Monitors);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel();
        var name = new TextBlock
        {
            Text = m.Name + (m.Primary ? "（主屏）" : ""),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
        var channel = new TextBlock { FontSize = 11, Margin = new Thickness(0, 2, 0, 0) };
        channel.SetResourceReference(TextBlock.ForegroundProperty, "B.TextTertiary");
        info.Children.Add(name);
        info.Children.Add(channel);

        var value = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 48,
            TextAlignment = TextAlignment.Right,
        };
        value.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
        Grid.SetColumn(value, 1);

        grid.Children.Add(info);
        grid.Children.Add(value);
        root.Child = grid;

        return new OverviewRow
        {
            MonitorId = m.Id,
            Root = root,
            NameText = name, ChannelText = channel, ValueText = value,
        };
    }

    private static void UpdateOverviewRow(OverviewRow row, MonitorDto m, bool echoValue)
    {
        row.NameText.Text = m.Name + (m.Primary ? "（主屏）" : "");
        row.ChannelText.Text = ChannelLabel(m.Brightness);
        if (echoValue)
            row.ValueText.Text = m.Brightness.Current is { } v ? $"{v}%" : "--";
    }

    private static string ChannelLabel(BrightnessDto b) => b.Supported
        ? b.Method switch
        {
            "ddc" => "硬件亮度 · DDC/CI",
            "wmi" => "硬件亮度 · WMI",
            _ => "硬件亮度",
        }
        : b.Method == "software" ? "软件调暗（覆盖层，非硬件亮度）" : "不支持硬件亮度";

    private MonitorRow BuildMonitorRow(MonitorDto m)
    {
        var card = new Border { Style = FindStyle("CardTight"), Margin = new Thickness(0, 0, 0, 8) };
        var panel = new StackPanel();

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
        var name = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        name.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.SetResourceReference(Border.BackgroundProperty, "B.SurfaceSunken");
        var badgeText = new TextBlock { FontSize = 10.5 };
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, "B.TextSecondary");
        badge.Child = badgeText;
        nameRow.Children.Add(name);
        nameRow.Children.Add(badge);

        var hint = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "B.TextTertiary");

        var info = new StackPanel();
        info.Children.Add(nameRow);
        info.Children.Add(hint);

        var value = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            MinWidth = 52,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
        };
        value.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
        Grid.SetColumn(value, 1);
        head.Children.Add(info);
        head.Children.Add(value);

        var slider = new Slider
        {
            Style = FindStyle("DeskSlider"),
            Margin = new Thickness(0, 10, 0, 0),
            Minimum = m.Brightness.Min,
            Maximum = m.Brightness.Max,
            Value = m.Brightness.Current ?? m.Brightness.Min,
        };
        var sliderHost = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        sliderHost.Children.Add(slider);

        panel.Children.Add(head);
        panel.Children.Add(sliderHost);
        card.Child = panel;

        var row = new MonitorRow
        {
            MonitorId = m.Id,
            Root = card,
            NameText = name,
            BadgeText = badgeText,
            HintText = hint,
            ValueText = value,
            Slider = slider,
            SliderHost = sliderHost,
            LastApplied = m.Brightness.Current ?? m.Brightness.Min,
        };

        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            Commit(row);
        };
        slider.ValueChanged += (_, _) =>
        {
            value.Text = $"{(int)slider.Value}%";
            // 程序化同步（刷新回写）不触发写入
            if (row.Syncing) return;
            // 拖动中：松手后由 DragCompleted 统一提交
            if (row.Dragging) return;

            var drifting = System.Math.Abs(slider.Value - row.LastApplied) > 0.01;
            if (!drifting && !row.CommitPending)
            {
                // 用户退回已确认值且没有在途写入：本行回到「无本地意图」
                row.PendingChange = false;
                // 代次已被本次往返抬高，在飞快照会被判过期丢弃 → 必须补一次刷新，
                // 否则手机端此刻的真实亮度不会反映到这一行。
                RefreshLive();
                return;
            }

            // 用户改动（轨道点击/滚轮/键盘/无障碍 RangeValue）先声明本地意图：
            // 在它落地前，任何在途刷新都不得回写滑块与文本（R1）。
            row.PendingChange = true;
            row.StateEpoch = ++_brightnessEpoch;
            debounce.Stop();
            debounce.Start();
        };
        // R6：松手只保留 DragCompleted 一个提交入口。原先 PreviewMouseLeftButtonUp 早于
        // DragCompleted 触发，一次松手会连写两次 DDC；轨道点击（DeskSlider 设了
        // IsMoveToPointEnabled）走去抖提交，键盘走 PreviewKeyUp。
        slider.PreviewKeyUp += (_, _) => { debounce.Stop(); Commit(row); };
        slider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) =>
        {
            row.Dragging = true;
            SetHint(row.HintText, "正在调节…");
        }));
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            row.Dragging = false;
            debounce.Stop();
            Commit(row);
        }));
        return row;
    }

    /// <summary>
    /// 快照能否回写到这一行：拖动中、提交在途、本地改动未落地时一律禁止；
    /// 且快照采集代次必须不早于本行最近一次状态变化（R1 的核心判断）。
    /// </summary>
    private static bool CanEcho(MonitorRow row, long snapshotEpoch) =>
        !row.Dragging && !row.CommitPending && !row.PendingChange && snapshotEpoch >= row.StateEpoch;

    private void UpdateMonitorRow(MonitorRow row, MonitorDto m, long snapshotEpoch)
    {
        row.NameText.Text = m.Name + (m.Primary ? "（主屏）" : "");
        row.BadgeText.Text = ChannelLabel(m.Brightness);
        var supported = m.Brightness.Supported || m.Brightness.Method == "software";
        row.Slider.IsEnabled = supported;
        row.Slider.Minimum = m.Brightness.Min;
        row.Slider.Maximum = m.Brightness.Max;

        if (!supported)
        {
            row.Slider.Visibility = Visibility.Collapsed;
            row.ValueText.Text = "--";
            SetHint(row.HintText, "不支持硬件调暗");
            return;
        }

        row.Slider.Visibility = Visibility.Visible;
        var current = m.Brightness.Current ?? m.Brightness.Min;

        if (!CanEcho(row, snapshotEpoch))
        {
            // 过期快照：采集发生在提交落地之前，带着旧值。回写会把刚确认的新值打回旧值，
            // 这正是「拖到 50% 后滑块仍显示旧值、切页才恢复」的根因。
            if (!row.Dragging && !row.CommitPending && !row.PendingChange &&
                System.Math.Abs(current - row.LastApplied) > 0.01)
                Log.Info($"丢弃过期亮度快照：{m.Name} 快照 {current}%（刷新 seq {snapshotEpoch}）早于本行 seq {row.StateEpoch}");
            return;
        }

        row.ValueText.Text = m.Brightness.Current is { } v ? $"{v}%" : "--";
        SetHint(row.HintText, m.Brightness.Method == "software" ? "软件调暗 · 覆盖层" : null);
        if (System.Math.Abs(current - row.LastApplied) > 0.01)
        {
            row.LastApplied = current;
            row.Syncing = true;
            try { row.Slider.Value = current; }
            finally { row.Syncing = false; }
        }
    }

    private void Commit(MonitorRow row)
    {
        var value = (int)row.Slider.Value;

        // 已在途且目标相同 → 不重复写硬件（一次松手两次提交的旧问题由此兜底）
        if (row.CommitPending && System.Math.Abs(value - row.PendingValue) <= 0.01) return;
        // 目标就是已读回确认的实际值 → 硬件无需再写
        if (!row.CommitPending && System.Math.Abs(value - row.LastApplied) <= 0.01)
        {
            row.PendingChange = false;
            return;
        }

        row.PendingChange = true;
        row.CommitPending = true;
        row.PendingValue = value;
        row.StateEpoch = ++_brightnessEpoch;
        row.PendingSeq = ++_commitSeq;
        var seq = row.PendingSeq;
        Log.Info($"亮度提交开始：{row.MonitorId} → {value}%（seq {seq}）");
        SetHint(row.HintText, "正在写入…");

        var monitorId = row.MonitorId;
        Task.Run(() =>
        {
            try { return _host.Brightness.Set(monitorId, value); }
            catch (Exception ex) { Log.Warn("设置亮度失败: " + ex.Message); return null; }
        }).ContinueWith(t =>
        {
            // 提交期间用户可能又改了目标：只有最后一次提交的结论才允许改写本行状态。
            // 必须用独立的提交序号：StateEpoch 会被「用户改值后又改回在途目标」抬高，
            // 若继续拿它比对，那次提交永远等不到 isLatest=true，
            // CommitPending/PendingChange 永不清除 → CanEcho 永久 false、该行冻结。
            var isLatest = row.PendingSeq == seq;
            if (isLatest)
            {
                row.CommitPending = false;
                row.StateEpoch = ++_brightnessEpoch;
                // 滑块仍停在本次目标上才解除本地意图；否则保留，等去抖提交把新目标落地
                if (System.Math.Abs(row.Slider.Value - value) <= 0.01) row.PendingChange = false;
            }

            if (t.Result is { } result)
            {
                var (ok, text) = DescribeBrightness($"亮度 {value}%", result);
                // 过期提交的全局反馈会覆盖更新的文案，只让最后一次提交弹反馈
                if (isLatest) ShowFeedback(text, !ok);
                if (isLatest) SetHint(row.HintText, ok ? "已写入并读回确认" : "未读回确认，详见提示");

                // R2：只有「写入成功且读回确认」的项才带 Current（Current 为钳制后目标值，非硬件读回）；
                // 失败/未确认一律不写 LastApplied，
                // 交给随后那次刷新用真实读回值纠正滑块，绝不拿目标值冒充已生效。
                var confirmed = result.Results.FirstOrDefault(x => x.Id == monitorId)?.Current;
                if (!isLatest)
                    Log.Info($"亮度提交结果已过期：{monitorId} 目标 {value}%（seq {seq} < 当前 {row.PendingSeq}），不回写 UI");
                else if (confirmed is { } actual)
                {
                    row.LastApplied = actual;
                    row.ValueText.Text = $"{actual}%";
                    // Current 由 BrightnessService.Apply 返回的是「钳制后的目标值」（BrightnessService.cs:492），
                    // 不是硬件读回值；读回一致性由 TryWriteBrightness 的容差保证
                    // （MonitorService.ReadbackTolerance = 2，当前位于 MonitorService.cs:750）。
                    Log.Info($"亮度提交确认：{monitorId} 目标 {value}%，已读回确认（上报值 {actual}%，容差 ±2）（seq {seq}）");
                }
                else
                    Log.Info($"亮度提交未确认：{monitorId} 目标 {value}%，刷新后用读回值纠正 UI（seq {seq}）");
            }
            else
            {
                if (isLatest)
                {
                    SetHint(row.HintText, "写入失败");
                    ShowFeedback("亮度写入失败：无法与电脑端完成写入。", true);
                }
                Log.Info($"亮度提交失败：{monitorId} 目标 {value}%（seq {seq}）");
            }
            RefreshLive();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // ============ 设备 ============

    private UIElement BuildDeviceRow(AuthorizedDevice d)
    {
        var row = new Grid { Margin = new Thickness(0, 7, 0, 7) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel();
        var name = new TextBlock { Text = d.DeviceName, FontSize = 13, FontWeight = FontWeights.SemiBold };
        name.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
        var meta = new TextBlock
        {
            Text = $"配对于 {d.PairedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}",
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "B.TextTertiary");
        info.Children.Add(name);
        info.Children.Add(meta);
        Grid.SetColumn(info, 0);
        row.Children.Add(info);

        var revoke = new Button
        {
            Content = "撤销",
            Style = FindStyle("SecondaryButton"),
            Padding = new Thickness(10, 5, 10, 5),
            VerticalAlignment = VerticalAlignment.Center,
        };
        revoke.SetResourceReference(Control.ForegroundProperty, "B.Danger");
        var deviceId = d.DeviceId;
        revoke.Click += (_, _) =>
        {
            if (MessageBox.Show(this,
                    $"撤销「{d.DeviceName}」后，它将无法再控制这台电脑。其他手机的授权不受影响。确定？",
                    "撤销设备", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _host.Devices.Revoke(deviceId);
                ShowFeedback($"已撤销「{d.DeviceName}」的授权。", true);
                RefreshLive();
            }
        };
        Grid.SetColumn(revoke, 1);
        row.Children.Add(revoke);
        return row;
    }

    // ============ 导航 ============

    private void Navigate(Page page)
    {
        _activePage = page;
        OverviewPage.Visibility = page == Page.Overview ? Visibility.Visible : Visibility.Collapsed;
        MonitorsPage.Visibility = page == Page.Monitors ? Visibility.Visible : Visibility.Collapsed;
        DevicesPage.Visibility = page == Page.Devices ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == Page.Settings ? Visibility.Visible : Visibility.Collapsed;

        NavOverview.Tag = page == Page.Overview ? "active" : null;
        NavMonitors.Tag = page == Page.Monitors ? "active" : null;
        NavDevices.Tag = page == Page.Devices ? "active" : null;
        NavSettings.Tag = page == Page.Settings ? "active" : null;

        // 页面切换后回到顶部：避免从滚动过的设置页切回概览时标题被裁掉
        ContentScroll.ScrollToTop();

        if (page == Page.Devices) EnsurePairingOffer();
        else _pairingTimer.Stop();

        if (page == Page.Settings) RefreshAll();
        else RefreshLive();
    }

    private void OnNavOverview(object sender, RoutedEventArgs e) => Navigate(Page.Overview);
    private void OnNavMonitors(object sender, RoutedEventArgs e) => Navigate(Page.Monitors);
    private void OnNavDevices(object sender, RoutedEventArgs e) => Navigate(Page.Devices);
    private void OnNavSettings(object sender, RoutedEventArgs e) => Navigate(Page.Settings);

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Control))
        {
            switch (e.Key)
            {
                case Key.D1: Navigate(Page.Overview); e.Handled = true; return;
                case Key.D2: Navigate(Page.Monitors); e.Handled = true; return;
                case Key.D3: Navigate(Page.Devices); e.Handled = true; return;
                case Key.D4: Navigate(Page.Settings); e.Handled = true; return;
            }
        }
        if (e.Key == Key.F5)
        {
            RefreshAll();
            e.Handled = true;
        }
    }

    // ============ 配对二维码 ============

    private void EnsurePairingOffer()
    {
        if (_pairingOffer is null || DateTime.Now >= _pairingExpiresAt) GeneratePairingOffer();
    }

    private void GeneratePairingOffer()
    {
        try
        {
            if (!_host.TryCreatePairingOffer(out var offer, out var error))
            {
                _pairingOffer = null;
                _pairingTimer.Stop();
                QrImage.Source = null;
                QrImage.Opacity = 0;
                PairCodeText.Text = "------";
                PairCountdownText.Text = error!;
                if (TryFindResource("B.Danger") is System.Windows.Media.Brush danger)
                    PairCountdownText.Foreground = danger;
                return;
            }
            _pairingOffer = offer;
            PairCountdownText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            _pairingExpiresAt = _pairingOffer.ExpiresAtUtc.ToLocalTime();
            QrImage.Source = QrRenderer.Render(_pairingOffer.QrText);
            QrImage.Opacity = 1;
            PairCodeText.Text = _pairingOffer.NumericCode;
            PairFingerprintText.Text = "证书指纹 " + ShortFingerprint(_host.Certs.FingerprintHex);
            UpdatePairingCountdown();
            _pairingTimer.Start();
        }
        catch (Exception ex)
        {
            Log.Error("生成配对二维码失败", ex);
            PairCountdownText.Text = "生成二维码失败：" + ex.Message;
            QrImage.Opacity = 0.2;
        }
    }

    private void UpdatePairingCountdown()
    {
        if (_pairingOffer is null) return;
        var left = _pairingExpiresAt - DateTime.Now;
        if (left <= TimeSpan.Zero)
        {
            _pairingTimer.Stop();
            QrImage.Opacity = 0.25;
            PairCountdownText.Text = "二维码已过期，请点击「刷新二维码」";
            return;
        }
        QrImage.Opacity = 1;
        PairCountdownText.Text = $"有效期剩余 {left.Minutes:0} 分 {left.Seconds:00} 秒";
    }

    private void MarkPairingStale()
    {
        _pairingTimer.Stop();
        _pairingOffer = null;
        QrImage.Opacity = 0.25;
        PairCountdownText.Text = "配对信息已更新，请刷新二维码";
    }

    private void OnRefreshPairing(object sender, RoutedEventArgs e) => GeneratePairingOffer();

    private void OnPairNew(object sender, RoutedEventArgs e)
    {
        Navigate(Page.Devices);
        GeneratePairingOffer();
    }

    private void OnOpenPairingWindow(object sender, RoutedEventArgs e)
    {
        (Application.Current as App)?.ShowPairingWindow();
        _pairingTimer.Stop();
        _pairingOffer = null;
        QrImage.Opacity = 0.25;
        PairCountdownText.Text = "二维码已在独立窗口显示";
    }

    // ============ 快捷操作 ============

    private void OnShowDesktop(object sender, RoutedEventArgs e)
        => RunAction("显示桌面", () => DescribeDesktop("显示桌面", _host.DesktopAction("show")));

    private void OnRestoreWindows(object sender, RoutedEventArgs e)
        => RunAction("恢复窗口", () => DescribeDesktop("恢复窗口", _host.DesktopAction("restore")));

    private void OnMinBrightness(object sender, RoutedEventArgs e)
        => RunAction("最低亮度", () => DescribeBrightness("最低亮度", _host.Brightness.SetMinimum()));

    private void OnRestoreBrightness(object sender, RoutedEventArgs e)
        => RunAction("恢复亮度", () => DescribeBrightness("恢复亮度", _host.Brightness.RestoreOriginal()));

    private void OnPrivacyToggle(object sender, RoutedEventArgs e)
        => RunAction("隐私模式", TogglePrivacy);

    private void OnRestoreScene(object sender, RoutedEventArgs e)
        => RunAction("恢复全部现场", RestoreScene);

    private void OnRestoreSceneTile(object sender, RoutedEventArgs e)
        => RunAction("恢复全部现场", RestoreScene);

    private (bool ok, string text) TogglePrivacy()
    {
        if (_host.Privacy.State == DeskTap.Core.Privacy.PrivacyState.Active)
            return DescribePrivacyExit(_host.Privacy.Exit());
        if (_host.Privacy.State != DeskTap.Core.Privacy.PrivacyState.Idle)
            return (false, "隐私模式正在切换，请稍候。");
        return DescribePrivacyEnter(_host.Privacy.Enter());
    }

    private static (bool ok, string text) DescribeDesktop(string label, DeskTap.Core.Desktop.DesktopActionResult r)
    {
        return r.Outcome switch
        {
            OperationOutcomes.Success => (true, $"{label}：已完成"),
            OperationOutcomes.NoOp => (true, r.Action == "restore"
                ? "恢复窗口：没有待恢复的窗口"
                : "显示桌面：没有可最小化的窗口"),
            OperationOutcomes.PartialSuccess => (false,
                $"{label}：部分完成，仍有 {r.Pending} 个窗口未处理（记录已保留，可重试）"),
            _ => (false, $"{label}失败：{r.Error ?? "电脑端执行未成功"}"),
        };
    }

    private static (bool ok, string text) DescribeBrightness(string label, BrightnessBatchResult r)
    {
        if (r.Results.Count == 0)
            return (true, $"{label}：无需操作（没有可调节的显示器，或目标状态已满足）");
        var failures = r.Results.Where(x => !x.Success).ToList();
        var unverified = r.Results.Where(x => x.Success && !x.Verified).ToList();
        return r.Outcome switch
        {
            OperationOutcomes.Success => (true, $"{label}：已完成并读回确认（{r.Results.Count} 台显示器）"),
            OperationOutcomes.NoOp => (true, $"{label}：无需操作（目标状态已满足）"),
            OperationOutcomes.PartialSuccess => (false,
                $"{label}：部分完成" +
                (failures.Count > 0 ? $"；失败 {failures.Count} 台（{failures[0].Name}: {failures[0].Message ?? "未知原因"}）" : "") +
                (unverified.Count > 0 ? $"；{unverified.Count} 台已下发但未能读回确认" : "") +
                "。未确认项不视为成功，记录已保留可重试。"),
            _ => (false, $"{label}失败：" +
                        (failures.FirstOrDefault()?.Message ?? "电脑端未能完成写入") + "（未恢复记录已保留）"),
        };
    }

    private static (bool ok, string text) DescribePrivacyEnter(DeskTap.Core.Privacy.PrivacyEnterResult r)
    {
        return r.Outcome switch
        {
            OperationOutcomes.Success => (true, "隐私模式已开启：窗口已隐藏，显示器已调暗" +
                (r.Audio is { Success: true, Verified: true } ? "，系统音频已静音" : "") + "。"),
            OperationOutcomes.PartialSuccess => (false,
                "隐私模式已开启，但部分项目未确认：" +
                string.Join("；", r.Results.Where(x => !x.Success)
                    .Select(x => $"{x.Name}：{x.Message ?? "调暗失败"}").Take(3)) +
                (r.DesktopFullyHidden ? "" : "；仍有窗口未被隐藏") +
                (r.Audio is { Success: false } ? $"；系统音频：{r.Audio.Message ?? "静音失败"}" : "") +
                (r.Audio is { Success: true, Verified: false } ? "；系统音频已下发但未读回确认" : "") +
                "。可点击「恢复现场」恢复。"),
            _ => (false, "隐私模式未能开启：" +
                         (r.Results.FirstOrDefault(x => !x.Success)?.Message ?? "桌面或亮度操作未成功")),
        };
    }

    private static (bool ok, string text) DescribePrivacyExit(DeskTap.Core.Privacy.PrivacyExitResult r)
    {
        var failed = r.Results.Where(x => !x.Success).ToList();
        return r.Outcome switch
        {
            OperationOutcomes.Success => (true, "已退出隐私模式：窗口、亮度与系统音频已恢复。"),
            OperationOutcomes.NoOp => (true, "隐私模式未开启"),
            OperationOutcomes.PartialSuccess => (false,
                "部分恢复未完成：" +
                (r.WindowsPending > 0 ? $"{r.WindowsPending} 个窗口待恢复；" : "") +
                (failed.Count > 0 ? string.Join("；", failed.Select(x => $"{x.Name}: {x.Message ?? "恢复失败"}").Take(3)) : "") +
                (r.Audio is { Success: false } ? $"系统音频: {r.Audio.Message ?? "恢复失败"}" : "") +
                (r.Audio is { Success: true, Verified: false } ? "系统音频已下发但未读回确认" : "") +
                "。记录已保留，可再次点击「恢复现场」。"),
            _ => (false, "退出隐私模式未完成：" +
                         (failed.FirstOrDefault()?.Message ?? r.Audio?.Message ?? "窗口、亮度或音量恢复失败") +
                         "（记录已保留，可重试）"),
        };
    }

    private (bool ok, string text) RestoreScene()
    {
        var acted = false;
        var problems = new List<string>();

        var exit = _host.Privacy.Exit();
        if (exit.Outcome != OperationOutcomes.NoOp) acted = true;
        problems.AddRange(exit.Results.Where(x => !x.Success)
            .Select(x => $"{x.Name}: {x.Message ?? "亮度恢复失败"}"));

        var brightness = _host.Brightness.RestoreOriginal();
        if (brightness.Results.Count > 0) acted = true;
        problems.AddRange(brightness.Results.Where(x => !x.Success)
            .Select(x => $"{x.Name}: {x.Message ?? "亮度恢复失败"}"));

        var audio = _host.Audio.RestoreOriginal();
        if (audio.Outcome != OperationOutcomes.NoOp || audio.RestoreAvailable) acted = true;
        if (!audio.Success || !audio.Verified)
            problems.Add("系统音量: " + (audio.Message ?? "原始音量/静音未能确认恢复"));

        var desktop = _host.Desktop.Restore();
        if (desktop.Outcome != OperationOutcomes.NoOp) acted = true;

        if (_host.Privacy.State == DeskTap.Core.Privacy.PrivacyState.Active)
            problems.Add("隐私模式仍未退出");
        var stillPending = _host.Desktop.PendingRestoreCount;
        if (stillPending > 0)
            problems.Add($"{stillPending} 个窗口仍待恢复");
        if (_host.Brightness.IsRestoreAvailable())
            problems.Add("仍有原始亮度记录未恢复，可单独点击「恢复亮度」重试");
        if (_host.Audio.IsRestoreAvailable)
            problems.Add("仍有系统音量记录未恢复，可单独点击「恢复音量」重试");

        if (problems.Count == 0)
            return (true, acted ? "已恢复全部现场" : "无需恢复：现场已处于正常状态");
        return (false, "以下内容未能完全恢复（记录已保留，可重试）：" + string.Join("；", problems.Distinct()));
    }

    private void RunAction(string label, Func<(bool ok, string text)> action)
    {
        Task.Run(() =>
        {
            try { return action(); }
            catch (Exception ex)
            {
                Log.Error($"{label}失败", ex);
                return (false, $"{label}失败：{ex.Message}");
            }
        }).ContinueWith(t =>
        {
            var (ok, text) = t.Result;
            ShowFeedback(text, !ok);
            RefreshLive();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ShowFeedback(string text, bool warning)
    {
        ActionFeedbackText.Text = text;
        ActionFeedbackText.Visibility = Visibility.Visible;
        ActionFeedbackText.SetResourceReference(TextBlock.ForegroundProperty,
            warning ? "B.Warning" : "B.TextSecondary");
        MonitorsFeedbackText.Text = text;
        MonitorsFeedbackText.Visibility = Visibility.Visible;
        MonitorsFeedbackText.SetResourceReference(TextBlock.ForegroundProperty,
            warning ? "B.Warning" : "B.TextSecondary");
    }

    private void OnShowPendingStatus(object sender, RoutedEventArgs e)
    {
        Navigate(Page.Overview);
        var windows = _host.Desktop.PendingRestoreCount;
        var brightness = _host.Brightness.IsRestoreAvailable();
        var audio = _host.Audio.IsRestoreAvailable;
        var privacy = _host.Privacy.State == DeskTap.Core.Privacy.PrivacyState.Active;
        var titles = _host.Desktop.PendingWindowTitles.Take(5).ToList();
        if (windows == 0 && !brightness && !audio && !privacy)
        {
            ShowFeedback("没有待恢复记录", false);
            return;
        }
        var text = $"隐私模式：{(privacy ? "进行中" : "未开启")}；待恢复窗口：{windows} 个；" +
                   $"原始亮度：{(brightness ? "待恢复" : "无")}；系统音量：{(audio ? "待恢复" : "无")}。" +
                   (titles.Count > 0 ? " 窗口：" + string.Join("、", titles) : "");
        ShowFeedback(text, true);
    }

    // ============ 设置 ============

    private void OnThemeChecked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || _suppressTheme) return;
        if (sender is not RadioButton { IsChecked: true } radio) return;
        var mode = radio == ThemeLight ? "light" : radio == ThemeDark ? "dark" : "system";
        _host.Settings.Update(s => s.ThemeMode = mode, AppData.Root);
        ThemeManager.Apply(mode);
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        AutoStart.Set(AutoStartCheck.IsChecked == true);
    }

    private void OnSoftwareDimChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var enabled = SoftwareDimCheck.IsChecked == true;
        _host.Settings.Update(s => s.SoftwareDimEnabled = enabled, AppData.Root);
        if (!enabled) _host.Dim.ClearAll();
        ShowFeedback(enabled ? "已启用软件调暗降级" : "已关闭软件调暗降级", false);
        RefreshLive();
    }

    private void OnPrivacyMuteAudioChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var enabled = PrivacyMuteAudioCheck.IsChecked == true;
        _host.Settings.Update(s => s.PrivacyMuteAudio = enabled, AppData.Root);
        ShowFeedback(enabled ? "已启用隐私联动静音" : "已关闭隐私联动静音", false);
        RefreshLive();
    }

    private void OnPortChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        if (!int.TryParse(PortBox.Text, out var port) || port is < 1024 or > 65535)
        {
            PortBox.Text = _host.Settings.Port.ToString();
            return;
        }
        if (port == _host.Settings.Port) return;
        _host.Settings.Update(s => s.Port = port, AppData.Root);
        MessageBox.Show(this,
            $"端口已保存为 {port}。重启 DeskTap 后生效。\n\n" +
            "若使用非默认端口，请以管理员身份重跑安装脚本更新防火墙放行：\n" +
            $"  install-windows.ps1 -Port {port}\n" +
            "（否则手机将无法连接新端口）", "端口修改",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnPortKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnPortChanged(sender, e);
    }

    /// <summary>
    /// 设备名称（多电脑场景区分用）。只改显示名称：
    /// 设备 ID / 配对凭据 / 待恢复亮度与窗口记录都不受影响，手机端已配对的电脑无需重新配对。
    /// </summary>
    private void OnDeviceNameChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var name = DeviceNameBox.Text.Trim();
        if (name.Length > 30) name = name[..30];
        if (string.Equals(name, _host.Settings.DeviceName, StringComparison.Ordinal)) return;
        _host.Settings.Update(s => s.DeviceName = name, AppData.Root);
        ShowFeedback("设备名称已更新", false);
        RefreshLive();
    }

    private void OnDeviceNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnDeviceNameChanged(sender, e);
    }

    private void OnDeviceNameTextChanged(object sender, TextChangedEventArgs e) => UpdateDeviceNamePlaceholder();

    private void UpdateDeviceNamePlaceholder()
    {
        DeviceNamePlaceholder.Visibility = string.IsNullOrEmpty(DeviceNameBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // ============ 工具 ============

    private Style FindStyle(string key) => (Style)FindResource(key);

    private static string ShortFingerprint(string hex) =>
        hex.Length > 20 ? $"{hex[..8]}…{hex[^8..]}" : hex;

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
}

/// <summary>开机自启（HKCU Run，无需管理员）。</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DeskTap";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"", RegistryValueKind.String);
        else
            key.DeleteValue(ValueName, false);
    }
}
