using System.Net;
using System.Net.Http;
using System.Text;
using DeskTap.Server;
using DeskTap.Server.Auth;
using DeskTap.Server.HttpApi;
using Xunit;

namespace DeskTap.Tests;

/// <summary>
/// /audio HTTP 契约（V1.2.0）：认证、参数校验、未确认语义与「目标状态已满足」的空操作。
/// 本测试**不改变**系统音频状态：只发送与当前真实状态一致的目标，避免测试改变用户现场。
/// </summary>
[Collection("Integration")]
public class AudioHttpSemanticsTests : IDisposable
{
    private const string DeviceId = "11111111-7777-8888-9999-000000000088";

    private readonly string _dir;
    private readonly DeskTapHost _host;
    private readonly HttpClient _http;

    public AudioHttpSemanticsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", _dir);
        Core.Logging.Log.Init(Path.Combine(_dir, "logs"));
        var port = 48410 + Random.Shared.Next(40);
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

    private async Task PairAsync()
    {
        var offer = _host.CreatePairingOffer();
        var body = ProtocolJson.Serialize(new PairCompleteRequest(offer.Token, DeviceId, "音频HTTP测试手机"));
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType =
            System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json");
        var resp = await _http.PostAsync("/api/v1/pair/complete", content);
        Assert.True(resp.IsSuccessStatusCode, $"配对失败: {resp.StatusCode}");
    }

