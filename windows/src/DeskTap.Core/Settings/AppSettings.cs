using DeskTap.Core.State;

namespace DeskTap.Core.Settings;

/// <summary>PC 端本地设置。</summary>
public sealed class AppSettings
{
    public int Port { get; set; } = 48317;
    public bool SoftwareDimEnabled { get; set; }

    /// <summary>
    /// 用户自定义的设备名称（多电脑场景区分「主力机/笔记本/ workstation」）。
    /// 留空则使用电脑主机名。名称只是显示标签，身份永远是 machineId（不含 IP/主机名派生）。
    /// </summary>
    public string DeviceName { get; set; } = "";

    /// <summary>界面主题：system（跟随系统）/ light / dark。只影响显示，不影响任何控制行为。</summary>
    public string ThemeMode { get; set; } = "system";

    /// <summary>
    /// 隐私模式是否同时静音系统音频（v1.2.0）。逐台电脑独立设置，默认关闭以保持旧版行为；
    /// 开启后隐私进入会先保存原始音量/静音状态再静音，退出按记录精确恢复。
    /// </summary>
    public bool PrivacyMuteAudio { get; set; }

    private string? _dir;

    public static AppSettings Load(string dataDir)
    {
        var s = JsonFile.Load<AppSettings>(Path.Combine(dataDir, "settings.json")) ?? new AppSettings();
        s._dir = dataDir;
        return s;
    }

    public void Save()
    {
        if (_dir is null) return;
        JsonFile.Save(Path.Combine(_dir, "settings.json"), this);
    }

    /// <summary>修改并立即持久化（线程安全）。</summary>
    public void Update(Action<AppSettings> mutate, string dataDir)
    {
        lock (this)
        {
            mutate(this);
            _dir = dataDir;
            Save();
        }
    }
}
