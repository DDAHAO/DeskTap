using System.Net;
using System.Net.Http;
using System.Text;
using DeskTap.Server;
using DeskTap.Server.Auth;
using DeskTap.Server.HttpApi;
using Xunit;

namespace DeskTap.Tests;

/// <summary>
/// /desktop 跨端结果语义 HTTP 层回归（audit-round3「跨端结果语义一致性」）。
///
/// 修复前：部分恢复（记录已保留可重试）也走 HTTP 500 + INTERNAL_ERROR，
/// 客户端只能看到一句泛化失败，`outcome` / `pending` 全部丢失，
/// 于是 Android 把「部分完成、可重试」和「彻底失败」显示成同一种错误。
/// 修复后：partial_success 以 200 返回并携带 outcome/success=false/pending/message。
/// </summary>
[Collection("Integration")]
public class DesktopHttpSemanticsTests : IDisposable
{
    private const string DeviceId = "11111111-7777-8888-9999-000000000077";

    private readonly string _dir;
    private readonly DeskTapHost _host;
    private readonly HttpClient _http;

    public DesktopHttpSemanticsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", _dir);
        Core.Logging.Log.Init(Path.Combine(_dir, "logs"));
        var port = 48350 + Random.Shared.Next(40);
        Core.State.JsonFile.Save(Path.Combine(_dir, "settings.json"),
            new DeskTap.Core.Settings.AppSettings { Port = port });
        _host = new DeskTapHost(new AutoApproveUi());
        _host.Start();
        Assert.True(string.IsNullOrEmpty(_host.StartError), _host.StartError);
        _host.Settings.Port = port;
        _http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert is not null &&
                Convert.ToHexString(cert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256))
                    .ToLowerInvariant() == _host.Certs.FingerprintHex,
        })
        {
            BaseAddress = new Uri($"https://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(20),
        };
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", null);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private async Task PostPairAsync()
    {
        var offer = _host.CreatePairingOffer();
        var body = ProtocolJson.Serialize(new PairCompleteRequest(offer.Token, DeviceId, "语义测试手机"));
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType =
            System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json");
        var resp = await _http.PostAsync("/api/v1/pair/complete", content);
        Assert.True(resp.IsSuccessStatusCode, $"配对失败: {resp.StatusCode}");
    }

    private async Task<(HttpStatusCode Status, string Json)> PostDesktop(string action)
    {
        var apiKey = _host.Devices.GetApiKey(DeviceId)!;
        var body = Encoding.UTF8.GetBytes(ProtocolJson.Serialize(new DesktopRequest(action)));
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))
            .ToLowerInvariant();
        var sig = AuthService.ComputeSignature(apiKey, DeviceId, ts, nonce, body);
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/desktop")
        {
            Content = new ByteArrayContent(body),
        };
        req.Content.Headers.ContentType =
            System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json");
        req.Headers.TryAddWithoutValidation("Authorization", $"DeskTap {DeviceId}:{ts}:{nonce}:{sig}");
        var resp = await _http.SendAsync(req);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PartialRestore_Returns200WithOutcomePendingAndMessage()
    {
        await PostPairAsync();

        using var appA = TestNotepad.Launch();
        using var appB = TestNotepad.Launch();

        var (showStatus, showJson) = await PostDesktop("show");
        Assert.Equal(HttpStatusCode.OK, showStatus);
        Assert.Contains("\"ok\":true", showJson);
        Assert.True(appA.IsIconicNow() && appB.IsIconicNow(), "show 后两个窗口应真实最小化");

        // 挂起其中一个 → restore 必然只能部分完成
        appA.Suspend();
        var (status, json) = await PostDesktop("restore");
        var iconicDuringSuspend = appA.IsIconicNow();
        appA.Resume();
        Thread.Sleep(500);

        Assert.True(iconicDuringSuspend, "挂起期间窗口应仍最小化（测试前提）");
        // 关键断言：不再是 500，而是 200 + 可行动的部分成功语义
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("\"ok\":true", json);
        Assert.Contains("\"outcome\":\"partial_success\"", json);
        Assert.Contains("\"success\":false", json);
        Assert.Contains("\"pending\":1", json);
        Assert.Contains("\"message\"", json);

        // 恢复窗口线程后重试：应真实完成，pending 归零
        var (retryStatus, retryJson) = await PostDesktop("restore");
        Assert.Equal(HttpStatusCode.OK, retryStatus);
        Assert.Contains("\"success\":true", retryJson);
        Assert.Contains("\"pending\":0", retryJson);
        Assert.False(appA.IsIconicNow(), "重试后挂起窗口必须真实还原");
        Assert.False(File.Exists(Path.Combine(_dir, "window-ownership.json")),
            "全部记录核对完成后所有权文件应被清除");
    }

    [Fact]
    public async Task IdempotentRestore_ReturnsNoOpNotFailure()
    {
        await PostPairAsync();
        var (status, json) = await PostDesktop("restore");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("\"outcome\":\"no_op\"", json);
        Assert.Contains("\"success\":true", json);
        Assert.Contains("\"pending\":0", json);
    }

    [Fact]
    public async Task IllegalAction_IsRejectedWith400()
    {
        await PostPairAsync();
        var apiKey = _host.Devices.GetApiKey(DeviceId)!;
        var body = Encoding.UTF8.GetBytes("{\"action\":\"cmd /c calc\"}");
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))
            .ToLowerInvariant();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/desktop")
        {
            Content = new ByteArrayContent(body),
        };
        req.Content.Headers.ContentType =
            System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json");
        req.Headers.TryAddWithoutValidation("Authorization",
            $"DeskTap {DeviceId}:{ts}:{nonce}:{AuthService.ComputeSignature(apiKey, DeviceId, ts, nonce, body)}");
        var resp = await _http.SendAsync(req);
        // 白名单之外的动作必须在入口被拒（安全红线：不存在任意命令执行面）
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("INVALID_PARAM", await resp.Content.ReadAsStringAsync());
    }
}
