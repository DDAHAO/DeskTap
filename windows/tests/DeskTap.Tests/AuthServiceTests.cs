using System.Security.Cryptography;
using System.Text;
using DeskTap.Server.Auth;

namespace DeskTap.Tests;

public class AuthServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly DeviceStore _store;
    private readonly AuthService _auth;
    private const string DeviceId = "11111111-2222-3333-4444-555555555555";
    private string _apiKey;

    public AuthServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new DeviceStore(Path.Combine(_dir, "devices.json.enc"));
        _apiKey = _store.Authorize(DeviceId, "测试手机").ApiKey;
        _auth = new AuthService(_store);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void CrossPlatformVector_MatchesAndroidAndPython()
    {
        // 三方一致性向量：apiKey=64 个 'a'（hex）、空 body；Android 端与独立 Python 实现均产出同一签名
        var apiKey = new string('a', 64);
        var deviceId = "11111111-2222-3333-4444-555555555555";
        var ts = "1732789200000";
        var nonce = "0123456789abcdef0123456789abcdef";

        var sig = AuthService.ComputeSignature(apiKey, deviceId, ts, nonce, Array.Empty<byte>());
        // ComputeSignature 内部对 body 取哈希，空 body 的哈希即 bodyHash，故直接比对整体
        Assert.Equal("9ea8780812e9ee85e433454704a22965f2f4cca774ead18d387723ceb05ba91a", sig);
    }

    private string Sign(string deviceId, string ts, string nonce, byte[] body, string? key = null)
        => AuthService.ComputeSignature(key ?? _apiKey, deviceId, ts, nonce, body);

    private string Header(string deviceId, string ts, string nonce, byte[] body, string? key = null) =>
        $"DeskTap {deviceId}:{ts}:{nonce}:{Sign(deviceId, ts, nonce, body, key)}";

    [Fact]
    public void ValidSignature_Passes()
    {
        var body = Encoding.UTF8.GetBytes("{\"action\":\"show\"}");
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var result = _auth.Authenticate(Header(DeviceId, ts, nonce, body), body);

        Assert.Equal(AuthCode.Ok, result);
    }

    [Fact]
    public void TamperedBody_Fails()
    {
        var body = Encoding.UTF8.GetBytes("{\"action\":\"show\"}");
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var header = Header(DeviceId, ts, nonce, body);
        var tampered = Encoding.UTF8.GetBytes("{\"action\":\"restore\"}");

        var result = _auth.Authenticate(header, tampered);

        Assert.Equal(AuthCode.BadSignature, result);
    }

    [Fact]
    public void WrongApiKey_Fails()
    {
        var body = Array.Empty<byte>();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var wrongKey = Convert.ToHexString(SHA256.HashData("wrong"u8.ToArray())).ToLowerInvariant();

        var result = _auth.Authenticate(Header(DeviceId, ts, nonce, body, wrongKey), body);

        Assert.Equal(AuthCode.BadSignature, result);
    }

    [Fact]
    public void StaleTimestamp_Fails()
    {
        var body = Array.Empty<byte>();
        var ts = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 121_000).ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var result = _auth.Authenticate(Header(DeviceId, ts, nonce, body), body);

        Assert.Equal(AuthCode.BadTimestamp, result);
    }

    [Fact]
    public void FutureTimestamp_Fails()
    {
        var body = Array.Empty<byte>();
        var ts = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 121_000).ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var result = _auth.Authenticate(Header(DeviceId, ts, nonce, body), body);

        Assert.Equal(AuthCode.BadTimestamp, result);
    }

    [Fact]
    public void Replay_Nonce_Fails()
    {
        var body = Encoding.UTF8.GetBytes("{\"value\":1}");
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var header = Header(DeviceId, ts, nonce, body);

        Assert.Equal(AuthCode.Ok, _auth.Authenticate(header, body));
        Assert.Equal(AuthCode.ReplayDetected, _auth.Authenticate(header, body));
    }

    [Fact]
    public void UnknownDevice_Fails()
    {
        var body = Array.Empty<byte>();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var other = "aaaaaaaa-0000-0000-0000-000000000000";

        var result = _auth.Authenticate(Header(other, ts, nonce, body), body);

        Assert.Equal(AuthCode.Unauthorized, result);
    }

    [Fact]
    public void MissingOrMalformedHeader_Fails()
    {
        Assert.Equal(AuthCode.MissingHeader, _auth.Authenticate(null, Array.Empty<byte>()));
        Assert.Equal(AuthCode.MissingHeader, _auth.Authenticate("", Array.Empty<byte>()));
        Assert.Equal(AuthCode.Malformed, _auth.Authenticate("Bearer abc", Array.Empty<byte>()));
        Assert.Equal(AuthCode.Malformed, _auth.Authenticate("DeskTap a:b:c", Array.Empty<byte>()));
    }

    [Fact]
    public void RevokedDevice_Fails()
    {
        _store.Revoke(DeviceId);
        var body = Array.Empty<byte>();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var result = _auth.Authenticate(Header(DeviceId, ts, nonce, body), body);

        // V1.0.2 适配（N-18）：撤销语义从笼统 UNAUTHORIZED 收紧为明确的 DEVICE_REVOKED
        // （协议 §3 同步定义；未配对设备仍为 UNAUTHORIZED，语义区分更准确）
        Assert.Equal(AuthCode.Revoked, result);
        Assert.Equal("DEVICE_REVOKED", AuthCodeText.ToCode(result));
    }
}
