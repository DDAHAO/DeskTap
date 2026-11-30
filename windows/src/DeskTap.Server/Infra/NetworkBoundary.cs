using System.Net;
using System.Net.Sockets;

namespace DeskTap.Server.Infra;

/// <summary>
/// 网络边界检查（N-17）：产品承诺「全部通信仅限局域网」→ 代码级强制。
/// 仅允许私有网段（RFC1918）、链路本地、ULA、环回来源；公网来源一律拒绝。
/// 与防火墙规则（localsubnet + private profile）形成双防线，不依赖防火墙单一机制。
/// </summary>
public static class NetworkBoundary
{
    public static bool IsAllowedRemote(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            // RFC1918 私有网段：10/8、172.16/12、192.168/16
            if (bytes[0] == 10) return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            // 链路本地 169.254/16（无 DHCP 局域网直连场景）
            if (bytes[0] == 169 && bytes[1] == 254) return true;
            return false;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv4MappedToIPv6)
                return IsAllowedRemote(ip.MapToIPv4());
            // 链路本地 fe80::/10 与 ULA fc00::/7
            var b0 = (int)ip.GetAddressBytes()[0];
            return b0 is >= 0xFC and <= 0xFD || b0 is >= 0xFE and <= 0xFE && ip.GetAddressBytes()[1] >= 0x80;
        }
        return false;
    }
}
