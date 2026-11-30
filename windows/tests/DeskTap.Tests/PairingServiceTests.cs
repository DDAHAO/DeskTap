using DeskTap.Server.Auth;
using DeskTap.Server.Certs;
using DeskTap.Server.Pairing;

namespace DeskTap.Tests;

public sealed class FakePairingUi : IPairingUi
{
    public bool Approve = true;
    public string? LastDeviceId;
    public string? LastDeviceName;

    public Task<bool> ConfirmPairingAsync(string deviceId, string deviceName)
    {
        LastDeviceId = deviceId;
        LastDeviceName = deviceName;
        return Task.FromResult(Approve);
    }
}

public class PairingServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly DeviceStore _devices;
    private readonly FakePairingUi _ui;
    private readonly PairingService _pairing;

    public PairingServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _devices = new DeviceStore(Path.Combine(_dir, "devices.json.enc"));
        _ui = new FakePairingUi();
        _pairing = new PairingService(
            new CertificateProvider(Path.Combine(_dir, "cert.pfx.enc")),
            _devices, "machine-id-1", "TEST-PC", _ui,
            () => 48317,
            tokenTtlSeconds: 2); // 测试用短 TTL
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void CreateOffer_QrContainsAllParams()
    {
        var offer = _pairing.CreateOffer("192.168.1.100");

        Assert.Contains("desktap://pair?v=1", offer.QrText);
        Assert.Contains("id=machine-id-1", offer.QrText);
        Assert.Contains("name=TEST-PC", offer.QrText);
        Assert.Contains("host=192.168.1.100", offer.QrText);
        Assert.Contains("port=48317", offer.QrText);
        Assert.Contains("fp=", offer.QrText);
        Assert.Equal(64, offer.FingerprintHex.Length); // SHA-256 hex
        Assert.True(offer.Token.Length == 64); // 32 字节 hex
    }

    [Fact]
    public async Task Complete_WithCorrectToken_IssuesApiKey()
    {
        var offer = _pairing.CreateOffer("192.168.1.100");

        var (apiKey, status) = await _pairing.CompleteAsync(offer.Token, null, "dev-1", "Pixel 8");

        Assert.Equal(PairCompleteStatus.Ok, status);
        Assert.NotNull(apiKey);
        Assert.Equal(64, apiKey!.Length);
        Assert.Equal("dev-1", _ui.LastDeviceId);
        Assert.True(_devices.IsAuthorized("dev-1"));
    }

    [Fact]
    public async Task Complete_WithNumericCode_AlsoWorks()
    {
        var offer = _pairing.CreateOffer("192.168.1.100");

        Assert.Matches("^\\d{6}$", offer.NumericCode);
        var (apiKey, status) = await _pairing.CompleteAsync(null, offer.NumericCode, "dev-1", "手机");

        Assert.Equal(PairCompleteStatus.Ok, status);
        Assert.NotNull(apiKey);
        Assert.True(_devices.IsAuthorized("dev-1"));
    }

    [Fact]
    public async Task Complete_WrongNumericCode_Fails()
    {
        _pairing.CreateOffer("192.168.1.100");

        var (_, status) = await _pairing.CompleteAsync(null, "000000", "dev-1", "手机");

        Assert.Equal(PairCompleteStatus.TokenInvalid, status);
    }

    [Fact]
    public async Task Complete_TokenIsSingleUse()
    {
        var offer = _pairing.CreateOffer("192.168.1.100");

        var first = await _pairing.CompleteAsync(offer.Token, null, "dev-1", "手机");
        var second = await _pairing.CompleteAsync(offer.Token, null, "dev-2", "手机2");

        Assert.Equal(PairCompleteStatus.Ok, first.Status);
        Assert.Equal(PairCompleteStatus.TokenUsed, second.Status);
        Assert.False(_devices.IsAuthorized("dev-2"));
    }

    [Fact]
    public async Task Complete_UnknownToken_Invalid()
    {
        var (_, status) = await _pairing.CompleteAsync(
            Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
            null, "dev-1", "手机");

        Assert.Equal(PairCompleteStatus.TokenInvalid, status);
    }

    [Fact]
    public async Task Complete_ExpiredToken_Fails()
    {
        var offer = _pairing.CreateOffer("192.168.1.100");
        await Task.Delay(2300); // TTL 2s

        var (_, status) = await _pairing.CompleteAsync(offer.Token, null, "dev-1", "手机");

        Assert.Equal(PairCompleteStatus.TokenExpired, status);
    }

    [Fact]
    public async Task Complete_UserDenies()
    {
        _ui.Approve = false;
        var offer = _pairing.CreateOffer("192.168.1.100");

        var (apiKey, status) = await _pairing.CompleteAsync(offer.Token, null, "dev-1", "手机");

        Assert.Null(apiKey);
        Assert.Equal(PairCompleteStatus.Denied, status);
        Assert.False(_devices.IsAuthorized("dev-1"));
    }

    [Fact]
    public async Task Complete_ReplacesPreviousPairingForSameDevice()
    {
        var offer1 = _pairing.CreateOffer("192.168.1.100");
        var key1 = (await _pairing.CompleteAsync(offer1.Token, null, "dev-1", "手机")).ApiKey;

        var offer2 = _pairing.CreateOffer("192.168.1.100");
        var key2 = (await _pairing.CompleteAsync(offer2.Token, null, "dev-1", "手机-改名")).ApiKey;

        Assert.NotEqual(key1, key2);
        Assert.Single(_devices.GetAll()); // 同 deviceId 只保留一条
        Assert.Equal("手机-改名", _devices.GetAll()[0].DeviceName);
    }

    [Fact]
    public async Task Revoke_RemovesAccess()
    {
        var offer = _pairing.CreateOffer("192.168.1.100");
        await _pairing.CompleteAsync(offer.Token, null, "dev-1", "手机");

        Assert.True(_devices.Revoke("dev-1"));
        Assert.False(_devices.IsAuthorized("dev-1"));
    }
}

