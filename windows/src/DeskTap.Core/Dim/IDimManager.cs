namespace DeskTap.Core.Dim;

/// <summary>软件调暗管理器抽象（测试可替换为空实现）。</summary>
public interface IDimManager : IDisposable
{
    /// <summary>
    /// 设置单台显示器的软件调暗等级（等效亮度 0-100，0 最暗）。
    /// 返回覆盖层是否真实创建并可见——失败必须如实上报，不得冒充硬件亮度成功。
    /// </summary>
    bool SetLevel(string monitorId, int level);

    /// <summary>移除单台显示器的调暗层。</summary>
    void Remove(string monitorId);

    /// <summary>移除全部调暗层。</summary>
    void ClearAll();

    bool HasActive { get; }

    IReadOnlyList<(string Id, int Level)> ActiveLevels { get; }
}
