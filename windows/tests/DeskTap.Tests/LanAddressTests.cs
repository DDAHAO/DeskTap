using System.Net;
using System.Net.NetworkInformation;
using DeskTap.Server;
using DeskTap.Server.Discovery;
using DeskTap.Server.Infra;
using DeskTap.Server.Pairing;

namespace DeskTap.Tests;

/// <summary>
/// 地址选择回归：本机 TUN（Meta 28.0.0.1）排在网卡枚举第一位，
/// 旧实现按「第一个有网关」取值，会把 TUN 地址写进二维码和 mDNS A 记录。
/// 这里全部用构造的网卡快照，不依赖运行测试的机器。
/// </summary>
public class LanAddressSelectorTests
{
    private static LanInterfaceSnapshot Nic(
        string name,
        string description,
        NetworkInterfaceType type,
        string[] addresses,
        string[]? gateways = null,
        int? metric = null,
        OperationalStatus status = OperationalStatus.Up)
        => new()
        {
            Name = name,
            Description = description,
            Type = type,
            Status = status,
            Addresses = addresses.Select(IPAddress.Parse).ToList(),
            Gateways = (gateways ?? Array.Empty<string>()).Select(IPAddress.Parse).ToList(),
            DefaultRouteMetric = metric,
        };

    private static LanInterfaceSnapshot[] RealMachineSnapshot() =>
    [
        Nic("Meta", "Meta Tunnel", NetworkInterfaceType.Tunnel,
            ["28.0.0.1"], ["28.0.0.2"], 0),
        Nic("VMware Network Adapter VMnet1", "VMware Virtual Ethernet Adapter for VMnet1",
            NetworkInterfaceType.Ethernet, ["192.168.33.1"]),
        Nic("VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter for VMnet8",
            NetworkInterfaceType.Ethernet, ["192.168.231.1"]),
        Nic("WLAN", "Realtek RTL8852AE WiFi 6 802.11ax PCIe Adapter",
            NetworkInterfaceType.Wireless80211, ["192.168.0.4"], ["192.168.0.1"], 0),
    ];

    [Fact]
    public void TunFirstInEnumeration_StillSelectsWlan()
    {
        var selected = LanAddressSelector.SelectAll(RealMachineSnapshot());

        Assert.Equal(new[] { IPAddress.Parse("192.168.0.4") }, selected);
    }

    [Fact]
    public void WithoutTun_StillSelectsWlan()
    {
        // 回归：关闭 TUN 后快照里没有 Tunnel 网卡，选择结果必须仍是 WLAN
        var snapshots = RealMachineSnapshot()
            .Where(n => n.Type != NetworkInterfaceType.Tunnel)
            .ToArray();

        Assert.Equal([IPAddress.Parse("192.168.0.4")], LanAddressSelector.SelectAll(snapshots));
    }

    [Fact]
    public void SelectionIsIndependentOfEnumerationOrder()
    {
        var forward = LanAddressSelector.SelectAll(RealMachineSnapshot());
        var reversed = LanAddressSelector.SelectAll(RealMachineSnapshot().Reverse());

        Assert.Equal(forward, reversed);
    }

    [Fact]
    public void NonPrivateCoordinates_AreNotExposed()
    {
        // 28/8 属于公网分配；169.254 链路本地与环回不能作为对外地址
        var snapshots = new[]
        {
            Nic("Ethernet", "Intel(R) Ethernet Connection", NetworkInterfaceType.Ethernet,
                ["28.0.0.1"], ["28.0.0.2"], 0),
            Nic("Ethernet 2", "Realtek PCIe GbE Family Controller", NetworkInterfaceType.Ethernet,
                ["169.254.94.237"]),
            Nic("Loopback Pseudo-Interface 1", "Software Loopback Interface 1",
                NetworkInterfaceType.Loopback, ["127.0.0.1"]),
        };

        Assert.Empty(LanAddressSelector.SelectAll(snapshots));
        Assert.Null(LanAddressSelector.SelectPrimary(snapshots));
    }

    [Fact]
    public void VirtualAdapterNames_AreExcludedEvenWhenTypeLooksLikeEthernet()
    {
        // TUN 也可能被系统报成 Ethernet；名称/描述兜底必须生效
        var snapshots = new[]
        {
            Nic("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter",
                NetworkInterfaceType.Ethernet, ["192.168.137.1"], ["192.168.137.1"], 0),
            Nic("Tailscale", "Tailscale Tunnel", NetworkInterfaceType.Ethernet,
                ["10.1.2.3"], ["10.1.2.1"], 0),
            Nic("WireGuard", "WireGuard Tunnel", NetworkInterfaceType.Ethernet,
                ["10.9.0.1"], ["10.9.0.2"], 0),
        };

        Assert.Empty(LanAddressSelector.SelectAll(snapshots));
    }

    [Fact]
    public void PrefersGatewayThenBestDefaultRouteMetric()
    {
        var snapshots = new[]
        {
            Nic("无网关网段", "Realtek PCIe GbE Family Controller", NetworkInterfaceType.Ethernet,
                ["192.168.9.9"], metric: 0),
            Nic("Ethernet", "Intel(R) Ethernet Connection", NetworkInterfaceType.Ethernet,
                ["10.0.0.5"], ["10.0.0.1"], 40),
            Nic("WLAN", "MediaTek Wi-Fi 6", NetworkInterfaceType.Wireless80211,
                ["192.168.0.4"], ["192.168.0.1"], 5),
        };

        var selected = LanAddressSelector.SelectAll(snapshots);

        // 有网关优先；同为有网关时 metric 小者优先；无网关地址排在最后
        Assert.Equal(
            new[] { IPAddress.Parse("192.168.0.4"), IPAddress.Parse("10.0.0.5"), IPAddress.Parse("192.168.9.9") },
            selected);
    }

