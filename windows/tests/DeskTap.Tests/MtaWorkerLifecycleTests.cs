using System.Reflection;
using DeskTap.Core.Audio;

namespace DeskTap.Tests;

/// <summary>
/// V1.2.0-rc.2 MTA 工作线程生命周期回归（独立验收 AUD-02）。
/// 修复前：Dispose 只 Join(1500) 后无条件释放队列，卡住的任务返回时抛出
/// 未处理 ObjectDisposedException 终止进程（验收探针退出码 127）。
/// 修复后：Running/Stopping/Stopped/Faulted 状态机；卡死时绝不释放仍被使用的资源。
/// 阻塞类用例使用 ManualResetEvent 模拟 COM 卡死，不触碰真实系统音频。
/// </summary>
public class MtaWorkerLifecycleTests
{
    private static MtaWorker NewWorker() => new("DeskTap-Audio-Test");

    [Fact]
    public void Dispose_EmptyQueue_StopsCleanly()
    {
        var worker = NewWorker();
        Assert.True(worker.IsRunning);

        worker.Dispose();

        Assert.False(worker.IsRunning);
        Assert.False(worker.IsFaulted);
        Assert.Throws<InvalidOperationException>(() => worker.Invoke(() => 1));
    }

    [Fact]
    public async Task Dispose_QueuedTasks_GetExplicitCancelledResults()
    {
        var worker = NewWorker();
        using var gate = new ManualResetEventSlim(false);
        // 占住工作线程，让后续任务排队
        worker.Post(() => gate.Wait());
        var queued = Task.Run(() => worker.Invoke(() => 42, 10_000));
        // 等待任务确实入队（被线程取走前 Dispose 才能取消它）
        await Task.Delay(100);

        worker.Dispose();

        // 未执行的任务必须得到明确的取消结果，而不是永远挂起
        var finished = await Task.WhenAny(queued, Task.Delay(5000));
        Assert.Same(queued, finished);
        var ex = await Record.ExceptionAsync(() => queued);
        Assert.NotNull(ex);
        Assert.IsType<TaskCanceledException>(ex is AggregateException ae ? ae.GetBaseException() : ex);
        gate.Set();
    }

    [Fact]
    public async Task Dispose_WhileTaskExecuting_CompletesWithoutCrash()
    {
        var worker = NewWorker();
        var running = Task.Run(() => worker.Invoke(() => { Thread.Sleep(300); return 7; }, 5000));
        await Task.Delay(50); // 任务正在执行中

        worker.Dispose();

        // 正在执行的任务正常完成；线程退出后资源才释放
        var finished = await Task.WhenAny(running, Task.Delay(5000));
        Assert.Same(running, finished);
        Assert.Equal(7, await running);
        Assert.False(worker.IsFaulted);
    }

    [Fact]
    public void BlockedTask_Timeout_EntersFaultedDegradedState()
    {
        var worker = NewWorker();
        using var gate = new ManualResetEventSlim(false);

        var ex = Record.Exception(() => worker.Invoke(() => { gate.Wait(); return 0; }, 150));

        Assert.IsType<TimeoutException>(ex);
        Assert.True(worker.IsFaulted);
        Assert.False(worker.IsRunning);
        // 降级后拒绝新任务
        Assert.Throws<InvalidOperationException>(() => worker.Invoke(() => 1));
        gate.Set();
        worker.Dispose();
    }

    [Fact]
    public async Task Dispose_WhileComAnalogBlocked_NoUnhandledException()
    {
        // AUD-02 核心复现场景（与验收探针 mta-crash 同构）：
        // 任务卡住 → Dispose 超时 → 绝不释放仍被工作线程使用的队列。
        var worker = NewWorker();
        using var gate = new ManualResetEventSlim(false);
        var unhandled = 0;
        void Handler(object s, UnhandledExceptionEventArgs e) => Interlocked.Increment(ref unhandled);
        AppDomain.CurrentDomain.UnhandledException += Handler;
        try
        {
            var blocked = Task.Run(() => Record.Exception(() =>
                worker.Invoke(() => { gate.Wait(); return 0; }, 150)));
            var finished = await Task.WhenAny(blocked, Task.Delay(5000));
            Assert.Same(blocked, finished);
            Assert.IsType<TimeoutException>(await blocked);

            worker.Dispose(); // 线程仍卡住 → Join 超时 → Faulted，不释放队列

            Assert.True(worker.IsFaulted);
            gate.Set(); // 卡住的调用最终返回
            await Task.Delay(300); // 给工作线程继续消费/退出的时间
            Assert.Equal(0, Volatile.Read(ref unhandled));
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= Handler;
            gate.Set();
        }
    }

