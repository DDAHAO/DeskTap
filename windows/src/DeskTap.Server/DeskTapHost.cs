using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using DeskTap.Core.Audio;
using DeskTap.Core.Brightness;
using DeskTap.Core.Dim;
using DeskTap.Core.Desktop;
using DeskTap.Core.Logging;
using DeskTap.Core.Monitors;
using DeskTap.Core.Privacy;
using DeskTap.Core.Settings;
using DeskTap.Server.Auth;
using DeskTap.Server.Certs;
using DeskTap.Server.Discovery;
using DeskTap.Server.HttpApi;
using DeskTap.Server.Infra;
using DeskTap.Server.Pairing;

namespace DeskTap.Server;

/// <summary>
/// DeskTap PC 端总宿主：组合核心能力与局域网服务，供 API 层与托盘 UI 共用。
/// </summary>
public sealed class DeskTapHost : IDisposable
{
    public AppSettings Settings { get; }
    public MachineIdentity Identity { get; }
    public CertificateProvider Certs { get; }
    public DeviceStore Devices { get; }
    public AuthService Auth { get; }
    public PairingService Pairing { get; }
    public MonitorService Monitors { get; }
    public ShellDesktopService Desktop { get; }
    public SoftwareDimManager Dim { get; }
    public JsonSnapshotStore Snapshots { get; }
    public BrightnessService Brightness { get; }
    public AudioService Audio { get; }
    public PrivacyStateMachine Privacy { get; }
    public MdnsResponder Mdns { get; }

    private ApiServer? _api;
    private DisplayChangeWindow? _displayWatch;
    private bool _started;
    private readonly Func<IReadOnlyList<LanInterfaceSnapshot>> _networkSnapshot;

    /// <summary>局域网服务启动失败的完整原因（null = 启动成功）。UI 据此显示错误状态（P1-07）。</summary>
    public string? StartError { get; private set; }

    /// <summary>
    /// 对外显示的设备名称：用户自定义优先，未设置时用电脑主机名。
    /// 身份永远是 <see cref="MachineIdentity.MachineId"/>（与名称/IP 无关），
    /// 改名不会破坏配对、凭据或待恢复记录。
    /// </summary>
    public string DisplayName
    {
        get
        {
            var custom = Settings.DeviceName?.Trim();
            return string.IsNullOrWhiteSpace(custom) ? Identity.MachineName : custom;
        }
    }

    /// <summary>Agent 版本（含构建提交号，供手机侧展示与发布溯源核对）。</summary>
    public static string AgentVersion
    {
        get
        {
            var asm = typeof(DeskTapHost).Assembly;
            var info = asm.GetCustomAttributes<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion;
            return info ?? asm.GetName().Version?.ToString() ?? "unknown";
        }
    }

    public DeskTapHost(IPairingUi pairingUi,
        Func<IReadOnlyList<LanInterfaceSnapshot>>? networkSnapshot = null)
    {
        // 快照来源可注入：单测用构造网卡覆盖「TUN 抢走地址」等本机难以复现的场景
        _networkSnapshot = networkSnapshot ?? LanNetworkSnapshot.Capture;
        Infra.AppData.Ensure();
        Settings = AppSettings.Load(Infra.AppData.Root);
        Identity = MachineIdentity.LoadOrCreate(Infra.AppData.Root);
        Certs = new CertificateProvider();
        Devices = new DeviceStore();
        Auth = new AuthService(Devices);
        Pairing = new PairingService(Certs, Devices, Identity.MachineId, Identity.MachineName,
            pairingUi, () => Settings.Port, nameAccessor: () => DisplayName);
        Monitors = new MonitorService(Infra.AppData.Root);
        // 窗口所有权记录必须落盘：Agent 重启后 /desktop restore 与托盘「恢复窗口」仍需可用（B-01）
        Desktop = new ShellDesktopService(Infra.AppData.Root);
        Dim = new SoftwareDimManager(Monitors);
        // 亮度与隐私共用同一个快照存储实例（两个实例竞争同一文件会导致互相覆盖）
        Snapshots = new JsonSnapshotStore(Infra.AppData.Root);
        // 系统音量：真实 Core Audio 后端 + 独立恢复记录（单一文件、单一实例）
        Audio = new AudioService(new CoreAudioBackend(), new JsonAudioRecoveryStore(Infra.AppData.Root));
        // 隐私进行中禁止最低亮度另立快照（防止把已调暗值当作原始值，N-07 同源风险）
        Brightness = new BrightnessService(Monitors, Snapshots, Dim, Settings,
            () => Privacy?.State != PrivacyState.Idle);
        Privacy = new PrivacyStateMachine(Monitors, Desktop, Snapshots, Dim, Settings, Infra.AppData.Root, Audio);
        Mdns = new MdnsResponder(Identity.MachineId, Identity.MachineName,
            () => Certs.FingerprintHex, () => Settings.Port);

        // 状态变化 → 广播
    }

