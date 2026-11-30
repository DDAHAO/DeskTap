using System.Net;
using System.Net.Sockets;
using System.Text;
using DeskTap.Server;

namespace DeskTap.Tests;

/// <summary>
/// P1-07 回归：端口被占用时必须如实报告启动失败，
/// 绝不允许「绑定失败但打印已监听/服务就绪、托盘显示运行中」的静默失败。
/// </summary>
[Collection("Integration")] // 与其他集成测试串行（共享 DESKTAP_DATA_DIR 环境变量）
public class PortConflictTests : IDisposable
{
    private readonly string _dir;

    public PortConflictTests()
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

    [Fact]
    public async Task PortOccupied_SecondHost_ReportsStartError_AndSkipsReadyLog()
    {
        var port = 48000 + Random.Shared.Next(500);
        DeskTap.Core.State.JsonFile.Save(
            Path.Combine(_dir, "settings.json"),
            new DeskTap.Core.Settings.AppSettings { Port = port });

        var host1 = new DeskTapHost(new AutoApproveUi());
        host1.Start();
        Assert.Null(host1.StartError); // 第一个实例正常启动

        try
        {
            var host2 = new DeskTapHost(new AutoApproveUi());
            host2.Start(); // 同端口 → 绑定失败

            Assert.False(string.IsNullOrEmpty(host2.StartError)); // 必须如实暴露（P1-07）
            Assert.Contains("端口", host2.StartError);
            host2.Dispose();

            // 第一个实例的 HTTPS 服务仍在正常工作
            using var http = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            })
            {
                BaseAddress = new Uri($"https://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(10),
            };
            var resp = await http.GetAsync("/api/v1/pair/cert-fp");
            Assert.True(resp.IsSuccessStatusCode);
        }
        finally
        {
            host1.Dispose();
        }
    }

    [Fact]
    public void PortOccupiedByExclusiveListener_ReportsStartError()
    {
        // Windows 上 Kestrel 可能与 SO_REUSEADDR 进程重复绑定同一端口；
        // 启动前的独占探测必须把这种情况判为启动失败，而不是显示「服务就绪」。
        var port = 49000 + Random.Shared.Next(400);
        var listener = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
        listener.Start();
        try
        {
            DeskTap.Core.State.JsonFile.Save(
                Path.Combine(_dir, "settings.json"),
                new DeskTap.Core.Settings.AppSettings { Port = port });

            var host = new DeskTapHost(new AutoApproveUi());
            host.Start();
            Assert.False(string.IsNullOrEmpty(host.StartError));
            Assert.Contains("端口", host.StartError);
            host.Dispose();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task PayloadTooLarge_IsRejectedWith413()
    {
        // P2-09 回归：超过 64KB 的请求体被快速拒绝，不被读入内存
        var port = 48000 + Random.Shared.Next(500);
        DeskTap.Core.State.JsonFile.Save(
            Path.Combine(_dir, "settings.json"),
            new DeskTap.Core.Settings.AppSettings { Port = port });

        var host = new DeskTapHost(new AutoApproveUi());
        host.Start();
        try
        {
            using var http = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            })
            {
                BaseAddress = new Uri($"https://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(10),
            };
            var big = new string('x', 128 * 1024);
            var resp = await http.PostAsync("/api/v1/pair/complete",
                new StringContent(big, Encoding.UTF8, "application/json"));
            Assert.Equal(System.Net.HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
        }
        finally
        {
            host.Dispose();
        }
    }
}
