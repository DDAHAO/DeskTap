using System.Security.Cryptography;
using DeskTap.Core.Logging;
using DeskTap.Server.Auth;
using DeskTap.Server.Certs;

namespace DeskTap.Server.Pairing;

/// <summary>一次配对会话（PC 端发起的 QR 提案）</summary>
public sealed record PairingOffer
{
    public required string Token { get; init; }
    public required string QrText { get; init; }
    public required DateTime ExpiresAtUtc { get; init; }
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required string FingerprintHex { get; init; }

    /// <summary>6 位数字配对码（由令牌派生，用于无法扫码时的手动输入配对）</summary>
    public required string NumericCode { get; init; }
}

/// <summary>配对完成结果</summary>
public enum PairCompleteStatus
{
    Ok,
    TokenInvalid,
    TokenExpired,
    TokenUsed,
    Denied,     // 用户拒绝或确认超时
    RateLimited, // 尝试次数过多，令牌作废（P2-01）
}

/// <summary>配对确认回调（由托盘 UI 实现，弹出确认窗）。</summary>
public interface IPairingUi
{
    /// <summary>请求用户确认配对（60 秒超时）。</summary>
    Task<bool> ConfirmPairingAsync(string deviceId, string deviceName);
}

/// <summary>
/// 安全配对：
///   1. 用户在 PC 托盘点「配对新设备」→ 生成一次性令牌（300s / 单次使用）并显示二维码
///   2. 手机扫码 → POST /pair/complete {token, deviceId, deviceName}
///   /pair/complete 到达 → PC 弹确认窗 → 允许 → 下发长期 apiKey
/// </summary>
public sealed class PairingService
{
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(60);

    /// <summary>同一令牌允许的错误凭证尝试次数（超过即作废令牌，防暴力穷举 6 位码）</summary>
    private const int MaxFailedAttempts = 5;

    /// <summary>同一来源 IP 在时间窗内允许的错误凭证尝试次数（N-19：防攻击者故意作废令牌 DoS）</summary>
    private const int MaxFailedAttemptsPerIp = 15;
    private static readonly TimeSpan PerIpWindow = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly CertificateProvider _certs;
    private readonly DeviceStore _devices;
    private readonly string _machineId;
    private readonly string _machineName;
    private readonly Func<string>? _nameAccessor;
    private readonly IPairingUi _ui;
    private readonly Func<int> _portAccessor;
    private readonly int _tokenTtlSeconds;
    private string? _token;
    private string _code = "";
    private DateTime _tokenExpiry = DateTime.MinValue;
    private bool _tokenUsed;
    private int _failedAttempts;
    private readonly Dictionary<string, List<DateTime>> _failedByIp = new();

    /// <summary>当前对外显示的设备名称（用户自定义优先）；身份仍用 machineId。</summary>
    private string DisplayName => _nameAccessor?.Invoke() ?? _machineName;

    public PairingService(
        CertificateProvider certs,
        DeviceStore devices,
        string machineId,
        string machineName,
        IPairingUi ui,
        Func<int> portAccessor,
        int tokenTtlSeconds = 300,
        Func<string>? nameAccessor = null)
    {
        _certs = certs;
        _devices = devices;
        _machineId = machineId;
        _machineName = machineName;
        _ui = ui;
        _portAccessor = portAccessor;
        _tokenTtlSeconds = tokenTtlSeconds;
        _nameAccessor = nameAccessor;
    }

    public PairingOffer CreateOffer(string localIp)
    {
        lock (_gate)
        {
            _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _tokenUsed = false;
            _failedAttempts = 0;
            _tokenExpiry = DateTime.UtcNow.AddSeconds(_tokenTtlSeconds);
            _code = DeriveCode(_token);
            var port = _portAccessor();
            var exp = new DateTimeOffset(_tokenExpiry).ToUnixTimeSeconds();
            var qr = $"desktap://pair?v=1&id={_machineId}&name={Uri.EscapeDataString(DisplayName)}" +
                     $"&host={localIp}&port={port}&fp={_certs.FingerprintHex}&token={_token}&exp={exp}";
            return new PairingOffer
            {
                Token = _token,
                QrText = qr,
                ExpiresAtUtc = _tokenExpiry,
                Host = localIp,
                Port = port,
                FingerprintHex = _certs.FingerprintHex,
                NumericCode = _code,
            };
        }
    }

