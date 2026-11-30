using System.Text;

namespace DeskTap.Core.Logging;

/// <summary>轻量级本地日志：控制台 + 按天滚动文件。日志失败绝不影响业务。</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _dir;

    public static void Init(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            _dir = dir;
            // 清理 14 天前的旧日志
            foreach (var f in Directory.GetFiles(dir, "app-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(f); // app-20261128
                if (name.Length >= 12 && DateTime.TryParseExact(
                        name[^8..], "yyyyMMdd", null,
                        System.Globalization.DateTimeStyles.None, out var d) &&
                    d < DateTime.Today.AddDays(-14))
                {
                    File.Delete(f);
                }
            }
        }
        catch
        {
            // 忽略：日志目录不可用时仅输出控制台
        }
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg, Exception? ex = null)
        => Write("ERROR", ex is null ? msg : $"{msg} :: {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}";
        try { Console.WriteLine(line); } catch { /* 无控制台场景（WinExe） */ }
        lock (Gate)
        {
            if (_dir is null) return;
            try
            {
                File.AppendAllText(
                    Path.Combine(_dir, $"app-{DateTime.Now:yyyyMMdd}.log"),
                    line + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch
            {
                // 磁盘写入失败静默忽略
            }
        }
    }
}