    [Fact]
    public void LateReturnAfterTimeout_DoesNotAffectOthers()
    {
        var worker = NewWorker();
        using var gate = new ManualResetEventSlim(false);
        Record.Exception(() => worker.Invoke(() => { gate.Wait(); return 99; }, 150));

        gate.Set(); // 超时后调用最终返回
        Thread.Sleep(200);

        // 迟到的结果不会抛出未处理异常；模块保持降级（由上层决定重建）
        Assert.True(worker.IsFaulted);
        worker.Dispose();
    }

    [Fact]
    public void Post_DuringExit_IsIgnoredSafely()
    {
        var worker = NewWorker();
        worker.Dispose();
        // 退出阶段迟到的回调（音频通知）不得抛出异常
        var ex = Record.Exception(() => worker.Post(() => throw new Exception("不应执行")));
        Assert.Null(ex);
    }

    [Fact]
    public void RepeatedDispose_IsSafe()
    {
        var worker = NewWorker();
        worker.Dispose();
        var ex = Record.Exception(() => { worker.Dispose(); worker.Dispose(); });
        Assert.Null(ex);
    }

    [Fact]
    public void ConcurrentDispose_IsSafe()
    {
        for (var round = 0; round < 5; round++)
        {
            var worker = NewWorker();
            var ex = Record.Exception(() => Parallel.Invoke(
                () => worker.Dispose(), () => worker.Dispose(),
                () => worker.Dispose(), () => worker.Dispose()));
            Assert.Null(ex);
            Assert.False(worker.IsRunning);
        }
    }

    [Fact]
    public void ConcurrentInvokeAndDispose_NoUnhandledException()
    {
        var worker = NewWorker();
        var unhandled = 0;
        void Handler(object s, UnhandledExceptionEventArgs e) => Interlocked.Increment(ref unhandled);
        AppDomain.CurrentDomain.UnhandledException += Handler;
        try
        {
            var ex = Record.Exception(() => Parallel.Invoke(
                () => { for (var i = 0; i < 50; i++) Record.Exception(() => worker.Invoke(() => i, 500)); },
                () => worker.Dispose(),
                () => { for (var i = 0; i < 50; i++) worker.Post(() => { }); }));
            Assert.Null(ex);
            Thread.Sleep(200);
            Assert.Equal(0, Volatile.Read(ref unhandled));
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= Handler;
        }
    }

    // ============ CoreAudioBackend 受限重建（真实 COM，只读） ============

    private static MtaWorker WorkerOf(CoreAudioBackend backend) =>
        (MtaWorker)typeof(CoreAudioBackend)
            .GetField("_worker", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(backend)!;

    private static void FaultWorker(MtaWorker worker)
    {
        using var gate = new ManualResetEventSlim(false);
        Record.Exception(() => worker.Invoke(() => { gate.Wait(); return 0; }, 100));
        gate.Set();
    }

    [Fact]
    public void FaultedBackend_RebuildsWorkerOnNextOperation()
    {
        using var backend = new CoreAudioBackend();
        var original = WorkerOf(backend);
        FaultWorker(original);
        Assert.True(original.IsFaulted);
        // 绕过重建间隔（测试不等待 5 秒）
        typeof(CoreAudioBackend)
            .GetField("_lastRebuildUtc", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(backend, DateTime.MinValue);

        // 只读操作触发重建：全新线程重新初始化 COM（不强制释放旧线程资源）
        backend.Read();

        var rebuilt = WorkerOf(backend);
        Assert.NotSame(original, rebuilt);
        Assert.True(rebuilt.IsRunning);
        Assert.False(rebuilt.IsFaulted);
    }

    [Fact]
    public void FaultedBackend_ExceedingRebuildLimit_ReportsUnavailableHonestly()
    {
        using var backend = new CoreAudioBackend();
        typeof(CoreAudioBackend)
            .GetField("_rebuildCount", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(backend, 3); // MaxRebuilds
        FaultWorker(WorkerOf(backend));

        var ok = backend.TrySetVolume("ep-any", 50, out var error);

        Assert.False(ok);
        Assert.Contains("重启 DeskTap", error);
        Assert.Null(backend.Read());
    }

    [Fact]
    public void Dispose_WithFaultedWorker_DoesNotThrow()
    {
        var backend = new CoreAudioBackend();
        FaultWorker(WorkerOf(backend));

        var ex = Record.Exception(() => { backend.Dispose(); backend.Dispose(); });

        Assert.Null(ex);
    }
}