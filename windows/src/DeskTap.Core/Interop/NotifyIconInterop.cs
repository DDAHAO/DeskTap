using System.Runtime.InteropServices;

namespace DeskTap.Core.Interop;

/// <summary>
/// Shell_NotifyIconW 互操作。字段顺序严格照抄 Win32 NOTIFYICONDATAW（含 V4 的 guidItem / hBalloonIcon）。
/// 两个必须守住的点：
/// 1. CharSet.Unicode 决定 ByValTStr 按 UTF-16 封送；缺失时按 ANSI(GBK) 写入 szTip，
///    shell 侧以宽字符解读即乱码。
/// 2. 字段顺序与 cbSize 决定 shell 用哪一版布局解析；顺序错位或 cbSize 非标准值会让
///    szInfo / szInfoTitle / guidItem 全部落到错误偏移上。
/// </summary>
public static class NotifyIconInterop
{
    public const uint NimAdd = 0x00, NimModify = 0x01, NimDelete = 0x02;
    public const uint NifMessage = 0x01, NifIcon = 0x02, NifTip = 0x04;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NotifyIconData
    {
        public uint CbSize;
        public IntPtr Hwnd;
        public uint UId;
        public uint UFlags;
        public uint UCallbackMessage;
        public IntPtr HIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string SzTip;
        public uint DwState;
        public uint DwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string SzInfo;
        public uint UTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string SzInfoTitle;
        public uint DwInfoFlags;
        public Guid GuidItem;
        public IntPtr HBalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    /// <summary>ByValTStr 不接受 null，统一给空串；cbSize 取真实结构大小（NOTIFYICONDATAW V4）。</summary>
    public static NotifyIconData Create() => new()
    {
        CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        SzTip = string.Empty,
        SzInfo = string.Empty,
        SzInfoTitle = string.Empty,
    };
}
