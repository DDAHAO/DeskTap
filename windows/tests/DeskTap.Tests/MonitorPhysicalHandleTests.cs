using DeskTap.Core.Monitors;

namespace DeskTap.Tests;

/// <summary>
/// DDC 零句柄兼容：本机外接屏的 hPhysicalMonitor 为 0，但 0 仍是有效 DDC 通道。
/// 这里只锁定「零句柄绝不销毁」这一可判定的约束；
/// 「零句柄条目必须保留」由 PhysicalMonitorPolicy.ShouldKeep 的 XML 注释留痕，
/// 它恒为 true，写成测试只是断言 true == true，已删除。
/// </summary>
public class MonitorPhysicalHandleTests
{
    [Fact]
    public void ZeroHandle_DestroyIsSkipped()
    {
        Assert.False(PhysicalMonitorPolicy.ShouldDestroy(IntPtr.Zero));
        Assert.True(PhysicalMonitorPolicy.ShouldDestroy(new IntPtr(0x1234)));
    }

    [Fact]
    public void ReleaseAll_NeverCallsDestroyWithZeroHandle()
    {
        var destroyed = new List<IntPtr>();
        var handles = new[] { IntPtr.Zero, new IntPtr(0x10), IntPtr.Zero, new IntPtr(0x20) };

        PhysicalMonitorPolicy.ReleaseAll(handles, h =>
        {
            destroyed.Add(h);
            return true;
        });

        Assert.Equal(new[] { new IntPtr(0x10), new IntPtr(0x20) }, destroyed);
    }
}