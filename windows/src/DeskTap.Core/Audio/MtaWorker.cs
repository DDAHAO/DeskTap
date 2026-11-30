using System.Collections.Concurrent;

namespace DeskTap.Core.Audio;

/// <summary>
/// 专用 MTA 工作线程：Core Audio 的 COM 对象与回调统一在该线程创建/释放，
/// 避免 STA 无消息泵时音量变化回调无法投递，也避免跨套间调用带来的不确定性。
///
/// 生命周期（V1.2.0-rc.2，AUD-02）：
///   Running  → 正常工作：接收并执行任务；
///   Stopping → Dispose 进行中：拒绝新任务，排队中的未执行任务得到明确取消结果；
///   Stopped  → 线程已退出，资源已释放（重复/并发 Dispose 安全）；
///   Faulted  → 任务卡死（如 COM 调用长时间阻塞）或退出超时线程未结束：
///               模块进入明确降级状态，拒绝新任务；绝不释放仍可能被工作线程使用的
///               队列/同步对象/COM 资源（后台线程不阻塞进程退出，资源随进程回收）。
///
/// 禁止使用不安全的强制线程终止；卡死时如实降级，由上层（CoreAudioBackend）决定重建策略。
/// </summary>
internal sealed class MtaWorker : IDisposable
{
    internal enum WorkerState
    {
        Running,
        Stopping,
        Stopped,
        Faulted,
    }

    private sealed record QueueItem(Action Execute, Action Cancel);

    private readonly BlockingCollection<QueueItem> _queue = new();
    private readonly Thread _thread;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _stateGate = new();
    private WorkerState _state = WorkerState.Running;

    public MtaWorker(string name = "DeskTap-Audio")
    {
        _thread = new Thread(Run) { Name = name, IsBackground = true };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>工作线程是否可接收任务（Running 以外一律拒绝）。</summary>
    public bool IsRunning
    {
        get { lock (_stateGate) return _state == WorkerState.Running; }
    }

    /// <summary>是否处于降级状态（任务卡死/退出超时）。</summary>
    public bool IsFaulted
    {
        get { lock (_stateGate) return _state == WorkerState.Faulted; }
    }

    public T Invoke<T>(Func<T> func, int timeoutMs = 4000)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateGate)
        {
            // 停止/降级过程中拒绝接收新任务（AUD-02）
            if (_state != WorkerState.Running)
                throw new InvalidOperationException("音频工作线程不可用（状态：" + _state + "）");
            _queue.Add(new QueueItem(
                () =>
                {
                    try { tcs.SetResult(func()); }
                    catch (Exception ex) { tcs.SetException(ex); }
                },
                () => tcs.TrySetCanceled()));
        }
        try
        {
            if (!tcs.Task.Wait(timeoutMs))
            {
                // 任务卡住（如 COM 调用阻塞）：工作线程不再可信 → 明确降级。
                // 不终止线程、不释放其仍在使用的资源；卡住的任务稍后返回也不影响他人。
                lock (_stateGate)
                {
                    if (_state == WorkerState.Running)
                    {
                        _state = WorkerState.Faulted;
                        Logging.Log.Error($"音频 COM 工作线程执行超时（{timeoutMs}ms），音频模块进入降级状态");
                    }
                }
                throw new TimeoutException($"音频 COM 工作线程执行超时（{timeoutMs}ms）");
            }
        }
        catch (AggregateException ex)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(ex.GetBaseException()).Throw();
        }
        return tcs.Task.Result;
    }

    public void Invoke(Action action, int timeoutMs = 4000) => Invoke<bool>(() =>
    {
        action();
        return true;
    }, timeoutMs);

    public void Post(Action action)
    {
        lock (_stateGate)
        {
            if (_state != WorkerState.Running) return; // 退出/降级阶段忽略迟到的回调
            try
            {
                _queue.Add(new QueueItem(action, () => { }));
            }
            catch (InvalidOperationException)
            {
                // Dispose 已关闭队列：退出阶段忽略迟到的回调
            }
        }
    }

    private void Run()
    {
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable(_cts.Token))
            {
                try { item.Execute(); }
                catch (Exception ex) { Logging.Log.Error("音频 COM 线程任务异常", ex); }
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose 正常退出
        }
        catch (ObjectDisposedException)
        {
            // 防御：任何情况下工作线程退出都不得抛出未处理异常（AUD-02）
        }
        catch (Exception ex)
        {
            Logging.Log.Error("音频 COM 线程意外退出", ex);
        }
    }

    /// <summary>
    /// 停止工作线程。重复调用与并发调用安全。
    /// 线程被卡住时在超时内无法退出 → 保持降级状态，不释放其仍可能使用的对象。
    /// </summary>
    public void Dispose()
    {
        bool proceed;
        lock (_stateGate)
        {
            proceed = _state == WorkerState.Running || _state == WorkerState.Faulted;
            if (proceed) _state = WorkerState.Stopping;
        }
        if (!proceed) return; // Stopping/Stopped：另一路 Dispose 正在处理或已完成

        try { _cts.Cancel(); } catch { /* 尽力而为 */ }
        try { _queue.CompleteAdding(); } catch { /* 尽力而为 */ }

        // 排队中未执行的任务获得明确的取消结果（AUD-02）
        try
        {
            while (_queue.TryTake(out var pending))
            {
                try { pending.Cancel(); } catch { /* 尽力而为 */ }
            }
        }
        catch { /* 尽力而为 */ }

        var joined = false;
        try { joined = _thread.Join(2000); } catch { /* 尽力而为 */ }

        lock (_stateGate)
        {
            if (joined)
            {
                _state = WorkerState.Stopped;
                try { _queue.Dispose(); } catch { /* 尽力而为 */ }
                try { _cts.Dispose(); } catch { /* 尽力而为 */ }
            }
            else
            {
                // 工作线程被卡住：绝不释放它仍可能访问的队列/同步对象（AUD-02）。
                // 后台线程不会阻塞进程退出；COM 资源随进程结束由系统回收。
                _state = WorkerState.Faulted;
                Logging.Log.Error("音频工作线程未能在退出超时内结束：音频模块降级，资源保留至进程退出");
            }
        }
    }
}
