using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeskTap.Core.Interop;
using DeskTap.Core.Logging;

namespace DeskTap.App.Ui;

/// <summary>
/// 程序图标工厂：从嵌入的多尺寸 ICO 中取出单个图标资源位，交给 CreateIconFromResourceEx
/// 生成 HICON（托盘用），与 EXE / 窗口图标完全同源。
/// </summary>
public static class IconFactory
{
    private const int SmCxsmIcon = 49;      // 当前 DPI 下托盘小图标边长
    private const int IdiApplication = 32512;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        [In] byte[] presbits, uint dwIconSize, bool fIcon, uint dwVer, int cxDesired, int cyDesired, uint flags);

    [DllImport("user32.dll", EntryPoint = "DestroyIcon", SetLastError = true)]
    private static extern bool DestroyIconNative(IntPtr hIcon);

    [DllImport("user32.dll", EntryPoint = "LoadIconW", SetLastError = true)]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr iconName);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    // LoadIcon 返回的是系统共享图标，由系统管理，绝不能对它调 DestroyIcon
    private static IntPtr _sharedFallback;

    public static IntPtr CreateIconHandle()
    {
        var desired = DesiredTraySize();
        var ico = LoadEmbeddedIco();
        if (ico is not null && IcoImage.TryPick(ico, desired, out var entry))
        {
            var handle = CreateIconFromResource(entry.Bits);
            if (handle != IntPtr.Zero)
            {
                Log.Info($"托盘图标：嵌入 ICO {entry.Width}x{entry.Height}（PNG 资源位，目标 {desired}px）");
                return handle;
            }
            Log.Warn($"托盘图标：ICO 资源位创建 HICON 失败，Win32Error={Marshal.GetLastWin32Error()}");
        }
        else
        {
            Log.Warn("托盘图标：嵌入 ICO 读取或解析失败");
        }

        // 回退 1：内存绘制的 PNG（与品牌同一几何语言）
        try
        {
            var png = RenderLogoPng(32);
            var handle = CreateIconFromResource(png);
            if (handle != IntPtr.Zero)
            {
                Log.Warn("托盘图标：已回退到内存绘制图标");
                return handle;
            }
            Log.Warn($"托盘图标：内存绘制图标创建失败，Win32Error={Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            Log.Warn($"托盘图标：内存绘制异常 {ex.GetType().Name}: {ex.Message}");
        }

        // 回退 2：系统默认应用图标。至少保证托盘不是空白，并如实记录降级，不冒充品牌图标。
        var fallback = LoadIcon(IntPtr.Zero, new IntPtr(IdiApplication));
        _sharedFallback = fallback;
        if (fallback == IntPtr.Zero)
            Log.Error($"托盘图标：所有来源均失败，Win32Error={Marshal.GetLastWin32Error()}");
        else
            Log.Warn("托盘图标：已降级为系统默认图标（品牌图标不可用）");
        return fallback;
    }

    /// <summary>释放自己创建的 HICON；共享图标由系统管理，跳过。</summary>
    public static void ReleaseIcon(IntPtr handle)
    {
        if (handle == IntPtr.Zero || handle == _sharedFallback) return;
        DestroyIconNative(handle);
    }

    /// <summary>
    /// presbits 必须是「单个 RT_ICON 资源位」（PNG 流或 DIB），不是 ICO 容器。
    /// 传整个 .ico 会让该 API 返回 NULL——这正是旧实现托盘空白的原因。
    /// </summary>
    private static IntPtr CreateIconFromResource(byte[] bits)
        => CreateIconFromResourceEx(bits, (uint)bits.Length, true, 0x00030000, 0, 0, 0);

    private static int DesiredTraySize()
    {
        var size = GetSystemMetrics(SmCxsmIcon);
        return size > 0 ? size : 16;
    }

    private static byte[]? LoadEmbeddedIco()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/desktap.ico"));
            if (info is null) return null;
            using var stream = info.Stream;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (Exception ex)
        {
            Log.Warn($"托盘图标：读取嵌入 ICO 失败 {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static byte[] RenderLogoPng(int size)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var s = (double)size;
            // 深墨蓝圆角底（在浅色与深色任务栏上都有足够对比）
            var bg = new SolidColorBrush(Color.FromRgb(0x16, 0x21, 0x3E));
            dc.DrawRoundedRectangle(bg, null, new Rect(0.02 * s, 0.02 * s, 0.96 * s, 0.96 * s), 0.24 * s, 0.24 * s);

            var white = Brushes.White;
            var pen = new Pen(white, System.Math.Max(s * 0.052, 1.4))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            // 显示器
            dc.DrawRoundedRectangle(null, pen,
                new Rect(0.255 * s, 0.275 * s, 0.49 * s, 0.335 * s), 0.055 * s, 0.055 * s);
            // 支架
            dc.DrawLine(pen, new Point(0.50 * s, 0.61 * s), new Point(0.50 * s, 0.705 * s));
            dc.DrawLine(pen, new Point(0.36 * s, 0.735 * s), new Point(0.64 * s, 0.735 * s));
            // 触点 + 涟漪
            var cx = 0.40 * s;
            var cy = 0.445 * s;
            dc.DrawEllipse(white, null, new Point(cx, cy), 0.042 * s, 0.042 * s);
            if (size >= 24)
            {
                dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
                    s * 0.028) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                    Arc(cx, cy, s * 0.085, -28, 58));
                dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)),
                    s * 0.026) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                    Arc(cx, cy, s * 0.14, -28, 58));
            }
        }

        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static StreamGeometry Arc(double cx, double cy, double r, double startDeg, double endDeg)
    {
        static Point OnCircle(double cx, double cy, double r, double deg)
        {
            var rad = deg * System.Math.PI / 180.0;
            return new Point(cx + r * System.Math.Cos(rad), cy + r * System.Math.Sin(rad));
        }
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(OnCircle(cx, cy, r, startDeg), false, false);
            ctx.ArcTo(OnCircle(cx, cy, r, endDeg), new Size(r, r), 0, false,
                SweepDirection.Clockwise, true, false);
        }
        geo.Freeze();
        return geo;
    }
}
