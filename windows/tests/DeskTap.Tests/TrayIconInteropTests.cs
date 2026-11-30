using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using DeskTap.Core.Interop;

namespace DeskTap.Tests;

/// <summary>托盘「图标空白 + 中文提示乱码」的回归测试。</summary>
public class TrayIconInteropTests
{
    private const string SampleTip = "DeskTap 桌面轻控（运行中）";
    private static string IcoPath => Path.Combine(AppContext.BaseDirectory, "desktap.ico");

    [Fact]
    public void 字段顺序符合NOTIFYICONDATAW_CbSize为结构真实大小()
    {
        var size = Marshal.SizeOf<NotifyIconInterop.NotifyIconData>();
        var tip = (int)Marshal.OffsetOf<NotifyIconInterop.NotifyIconData>(nameof(NotifyIconInterop.NotifyIconData.SzTip));
        var info = (int)Marshal.OffsetOf<NotifyIconInterop.NotifyIconData>(nameof(NotifyIconInterop.NotifyIconData.SzInfo));
        var title = (int)Marshal.OffsetOf<NotifyIconInterop.NotifyIconData>(nameof(NotifyIconInterop.NotifyIconData.SzInfoTitle));
        var flags = (int)Marshal.OffsetOf<NotifyIconInterop.NotifyIconData>(nameof(NotifyIconInterop.NotifyIconData.DwInfoFlags));
        var guid = (int)Marshal.OffsetOf<NotifyIconInterop.NotifyIconData>(nameof(NotifyIconInterop.NotifyIconData.GuidItem));
        var balloon = (int)Marshal.OffsetOf<NotifyIconInterop.NotifyIconData>(nameof(NotifyIconInterop.NotifyIconData.HBalloonIcon));

        // SDK 顺序：szTip[128] → dwState/dwStateMask(8) → szInfo[256] → uTimeout(4)
        //          → szInfoTitle[64] → dwInfoFlags → guidItem(16) → hBalloonIcon
        // 旧实现把 szInfoTitle/dwInfoFlags 放到了 szInfo 前面，cbSize 也不是任何标准版本大小。
        Assert.Equal(tip + 128 * 2 + 8, info);
        Assert.Equal(info + 256 * 2 + 4, title);
        Assert.Equal(title + 64 * 2, flags);
        Assert.Equal(flags + 4, guid);
        Assert.Equal(guid + 16, balloon);
        Assert.Equal(size, balloon + IntPtr.Size);
        Assert.Equal((uint)size, NotifyIconInterop.Create().CbSize);
    }

    [Fact]
    public void 中文提示以UTF16LE写入szTip_可原样读回且有空终止()
    {
        var data = NotifyIconInterop.Create();
        data.SzTip = SampleTip;
        var size = Marshal.SizeOf<NotifyIconInterop.NotifyIconData>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(data, ptr, false);
            var offset = (int)Marshal.OffsetOf<NotifyIconInterop.NotifyIconData>(nameof(NotifyIconInterop.NotifyIconData.SzTip));
            var bytes = new byte[128 * 2];
            Marshal.Copy(ptr + offset, bytes, 0, bytes.Length);

            Assert.Equal(Encoding.Unicode.GetBytes(SampleTip), bytes[..(SampleTip.Length * 2)]);
            Assert.Equal((byte)0, bytes[SampleTip.Length * 2]);
            Assert.Equal((byte)0, bytes[SampleTip.Length * 2 + 1]);
            Assert.StartsWith(SampleTip, Marshal.PtrToStringUni(ptr + offset, 128)!);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [Fact]
    public void ANSI封送对照_中文按宽字符读回必然乱码()
    {
        // 反例：修复前 TrayIcon 的 NOTIFYICONDATA 未声明 CharSet，ByValTStr 默认走 ANSI。
        var ansi = new AnsiTip { Text = SampleTip };
        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<AnsiTip>());
        try
        {
            Marshal.StructureToPtr(ansi, ptr, false);
            var bytes = new byte[128];
            Marshal.Copy(ptr, bytes, 0, bytes.Length);
            Assert.NotEqual(SampleTip, Encoding.Unicode.GetString(bytes));
            Assert.NotEqual(Encoding.Unicode.GetBytes(SampleTip)[..4], bytes[..4]);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [Fact]
    public void 真实ICO能取出PNG资源位_且已剥离ICONDIR头()
    {
        var ico = File.ReadAllBytes(IcoPath);
        Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(ico));   // reserved
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(ico[2..])); // type = icon

        Assert.True(IcoImage.TryPick(ico, 16, out var e16));
        Assert.Equal(16, e16.Width);
        Assert.Equal(16, e16.Height);
        Assert.Equal((byte)0x89, e16.Bits[0]);
        Assert.Equal((byte)'P', e16.Bits[1]);
        Assert.Equal((byte)'N', e16.Bits[2]);
        Assert.Equal((byte)'G', e16.Bits[3]);
        // 目录里登记的 bytesInRes 就是资源位长度；整份 ICO（含 22B 目录头）绝不能原样交出去
        Assert.Equal((int)BinaryPrimitives.ReadUInt32LittleEndian(ico.AsSpan(14, 4)), e16.Bits.Length);
        Assert.True(e16.Bits.Length < ico.Length);

        Assert.True(IcoImage.TryPick(ico, 24, out var e24));
        Assert.Equal(24, e24.Width);
        Assert.True(IcoImage.TryPick(ico, 100, out var e100));
        Assert.Equal(128, e100.Width); // 距离 64→36、128→28，选最接近的 128
    }

    [Fact]
    public void 非法或越界ICO一律拒绝()
    {
        Assert.False(IcoImage.TryPick(ReadOnlySpan<byte>.Empty, 16, out _));
        Assert.False(IcoImage.TryPick(new byte[] { 0, 0, 1, 0, 1, 0 }, 16, out _)); // count=1 但目录被截断

        var header = new byte[22];
        header[2] = 1;   // type = icon
        header[4] = 1;   // count = 1
        header[6] = 16; header[7] = 16;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(14, 4), 100); // bytesInRes
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18, 4), 22);  // imageOffset 越过文件尾
        Assert.False(IcoImage.TryPick(header, 16, out _));
    }

    [Fact]
    public void Win32实测_ICO容器被拒绝_PNG资源位生成有效HICON()
    {
        var ico = File.ReadAllBytes(IcoPath);
        Assert.True(IcoImage.TryPick(ico, 16, out var entry));

        Assert.Equal(IntPtr.Zero, FromResource(ico));  // 旧实现：把整个容器传进去，返回 NULL
        var handle = FromResource(entry.Bits);
        Assert.NotEqual(IntPtr.Zero, handle);
        Assert.True(DestroyIcon(handle));
    }

    private static IntPtr FromResource(byte[] bits)
        => CreateIconFromResourceEx(bits, (uint)bits.Length, true, 0x00030000, 0, 0, 0);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct AnsiTip
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        [In] byte[] bits, uint size, [MarshalAs(UnmanagedType.Bool)] bool fIcon,
        uint version, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "DestroyIcon")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