    private async Task<(HttpStatusCode Status, T? Data, ApiErrorDto? Error)> Send<T>(
        HttpMethod method, string path, object? payload, bool auth = true) where T : class
    {
        var body = payload is null
            ? Array.Empty<byte>()
            : Encoding.UTF8.GetBytes(ProtocolJson.Serialize(payload));
        var req = new HttpRequestMessage(method, path);
        if (body.Length > 0)
        {
            req.Content = new ByteArrayContent(body);
            req.Content.Headers.ContentType =
                System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json");
        }
        if (auth)
        {
            var apiKey = _host.Devices.GetApiKey(DeviceId)!;
            var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))
                .ToLowerInvariant();
            var sig = AuthService.ComputeSignature(apiKey, DeviceId, ts, nonce, body);
            req.Headers.TryAddWithoutValidation("Authorization", $"DeskTap {DeviceId}:{ts}:{nonce}:{sig}");
        }
        var resp = await _http.SendAsync(req);
        var json = await resp.Content.ReadAsStringAsync();
        var envelope = ProtocolJson.Deserialize<ApiEnvelope<T>>(json);
        return (resp.StatusCode, envelope?.Data, envelope?.Error);
    }

    [Fact]
    public async Task Status_And_Get_ExposeRealAudioState()
    {
        await PairAsync();

        var (statusCode, status, _) = await Send<StatusResponse>(HttpMethod.Get, "/api/v1/status", null);
        Assert.Equal(HttpStatusCode.OK, statusCode);
        Assert.NotNull(status);
        Assert.NotNull(status!.Audio);
        Assert.False(status.PendingRestore.Audio);

        var (getCode, get, error) = await Send<AudioResponseData>(
            HttpMethod.Post, "/api/v1/audio", new AudioRequest("get"));
        Assert.Equal(HttpStatusCode.OK, getCode);
        Assert.Null(error);
        Assert.NotNull(get);
        Assert.Equal("get", get!.Action);
        Assert.Equal(status.Audio!.EndpointId, get.EndpointId);

        if (!get.Available) return; // 本机无音频设备时只验证「如实报告不可用」

        // 幂等：把当前真实音量/静音状态原样再设一次，不应改变现场
        var sameVolume = await Send<AudioResponseData>(
            HttpMethod.Post, "/api/v1/audio", new AudioRequest("set", get.Volume));
        Assert.Equal(HttpStatusCode.OK, sameVolume.Status);
        Assert.Equal("no_op", sameVolume.Data!.Outcome);
        Assert.Equal(get.Volume, sameVolume.Data.Volume);

        var sameMute = await Send<AudioResponseData>(
            HttpMethod.Post, "/api/v1/audio",
            new AudioRequest(get.Muted == true ? "mute" : "unmute"));
        Assert.Equal(HttpStatusCode.OK, sameMute.Status);
        Assert.Equal("no_op", sameMute.Data!.Outcome);
        Assert.Equal(get.Muted, sameMute.Data.Muted);
        Assert.Equal(get.Volume, sameMute.Data.Volume); // 静音不改变音量数值
    }

    [Fact]
    public async Task Audio_RejectsInvalidParameters_And_RequiresAuth()
    {
        await PairAsync();

        var unknown = await Send<AudioResponseData>(
            HttpMethod.Post, "/api/v1/audio", new AudioRequest("toggle"));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);
        Assert.Equal("INVALID_PARAM", unknown.Error?.Code);

        var badVolume = await Send<AudioResponseData>(
            HttpMethod.Post, "/api/v1/audio", new AudioRequest("set", 101));
        Assert.Equal(HttpStatusCode.BadRequest, badVolume.Status);
        Assert.Equal("INVALID_PARAM", badVolume.Error?.Code);

        var missingVolume = await Send<AudioResponseData>(
            HttpMethod.Post, "/api/v1/audio", new AudioRequest("set"));
        Assert.Equal(HttpStatusCode.BadRequest, missingVolume.Status);
        Assert.Equal("INVALID_PARAM", missingVolume.Error?.Code);

        var anonymous = await Send<AudioResponseData>(
            HttpMethod.Post, "/api/v1/audio", new AudioRequest("get"), auth: false);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.Status);
    }

    [Fact]
    public async Task CorruptRecoveryStore_MinimumRejected_StoreFaultExposed_OtherFeaturesUnaffected()
    {
        await PairAsync();
        // AUD-01：损坏恢复文件 → minimum 拒绝 + store_fault 贯通到 HTTP 响应与 /status
        File.WriteAllText(Path.Combine(_dir, "audio-recovery.json"), "{broken-json");

        var (minCode, min, _) = await Send<AudioResponseData>(
            HttpMethod.Post, "/api/v1/audio", new AudioRequest("minimum"));
        Assert.Equal(HttpStatusCode.OK, minCode);
        Assert.False(min!.Success);
        Assert.Equal("failed", min.Outcome);
        Assert.NotNull(min.StoreFault);

        var (_, status, _) = await Send<StatusResponse>(HttpMethod.Get, "/api/v1/status", null);
        Assert.NotNull(status!.Audio);
        Assert.NotNull(status.Audio!.StoreFault);

        // 音频存储异常不得拖垮其他功能：亮度查询与状态仍正常
        var (bCode, brightness, _) = await Send<BrightnessResponseData>(
            HttpMethod.Post, "/api/v1/brightness", new BrightnessRequest("get"));
        Assert.Equal(HttpStatusCode.OK, bCode);
        Assert.NotNull(brightness);

        // 普通音量调节不受存储异常影响（幂等写回当前值，不改变现场）
        var (_, get, _) = await Send<AudioResponseData>(
            HttpMethod.Post, "/api/v1/audio", new AudioRequest("get"));
        if (get!.Available)
        {
            var (setCode, set, _) = await Send<AudioResponseData>(
                HttpMethod.Post, "/api/v1/audio", new AudioRequest("set", get.Volume));
            Assert.Equal(HttpStatusCode.OK, setCode);
            Assert.True(set!.Success);
            Assert.Null(set.StoreFault);
        }
    }

    [Fact]
    public async Task FaultedAudioWorker_StatusAndBrightnessStillAvailable()
    {
        await PairAsync();
        // AUD-02：音频工作线程降级不得无条件拖垮整个 Agent
        var backendField = typeof(DeskTap.Core.Audio.AudioService)
            .GetField("_backend", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var backend = (DeskTap.Core.Audio.CoreAudioBackend)backendField.GetValue(_host.Audio)!;
        var workerField = typeof(DeskTap.Core.Audio.CoreAudioBackend)
            .GetField("_worker", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var worker = (DeskTap.Core.Audio.MtaWorker)workerField.GetValue(backend)!;
        using var gate = new ManualResetEventSlim(false);
        try
        {
            Record.Exception(() => worker.Invoke(() => { gate.Wait(); return 0; }, 100));
        }
        finally { gate.Set(); }
        Assert.True(worker.IsFaulted);

        var (statusCode, status, _) = await Send<StatusResponse>(HttpMethod.Get, "/api/v1/status", null);
        Assert.Equal(HttpStatusCode.OK, statusCode);
        Assert.NotNull(status);

        var (bCode, _, _) = await Send<BrightnessResponseData>(
            HttpMethod.Post, "/api/v1/brightness", new BrightnessRequest("get"));
        Assert.Equal(HttpStatusCode.OK, bCode);
    }
}
