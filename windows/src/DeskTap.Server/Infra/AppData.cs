using System.Security.Cryptography;
using DeskTap.Core.Logging;

namespace DeskTap.Server.Infra;

/// <summary>PC 端稳定机器标识（首次运行生成，永不变化）。</summary>
public sealed class MachineIdentity
{
    public string MachineId { get; }
    public string MachineName { get; }

    private MachineIdentity(string machineId, string machineName)
    {
        MachineId = machineId;
        MachineName = machineName;
    }

    public static MachineIdentity LoadOrCreate(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, "machine-id.txt");
        var id = File.Exists(path)
            ? File.ReadAllText(path).Trim()
            : Guid.NewGuid().ToString("D");
        if (string.IsNullOrWhiteSpace(id))
            id = Guid.NewGuid().ToString("D");
        File.WriteAllText(path, id);
        return new MachineIdentity(id, Environment.MachineName);
    }
}

/// <summary>DPAPI 加密的本地存储辅助（当前用户作用域，仅本机本用户可解）。</summary>
public static class DpapiStore
{
    private static readonly byte[] Entropy =
        "DeskTap-Local-Secret-v1"u8.ToArray();

    public static void ProtectToFile(string path, byte[] data)
    {
        var protectedData = System.Security.Cryptography.ProtectedData.Protect(data, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, protectedData);
    }

    public static byte[]? UnprotectFromFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var blob = File.ReadAllBytes(path);
            return System.Security.Cryptography.ProtectedData.Unprotect(blob, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        }
        catch (Exception ex)
        {
            Log.Warn($"DPAPI 解密失败 {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }
}

/// <summary>数据目录约定：%LOCALAPPDATA%\DeskTap（可用环境变量 DESKTAP_DATA_DIR 覆盖，供测试隔离）。</summary>
public static class AppData
{
    public static string Root => Environment.GetEnvironmentVariable("DESKTAP_DATA_DIR")
        is { } dir && !string.IsNullOrWhiteSpace(dir)
            ? dir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskTap");

    public static string LogsDir => Path.Combine(Root, "logs");
    public static string CertPath => Path.Combine(Root, "cert.pfx.enc");
    public static string DevicesPath => Path.Combine(Root, "devices.json.enc");
    public static string PrivacyStatePath => Path.Combine(Root, "privacy-state.json");

    public static void Ensure() => Directory.CreateDirectory(Root);

    public static void DeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { Log.Warn($"删除文件失败 {path}: {ex.Message}"); }
    }
}
