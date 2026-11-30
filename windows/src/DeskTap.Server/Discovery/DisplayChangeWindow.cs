using System.Runtime.InteropServices;
using DeskTap.Core.Logging;
using DeskTap.Core.Interop;

namespace DeskTap.Server.Discovery;

/// <summary>
/// 消息窗口监听显示器热插拔（WM_DISPLAYCHANGE / WM_DEVICECHANGE），
/// 触发 MonitorService 重新枚举。独立后台 STA 线程，不影响 UI。
/// </summary>
public sealed class DisplayChangeWindow : IDisposable
{
    private const string ClassName = "DeskTapDisplayWatch";
    private const uint WmDisplayChange = 0x007E;
    private const uint WmDeviceChange = 0x0219;
    private const int DbtDevnodesChanged = 0x0007;
    private static readonly Guid GuidDevInterfaceMonitor = new("E6F07B5F-EE97-4A90-B076-33F571440196");

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);

    private WndProcDelegate? _wndProcRoot;
    private Thread? _thread;
    private IntPtr _hwnd;
    private IntPtr _notifyHandle;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Action _onDisplayChanged;
    private long _lastNotifyTicks;

    public DisplayChangeWindow(Action onDisplayChanged) => _onDisplayChanged = onDisplayChanged;

    public void Start()
    {
        _thread = new Thread(Run) { Name = "DeskTap-DisplayWatch", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(3000);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    private static IntPtr ExeInstance => GetModuleHandle(null);

    private void Run()
    {
        try
        {
            _wndProcRoot = WndProc;
            var wc = new NativeMethods.WndClassEx
            {
                CbSize = (uint)Marshal.SizeOf<NativeMethods.WndClassEx>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(_wndProcRoot),
                Instance = ExeInstance,
                ClassName = ClassName,
            };
            NativeMethods.RegisterClassEx(ref wc);

            // HWND_MESSAGE：仅消息窗口
            _hwnd = NativeMethods.CreateWindowEx(
                0, ClassName, "DeskTapDisplayWatch", 0,
                0, 0, 0, 0, (IntPtr)(-3) /* HWND_MESSAGE */, IntPtr.Zero,
                ExeInstance, IntPtr.Zero);

            // 注册显示器设备接口通知（热插拔）
            var filterSize = Marshal.SizeOf<DevBroadcastDeviceInterface>();
            var filter = Marshal.AllocHGlobal(filterSize);
            var dbi = new DevBroadcastDeviceInterface
            {
                Size = filterSize,
                DeviceType = 5, // DBT_DEVTYP_DEVICEINTERFACE
                ClassGuid = GuidDevInterfaceMonitor,
            };
            Marshal.StructureToPtr(dbi, filter, false);
            // DEVICE_NOTIFY_WINDOW_HANDLE = 0（接收 WM_DEVICECHANGE 广播）
            _notifyHandle = NativeMethods.RegisterDeviceNotification(_hwnd, filter, 0u);

            _ready.Set();

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            Log.Error("显示器热插拔监听线程异常", ex);
            _ready.Set();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmDisplayChange ||
            (msg == WmDeviceChange && wParam.ToInt64() == DbtDevnodesChanged))
        {
            // 节流：500ms 内合并多次事件
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastNotifyTicks) > 500)
            {
                Interlocked.Exchange(ref _lastNotifyTicks, now);
                try { _onDisplayChanged(); }
                catch (Exception ex) { Log.Error("热插拔处理失败", ex); }
            }
        }
        return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevBroadcastDeviceInterface
    {
        public int Size;
        public int DeviceType;
        public int Reserved;
        public Guid ClassGuid;
        public char Name; // 占位，可变长
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Msg msg);

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public NativeMethods.Point Pt;
    }

    public void Dispose()
    {
        try
        {
            if (_notifyHandle != IntPtr.Zero)
                NativeMethods.UnregisterDeviceNotification(_notifyHandle);
            if (_hwnd != IntPtr.Zero)
                NativeMethods.DestroyWindow(_hwnd);
            _cts.Cancel();
        }
        catch { /* 尽力释放 */ }
    }
}
