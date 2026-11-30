using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using DeskTap.Core.Logging;
using DeskTap.Server.Infra;

namespace DeskTap.Server.Discovery;

/// <summary>
/// 最小 mDNS 响应器（RFC 6762/6763 子集）：
///   - 服务：_desktap._tcp.local.（TXT: v/id/name/fp/os）
///   - 响应 PTR/SRV/TXT/A 查询；启动时主动通告（3 次），此后每 60s 刷新
///   - 多网卡：在每个 IPv4 非环回接口上加入组播组
/// 无第三方依赖；Windows 自带 mDNS 占用 5353 时通过 SO_REUSEADDR 共存。
/// </summary>
public sealed class MdnsResponder : IDisposable
{
    public const string ServiceType = "_desktap._tcp.local";
    private const int MdnsPort = 5353;
    private static readonly IPAddress GroupAddress = IPAddress.Parse("224.0.0.251");

    private readonly string _machineId;
    private readonly string _machineName;
    private readonly Func<string> _fingerprintAccessor;
    private readonly Func<int> _portAccessor;

    private Socket? _socket;
    private CancellationTokenSource? _cts;
    private Timer? _announceTimer;
    private readonly object _gate = new();
    private readonly byte[] _instanceName;    // <name>._desktap._tcp.local（线格式）
    private readonly byte[] _hostName;        // <name>.local（线格式）
    private readonly byte[] _serviceTypeName; // _desktap._tcp.local（线格式）

    public MdnsResponder(string machineId, string machineName,
        Func<string> fingerprintAccessor, Func<int> portAccessor)
    {
        _machineId = machineId;
        _machineName = machineName;
        _fingerprintAccessor = fingerprintAccessor;
        _portAccessor = portAccessor;

        // mDNS 实例名建议 ASCII；非 ASCII 计算机名回退为 DeskTap
        var label = IsAscii(machineName) && machineName.Length is >= 1 and <= 60
            ? machineName
            : "DeskTap";
        _serviceTypeName = DnsMessage.ToWireName(ServiceType);
        _instanceName = DnsMessage.ToWireName($"{label}.{ServiceType}");
        _hostName = DnsMessage.ToWireName($"{label}.local");
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_socket is not null) return;

            // 没有合格局域网地址时不要通告：A 记录里塞环回/虚拟网卡只会让手机解析到不可达地址
            var addresses = GetJoinAddresses();
            if (addresses.Count == 0)
            {
                Log.Warn("mDNS 通告未启动：未找到可用的局域网 IPv4 地址（可能被代理 TUN 虚拟网卡占用），" +
                         "设备发现将退化为手动输入 IP");
                return;
            }

            try
            {
                _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _socket.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);

