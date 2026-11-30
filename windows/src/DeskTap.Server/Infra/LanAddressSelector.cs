using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DeskTap.Server.Infra;

/// <summary>
/// 单个网卡的地址快照。选择器只依赖快照而不直接枚举网卡，
/// 这样才能用构造数据覆盖 TUN/VMnet 等真实环境难以复现的组合。
/// </summary>
public sealed record LanInterfaceSnapshot
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required NetworkInterfaceType Type { get; init; }
    public required OperationalStatus Status { get; init; }
    public required IReadOnlyList<IPAddress> Addresses { get; init; }
    public required IReadOnlyList<IPAddress> Gateways { get; init; }

    /// <summary>该接口上 0.0.0.0/0 默认路由的 metric；null 表示路由表不可读。</summary>
    public int? DefaultRouteMetric { get; init; }
}

/// <summary>
/// 选择「本机局域网地址」的纯函数：只认 RFC1918 私网，排除 TUN/虚拟机虚拟网卡，
/// 再按「有默认网关 → 默认路由 metric 更优」排序。
///
/// 不用枚举顺序作判据：本机 Meta Tunnel 恰好排在 WLAN 之前，
/// 旧实现取第一个有网关的网卡，于是把 28.0.0.1 当成了本机局域网地址。
/// </summary>
public static class LanAddressSelector
{
    private static readonly string[] VirtualAdapterKeywords =
    {
        "TAP", "TUN", "Meta", "Clash", "WireGuard", "Tailscale",
        "ZeroTier", "VMware", "VirtualBox", "Hyper-V", "vEthernet",
    };

    /// <summary>RFC1918 私网 IPv4；环回与链路本地（169.254/16）不作为对外地址。</summary>
    public static bool IsPrivateIPv4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = ip.GetAddressBytes();
        return bytes[0] == 10
               || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
               || (bytes[0] == 192 && bytes[1] == 168);
    }

    /// <summary>按名称/描述识别常见虚拟网卡（TUN 类型之外的兜底）。</summary>
    public static bool IsVirtualAdapter(string name, string description)
    {
        foreach (var keyword in VirtualAdapterKeywords)
        {
            if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
            if (description.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>全部合格地址，按「最可能可达」排序（最佳在前）；空列表表示只能手工输入 IP。</summary>
    public static IReadOnlyList<IPAddress> SelectAll(IEnumerable<LanInterfaceSnapshot> interfaces)
    {
        var candidates = new List<(IPAddress Ip, bool HasGateway, int Metric)>();
        foreach (var nic in interfaces)
        {
            if (nic.Status != OperationalStatus.Up) continue;
            if (nic.Type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (IsVirtualAdapter(nic.Name, nic.Description)) continue;

            var hasGateway = nic.Gateways.Any(g =>
                g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any));
            foreach (var ip in nic.Addresses)
            {
                if (!IsPrivateIPv4(ip)) continue;
                candidates.Add((ip, hasGateway, nic.DefaultRouteMetric ?? int.MaxValue));
            }
        }

        return candidates
            .OrderByDescending(c => c.HasGateway)
            .ThenBy(c => c.Metric)
            .ThenBy(c => ToNumeric(c.Ip))
            .Select(c => c.Ip)
            .ToList();
    }

    /// <summary>配对二维码唯一对外地址；没有合格地址时返回 null（调用方必须提示原因，不得回退环回）。</summary>
    public static IPAddress? SelectPrimary(IEnumerable<LanInterfaceSnapshot> interfaces)
        => SelectAll(interfaces).FirstOrDefault();

    private static long ToNumeric(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return ((long)bytes[0] << 24) | ((long)bytes[1] << 16) | ((long)bytes[2] << 8) | bytes[3];
    }
}