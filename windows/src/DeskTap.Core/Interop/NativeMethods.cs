using System.Runtime.InteropServices;
using System.Text;

namespace DeskTap.Core.Interop;

/// <summary>显示器相关的 Win32 / dxva2 互操作。供 Core 与 Server 的窗口/热插拔逻辑使用。</summary>
public static class NativeMethods
{
    // ---- 枚举显示器 ----

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect rect, IntPtr data);

    [DllImport("user32.dll", SetLastError = false)]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clipRect, MonitorEnumProc proc, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MonitorInfoEx
    {
        public int CbSize;
        public Rect Monitor;
        public Rect WorkArea;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    public const uint MonitorinfofPrimary = 1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx info);

    // ---- Monitor Configuration API（DDC/CI 官方封装，dxva2.dll）----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
    }

    [DllImport("dxva2.dll", SetLastError = true, EntryPoint = "GetNumberOfPhysicalMonitorsFromHMONITOR")]
    public static extern bool GetNumberOfPhysicalMonitorsFromHMonitor(IntPtr hMonitor, ref uint count);

    [DllImport("dxva2.dll", SetLastError = true, EntryPoint = "GetPhysicalMonitorsFromHMONITOR")]
    public static extern bool GetPhysicalMonitorsFromHMonitor(
        IntPtr hMonitor, uint count, [Out] PhysicalMonitor[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    public static extern bool DestroyPhysicalMonitor(IntPtr handle);

    [DllImport("dxva2.dll", SetLastError = true)]
    public static extern bool GetMonitorBrightness(
        IntPtr handle, out uint min, out uint current, out uint max);

    [DllImport("dxva2.dll", SetLastError = true)]
    public static extern bool SetMonitorBrightness(IntPtr handle, uint value);

    // ---- 软件调暗覆盖层窗口 ----

    public const int HwndTopmost = -1;
    public const uint SwpNomove = 0x0002, SwpNosize = 0x0001, SwpNoactivate = 0x0010,
                      SwpShowwindow = 0x0040, SwpNoredraw = 0x0008;
    public const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    public const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000;
    public const uint WS_EX_LAYERED = 0x00080000, WS_EX_TRANSPARENT = 0x00000020,
                      WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000;
    public const byte ULW_ALPHA = 2;
    public const uint AC_SRC_OVER = 0, AC_SRC_ALPHA = 1;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode,
        EntryPoint = "CreateWindowExW")]
    public static extern IntPtr CreateWindowEx(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
        public static BlendFunction Constant(byte alpha) => new()
        {
            BlendOp = (byte)AC_SRC_OVER,
            SourceConstantAlpha = alpha,
            AlphaFormat = (byte)AC_SRC_ALPHA,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BmiHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
        public static BmiHeader TopDown(int w, int h) => new()
        {
            Size = (uint)Marshal.SizeOf<BmiHeader>(),
            Width = w,
            Height = -h, // 负高度 = 自上而下
            Planes = 1,
            BitCount = 32,
            Compression = 0,
        };
    }

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateDIBSection(IntPtr dc, ref BmiHeader bmi, uint usage,
        out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr dc);

    [DllImport("user32.dll")]
    public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref Point pptDst,
        ref Size psize, IntPtr hdcSrc, ref Point pptSrc, uint colorKey, ref BlendFunction blend, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Size { public int Width, Height; }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode,
        EntryPoint = "RegisterClassExW")]
    public static extern IntPtr RegisterClassEx(ref WndClassEx wc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WndClassEx
    {
        public uint CbSize;
        public uint Style;
        public IntPtr WndProc;
        public int ClsExtra;
        public int WndExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr BackgroundBrush;
        public string MenuName;
        public string ClassName;
        public IntPtr SmallIcon; // WNDCLASSEX 最后一字段为 hIconSm（P1-03：删除多余的 LargeIcon，x64 下 80 字节）

        /// <summary>编译期守卫：结构体布局必须与 Win32 WNDCLASSEXW 完全一致，否则 RegisterClassEx 失败。</summary>
        public static void ValidateLayout()
        {
            if (Marshal.SizeOf<WndClassEx>() != 80)
                throw new InvalidOperationException(
                    $"WndClassEx 结构体大小异常（{Marshal.SizeOf<WndClassEx>()}，应为 80），窗口类注册会失败");
        }
    }

    [DllImport("user32.dll")]
    public static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int cmdShow);

    /// <summary>
    /// 异步投递版 ShowWindow：对其他线程/进程的窗口不阻塞等待处理
    /// （同步 ShowWindow 对繁忙/挂起线程的窗口可阻塞至 ~5s，多窗口恢复时会拖垮 STA 队列）。
    /// 恢复结果由调用方按 IsIconic 轮询复核。
    /// </summary>
    [DllImport("user32.dll")]
    public static extern bool ShowWindowAsync(IntPtr hwnd, int cmdShow);

    // ---- 显示器热插拔 ----

    public const int WM_DISPLAYCHANGE = 0x007E;
    public const int WM_DEVICECHANGE = 0x0219;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr RegisterDeviceNotification(IntPtr recipient, IntPtr filter, uint flags);

    [DllImport("user32.dll")]
    public static extern bool UnregisterDeviceNotification(IntPtr handle);

    // ---- 显示器稳定身份（EDID / PnP 设备键）----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DisplayDevice
    {
        public int Cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    /// <summary>
    /// EnumDisplayDevices：按 GDI 设备名（如 \\.\DISPLAY1）取其 PnP 属主信息。
    /// 注意第 4 参必须传 0（EDD_GET_DEVICE_FOR_NAME），传 EDD_GET_MONITOR_INFORMATION 时
    /// 在部分驱动上返回假数据（Microsoft 文档明确警告）。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode,
        EntryPoint = "EnumDisplayDevicesW")]
    public static extern bool EnumDisplayDevices(
        string? deviceName, uint devNum, ref DisplayDevice dev, uint flags);
}
