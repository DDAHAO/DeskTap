using DeskTap.Server;
using DeskTap.Server.Pairing;

// ============================================================================
// 跨端 E2E 宿主 harness（回归测试用）：
//   启动真实的 DeskTap 服务端（真实 Kestrel + HMAC 认证 + 证书 pin 目标），
//   自动确认配对（模拟人工点击「允许」），把配对二维码与连接信息写到指定文件，
//   供测试脚本注入 Android 模拟器深链（desktap://pair）并做带签名的独立复核探测。
//
// 用法: E2EHost <dataDir> <port> <qrFile> [androidHost=10.0.2.2] [infoFile] [lifetimeMin=10]
//
// infoFile 会被写成 JSON：{ machineId, machineName, fingerprint, port, qr, devices:[{deviceId, apiKey}] }
// ——apiKey 供测试脚本以「另一台控制器」的身份独立复核电脑端真实状态，
//   从而不依赖手机 UI 的文字判断成败。
// 退出码: 0 = 正常退出；非 0 = 启动失败
// ============================================================================

var dataDir = args.ElementAtOrDefault(0) ?? throw new ArgumentException("缺少 dataDir");
var port = int.TryParse(args.ElementAtOrDefault(1), out var p) ? p : 48888;
var qrFile = args.ElementAtOrDefault(2) ?? throw new ArgumentException("缺少 qrFile");
var androidHost = args.ElementAtOrDefault(3) ?? "10.0.2.2"; // 模拟器访问宿主机回环的固定地址
var infoFile = args.ElementAtOrDefault(4) ?? Path.ChangeExtension(qrFile, ".info.json");
var lifetimeMin = int.TryParse(args.ElementAtOrDefault(5), out var lm) ? lm : 10;

Environment.SetEnvironmentVariable("DESKTAP_DATA_DIR", dataDir);
Directory.CreateDirectory(dataDir);
DeskTap.Core.State.JsonFile.Save(Path.Combine(dataDir, "settings.json"),
    new DeskTap.Core.Settings.AppSettings { Port = port });
DeskTap.Core.Logging.Log.Init(Path.Combine(dataDir, "logs"));

string qr = "";
var paired = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
var deviceKeys = new List<PairedDevice>();
var gate = new object();

var host = new DeskTapHost(new AutoApproveUi());
host.Devices.Changed += () =>
{
    lock (gate)
    {
        deviceKeys.Clear();
        foreach (var d in host.Devices.GetAll())
            deviceKeys.Add(new PairedDevice(d.DeviceId, d.DeviceName, d.ApiKey));
    }
    WriteInfo();
    var last = host.Devices.GetAll().LastOrDefault();
    if (last is not null) paired.TrySetResult(last.DeviceName);
};
host.Start();

// 复用既有配对（stay 模式/视觉取证）时，启动即导出当前设备凭据，便于独立签名复核
lock (gate)
{
    foreach (var d in host.Devices.GetAll())
        deviceKeys.Add(new PairedDevice(d.DeviceId, d.DeviceName, d.ApiKey));
}
WriteInfo();

if (!string.IsNullOrEmpty(host.StartError))
{
    Console.Error.WriteLine($"E2E-ERROR: {host.StartError}");
    return 2;
}

// DeskTapHost.CreatePairingOffer() 使用本机局域网 IP；模拟器经 10.0.2.2 访问宿主回环，
// 这里重写 QR 的 host 字段（其余参数不变）
var lanOffer = host.CreatePairingOffer();
qr = System.Text.RegularExpressions.Regex.Replace(lanOffer.QrText, "(host=)([^&]+)", $"${{1}}{androidHost}");
var offer = lanOffer with { QrText = qr, Host = androidHost };
await File.WriteAllTextAsync(qrFile, offer.QrText);
await File.WriteAllTextAsync(Path.Combine(dataDir, "e2e-qr.txt"), offer.QrText);
WriteInfo();
Console.WriteLine($"E2E-READY port={port} qr={qrFile} info={infoFile}");
Console.WriteLine($"E2E-QR {offer.QrText}");
Console.WriteLine($"E2E-ID machineId={host.Identity.MachineId} fp={host.Certs.FingerprintHex} name={host.DisplayName}");

var pairedName = "（未等待新配对）";
if (args.ElementAtOrDefault(6) == "stay")
    Console.WriteLine("E2E-STAY 跳过新配对等待（用于复用既有配对的视觉取证）");
else
    pairedName = await paired.Task.WaitAsync(TimeSpan.FromMinutes(4));
Console.WriteLine($"E2E-PAIRED {pairedName}");

// 保持运行，等待测试脚本驱动指令并取证；收到退出信号后结束
await Task.Delay(TimeSpan.FromMinutes(lifetimeMin));
host.Dispose();
return 0;

void WriteInfo()
{
    PairedDevice[] snapshot;
    lock (gate) snapshot = deviceKeys.ToArray();
    // 显式键名（不依赖命名策略），供 Python 测试脚本稳定读取
    var info = new System.Collections.Generic.Dictionary<string, object>
    {
        ["machineId"] = host.Identity.MachineId,
        ["machineName"] = host.Identity.MachineName,
        ["displayName"] = host.DisplayName,
        ["fingerprint"] = host.Certs.FingerprintHex,
        ["port"] = port,
        ["dataDir"] = dataDir,
        ["qr"] = qr,
        ["devices"] = snapshot.Select(d => new System.Collections.Generic.Dictionary<string, string>
        {
            ["deviceId"] = d.DeviceId,
            ["deviceName"] = d.DeviceName,
            ["apiKey"] = d.ApiKey,
        }).ToArray(),
    };
    try
    {
        File.WriteAllText(infoFile,
            System.Text.Json.JsonSerializer.Serialize(info, new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,

            }));
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"E2E-INFO-WRITE-FAILED {ex.Message}");
    }
}

internal sealed record PairedDevice(string DeviceId, string DeviceName, string ApiKey);

/// <summary>自动确认所有配对请求（E2E 专用；生产宿主弹窗由人确认）。</summary>
internal sealed class AutoApproveUi : IPairingUi
{
    public Task<bool> ConfirmPairingAsync(string deviceId, string deviceName)
    {
        Console.WriteLine($"E2E-CONFIRM {deviceId} {deviceName}");
        return Task.FromResult(true);
    }
}
