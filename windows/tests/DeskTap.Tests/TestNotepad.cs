using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeskTap.Tests;

/// <summary>
/// V1.0.2 真实窗口回归测试辅助：以 Shell.Application COM 启动真实记事本，
/// 支持手动最小化/还原、挂起线程模拟无响应窗口。
/// 与 RemediationTests.NotepadTestApp 同源（audit 工具不可改动，此处为测试侧独立副本）。
/// </summary>
public sealed class TestNotepad : IDisposable
{
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int max);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool ShowWindowNative(IntPtr hwnd, int cmdShow);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenThread(uint access, bool inherit, uint tid);

    [DllImport("kernel32.dll")]
    private static extern int SuspendThread(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern int ResumeThread(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private const uint ThreadSuspendResume = 0x0002;

    private readonly string _file;
    private readonly uint _pid;
    private readonly List<IntPtr> _threadHandles = new();
    private bool _suspended;
    private bool _killed;

    private TestNotepad(IntPtr hwnd, uint pid, string file)
    {
        Hwnd = hwnd;
        _pid = pid;
        _file = file;
    }

    public IntPtr Hwnd { get; }

    public static TestNotepad Launch()
    {
        var file = Path.Combine(Path.GetTempPath(), $"desktap-v102test-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "DeskTap V1.0.2 回归测试临时文件\n");
        var fileName = Path.GetFileName(file);

        var type = Type.GetTypeFromProgID("Shell.Application")
            ?? throw new InvalidOperationException("未找到 Shell.Application COM");
        dynamic shell = Activator.CreateInstance(type)!;
        shell.ShellExecute("notepad.exe", $"\"{file}\"", null, "open", 1);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var hwnd = FindWindowByTitleFragment(fileName);
            if (hwnd is IntPtr found)
            {
                GetWindowThreadProcessId(found, out var pid);
                using var p = Process.GetProcessById((int)pid);
                if (p.ProcessName == "notepad")
                    return new TestNotepad(found, pid, file);
            }
            Thread.Sleep(250);
        }
        throw new InvalidOperationException(
            $"记事本窗口未在时限内出现（查找标题片段: {fileName}），测试前提不成立");
    }

    private static IntPtr? FindWindowByTitleFragment(string fragment)
    {
        IntPtr? hit = null;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var sb = new System.Text.StringBuilder(512);
            var len = GetWindowText(hwnd, sb, sb.Capacity);
            if (len > 0 && sb.ToString().Contains(fragment, StringComparison.Ordinal))
            {
                hit = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return hit;
    }

    /// <summary>等待窗口进入最小化状态（轮询最长 ~3s；Shell 异步投递在负载下可能延迟）。</summary>
    public bool IsIconicNow()
    {
        for (var i = 0; i < 15; i++)
        {
            if (IsIconic(Hwnd)) return true;
            Thread.Sleep(200);
        }
        return IsIconic(Hwnd);
    }

    public bool IsWindowAlive() => IsWindowVisible(Hwnd) || IsIconic(Hwnd);

    public void MinimizeManually() => ShowWindowNative(Hwnd, 6); // SW_MINIMIZE

    public void RestoreManually() => ShowWindowNative(Hwnd, 9); // SW_RESTORE

    public void Suspend()
    {
        if (_suspended) return;
        using var proc = Process.GetProcessById((int)_pid);
        foreach (ProcessThread t in proc.Threads)
        {
            var h = OpenThread(ThreadSuspendResume, false, (uint)t.Id);
            if (h == IntPtr.Zero) continue;
            SuspendThread(h);
            _threadHandles.Add(h);
        }
        _suspended = true;
        Thread.Sleep(200);
    }

    public void Resume()
    {
        if (!_suspended) return;
        foreach (var h in _threadHandles)
        {
            ResumeThread(h);
            CloseHandle(h);
        }
        _threadHandles.Clear();
        _suspended = false;
        Thread.Sleep(200);
    }

    public void Dispose()
    {
        Resume();
        if (!_killed)
        {
            try
            {
                using var p = Process.GetProcessById((int)_pid);
                if (!p.HasExited) p.Kill();
                _killed = true;
            }
            catch { /* 进程可能已退出 */ }
        }
        try { File.Delete(_file); } catch { }
    }
}