    /// <summary>启动全部服务（幂等）。</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;

        Log.Init(Infra.AppData.LogsDir);
        Log.Info($"DeskTap 启动（machineId={Identity.MachineId[..8]}…, port={Settings.Port}）");

        // 升级迁移：旧版 GDI 派生的显示器 ID → 稳定硬件签名 ID（否则待恢复亮度记录会变孤儿）
        try
        {
            Core.State.StateMigration.MigrateMonitorIds(Infra.AppData.Root, Monitors.ResolveLegacyMonitorId);
        }
        catch (Exception ex)
        {
            Log.Error("显示器 ID 迁移失败（待恢复记录可能仍指向旧 ID）", ex);
        }

        // 崩溃自愈：上次异常退出时恢复亮度与窗口
        try
        {
            if (Privacy.RecoverIfNeeded())
                Log.Info("启动自愈：已恢复隐私模式前的亮度");
        }
        catch (Exception ex)
        {
            Log.Error("启动自愈失败", ex);
        }

        // B-01：窗口所有权跨进程持久化。隐私自愈未覆盖（或无隐私记录）时，
        // 仍按落盘记录恢复上次被 DeskTap 最小化的窗口——不再只依赖内存记录。
        try
        {
            if (Desktop.PendingRestoreCount > 0)
            {
                var r = Desktop.Restore();
                Log.Info($"启动自愈：按持久窗口记录恢复（outcome={r.Outcome}，剩余待恢复 {r.Pending}）");
            }
        }
        catch (Exception ex)
        {
            Log.Error("启动自愈：窗口恢复异常", ex);
        }

        // 音频自愈：即使 privacy-state 已不存在，隐私静音记录仍应被恢复（记录独立落盘）
        try
        {
            if (Audio.HasPrivacyPending)
            {
                var r = Audio.RecoverOnStartup();
                Log.Info($"启动自愈：隐私静音恢复（{r.Outcome}，剩余记录={r.RestoreAvailable}）");
            }
        }
        catch (Exception ex)
        {
            Log.Error("启动自愈：音频恢复异常", ex);
        }

        // 热插拔监听
        _displayWatch = new DisplayChangeWindow(() => Monitors.OnDisplayChange());
        _displayWatch.Start();

