using System.Runtime.InteropServices;
using DeskTap.Core.Interop;
using DeskTap.Core.Logging;

namespace DeskTap.Core.Dim;

/// <summary>
/// 软件调暗覆盖层（可选降级方案）：每台不支持硬件亮度的显示器铺一层黑色分层窗口。
/// 仅在用户于 PC 端显式开启「软件调暗」时启用；协议与 UI 中必须明确标记为软件效果，
/// 绝不与真实硬件亮度混淆。点击穿透，不干扰正常操作。
/// </summary>
public sealed class SoftwareDimOverlay : IDisposable
{
    private const string ClassName = "DeskTapDimOverlay";

    private static ushort _classRegistered;
    private static WndProcDelegate? _wndProcRoot; // 防止委托被 GC

    private readonly object _gate = new();
    private readonly List<IntPtr> _windows = new();

    public delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);

    /// <summary>
    /// 在给定显示器矩形上铺调暗层。level 为等效「亮度」0-100（0 最暗），每台显示器独立。
    /// level=100（无需调暗）视为成功（NO_OP，不创建窗口）——N-12：不再误报失败。
    /// 返回真实创建且可见的覆盖层（或无需覆盖）对应的显示器 id 集合——失败必须让上层如实上报，绝不虚报成功。
    /// </summary>
    public HashSet<string> Apply(IReadOnlyList<(string Id, int X, int Y, int Width, int Height, int Level)> bounds)
    {
        lock (_gate)
        {
            ClearLocked();
            var served = new HashSet<string>();
            if (bounds.Count == 0) return served;

            foreach (var b in bounds)
            {
                var alpha = LevelToAlpha(b.Level);
                if (alpha == 0)
                {
                    // N-12：等效亮度 100% = 无需调暗，移除该屏覆盖层并报告成功
                    served.Add(b.Id);
                    continue;
                }

                try
                {
                    var hwnd = CreateOverlay(b.X, b.Y, b.Width, b.Height, alpha);
                    if (hwnd != IntPtr.Zero && WaitVisible(hwnd))
                    {
                        _windows.Add(hwnd);
                        served.Add(b.Id);
                        continue;
                    }
                    if (hwnd != IntPtr.Zero)
                    {
                        var style = GetWindowLongSafe(hwnd);
                        NativeMethods.DestroyWindow(hwnd); // 创建了但不可见 → 视为失败并清理
                        Log.Warn($"软件调暗窗口创建后不可见 ({b.X},{b.Y}) style=0x{style:X8}");
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"软件调暗窗口创建失败 ({b.X},{b.Y}): {ex.Message}");
                }
            }
            Log.Info($"软件调暗已启用：{served.Count}/{bounds.Count} 层（逐屏独立等级）");
            return served;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_windows.Count == 0) return;
            ClearLocked();
            Log.Info("软件调暗已移除");
        }
    }

    private void ClearLocked()
    {
        foreach (var hwnd in _windows)
        {
            try { NativeMethods.DestroyWindow(hwnd); }
            catch { /* 尽力释放 */ }
        }
        _windows.Clear();
    }

    public void Dispose() => Clear();

    private static byte LevelToAlpha(int level)
    {
        // 亮度 100 → 透明（0）；亮度 0 → 最暗（215，仍保留微弱可见度以防完全黑屏困惑）
        return (byte)Math.Clamp((100 - level) * 215 / 100, 0, 215);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    private static IntPtr ExeInstance => GetModuleHandle(null);

    private static void EnsureClass()
    {
        if (Interlocked.Exchange(ref _classRegistered, 1) == 1) return;

        NativeMethods.WndClassEx.ValidateLayout(); // P1-03 守卫：布局错误立即失败而非注册静默失败
        _wndProcRoot = DefWndProc;
        var wc = new NativeMethods.WndClassEx
        {
            CbSize = (uint)Marshal.SizeOf<NativeMethods.WndClassEx>(),
            WndProc = Marshal.GetFunctionPointerForDelegate(_wndProcRoot),
            Instance = ExeInstance,
            ClassName = ClassName,
        };
        var atom = NativeMethods.RegisterClassEx(ref wc);
        if (atom == 0)
        {
            _classRegistered = 0; // 允许后续重试（如临时错误）
            throw new InvalidOperationException($"注册覆盖层窗口类失败（{Marshal.GetLastWin32Error()}）");
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    private const int GWL_STYLE = -16;

    /// <summary>窗口创建后短暂等待可见（DWM/合成器首次合成有延迟）；最多 ~1s。</summary>
    private static bool WaitVisible(IntPtr hwnd)
    {
        for (var i = 0; i < 10; i++)
        {
            if (IsWindowVisibleSafe(hwnd)) return true;
            Thread.Sleep(100);
        }
        return IsWindowVisibleSafe(hwnd);
    }

    private static bool IsWindowVisibleSafe(IntPtr hwnd)
    {
        try { return IsWindowVisible(hwnd); }
        catch { return false; }
    }

    private static int GetWindowLongSafe(IntPtr hwnd)
    {
        try { return GetWindowLong(hwnd, GWL_STYLE); }
        catch { return 0; }
    }

    private static IntPtr CreateOverlay(int x, int y, int w, int h, byte alpha)
    {
        EnsureClass();
        // Z-order 策略（N-12）：TOPMOST——调暗层覆盖在普通窗口之上（隐私遮挡语义），
        // 点击穿透（WS_EX_TRANSPARENT）不干扰操作；仍不高于任务栏等其他 topmost 的边界见文档声明。
        const int WS_EX_TOPMOST = 0x00000008;
        var hwnd = NativeMethods.CreateWindowEx(
            NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT |
            NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE | WS_EX_TOPMOST,
            ClassName, "DeskTap 软件调暗",
            NativeMethods.WS_POPUP,
            x, y, w, h, IntPtr.Zero, IntPtr.Zero,
            ExeInstance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"覆盖层窗口创建失败（{Marshal.GetLastWin32Error()}）");

        // UpdateLayeredWindow 建立内容（纯黑位图 + 常量 alpha）
        var hdcScreen = GetDcSafe(IntPtr.Zero);
        var memDc = NativeMethods.CreateCompatibleDC(hdcScreen);
        try
        {
            var bmi = NativeMethods.BmiHeader.TopDown(w, h);
            var dib = NativeMethods.CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero)
                throw new InvalidOperationException("CreateDIBSection 失败");

            var pixelCount = w * h;
            var byteCount = pixelCount * 4;
            var pixels = new byte[byteCount];
            // 预乘格式下的纯黑不透明像素：BGRA = 00 00 00 FF
            for (var i = 0; i < pixelCount; i++)
            {
                pixels[i * 4 + 3] = 0xFF;
            }
            Marshal.Copy(pixels, 0, bits, byteCount);
            NativeMethods.SelectObject(memDc, dib);

            var dst = new NativeMethods.Point { X = x, Y = y };
            var size = new NativeMethods.Size { Width = w, Height = h };
            var src = new NativeMethods.Point { X = 0, Y = 0 };
            var blend = NativeMethods.BlendFunction.Constant(alpha);

            var ok = NativeMethods.UpdateLayeredWindow(
                hwnd, hdcScreen, ref dst, ref size, memDc, ref src, 0, ref blend,
                NativeMethods.ULW_ALPHA);
            NativeMethods.DeleteObject(dib);
            if (!ok)
                throw new InvalidOperationException($"UpdateLayeredWindow 失败（{Marshal.GetLastWin32Error()}）");

            // P1-03：窗口以隐藏创建（未带 WS_VISIBLE），ULW 内容就绪后必须真实显示。
            // SW_SHOWNA（8）：不抢焦点，保持覆盖层不激活语义。
            if (!NativeMethods.ShowWindow(hwnd, 8) && !IsWindowVisibleSafe(hwnd))
                throw new InvalidOperationException("覆盖层窗口显示失败（ShowWindow 未生效）");
        }
        finally
        {
            NativeMethods.DeleteDC(memDc);
            if (hdcScreen != IntPtr.Zero) ReleaseDcSafe(IntPtr.Zero, hdcScreen);
        }
        return hwnd;
    }

    private static IntPtr DefWndProc(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam)
        => NativeMethods.DefWindowProc(hwnd, msg, wparam, lparam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    private static IntPtr GetDcSafe(IntPtr hwnd)
    {
        try { return GetDC(hwnd); }
        catch { return IntPtr.Zero; }
    }

    private static void ReleaseDcSafe(IntPtr hwnd, IntPtr hdc)
    {
        try { ReleaseDC(hwnd, hdc); }
        catch { /* 尽力释放 */ }
    }
}