/// <summary>
/// P2-01 回归：配对码尝试次数限制 + 令牌原子消费（并发同令牌只有一个成功）。
/// </summary>
public class PairingSecurityTests : IDisposable
{
    private readonly string _dir;
    private readonly DeviceStore _devices;
    private readonly FakePairingUi _ui;
    private readonly PairingService _pairing;

    public PairingSecurityTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _devices = new DeviceStore(Path.Combine(_dir, "devices.json.enc"));
        _ui = new FakePairingUi();
        _pairing = new PairingService(
            new CertificateProvider(Path.Combine(_dir, "cert.pfx.enc")),
            _devices, "machine-id-1", "TEST-PC", _ui, () => 48317, tokenTtlSeconds: 300);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task WrongCode_FiveTimes_InvalidatesToken()
    {
        var offer = _pairing.CreateOffer("192.168.1.100");

        for (var i = 1; i <= 4; i++)
        {
            var (key, status) = await _pairing.CompleteAsync(null, "000000", "dev-1", "手机1");
            Assert.Null(key);
            Assert.Equal(PairCompleteStatus.TokenInvalid, status);
        }

        // 第 5 次错误 → 令牌作废
        var (k5, s5) = await _pairing.CompleteAsync(null, "000000", "dev-1", "手机1");
        Assert.Null(k5);
        Assert.Equal(PairCompleteStatus.RateLimited, s5);

        // 即使此后提交正确令牌也已无效
        var (k6, s6) = await _pairing.CompleteAsync(offer.Token, null, "dev-1", "手机1");
        Assert.Null(k6);
        Assert.Equal(PairCompleteStatus.TokenUsed, s6);
    }

    [Fact]
    public async Task ConcurrentSameToken_OnlyOneSucceeds()
    {
        _ = _pairing.CreateOffer("192.168.1.100");
        var token = _pairing.CreateOffer("192.168.1.100").Token;

        var tasks = Enumerable.Range(0, 8).Select(i =>
            _pairing.CompleteAsync(token, null, $"dev-{i}", $"手机{i}")).ToArray();
        var results = await Task.WhenAll(tasks);

        var okCount = results.Count(r => r.ApiKey is not null);
        Assert.Equal(1, okCount); // 原子消费：并发下只有一个获得 apiKey
        Assert.Contains(results, r => r.Status == PairCompleteStatus.TokenUsed);
    }
}