        // 局域网服务：启动失败必须如实暴露（P1-07），不得打印“服务就绪”
        try
        {
            _api = new ApiServer(this);
            _api.Start();
            Mdns.Start();
            StartError = null;
            Log.Info("DeskTap 服务就绪");
        }
        catch (Exception ex)
        {
            StartError = ex.Message;
            try { _api?.Dispose(); } catch { }
            _api = null;
            try { Mdns.Dispose(); } catch { }
            Log.Error("DeskTap 局域网服务启动失败", ex);
        }
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        try { Mdns.Dispose(); } catch { }
        try { _api?.Dispose(); } catch { }
        try { _displayWatch?.Dispose(); } catch { }
        Log.Info("DeskTap 已停止");
    }

    // ============ 业务操作（API 与托盘共用）============

    public StatusResponse BuildStatus()
    {
        var monitors = new List<MonitorDto>();
        foreach (var (info, reading) in Brightness.GetStatus())
        {
            monitors.Add(new MonitorDto(
                info.Id, info.Name, info.Internal, info.Primary,
                new BrightnessDto(
                    reading?.Current, info.Min, info.Max, info.Supported,
                    info.Method switch
                    {
                        BrightnessMethod.Ddc => "ddc",
                        BrightnessMethod.Wmi => "wmi",
                        BrightnessMethod.Software => "software",
                        _ => "none",
                    })));
        }

        var audio = Audio.Get();
        var audioDto = new AudioDto(
            audio.EndpointId, audio.EndpointName, audio.Volume,
            audio.Muted ?? false, audio.Available, audio.Verified,
            PendingRestore: Audio.IsRestoreAvailable,
            StoreFault: audio.StoreFault);

        return new StatusResponse(
            DisplayName, Identity.MachineId, 1,
            new PrivacyDto(Privacy.Status.State, Privacy.Status.EnteredAtUtc),
            new PendingRestoreDto(Desktop.PendingRestoreCount, Brightness.IsRestoreAvailable(),
                Audio.IsRestoreAvailable),
            monitors,
            Identity.MachineName, Identity.MachineId, AgentVersion, audioDto);
    }

    public DesktopActionResult DesktopAction(string action) => action switch
    {
        "show" => Desktop.Show(),
        "restore" => Desktop.Restore(),
        "toggle" => Desktop.Toggle(),
        _ => throw new ArgumentOutOfRangeException(nameof(action), "未知桌面指令"),
    };

    /// <summary>音频指令（/audio 与托盘共用）；未知动作/越界音量在 API 层先行校验。</summary>
    public AudioOperationResult AudioAction(string action, int? volume) => action switch
    {
        "get" => Audio.Get(),
        "set" => Audio.SetVolume(volume ?? throw new ArgumentOutOfRangeException(nameof(volume), "缺少音量值")),
        "mute" => Audio.SetMuted(true),
        "unmute" => Audio.SetMuted(false),
        "minimum" => Audio.SetMinimum(),
        "restore" => Audio.RestoreOriginal(),
        _ => throw new ArgumentOutOfRangeException(nameof(action), "未知音频指令"),
    };

    /// <summary>
    /// 生成配对二维码。没有可用局域网地址时抛出 <see cref="PairingAddressException"/>，
    /// 由 UI 提示原因；绝不把环回或 TUN 地址下发给手机。
    /// </summary>
    public PairingOffer CreatePairingOffer()
    {
        if (!TryCreatePairingOffer(out var offer, out var error))
            throw new PairingAddressException(error ?? PairingAddressException.MessageText);
        return offer;
    }

    /// <summary>
    /// 尝试生成配对二维码：<paramref name="error"/> 为可直接展示给用户的原因。
    /// </summary>
    public bool TryCreatePairingOffer([NotNullWhen(true)] out PairingOffer? offer, out string? error)
    {
        var primary = LanAddressSelector.SelectPrimary(_networkSnapshot());
        if (primary is null)
        {
            offer = null;
            error = PairingAddressException.MessageText;
            Log.Warn("配对二维码未生成：未找到可用的局域网 IPv4 地址（可能被代理 TUN 虚拟网卡占用）");
            return false;
        }

        offer = Pairing.CreateOffer(primary.ToString());
        error = null;
        return true;
    }

    public void Dispose()
    {
        Stop();
        try { Desktop.Dispose(); } catch { }
        try { Monitors.Dispose(); } catch { }
        try { Dim.Dispose(); } catch { }
        try { Audio.Dispose(); } catch { }
    }
}