    /// <summary>由令牌派生 6 位数字配对码（HMAC-SHA256 截断，非令牌本身）。</summary>
    private static string DeriveCode(string token)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(
            System.Text.Encoding.UTF8.GetBytes("desktap-pair-code"));
        var hash = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(token));
        var value = BitConverter.ToUInt32(hash, 0) % 1000000;
        return value.ToString("D6");
    }

    /// <summary>
    /// 手机端调用 /pair/complete 时走此流程。
    /// 凭证二选一：token（扫码）或 code（手动输入的 6 位配对码，同令牌一次性）。
    /// P2-01：校验+计数+消费在同一个锁内原子完成——
    ///   - 错误凭证累计 5 次即作废令牌（防 6 位码暴力穷举）；
    ///   - 校验通过的请求立即标记已用，并发同令牌只有一个能进入确认流程（消除 TOCTOU）。
    /// </summary>
    public async Task<(string? ApiKey, PairCompleteStatus Status)> CompleteAsync(
        string? token, string? code, string deviceId, string deviceName,
        string? remoteIp = null)
    {
        var consumed = false;
        lock (_gate)
        {
            // N-19：每 IP 限速——同一来源错误尝试过多时优先拒绝，
            // 防止局域网攻击者反复错误凭证把正常用户的令牌故意作废（DoS）
            if (remoteIp is not null)
            {
                if (_failedByIp.TryGetValue(remoteIp, out var window))
                {
                    window.RemoveAll(t => DateTime.UtcNow - t > PerIpWindow);
                    if (window.Count >= MaxFailedAttemptsPerIp)
                    {
                        Log.Warn($"配对请求来源 {remoteIp} 错误尝试过多（{window.Count}），已限速");
                        return (null, PairCompleteStatus.RateLimited);
                    }
                }
            }

            // 已消费/已作废的令牌最先判断（优先返回更明确的 TokenUsed 语义）
            if (_tokenUsed)
                return (null, PairCompleteStatus.TokenUsed);

            if (string.IsNullOrWhiteSpace(_token))
                return (null, PairCompleteStatus.TokenInvalid);

            var credentialOk =
                !string.IsNullOrWhiteSpace(token) &&
                string.Equals(_token, token, StringComparison.Ordinal);
            if (!credentialOk)
            {
                credentialOk =
                    !string.IsNullOrWhiteSpace(code) &&
                    string.Equals(_code, code.Trim(), StringComparison.Ordinal);
            }
            if (!credentialOk)
            {
                _failedAttempts++;
                Log.Warn($"配对凭证错误（{_failedAttempts}/{MaxFailedAttempts}）");
                if (remoteIp is not null)
                {
                    if (!_failedByIp.TryGetValue(remoteIp, out var window))
                        _failedByIp[remoteIp] = window = new List<DateTime>();
                    window.Add(DateTime.UtcNow);
                }
                if (_failedAttempts >= MaxFailedAttempts)
                {
                    // 令牌作废：即使猜中也已无法使用
                    _tokenUsed = true;
                    _token = null;
                    _code = "";
                    Log.Error("配对错误次数超限，令牌已作废");
                    return (null, PairCompleteStatus.RateLimited);
                }
                return (null, PairCompleteStatus.TokenInvalid);
            }

            if (DateTime.UtcNow > _tokenExpiry)
                return (null, PairCompleteStatus.TokenExpired);

            // 校验通过：同一锁内立即消费（单次使用语义在此闭环）
            _tokenUsed = true;
            consumed = true;
        }

        if (!consumed)
            return (null, PairCompleteStatus.TokenUsed);

        try
        {
            var approved = await _ui.ConfirmPairingAsync(deviceId, deviceName).WaitAsync(ConfirmTimeout);
            if (!approved)
            {
                Log.Info($"配对被拒绝: {deviceId}");
                return (null, PairCompleteStatus.Denied);
            }
        }
        catch (TimeoutException)
        {
            Log.Info($"配对确认超时: {deviceId}");
            return (null, PairCompleteStatus.Denied);
        }

        var device = _devices.Authorize(deviceId, deviceName);
        Log.Info($"配对完成: {device.DeviceName}");
        return (device.ApiKey, PairCompleteStatus.Ok);
    }

    /// <summary>配对窗口关闭时作废未使用的令牌。</summary>
    public void InvalidateCurrentToken()
    {
        lock (_gate)
        {
            _token = null;
            _code = "";
            _tokenUsed = true;
        }
    }
}