    [Fact]
    public void DownInterface_IsIgnored()
    {
        var snapshots = new[]
        {
            Nic("WLAN", "MediaTek Wi-Fi 6", NetworkInterfaceType.Wireless80211,
                ["192.168.0.4"], ["192.168.0.1"], 0, OperationalStatus.Down),
        };

        Assert.Empty(LanAddressSelector.SelectAll(snapshots));
    }

    [Fact]
    public void MdnsResponse_ContainsOnlySelectedAddresses()
    {
        var addresses = LanAddressSelector.SelectAll(RealMachineSnapshot()).ToList();
        var packet = DnsMessage.BuildServiceResponse(
            0, DnsMessage.ToWireName("PC._desktap._tcp.local"),
            DnsMessage.ToWireName("_desktap._tcp.local"), DnsMessage.ToWireName("PC.local"),
            48317, ["v=1"], addresses);

        Assert.True(ContainsBytes(packet, [192, 168, 0, 4]));
        Assert.False(ContainsBytes(packet, [28, 0, 0, 1]));
        Assert.False(ContainsBytes(packet, [192, 168, 33, 1]));
        Assert.False(ContainsBytes(packet, [192, 168, 231, 1]));
    }

    [Fact]
    public void MdnsResponse_WithoutAddresses_HasNoARecord()
    {
        var packet = DnsMessage.BuildServiceResponse(
            0, DnsMessage.ToWireName("PC._desktap._tcp.local"),
            DnsMessage.ToWireName("_desktap._tcp.local"), DnsMessage.ToWireName("PC.local"),
            48317, ["v=1"], []);

        var arcount = (packet[10] << 8) | packet[11];
        Assert.Equal(2, arcount); // 只有 SRV 与 TXT，绝不合成环回 A 记录
        Assert.False(ContainsBytes(packet, [127, 0, 0, 1]));
    }

    private static bool ContainsBytes(byte[] packet, byte[] needle)
        => packet.AsSpan().IndexOf(needle) >= 0;
}

/// <summary>
/// 安全边界不得为了可用性放宽（N-17）：TUN 使用的 28/8、CGNAT 198.18/15 等仍必须被拒绝。
/// </summary>
public class NetworkBoundaryTests
{
    [Theory]
    [InlineData("28.0.0.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("192.168.0.4", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("127.0.0.1", true)]
    public void BoundaryIsUnchangedForTunAddresses(string ip, bool allowed)
        => Assert.Equal(allowed, NetworkBoundary.IsAllowedRemote(IPAddress.Parse(ip)));
}

/// <summary>
/// 配对二维码地址的端到端回归：host 必须来自选择器；无合格地址时把原因交给 UI，
/// 不允许静默回退 127.0.0.1 或 TUN 地址。
/// </summary>
[Collection("Integration")]
public class PairingOfferAddressTests : IDisposable
{
    private readonly string _dir;

    public PairingOfferAddressTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", _dir);
        Core.Logging.Log.Init(Path.Combine(_dir, "logs"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", null);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static LanInterfaceSnapshot Nic(
        string name, string description, NetworkInterfaceType type,
        string[] addresses, string[]? gateways = null, int? metric = null)
        => new()
        {
            Name = name,
            Description = description,
            Type = type,
            Status = OperationalStatus.Up,
            Addresses = addresses.Select(IPAddress.Parse).ToList(),
            Gateways = (gateways ?? Array.Empty<string>()).Select(IPAddress.Parse).ToList(),
            DefaultRouteMetric = metric,
        };

    [Fact]
    public void CreateOffer_WithTunAndVmnet_UsesWlanHost()
    {
        var snapshots = new List<LanInterfaceSnapshot>
        {
            Nic("Meta", "Meta Tunnel", NetworkInterfaceType.Tunnel,
                ["28.0.0.1"], ["28.0.0.2"], 0),
            Nic("VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter for VMnet8",
                NetworkInterfaceType.Ethernet, ["192.168.231.1"]),
            Nic("WLAN", "Realtek RTL8852AE WiFi 6 802.11ax PCIe Adapter",
                NetworkInterfaceType.Wireless80211, ["192.168.0.4"], ["192.168.0.1"], 0),
        };
        using var host = new DeskTapHost(new FakePairingUi(), () => snapshots);

        var offer = host.CreatePairingOffer();

        Assert.Equal("192.168.0.4", offer.Host);
        Assert.Contains("host=192.168.0.4", offer.QrText);
        Assert.DoesNotContain("28.0.0.1", offer.QrText);
    }

    [Fact]
    public void NoLanAddress_ReportsReasonInsteadOfFallback()
    {
        var snapshots = new List<LanInterfaceSnapshot>
        {
            Nic("Meta", "Meta Tunnel", NetworkInterfaceType.Tunnel,
                ["28.0.0.1"], ["28.0.0.2"], 0),
        };
        using var host = new DeskTapHost(new FakePairingUi(), () => snapshots);

        Assert.False(host.TryCreatePairingOffer(out var offer, out var error));
        Assert.Null(offer);
        Assert.Contains("TUN", error!);
        Assert.Contains("手动输入", error!);

        var ex = Assert.Throws<PairingAddressException>(() => host.CreatePairingOffer());
        Assert.Contains("局域网", ex.Message);
        Assert.DoesNotContain("127.0.0.1", ex.Message);
    }
}