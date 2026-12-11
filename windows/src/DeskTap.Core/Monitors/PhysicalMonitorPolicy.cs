namespace DeskTap.Core.Monitors;

/// <summary>
/// 物理监视器句柄的保留 / 释放判定（DDC 零句柄兼容）。
///
/// 背景：部分 NVIDIA DisplayPort 驱动栈下，GetPhysicalMonitorsFromHMONITOR 返回
/// hPhysicalMonitor = 0，但只读探测证实该 0 仍是可用的 DDC/CI 通道
/// （GetMonitorBrightness 能读到真实亮度），而伪造的非零句柄会被 dxva2 拒绝。
/// 因此不能按 handle != 0 过滤条目，否则唯一外接屏会整条消失；
/// 同时 0 并非 dxva2 分配的资源，DestroyPhysicalMonitor(0) 必须跳过。
/// </summary>
internal static class PhysicalMonitorPolicy
{
    /// <summary>
    /// 该物理监视器是否保留为一条显示器条目。
    /// 零句柄同样保留——能否走硬件亮度由后续只读探测决定，而不是由句柄值决定。
    /// </summary>
    public static bool ShouldKeep(IntPtr handle) => true;

    /// <summary>
    /// 枚举结束后是否需要销毁该句柄。零句柄不是有效 dxva2 资源，
    /// DestroyPhysicalMonitor(0) 无意义且可能污染 Win32 last-error，必须跳过。
    /// </summary>
    public static bool ShouldDestroy(IntPtr handle) => handle != IntPtr.Zero;

    /// <summary>按 <see cref="ShouldDestroy"/> 释放句柄集合：零句柄绝不调用 destroy。</summary>
    public static void ReleaseAll(IEnumerable<IntPtr> handles, Func<IntPtr, bool> destroy)
    {
        foreach (var handle in handles)
            if (ShouldDestroy(handle)) destroy(handle);
    }
}