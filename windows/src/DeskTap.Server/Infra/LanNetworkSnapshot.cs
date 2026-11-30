using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace DeskTap.Server.Infra;

/// <summary>
/// 真实网卡/路由表采集：把 Windows 的接口信息整理成 <see cref="LanInterfaceSnapshot"/>，
/// 选择规则全部留在 <see cref="LanAddressSelector"/> 里。
/// </summary>
public static class LanNetworkSnapshot
{
    public static IReadOnlyList<LanInterfaceSnapshot> Capture()
    {
        var metrics = TryReadDefaultRouteMetrics();
        var result = new List<LanInterfaceSnapshot>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var props = ni.GetIPProperties();
                var addresses = props.UnicastAddresses.Select(a => a.Address).ToList();
                var gateways = props.GatewayAddresses.Select(g => g.Address).ToList();

                int? ifIndex = null;
                try { ifIndex = props.GetIPv4Properties()?.Index; }
                catch (NetworkInformationException) { /* 无 IPv4 栈的接口 */ }

                result.Add(new LanInterfaceSnapshot
                {
                    Name = ni.Name,
                    Description = ni.Description,
                    Type = ni.NetworkInterfaceType,
                    Status = ni.OperationalStatus,
                    Addresses = addresses,
                    Gateways = gateways,
                    DefaultRouteMetric = ifIndex is { } idx && metrics.TryGetValue(idx, out var m) ? m : null,
                });
            }
            catch (NetworkInformationException)
            {
                // 单个接口读取失败不应让整次选择失败（设备热插拔时可能瞬时抛错）
            }
        }
        return result;
    }

    private const uint ErrorInsufficientBuffer = 122;

    /// <summary>MIB_IPROUTE_TYPE_INDIRECT：默认路由必须是「经网关」而非直连。</summary>
    private const int RouteTypeIndirect = 4;

    /// <summary>MIB_IPFORWARDROW 是 14 个 DWORD 的定长结构。</summary>
    private const int ForwardRowSize = 56;

    /// <summary>读取每个接口上默认路由（0.0.0.0/0）的最小 metric，供选择器比较「最具体默认路由」。</summary>
    private static Dictionary<int, int> TryReadDefaultRouteMetrics()
    {
        var result = new Dictionary<int, int>();
        var size = 0u;
        var rc = GetIpForwardTable(IntPtr.Zero, ref size, false);
        if (rc != ErrorInsufficientBuffer || size == 0) return result;

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            rc = GetIpForwardTable(buffer, ref size, false);
            if (rc != 0) return result;

            var count = Marshal.ReadInt32(buffer);
            var row = IntPtr.Add(buffer, 4);
            for (var i = 0; i < count; i++, row = IntPtr.Add(row, ForwardRowSize))
            {
                var destination = Marshal.ReadInt32(row, 0);
                var mask = Marshal.ReadInt32(row, 4);
                var nextHop = Marshal.ReadInt32(row, 12);
                var ifIndex = Marshal.ReadInt32(row, 16);
                var routeType = Marshal.ReadInt32(row, 20);
                var metric = Marshal.ReadInt32(row, 36);
                if (destination != 0 || mask != 0 || nextHop == 0 || routeType != RouteTypeIndirect)
                    continue;

                if (!result.TryGetValue(ifIndex, out var existing) || metric < existing)
                    result[ifIndex] = metric;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 读不到路由表时退化为按地址排序（选择器仍会排除虚拟/TUN 网卡）
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetIpForwardTable(IntPtr table, ref uint size, bool order);
}