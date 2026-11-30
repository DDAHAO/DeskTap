using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using DeskTap.Server;
using DeskTap.Server.Auth;

namespace DeskTap.Tests;

/// <summary>
/// 服务端到端集成测试：真实 Kestrel + 真实认证链路（本机回环，只读操作）。
/// 通过 DESKTAP_DATA_DIR 隔离数据目录，随机端口避免冲突。
/// </summary>
[Collection("Integration")]
public class ServerIntegrationTests : IDisposable
{
    private readonly string _dir;
    private readonly DeskTapHost _host;
    private readonly HttpClient _http;
    private const string DeviceId = "11111111-2222-3333-4444-555555555555";

    public ServerIntegrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", _dir);
        Core.Logging.Log.Init(Path.Combine(_dir, "logs"));

        var settings = new DeskTap.Core.Settings.AppSettings { Port = 48300 + Random.Shared.Next(100) };
        DeskTap.Core.State.JsonFile.Save(Path.Combine(_dir, "settings.json"), settings);

        _host = new DeskTapHost(new AutoApproveUi());
        _host.Start();
        _host.Settings.Port = settings.Port; // 同步到 host 引用

        _http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert is not null &&
                string.Equals(Convert.ToHexString(cert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256)).ToLowerInvariant(),
                    _host.Certs.FingerprintHex, StringComparison.Ordinal),
            // 指纹校验失败时放行以便断言错误行为 —— 不放行：校验失败直接拒绝
        });
        _http.BaseAddress = new Uri($"https://127.0.0.1:{settings.Port}");
        _http.Timeout = TimeSpan.FromSeconds(10);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", null);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private async Task PairAsync()
    {
        var offer = _host.CreatePairingOffer();
        var body = DeskTap.Server.HttpApi.ProtocolJson.Serialize(
            new DeskTap.Server.HttpApi.PairCompleteRequest(offer.Token, DeviceId, "集成测试手机"));
        var resp = await _http.PostAsync("/api/v1/pair/complete",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.True(resp.IsSuccessStatusCode, $"配对失败: {resp.StatusCode}");
    }

    private (string Header, string Nonce) SignedHeader(string apiKey, byte[] body)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var sig = AuthService.ComputeSignature(apiKey, DeviceId, ts, nonce, body);
        return ($"DeskTap {DeviceId}:{ts}:{nonce}:{sig}", nonce);
    }

    [Fact]
    public async Task CertFp_Endpoint_MatchesHostFingerprint()
    {
        var resp = await _http.GetAsync("/api/v1/pair/cert-fp");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync();
        Assert.Contains($"\"fp\":\"{_host.Certs.FingerprintHex}\"", json);
        Assert.Contains("\"ok\":true", json);
    }

    [Fact]
    public async Task FullFlow_PairThenSignedStatus()
    {
        await PairAsync();

        var body = Array.Empty<byte>();
        var (header, _) = SignedHeader(_host.Devices.GetApiKey(DeviceId)!, body);
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status");
        req.Headers.TryAddWithoutValidation("Authorization", header);
        var resp = await _http.SendAsync(req);
        Assert.True(resp.IsSuccessStatusCode,
            $"签名请求 /status 失败: {resp.StatusCode}");
        var json = await resp.Content.ReadAsStringAsync();
        Assert.Contains("\"ok\":true", json);
        Assert.Contains("\"monitors\"", json);
    }

    [Fact]
    public async Task Unauthorized_Request_IsRejected()
    {
        await PairAsync();
        var resp = await _http.GetAsync("/api/v1/status");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync();
        Assert.Contains("UNAUTHORIZED", json);
    }

    [Fact]
    public async Task WrongSignature_IsRejected()
    {
        await PairAsync();
        var apiKey = _host.Devices.GetApiKey(DeviceId)!;
        var body = Array.Empty<byte>();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var badSig = Convert.ToHexString(SHA256.HashData("bad"u8.ToArray())).ToLowerInvariant();
        var header = $"DeskTap {DeviceId}:{ts}:{nonce}:{badSig}";
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status");
        req.Headers.TryAddWithoutValidation("Authorization", header);
        var resp = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Contains("BAD_SIGNATURE", await resp.Content.ReadAsStringAsync());
        _ = apiKey;
    }

    [Fact]
    public async Task Replay_IsRejected()
    {
        await PairAsync();
        var apiKey = _host.Devices.GetApiKey(DeviceId)!;
        var body = Array.Empty<byte>();
        var (header, _) = SignedHeader(apiKey, body);
        var req1 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status");
        req1.Headers.TryAddWithoutValidation("Authorization", header);
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(req1)).StatusCode);

        var req2 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status");
        req2.Headers.TryAddWithoutValidation("Authorization", header);
        var resp2 = await _http.SendAsync(req2);
        Assert.Equal(HttpStatusCode.Unauthorized, resp2.StatusCode);
        Assert.Contains("REPLAY_DETECTED", await resp2.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task BrightnessGet_ReadOnly_Works()
    {
        await PairAsync();
        var body = DeskTap.Server.HttpApi.ProtocolJson.Serialize(
            new DeskTap.Server.HttpApi.BrightnessRequest("get"));
        var (header, _) = SignedHeader(_host.Devices.GetApiKey(DeviceId)!, Encoding.UTF8.GetBytes(body));
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/brightness")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("Authorization", header);
        var resp = await _http.SendAsync(req);
        var json = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode,
            $"brightness get 失败: {resp.StatusCode} body={json}");
        Assert.Contains("\"results\"", json);
    }

    [Fact]
    public async Task UnknownRoute_Authenticated_Returns404()
    {
        await PairAsync();
        var body = Array.Empty<byte>();
        var (header, nonce) = SignedHeader(_host.Devices.GetApiKey(DeviceId)!, body);
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/exec");
        req.Headers.TryAddWithoutValidation("Authorization", header);
        var resp = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        // 未授权请求未知路由应返回 401（不泄露路由存在性）
        var anon = await _http.GetAsync("/api/v1/exec");
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
    }

    [Fact]
    public async Task Pairing_TokenSingleUse_OverHttp()
    {
        var offer = _host.CreatePairingOffer();
        var body = DeskTap.Server.HttpApi.ProtocolJson.Serialize(
            new DeskTap.Server.HttpApi.PairCompleteRequest(offer.Token, "99999999-0000-0000-0000-000000000000", "第二台"));
        var resp1 = await _http.PostAsync("/api/v1/pair/complete",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.True(resp1.IsSuccessStatusCode);

        var resp2 = await _http.PostAsync("/api/v1/pair/complete",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, resp2.StatusCode);
        Assert.Contains("PAIRING_TOKEN_USED", await resp2.Content.ReadAsStringAsync());
    }
}
