namespace DeskTap.App.Ui;

/// <summary>把底层启动异常翻译成用户能理解的中文提示（日志中保留原始异常）。</summary>
internal static class ServiceErrorText
{
    public static string Friendly(string? error, int port)
    {
        if (string.IsNullOrWhiteSpace(error)) return "";
        if (port is < 1024 or > 65535)
            return $"端口 {port} 无效（有效范围 1024–65535），请在设置中修正后重启 DeskTap";
        if (error.Contains("address already in use", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("Only one usage of each socket address", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("AddressInUse", StringComparison.OrdinalIgnoreCase))
            return $"端口 {port} 已被其他程序占用，请关闭占用程序或在设置中改用其他端口";
        if (error.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            return $"没有权限监听端口 {port}，请改用 1024 以上的端口";
        if (error.Contains("certificate", StringComparison.OrdinalIgnoreCase))
            return "TLS 证书加载失败，请检查本机证书文件或重新运行 DeskTap";
        return error.Length > 160 ? error[..160] + "…" : error;
    }
}
