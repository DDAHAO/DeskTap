namespace DeskTap.Core.Desktop;

/// <summary>
/// 跨进程保留的窗口所有权记录。
/// 只存身份（pid + 进程启动时刻 + 类名 + 标题），不存句柄——句柄在进程重启后必然失效，
/// 恢复时按身份重新解析，杜绝句柄复用误恢复。
/// </summary>
public sealed record DurableWindow
{
    public uint Pid { get; init; }

    /// <summary>进程启动时刻（防 pid 复用：重启后同一 pid 可能属于另一个进程）</summary>
    public DateTime PidStartedAtUtc { get; init; }

    public string ClassName { get; init; } = "";

    public string Title { get; init; } = "";

    /// <summary>来源：desktop（显示桌面指令）/ privacy（隐私模式）</summary>
    public string Origin { get; init; } = "desktop";

    public DateTime MinimizedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>窗口所有权文件内容（window-ownership.json）</summary>
public sealed record WindowOwnershipData
{
    public int Version { get; init; } = 1;
    public List<DurableWindow> Windows { get; init; } = new();
}

/// <summary>
/// 窗口所有权持久化。删除失败必须如实返回，调用方不得把「未清除」当作「已清除」。
/// </summary>
public sealed class WindowOwnershipStore
{
    private readonly string? _path;

    /// <summary>path 为 null 时持久化关闭（仅内存，供无磁盘依赖的探针/单测使用）。</summary>
    public WindowOwnershipStore(string? path) => _path = path;

    public bool Enabled => _path is not null;

    public List<DurableWindow> Load()
    {
        if (_path is null) return new List<DurableWindow>();
        try
        {
            return State.JsonFile.Load<WindowOwnershipData>(_path)?.Windows
                   ?? new List<DurableWindow>();
        }
        catch (Exception ex)
        {
            Logging.Log.Error("读取窗口所有权记录失败（按无记录处理，不丢弃磁盘文件）", ex);
            return new List<DurableWindow>();
        }
    }

    public bool Save(IReadOnlyList<DurableWindow> windows)
    {
        if (_path is null) return true;
        try
        {
            State.JsonFile.Save(_path, new WindowOwnershipData { Windows = windows.ToList() });
            return true;
        }
        catch (Exception ex)
        {
            Logging.Log.Error("保存窗口所有权记录失败（恢复能力降级，必须留痕）", ex);
            return false;
        }
    }

    /// <summary>清除持久记录；返回是否真正清除成功（false = 文件仍在，下次启动仍会尝试恢复）。</summary>
    public bool Clear()
    {
        if (_path is null) return true;
        var ok = State.JsonFile.Delete(_path);
        if (!ok) Logging.Log.Warn("窗口所有权记录清除未完成，下次启动仍会按记录核对恢复");
        return ok;
    }
}

/// <summary>单条待恢复窗口的视图（/status pending 详情与托盘诊断用）</summary>
public sealed record PendingWindowInfo(uint Pid, string Title, string ClassName, string Origin);
