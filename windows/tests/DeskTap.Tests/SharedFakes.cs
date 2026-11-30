using DeskTap.Server.Pairing;

namespace DeskTap.Tests;

/// <summary>测试共享替身：自动同意配对的 UI。</summary>
public sealed class AutoApproveUi : IPairingUi
{
    public Task<bool> ConfirmPairingAsync(string deviceId, string deviceName) => Task.FromResult(true);
}