                foreach (var ip in addresses)
                {
                    try
                    {
                        _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                            new MulticastOption(GroupAddress, ip));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"mDNS 加入组播失败（{ip}）: {ex.Message}");
                    }
                }

                _cts = new CancellationTokenSource();
                _ = Task.Run(() => ReceiveLoop(_cts.Token));

                // 启动通告 3 次（间隔 1s），之后每 60s 刷新
                _ = Task.Run(async () =>
                {
                    for (var i = 0; i < 3; i++)
                    {
                        Announce();
                        await Task.Delay(1000);
                    }
                });
                _announceTimer = new Timer(_ => Announce(), null,
                    TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
                Log.Info("mDNS 响应器已启动 (_desktap._tcp)");
            }
            catch (Exception ex)
            {
                Log.Error("mDNS 启动失败（设备发现将依赖手动 IP）", ex);
                try { _socket?.Dispose(); } catch { }
                _socket = null;
            }
        }
    }

    /// <summary>
    /// 通告/应答使用的地址：与配对二维码共用同一选择规则，
    /// 否则手机会从 A 记录里拿到 TUN 或 VMnet 地址（前者被拒、后者没有路由）。
    /// </summary>
    private static IReadOnlyList<IPAddress> GetJoinAddresses()
    {
        try
        {
            return LanAddressSelector.SelectAll(LanNetworkSnapshot.Capture());
        }
        catch (Exception ex)
        {
            Log.Warn($"mDNS 网卡枚举失败: {ex.Message}");
            return Array.Empty<IPAddress>();
        }
    }

    private void ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[4096];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested && _socket is not null)
        {
            try
            {
                var len = _socket.ReceiveFrom(buffer, ref remote);
                HandlePacket(buffer.AsSpan(0, len));
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Log.Warn($"mDNS 接收异常: {ex.Message}");
                try { Task.Delay(500, ct).Wait(ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>同一查询的响应去重窗口（P2-13：多接口成员会重复收到同一查询）</summary>
    private static readonly TimeSpan QueryDedupeWindow = TimeSpan.FromMilliseconds(500);

    private readonly Dictionary<ushort, DateTime> _recentQueries = new();
    private readonly object _dedupeGate = new();

    private void HandlePacket(ReadOnlySpan<byte> packet)
    {
        try
        {
            var q = DnsMessage.ParseQuery(packet);
            if (q is null || q.IsResponse) return;
            if (!DnsMessage.WantsService(q, _serviceTypeName, _instanceName)) return;

            // 去重：同一事务 ID 在窗口内只响应一次（多接口成员关系导致同一查询收到多次）
            lock (_dedupeGate)
            {
                var now = DateTime.UtcNow;
                if (_recentQueries.Count > 64)
                {
                    // 清理过期条目，防止长期驻留
                    foreach (var k in _recentQueries.Where(kv => now - kv.Value > QueryDedupeWindow).Select(kv => kv.Key).ToList())
                        _recentQueries.Remove(k);
                }
                if (_recentQueries.TryGetValue(q.Id, out var last) && now - last < QueryDedupeWindow)
                    return;
                _recentQueries[q.Id] = now;
            }

            var addresses = GetJoinAddresses();
            if (addresses.Count == 0) return;
            MulticastSend(BuildResponse(q.Id, addresses), addresses);
        }
        catch (Exception ex)
        {
            Log.Warn($"mDNS 查询处理失败: {ex.Message}");
        }
    }

    /// <summary>上次写入日志的通告地址集合，用于地址变化时留痕（避免 60s 刷屏）。</summary>
    private string _lastAnnouncedAddresses = "";

    public void Announce()
    {
        try
        {
            var addresses = GetJoinAddresses();
            var addressesText = string.Join(", ", addresses);
            if (addressesText != _lastAnnouncedAddresses)
            {
                Log.Info($"mDNS 通告地址: {addressesText}");
                _lastAnnouncedAddresses = addressesText;
            }
            MulticastSend(BuildResponse(0, addresses), addresses);
        }
        catch (Exception ex)
        {
            Log.Warn($"mDNS 通告失败: {ex.Message}");
        }
    }

    private byte[] BuildResponse(ushort id, IReadOnlyList<IPAddress> addresses)
    {
        var fp = _fingerprintAccessor();
        var port = _portAccessor();
        var txt = new List<string>
        {
            "v=1",
            $"id={_machineId}",
            $"name={_machineName}",
            $"fp={fp}",
            "os=windows",
        };
        return DnsMessage.BuildServiceResponse(
            id,
            instanceName: _instanceName,
            serviceTypeName: _serviceTypeName,
            hostName: _hostName,
            port: port,
            txtRecords: txt,
            addresses: addresses.ToList());
    }

    private void MulticastSend(byte[] payload, IReadOnlyList<IPAddress> addresses)
    {
        if (_socket is null) return;
        foreach (var ip in addresses)
        {
            try
            {
                // 不指定出口时系统按路由表选路，TUN 的低 metric 默认路由会把通告带离 Wi-Fi
                _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                    ip.GetAddressBytes());
                _socket.SendTo(payload, new IPEndPoint(GroupAddress, MdnsPort));
            }
            catch (Exception ex)
            {
                Log.Warn($"mDNS 发送失败（{ip}）: {ex.Message}");
            }
        }
    }

    private static bool IsAscii(string s)
    {
        foreach (var c in s)
            if (c > 127) return false;
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _announceTimer?.Dispose();
            _announceTimer = null;
            try { _cts?.Cancel(); } catch { }
            try { _socket?.Dispose(); } catch { }
            _socket = null;
        }
    }
}

/// <summary>极简 DNS 编解码（仅覆盖 mDNS 应答所需子集）。</summary>
public static class DnsMessage
{
    private const ushort FlagQrResponse = 0x8000;
    private const ushort FlagAa = 0x0400;

    public sealed class ParsedQuery
    {
        public ushort Id;
        public bool IsResponse;
        public List<(byte[] Name, ushort Type, ushort Class)> Questions = new();
    }

    public static ParsedQuery? ParseQuery(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return null;
        var id = (ushort)((data[0] << 8) | data[1]);
        var flags = (ushort)((data[2] << 8) | data[3]);
        var qdcount = (ushort)((data[4] << 8) | data[5]);

        var query = new ParsedQuery { Id = id, IsResponse = (flags & FlagQrResponse) != 0 };
        var pos = 12;
        for (var i = 0; i < qdcount && pos < data.Length; i++)
        {
            var (name, next) = ReadName(data, pos);
            if (name is null || next + 4 > data.Length) break;
            var type = (ushort)((data[next] << 8) | data[next + 1]);
            var cls = (ushort)((data[next + 2] << 8) | data[next + 3]);
            query.Questions.Add((name, type, cls));
            pos = next + 4;
        }
        return query;
    }

    /// <summary>该查询是否与我们的服务/实例相关。</summary>
    public static bool WantsService(ParsedQuery q, byte[] serviceTypeName, byte[] instanceName)
    {
        foreach (var (name, _, _) in q.Questions)
        {
            if (name.AsSpan().SequenceEqual(serviceTypeName)) return true;
            if (name.AsSpan().SequenceEqual(instanceName)) return true;
        }
        return false;
    }

    /// <summary>读取域名（支持压缩指针），返回「长度前缀格式」名称与下一位置。</summary>
    private static (byte[]? Name, int Next) ReadName(ReadOnlySpan<byte> data, int pos)
    {
        var labels = new List<byte[]>();
        var next = -1;
        var hops = 0;
        while (pos < data.Length && hops++ < 32)
        {
            var len = data[pos];
            if (len == 0) { pos += 1; if (next < 0) next = pos; break; }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= data.Length) return (null, -1);
                var ptr = ((len & 0x3F) << 8) | data[pos + 1];
                if (next < 0) next = pos + 2;
                pos = ptr;
                continue;
            }
            if (len > 63 || pos + 1 + len > data.Length) return (null, -1);
            labels.Add(data.Slice(pos + 1, len).ToArray());
            pos += 1 + len;
        }
        if (next < 0) next = pos;
        var total = labels.Sum(l => l.Length + 1) + 1;
        var name = new byte[total];
        var w = 0;
        foreach (var l in labels)
        {
            name[w++] = (byte)l.Length;
            Array.Copy(l, 0, name, w, l.Length);
            w += l.Length;
        }
        name[w] = 0;
        return (name, next);
    }

    /// <summary>把「a.b.c」形式的域名编码为 DNS 线格式（长度前缀标签 + 结尾 0）。</summary>
    public static byte[] ToWireName(string dottedName)
    {
        var parts = dottedName.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var length = 1 + parts.Sum(p => p.Length + 1);
        using var ms = new MemoryStream(length);
        foreach (var p in parts)
        {
            ms.WriteByte((byte)p.Length);
            ms.Write(Encoding.ASCII.GetBytes(p));
        }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    /// <summary>构建服务应答：PTR 答案（1 条）+ SRV/TXT/A 附加记录。所有名称均为线格式。</summary>
    public static byte[] BuildServiceResponse(
        ushort id,
        byte[] instanceName,
        byte[] serviceTypeName,
        byte[] hostName,
        int port,
        List<string> txtRecords,
        List<IPAddress> addresses)
    {
        // 没有合格地址时不构造 A 记录：环回 A 记录会让手机解析到本机自身，永远不可达
        var arcount = 2 + addresses.Count;
        var txtBytes = txtRecords
            .Select(t => Encoding.UTF8.GetBytes(t))
            .Select(b => b.Length > 255 ? b[..255] : b)
            .ToList();

        using var ms = new MemoryStream();

        // DNS 为大端序，使用显式 BE 写入辅助
        void U16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        void U32(long v) { ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16)); ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        void Name(byte[] wire) => ms.Write(wire);
        void RrHeader(byte[] owner, int type, int ttl, int rdlength)
        {
            Name(owner);
            U16(type);
            U16(1); // CLASS IN
            U32(ttl);
            U16(rdlength);
        }

        // Header
        U16(id);
        U16(FlagQrResponse | FlagAa);
        U16(0);          // QDCOUNT
        U16(1);          // ANCOUNT（PTR）
        U16(0);          // NSCOUNT
        U16(arcount);

        // ANSWER: PTR → 实例名
        RrHeader(serviceTypeName, 12, 120, instanceName.Length);
        ms.Write(instanceName);

        // ADDITIONAL: SRV
        ms.Position += 0; //（顺序：SRV → TXT → A）
        RrHeader(instanceName, 33, 120, 6 + hostName.Length);
        U16(0);          // priority
        U16(0);          // weight
        U16(port);
        ms.Write(hostName);

        // ADDITIONAL: TXT
        RrHeader(instanceName, 16, 120, txtBytes.Sum(b => 1 + b.Length));
        foreach (var b in txtBytes)
        {
            ms.WriteByte((byte)b.Length);
            ms.Write(b);
        }

        // ADDITIONAL: A（每网卡一条）
        foreach (var ip in addresses)
        {
            RrHeader(hostName, 1, 120, 4);
            ms.Write(ip.GetAddressBytes());
        }

        return ms.ToArray();
    }
}
