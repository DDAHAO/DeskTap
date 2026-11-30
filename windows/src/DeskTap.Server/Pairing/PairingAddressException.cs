namespace DeskTap.Server.Pairing;

/// <summary>
/// 找不到可以下发到手机的局域网地址时抛出：此时宁可让 UI 提示原因，
/// 也不能回退 127.0.0.1 或 TUN 地址——前者手机连不上，后者会被手机的局域网校验拒绝。
/// </summary>
public sealed class PairingAddressException : Exception
{
    public const string MessageText =
        "未找到局域网地址（可能被代理/TUN 虚拟网卡占用）。请临时关闭 Clash/Mihomo 的 TUN 模式后刷新二维码，" +
        "或在手机端手动输入电脑的局域网 IP。";

    public PairingAddressException() : base(MessageText) { }

    public PairingAddressException(string message) : base(message) { }
}