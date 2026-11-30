using System.Collections.Concurrent;
using System.Security.Cryptography;
using DeskTap.Core.Logging;

namespace DeskTap.Server.Auth;

/// <summary>认证结果</summary>
public enum AuthCode
{
    Ok,
    MissingHeader,
    Malformed,
    Unauthorized,      // 设备未配对
    Revoked,           // 设备已被撤销（v1.0.2 起真实区分，N-18）
    BadSignature,
    BadTimestamp,      // 超出时钟窗
    ReplayDetected,    // nonce 重复
}

/// <summary>认证失败详情（协议 error.code）</summary>
public static class AuthCodeText
{
    public static string ToCode(AuthCode c) => c switch
    {
        AuthCode.Ok => "",
        AuthCode.MissingHeader => "UNAUTHORIZED",
        AuthCode.Malformed => "UNAUTHORIZED",
        AuthCode.Unauthorized => "UNAUTHORIZED",
        AuthCode.Revoked => "DEVICE_REVOKED",
        AuthCode.BadSignature => "BAD_SIGNATURE",
        AuthCode.BadTimestamp => "BAD_TIMESTAMP",
        AuthCode.ReplayDetected => "REPLAY_DETECTED",
        _ => "UNAUTHORIZED",
    };

    public static string ToMessage(AuthCode c) => c switch
    {
        AuthCode.MissingHeader => "缺少认证头",
        AuthCode.Malformed => "认证头格式错误",
        AuthCode.Unauthorized => "设备未授权",
        AuthCode.Revoked => "设备已被撤销授权，请重新配对",
        AuthCode.BadSignature => "请求签名校验失败",
        AuthCode.BadTimestamp => "请求时间戳超出允许范围（请检查两端时钟）",
        AuthCode.ReplayDetected => "检测到重放请求",
        _ => "认证失败",
    };
}

/// <summary>
/// HMAC 请求认证：防伪造 + 防重放（时间窗 ±120s，nonce 去重 300s）。
/// 签名串：deviceId \n timestampMs \n nonceHex \n SHA256Hex(body)
/// </summary>
public sealed class AuthService
{
    private const long ClockSkewMs = 120_000;
    private static readonly TimeSpan NonceTtl = TimeSpan.FromSeconds(300);

    private readonly DeviceStore _devices;
    private readonly ConcurrentDictionary<string, DateTime> _nonces = new();
    private DateTime _lastSweep = DateTime.UtcNow;

    public AuthService(DeviceStore devices) => _devices = devices;

    /// <summary>签名计算（Android 端使用相同算法，此处也用于测试）。</summary>
    public static string ComputeSignature(string apiKey, string deviceId, string timestampMs, string nonceHex, byte[] body)
    {
        var bodyHash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        var payload = $"{deviceId}\n{timestampMs}\n{nonceHex}\n{bodyHash}";
        using var hmac = new HMACSHA256(Convert.FromHexString(apiKey));
        var sig = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(sig).ToLowerInvariant();
    }

    public AuthCode Authenticate(string? authHeader, byte[] body)
    {
        var result = AuthenticateCore(authHeader, body);
        SweepNoncesIfNeeded();
        return result;
    }

    private AuthCode AuthenticateCore(string? authHeader, byte[] body)
    {
        if (string.IsNullOrWhiteSpace(authHeader))
            return AuthCode.MissingHeader;

        var parts = authHeader.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !string.Equals(parts[0], "DeskTap", StringComparison.Ordinal))
            return AuthCode.Malformed;

        var segments = parts[1].Split(':');
        if (segments.Length != 4)
            return AuthCode.Malformed;

        var (deviceId, tsStr, nonce, sig) = (segments[0], segments[1], segments[2], segments[3]);

        var apiKey = _devices.GetApiKey(deviceId);
        if (apiKey is null)
        {
            // N-18：区分「从未配对/已删除」与「明确撤销」——客户端据此前瞻性引导重新配对
            return _devices.IsRevoked(deviceId) ? AuthCode.Revoked : AuthCode.Unauthorized;
        }

        // 先验签，再做时间/nonce 检查（避免未认证请求污染 nonce 缓存）
        var expected = ComputeSignature(apiKey, deviceId, tsStr, nonce, body);
        if (!CryptFixedTimeEquals(expected, sig))
            return AuthCode.BadSignature;

        if (!long.TryParse(tsStr, out var ts))
            return AuthCode.BadTimestamp;
        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts) > ClockSkewMs)
            return AuthCode.BadTimestamp;

        if (nonce.Length < 16)
            return AuthCode.Malformed;
        if (!_nonces.TryAdd(nonce, DateTime.UtcNow))
            return AuthCode.ReplayDetected;

        return AuthCode.Ok;
    }

    private void SweepNoncesIfNeeded()
    {
        var now = DateTime.UtcNow;
        if (now - _lastSweep < TimeSpan.FromSeconds(30)) return;
        _lastSweep = now;
        foreach (var kv in _nonces)
        {
            if (now - kv.Value > NonceTtl)
                _nonces.TryRemove(kv.Key, out _);
        }
    }

    private static bool CryptFixedTimeEquals(string aHex, string bHex)
    {
        try
        {
            var a = Convert.FromHexString(aHex);
            var b = Convert.FromHexString(bHex);
            return CryptographicOperations.FixedTimeEquals(a, b);
        }
        catch
        {
            return false;
        }
    }
}
