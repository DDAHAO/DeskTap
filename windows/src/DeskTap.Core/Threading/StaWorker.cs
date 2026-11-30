using System.Collections.Concurrent;

namespace DeskTap.Core.Threading;

/// <summary>
/// 专用 STA 工作线程。Shell COM 对象（MinimizeAll 等）要求 STA 单元，
/// 所有桌面操作都排队到该线程串行执行，天然避免并发重入。
/// </summary>
public sealed class StaWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private readonly CancellationTokenSource _cts = new();

    public StaWorker(string name = "DeskTap-STA")
    {
        _thread = new Thread(Run) { Name = name, IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public T Invoke<T>(Func<T> func, int timeoutMs = 8000)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        try
        {
            if (!tcs.Task.Wait(timeoutMs))
            {
                // P3-05：超时说明窗口操作未被处理（如 Shell 挂起）。任务仍在 STA 队列中
                // 排队/执行（无法安全取消），但其结果不再属于本次调用——如实抛出超时。
                throw new TimeoutException(
                    $"STA 工作线程执行超时（{timeoutMs}ms）；操作仍在后台继续，结果可能稍后生效");
            }
        }
        catch (AggregateException ex)
        {
            // P3-05：解包 AggregateException，直接抛出原始异常让错误消息可读
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(ex.GetBaseException()).Throw();
        }
        return tcs.Task.Result;
    }

    public void Invoke(Action action, int timeoutMs = 8000) => Invoke<object?>(() =>
    {
        action();
        return null;
    }, timeoutMs);

    private void Run()
    {
        try
        {
            foreach (var action in _queue.GetConsumingEnumerable(_cts.Token))
            {
                try { action(); }
                catch (Exception ex) { Logging.Log.Error("STA 线程任务异常", ex); }
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose 触发的正常退出路径
        }
    }

    public void Dispose()
    {
        try
        {
            _cts.Cancel();
            _queue.CompleteAdding();
            _thread.Join(1500);
        }
        catch { /* 退出阶段尽力而为 */ }
    }
}
