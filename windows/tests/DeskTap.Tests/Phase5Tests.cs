using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using DeskTap.Server;
using DeskTap.Server.Auth;
using DeskTap.Server.HttpApi;
using DeskTap.Server.Pairing;

namespace DeskTap.Tests;

/// <summary>
/// Phase 5 集成测试：真实 Kestrel + 真实显示器（WMI 通道）。
/// 覆盖：重复指令幂等 / 并发指令 / 隐私模式往返 / 崩溃自愈 / 指令延迟测量。
/// 注意：隐私模式与最低亮度测试会让屏幕短暂变暗（约 3-5 秒）。
/// </summary>
[Collection("Integration")]
public class Phase5Tests : IDisposable
{
    private readonly string _dir;
    private readonly DeskTapHost _host;
    private readonly HttpClient _http;
    private const string DeviceId = "22222222-3333-4444-5555-666666666666";

    public Phase5Tests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", _dir);
        Core.Logging.Log.Init(Path.Combine(_dir, "logs"));

        var settings = new DeskTap.Core.Settings.AppSettings { Port = 48450 + Random.Shared.Next(50) };
        Core.State.JsonFile.Save(Path.Combine(_dir, "settings.json"), settings);

        _host = new DeskTapHost(new AutoApproveUi());
        _host.Start();
        _host.Settings.Port = settings.Port;

