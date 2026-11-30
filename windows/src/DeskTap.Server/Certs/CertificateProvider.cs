using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DeskTap.Core.Logging;
using DeskTap.Server.Infra;

namespace DeskTap.Server.Certs;

/// <summary>
/// 自签 TLS 证书：首次运行生成（RSA 2048 / 20 年有效），PFX 用 DPAPI 加密落盘。
/// 手机端通过二维码/mDNS TXT 中的指纹（SHA-256）校验，建立局域网内信任链。
/// </summary>
public sealed class CertificateProvider
{
    private const string CertSubject = "CN=DeskTap Local Service";

    private readonly object _gate = new();
    private readonly string _certPath;
    private X509Certificate2? _cert;
    private string? _fingerprintHex;

    /// <summary>certPath 为空时使用默认 %LOCALAPPDATA%\DeskTap\cert.pfx.enc。</summary>
    public CertificateProvider(string? certPath = null)
    {
        _certPath = certPath ?? Infra.AppData.CertPath;
    }

    public string FingerprintHex
    {
        get
        {
            lock (_gate)
            {
                if (_fingerprintHex is null)
                {
                    var cert = GetOrCreate();
                    var fp = cert.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                    _fingerprintHex = Convert.ToHexString(fp).ToLowerInvariant();
                }
                return _fingerprintHex;
            }
        }
    }

    /// <summary>带私钥的服务器证书（用于 Kestrel HTTPS）。</summary>
    public X509Certificate2 ServerCertificate => GetOrCreate();

    public void Reset() // 撤销/重建场景（预留）
    {
        lock (_gate)
        {
            _cert = null;
            _fingerprintHex = null;
            Infra.AppData.DeleteFile(_certPath);
        }
    }

    private X509Certificate2 GetOrCreate()
    {
        lock (_gate)
        {
            if (_cert is not null) return _cert;

            var loaded = LoadFromDisk();
            if (loaded is not null)
            {
                _cert = loaded;
                _fingerprintHex = null;
                return _cert;
            }

            var created = Generate();
            _cert = created;
            _fingerprintHex = null;
            return _cert;
        }
    }

    private X509Certificate2? LoadFromDisk()
    {
        var bytes = DpapiStore.UnprotectFromFile(_certPath);
        if (bytes is null) return null;
        try
        {
            return X509CertificateLoader.LoadPkcs12(
                bytes, null,
                X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
        }
        catch (Exception ex)
        {
            Log.Warn($"证书文件损坏，重新生成: {ex.Message}");
            return null;
        }
    }

    private X509Certificate2 Generate()
    {
        Log.Info("生成新的自签 TLS 证书…");
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            CertSubject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(
            // P3-02：服务器证书不是 CA——BasicConstraints 标记 CA=false（对 pin 场景语义不变，
            // 仅修正证书形状；已安装实例的旧证书不做强制轮换，避免破坏已配对设备的指纹 pin）
            new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") /* serverAuth */ }, true));
        // 不设 SAN：手机端仅校验证书指纹（pin），不依赖主机名校验链

        var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddYears(20));

        var pfx = cert.Export(X509ContentType.Pfx);
        DpapiStore.ProtectToFile(_certPath, pfx);
        Log.Info("TLS 证书已生成并加密保存");
        return X509CertificateLoader.LoadPkcs12(
            pfx, null,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
    }
}
