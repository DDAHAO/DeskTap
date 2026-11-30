using System.Text;
using DeskTap.Server.Discovery;

namespace DeskTap.Tests;

public class MdnsCodecTests
{
    private static byte[] Label(string s) => Encoding.ASCII.GetBytes(s);

    [Fact]
    public void ToWireName_EncodesLabelsCorrectly()
    {
        var wire = DnsMessage.ToWireName("_desktap._tcp.local");

        // 08 '_desktap' 04 '_tcp' 05 'local' 00
        var expected = new byte[]
        {
            8, (byte)'_', (byte)'d', (byte)'e', (byte)'s', (byte)'k', (byte)'t', (byte)'a', (byte)'p',
            4, (byte)'_', (byte)'t', (byte)'c', (byte)'p',
            5, (byte)'l', (byte)'o', (byte)'c', (byte)'a', (byte)'l',
            0,
        };
        Assert.Equal(expected, wire);
    }

    [Fact]
    public void BuildServiceResponse_HasValidHeaderAndRecords()
    {
        var svcName = DnsMessage.ToWireName("_desktap._tcp.local");
        var instanceName = DnsMessage.ToWireName("MYPC._desktap._tcp.local");
        var hostName = DnsMessage.ToWireName("MYPC.local");

        var packet = DnsMessage.BuildServiceResponse(
            0x1234, instanceName, svcName, hostName, 48317,
            new List<string> { "v=1", "id=test-id", "fp=" + new string('a', 64), "os=windows" },
            new List<System.Net.IPAddress> { System.Net.IPAddress.Parse("192.168.1.50") });

        // Header: QR=1, AA=1, ANCOUNT=1, ARCOUNT=3
        Assert.Equal(0x12, packet[0]);
        Assert.Equal(0x34, packet[1]);
        var flags = (packet[2] << 8) | packet[3];
        Assert.True((flags & 0x8000) != 0, "QR 位应为 1（响应）");
        Assert.True((flags & 0x0400) != 0, "AA 位应为 1（权威）");
        Assert.Equal(1, (packet[6] << 8) | packet[7]);   // ANCOUNT
        Assert.Equal(3, (packet[10] << 8) | packet[11]); // ARCOUNT

        var text = Encoding.ASCII.GetString(packet);
        Assert.Contains("_desktap", text);
        Assert.Contains("v=1", text);
        Assert.Contains("fp=", text);

        // A 记录：IP 以原始 4 字节存在
        var ipBytes = new byte[] { 192, 168, 1, 50 };
        Assert.Contains(ipBytes, packet);
        // 端口 48317 = 0xBCBD（大端）
        Assert.Contains(new byte[] { 0xBC, 0xBD }, packet);
    }

    [Fact]
    public void ParseQuery_ReadsQuestions()
    {
        // 构造一个 PTR 查询：header + QNAME + QTYPE=12 + QCLASS=1（大端序）
        using var ms = new MemoryStream();
        void U16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        U16(0xABCD); // id
        U16(0x0000); // flags: 标准查询
        U16(1);      // qdcount
        U16(0); U16(0); U16(0);
        ms.Write(DnsMessage.ToWireName("_desktap._tcp.local"));
        U16(12);     // PTR
        U16(1);      // IN
        ms.Flush();

        var parsed = DnsMessage.ParseQuery(ms.ToArray());

        Assert.NotNull(parsed);
        Assert.False(parsed!.IsResponse);
        Assert.Equal(0xABCD, parsed.Id);
        Assert.Single(parsed.Questions);
        Assert.Equal(12, parsed.Questions[0].Type);
        Assert.True(DnsMessage.WantsService(
            parsed,
            DnsMessage.ToWireName("_desktap._tcp.local"),
            DnsMessage.ToWireName("MYPC._desktap._tcp.local")));
    }

    [Fact]
    public void ParseQuery_IrrelevantName_NotWanted()
    {
        using var ms = new MemoryStream();
        void U16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        U16(1); U16(0); U16(1);
        U16(0); U16(0); U16(0);
        ms.Write(DnsMessage.ToWireName("other.service.local"));
        U16(12); U16(1);
        ms.Flush();

        var parsed = DnsMessage.ParseQuery(ms.ToArray())!;

        Assert.False(DnsMessage.WantsService(
            parsed,
            DnsMessage.ToWireName("_desktap._tcp.local"),
            DnsMessage.ToWireName("MYPC._desktap._tcp.local")));
    }
}