        _http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        })
        {
            BaseAddress = new Uri($"https://127.0.0.1:{settings.Port}"),
            Timeout = TimeSpan.FromSeconds(15),
        };

        // 配对一次，供签名请求使用
        var offer = _host.CreatePairingOffer();
        var body = ProtocolJson.Serialize(new PairCompleteRequest(offer.Token, DeviceId, "Phase5 手机"));
        _http.PostAsync("/api/v1/pair/complete",
            new StringContent(body, Encoding.UTF8, "application/json")).Wait();
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", null);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private (HttpRequestMessage Req, string Nonce) SignedPost(string path, string body)
    {
        var apiKey = _host.Devices.GetApiKey(DeviceId)!;
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var sig = AuthService.ComputeSignature(apiKey, DeviceId, ts, nonce, Encoding.UTF8.GetBytes(body));
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("Authorization",
            $"DeskTap {DeviceId}:{ts}:{nonce}:{sig}");
        return (req, nonce);
    }

    private (HttpRequestMessage Req, string Nonce) SignedGet(string path)
    {
        var apiKey = _host.Devices.GetApiKey(DeviceId)!;
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var sig = AuthService.ComputeSignature(apiKey, DeviceId, ts, nonce, Array.Empty<byte>());
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.TryAddWithoutValidation("Authorization",
            $"DeskTap {DeviceId}:{ts}:{nonce}:{sig}");
        return (req, nonce);
    }

    private async Task<BrightnessResponseData> BrightnessAsync(string body)
    {
        var (req, _) = SignedPost("/api/v1/brightness", body);
        var resp = await _http.SendAsync(req);
        Assert.True(resp.IsSuccessStatusCode, $"brightness 失败: {resp.StatusCode}");
        var env = ProtocolJson.Deserialize<ApiEnvelope<BrightnessResponseData>>(
            await resp.Content.ReadAsStringAsync())!;
        Assert.True(env.Ok);
        return env.Data!;
    }

    private async Task<StatusResponse> StatusAsync()
    {
        var (req, _) = SignedGet("/api/v1/status");
        var resp = await _http.SendAsync(req);
        Assert.True(resp.IsSuccessStatusCode, $"status 失败: {resp.StatusCode}");
        var env = ProtocolJson.Deserialize<ApiEnvelope<StatusResponse>>(
            await resp.Content.ReadAsStringAsync())!;
        Assert.True(env.Ok);
        return env.Data!;
    }

    // ============ 测试 ============

    [Fact]
    public async Task Minimum_Twice_Then_Restore_KeepsOriginal()
    {
        var before = await StatusAsync();
        var monitor = before.Monitors.First(m => m.Brightness.Supported);
        var original = monitor.Brightness.Current!.Value;

        var min1 = await BrightnessAsync("""{"action":"minimum"}""");
        Assert.True(min1.OriginalSaved);

        var min2 = await BrightnessAsync("""{"action":"minimum"}""");
        Assert.False(min2.OriginalSaved); // 幂等：不覆盖原始记录

        var restore = await BrightnessAsync("""{"action":"restore"}""");
        Assert.True(restore.RestoreAvailable == false);

        var after = await StatusAsync();
        var m = after.Monitors.First(x => x.Id == monitor.Id);
        Assert.Equal(original, m.Brightness.Current);
    }

    [Fact]
    public async Task ConcurrentCommands_AllSucceed()
    {
        var before = await StatusAsync();
        var monitor = before.Monitors.First(m => m.Brightness.Supported);

        // 10 个并发 set 指令
        var tasks = Enumerable.Range(30, 10).Select(async v =>
        {
            var (req, _) = SignedPost("/api/v1/brightness",
                ProtocolJson.Serialize(new BrightnessRequest("set", monitor.Id, v)));
            var resp = await _http.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
        }).ToList();
        await Task.WhenAll(tasks);

        // 恢复原值
        var original = monitor.Brightness.Current!.Value;
        await BrightnessAsync(ProtocolJson.Serialize(
            new BrightnessRequest("set", monitor.Id, original)));
    }

    [Fact]
    public async Task Privacy_RoundTrip_RestoresBrightness()
    {
        var before = await StatusAsync();
        var monitor = before.Monitors.First(m => m.Brightness.Supported);
        var original = monitor.Brightness.Current!.Value;

        var (enterReq, _) = SignedPost("/api/v1/privacy", """{"action":"enter"}""");
        var enterResp = await _http.SendAsync(enterReq);
        Assert.True(enterResp.IsSuccessStatusCode);
        var enterEnv = ProtocolJson.Deserialize<ApiEnvelope<PrivacyEnterData>>(
            await enterResp.Content.ReadAsStringAsync())!;
        Assert.True(enterEnv.Ok);
        Assert.Equal("active", enterEnv.Data!.State);
        Assert.True(enterEnv.Data.DesktopShown);

        // 幂等：重复 enter 不覆盖快照
        var (enter2Req, _) = SignedPost("/api/v1/privacy", """{"action":"enter"}""");
        var enter2 = ProtocolJson.Deserialize<ApiEnvelope<PrivacyEnterData>>(
            await (await _http.SendAsync(enter2Req)).Content.ReadAsStringAsync())!;
        Assert.False(enter2.Data!.BrightnessSaved);

        var (exitReq, _) = SignedPost("/api/v1/privacy", """{"action":"exit"}""");
        var exit = ProtocolJson.Deserialize<ApiEnvelope<PrivacyExitData>>(
            await (await _http.SendAsync(exitReq)).Content.ReadAsStringAsync())!;
        Assert.True(exit.Ok);
        Assert.Equal("idle", exit.Data!.State);
        Assert.True(exit.Data.BrightnessRestored);

        var after = await StatusAsync();
        Assert.Equal(original, after.Monitors.First(x => x.Id == monitor.Id).Brightness.Current);
    }

    [Fact]
    public async Task CrashRecovery_HostRestart_RestoresBrightness()
    {
        var before = await StatusAsync();
        var monitor = before.Monitors.First(m => m.Brightness.Supported);
        var original = monitor.Brightness.Current!.Value;

        // 1. 进入隐私模式
        var (enterReq, _) = SignedPost("/api/v1/privacy", """{"action":"enter"}""");
        var enter = ProtocolJson.Deserialize<ApiEnvelope<PrivacyEnterData>>(
            await (await _http.SendAsync(enterReq)).Content.ReadAsStringAsync())!;
        // V1.0.2：enter 失败时服务端返回失败信封（PRIVACY_ENTER_FAILED），先断言 Ok 给出可读原因
        Assert.True(enter.Ok, enter.Error?.Message ?? "隐私 enter 失败");
        Assert.Equal("active", enter.Data!.State);

        // 2. 模拟崩溃：直接停掉宿主（不走 exit）
        _host.Dispose();

        // 3. 重启宿主（同一数据目录：设备/快照/状态文件均保留）
        var host2 = new DeskTapHost(new AutoApproveUi());
        try
        {
            host2.Start();

            // 4. 启动自愈应已恢复亮度 —— 通过新宿主验证
            var after = await StatusOnAsync(host2);
            Assert.Equal(
                original,
                after.Monitors.First(x => x.Id == monitor.Id).Brightness.Current);
        }
        finally
        {
            host2.Dispose();
        }
    }

    private async Task<StatusResponse> StatusOnAsync(DeskTapHost target)
    {
        var apiKey = target.Devices.GetApiKey(DeviceId)!;
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var sig = AuthService.ComputeSignature(apiKey, DeviceId, ts, nonce, Array.Empty<byte>());
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status");
        req.Headers.TryAddWithoutValidation("Authorization",
            $"DeskTap {DeviceId}:{ts}:{nonce}:{sig}");
        var resp = await _http.SendAsync(req);
        Assert.True(resp.IsSuccessStatusCode);
        var env = ProtocolJson.Deserialize<ApiEnvelope<StatusResponse>>(
            await resp.Content.ReadAsStringAsync())!;
        Assert.True(env.Ok);
        return env.Data!;
    }

    [Fact]
    public async Task CommandLatency_Loopback_Measured()
    {
        // 预热（TLS 握手）
        await StatusAsync();

        var samples = new List<long>();
        for (var i = 0; i < 12; i++)
        {
            var sw = Stopwatch.StartNew();
            await StatusAsync();
            samples.Add(sw.ElapsedMilliseconds);
        }
        samples.Sort();
        var p50 = samples[samples.Count / 2];
        var p95 = samples[(int)(samples.Count * 0.95)];

        // 桌面指令（会短暂最小化窗口，随后恢复）
        var (showReq, _) = SignedPost("/api/v1/desktop", """{"action":"show"}""");
        var swShow = Stopwatch.StartNew();
        var showResp = await _http.SendAsync(showReq);
        var showMs = swShow.ElapsedMilliseconds;
        Assert.True(showResp.IsSuccessStatusCode);
        var (restoreReq, _) = SignedPost("/api/v1/desktop", """{"action":"restore"}""");
        var swRestore = Stopwatch.StartNew();
        var restoreResp = await _http.SendAsync(restoreReq);
        var restoreMs = swRestore.ElapsedMilliseconds;
        Assert.True(restoreResp.IsSuccessStatusCode);

        // 输出实测数据（dotnet test 日志可见）
        Console.WriteLine($"[PERF] /status p50={p50}ms p95={p95}ms (n={samples.Count}, loopback)");
        Console.WriteLine($"[PERF] /desktop show={showMs}ms restore={restoreMs}ms");
    }
}
