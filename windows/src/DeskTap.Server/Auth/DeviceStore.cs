using System.Security.Cryptography;
using DeskTap.Core.Logging;
using DeskTap.Server.Infra;

namespace DeskTap.Server.Auth;

/// <summary>一台已授权手机的记录。</summary>
public sealed record AuthorizedDevice
{
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required string ApiKey { get; init; }        // 256-bit hex
    public DateTime PairedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>存储容器（v1.0.2）：设备列表 + 已撤销 id 记忆（N-18：撤销后返回 DEVICE_REVOKED 而非笼统 UNAUTHORIZED）。</summary>
public sealed record DeviceStoreData
{
    public List<AuthorizedDevice> Devices { get; init; } = new();
    public List<string> RevokedIds { get; init; } = new();
}

/// <summary>
/// 已授权设备存储（DPAPI 加密落盘）。密钥仅存本机本用户。
/// </summary>
public sealed class DeviceStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private List<AuthorizedDevice> _devices = new();
    private HashSet<string> _revokedIds = new(StringComparer.Ordinal);

    public event Action? Changed;

    /// <summary>path 为空时使用默认 %LOCALAPPDATA%\DeskTap\devices.json.enc。</summary>
    public DeviceStore(string? path = null)
    {
        _path = path ?? Infra.AppData.DevicesPath;
        var bytes = DpapiStore.UnprotectFromFile(_path);
        if (bytes is not null)
        {
            try
            {
                var data = System.Text.Json.JsonSerializer.Deserialize<DeviceStoreData>(bytes);
                if (data is not null)
                {
                    _devices = data.Devices;
                    _revokedIds = new HashSet<string>(data.RevokedIds, StringComparer.Ordinal);
                }
            }
            catch
            {
                // 旧格式（裸 List<AuthorizedDevice>）兼容读取
                try
                {
                    _devices = System.Text.Json.JsonSerializer.Deserialize<List<AuthorizedDevice>>(bytes)
                        ?? new List<AuthorizedDevice>();
                }
                catch (Exception ex)
                {
                    Log.Warn($"授权设备文件损坏（忽略）: {ex.Message}");
                }
            }
        }
    }

    public List<AuthorizedDevice> GetAll()
    {
        lock (_gate) return _devices.ToList();
    }

    public string? GetApiKey(string deviceId)
    {
        lock (_gate)
            return _devices.FirstOrDefault(d =>
                string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal))?.ApiKey;
    }

    public bool IsAuthorized(string deviceId) => GetApiKey(deviceId) is not null;

    /// <summary>设备是否已被撤销（撤销后重新配对会清除该记忆）。</summary>
    public bool IsRevoked(string deviceId)
    {
        lock (_gate) return _revokedIds.Contains(deviceId);
    }

    public AuthorizedDevice Authorize(string deviceId, string deviceName)
    {
        var apiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var device = new AuthorizedDevice
        {
            DeviceId = deviceId,
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "未命名设备" : deviceName.Trim(),
            ApiKey = apiKey,
        };
        lock (_gate)
        {
            _devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            _revokedIds.Remove(deviceId); // 重新配对 → 撤销记忆清除
            _devices.Add(device);
            PersistLocked();
        }
        Log.Info($"设备已授权: {device.DeviceName} ({device.DeviceId[..Math.Min(8, device.DeviceId.Length)]}…)");
        Changed?.Invoke();
        return device;
    }

    public bool Revoke(string deviceId)
    {
        bool removed;
        lock (_gate)
        {
            var count = _devices.Count;
            _devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            removed = _devices.Count != count;
            _revokedIds.Add(deviceId); // 记忆撤销（后续请求返回 DEVICE_REVOKED）
            PersistLocked();
        }
        if (removed)
        {
            Log.Info($"设备已撤销: {deviceId[..Math.Min(8, deviceId.Length)]}…");
            Changed?.Invoke();
        }
        return removed;
    }

    private void PersistLocked()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new DeviceStoreData
        {
            Devices = _devices,
            RevokedIds = _revokedIds.ToList(),
        });
        DpapiStore.ProtectToFile(_path, System.Text.Encoding.UTF8.GetBytes(json));
    }
}
