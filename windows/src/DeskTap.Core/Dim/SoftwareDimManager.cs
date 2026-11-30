using DeskTap.Core.Logging;
using DeskTap.Core.Monitors;

namespace DeskTap.Core.Dim;

/// <summary>
/// 软件调暗管理器：维护「显示器 → 等效亮度」映射并统一渲染覆盖层。
/// 仅在用户显式开启软件调暗降级时使用；所有使用点都必须把 method 标记为 software。
/// </summary>
public sealed class SoftwareDimManager : IDimManager
{
    private readonly SoftwareDimOverlay _overlay = new();
    private readonly IMonitorService _monitors;
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _levels = new();

    public SoftwareDimManager(IMonitorService monitors) => _monitors = monitors;

    /// <summary>
    /// 设置单台显示器的软件调暗等级（等效亮度 0-100，0 最暗）。
    /// 返回该显示器的覆盖层是否真实创建且可见——调用方据此如实上报成败。
    /// </summary>
    public bool SetLevel(string monitorId, int level)
    {
        lock (_gate)
        {
            _levels[monitorId] = Math.Clamp(level, 0, 100);
            var served = Render();
            return served.Contains(monitorId);
        }
    }

    /// <summary>移除单台显示器的调暗层。</summary>
    public void Remove(string monitorId)
    {
        lock (_gate)
        {
            _levels.Remove(monitorId);
            Render();
        }
    }

    /// <summary>移除全部调暗层。</summary>
    public void ClearAll()
    {
        lock (_gate)
        {
            _levels.Clear();
            _overlay.Clear();
        }
    }

    /// <summary>当前是否有任何调暗层。</summary>
    public bool HasActive
    {
        get { lock (_gate) return _levels.Count > 0; }
    }

    public IReadOnlyList<(string Id, int Level)> ActiveLevels
    {
        get
        {
            lock (_gate) return _levels.Select(kv => (kv.Key, kv.Value)).ToList();
        }
    }

    /// <summary>渲染全部调暗层，返回实际获得覆盖窗口（或无需覆盖=100%）的显示器 id 集合。</summary>
    private HashSet<string> Render()
    {
        var infos = _monitors.GetMonitors();
        var rects = new List<(string Id, int X, int Y, int Width, int Height, int Level)>();
        var missingBounds = new List<string>();
        foreach (var (id, level) in _levels)
        {
            var info = infos.FirstOrDefault(m => m.Id == id);
            if (info is null) continue; // 显示器已断开 → 跳过其覆盖层
            if (info.Bounds.Width <= 0 || info.Bounds.Height <= 0)
            {
                missingBounds.Add(info.Name);
                continue;
            }
            // N-12：按显示器独立等级渲染（此前全局取最小值导致「单屏设置」失效）
            rects.Add((id, info.Bounds.X, info.Bounds.Y, info.Bounds.Width, info.Bounds.Height, level));
        }
        var served = new HashSet<string>();
        try
        {
            served = _overlay.Apply(rects);
            if (missingBounds.Count > 0)
                Log.Warn($"软件调暗跳过（无显示矩形）: {string.Join(", ", missingBounds)}");
        }
        catch (Exception ex)
        {
            Log.Error("软件调暗渲染失败", ex);
        }
        return served;
    }

    public void Dispose() => _overlay.Dispose();
}
