using System.Runtime.InteropServices;

namespace DeskTap.Core.Audio;

/// <summary>
/// 真实 Windows Core Audio 后端：
///   IMMDeviceEnumerator → 默认多媒体端点（eRender/eMultimedia）→ IAudioEndpointVolume；
///   注册 IAudioEndpointVolumeCallback 感知外部音量/静音变化；
///   注册 IMMNotificationClient 感知默认设备切换与设备插拔。
/// 所有调用集中于 MTA 工作线程；任何 COM 失败都转换为可读错误，不静默假装成功。
/// </summary>
public sealed class CoreAudioBackend : IAudioBackend
{
    private const int MaxRebuilds = 3;
    private const double RebuildIntervalSeconds = 5;

    private readonly object _gate = new();
    private volatile MtaWorker _worker = new("DeskTap-Audio");
    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _device;
    private IAudioEndpointVolume? _volume;
    private AudioEndpointVolumeCallback? _volumeCallback;
    private AudioNotificationClient? _notification;
    private string _endpointId = "";
    private string _endpointName = "";
    private bool _disposed;
    private int _rebuildCount;
    private DateTime _lastRebuildUtc = DateTime.MinValue;

    public event Action? Changed;

    /// <summary>工作线程是否处于降级状态（COM 卡死/退出超时；AUD-02）。</summary>
    public bool IsFaulted => _worker.IsFaulted;

    /// <summary>
    /// 确保工作线程可用；处于降级状态时按受限策略重建（进程级恢复策略，AUD-02）。
    /// 重建放弃旧线程与旧 COM 对象（不强制释放——旧线程可能仍在使用它们；
    /// MTA 套间内的 COM 资源随进程结束由系统回收），并在全新线程上重新初始化。
    /// 超出重建上限后如实返回不可用，绝不无限创建线程。
    /// </summary>
    private bool EnsureWorkerAvailable(out string? error)
    {
        if (_disposed)
        {
            error = "服务已停止";
            return false;
        }
        if (_worker.IsFaulted)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    error = "服务已停止";
                    return false;
                }
                if (_worker.IsFaulted)
                {
                    var now = DateTime.UtcNow;
                    if (_rebuildCount >= MaxRebuilds)
                    {
                        error = "音频模块持续异常（工作线程多次卡死），请重启 DeskTap 恢复音频控制";
                        return false;
                    }
                    if ((now - _lastRebuildUtc).TotalSeconds < RebuildIntervalSeconds)
                    {
                        error = "音频模块处于降级状态（工作线程卡死），请稍后重试";
                        return false;
                    }
                    _rebuildCount++;
                    _lastRebuildUtc = now;
                    Logging.Log.Warn($"音频工作线程此前卡死：第 {_rebuildCount} 次重建音频模块" +
                                     "（旧线程与 COM 对象保留至进程回收，不强制释放）");
                    _worker = new MtaWorker("DeskTap-Audio-" + _rebuildCount);
                    _enumerator = null;
                    _device = null;
                    _volume = null;
                    _volumeCallback = null;
                    _notification = null;
                    _endpointId = "";
                    _endpointName = "";
                }
            }
        }
        error = null;
        return true;
    }

    public AudioDeviceState? Read()
    {
        if (!EnsureWorkerAvailable(out _)) return null;
        try
        {
            return _worker.Invoke(ReadCore, 4000);
        }
        catch (Exception ex)
        {
            Logging.Log.Warn("读取系统音量失败: " + ex.Message);
            return null;
        }
    }

    public bool TrySetVolume(string endpointId, int volume, out string? error)
    {
        if (!EnsureWorkerAvailable(out error)) return false;
        string? localError = null;
        try
        {
            var ok = _worker.Invoke(() =>
            {
                if (!EnsureEndpointFor(endpointId, out var reason))
                {
                    localError = reason;
                    return false;
                }
                var hr = _volume!.SetMasterVolumeLevelScalar(
                    CoreAudioInterop.PercentToScalar(volume), Guid.Empty);
                // COM 约定：S_FALSE(1) 也是成功（值未变化时系统可能返回它），只有负 HRESULT 才是失败
                if (hr < 0)
                {
                    localError = $"系统拒绝设置音量（HRESULT 0x{hr:X8}）";
                    return false;
                }
                return true;
            }, 4000);
            error = localError;
            return ok;
        }
        catch (Exception ex)
        {
            error = "设置音量失败：" + ex.Message;
            return false;
        }
    }

    public bool TrySetMute(string endpointId, bool muted, out string? error)
    {
        if (!EnsureWorkerAvailable(out error)) return false;
        string? localError = null;
        try
        {
            var ok = _worker.Invoke(() =>
            {
                if (!EnsureEndpointFor(endpointId, out var reason))
                {
                    localError = reason;
                    return false;
                }
                var hr = _volume!.SetMute(muted, Guid.Empty);
                if (hr < 0)
                {
                    localError = $"系统拒绝设置静音（HRESULT 0x{hr:X8}）";
                    return false;
                }
                return true;
            }, 4000);
            error = localError;
            return ok;
        }
        catch (Exception ex)
        {
            error = "设置静音失败：" + ex.Message;
            return false;
        }
    }

    // ============ 内部（仅 MTA 工作线程访问）============

    private AudioDeviceState? ReadCore()
    {
        try
        {
            if (!EnsureInitialized()) return null;
            if (_volume is null || _device is null || !IsDefaultCurrent()) RefreshEndpoint();
            if (_volume is null || _device is null) return null;

            var stateHr = _device.GetState(out var state);
            var muteHr = _volume.GetMute(out var muted);
            var volumeHr = _volume.GetMasterVolumeLevelScalar(out var scalar);
            if (muteHr != 0 || volumeHr != 0)
            {
                // 端点刚被移除时读到失败：刷新后重试一次，仍失败则如实返回 null
                RefreshEndpoint();
                if (_volume is null || _device is null) return null;
                stateHr = _device.GetState(out state);
                muteHr = _volume.GetMute(out muted);
                volumeHr = _volume.GetMasterVolumeLevelScalar(out scalar);
                if (muteHr != 0 || volumeHr != 0) return null;
            }

            var available = stateHr == 0 &&
                            (state & CoreAudioInterop.DeviceStateActive) != 0 &&
                            !string.IsNullOrEmpty(_endpointId);
            return new AudioDeviceState(
                _endpointId, _endpointName,
                CoreAudioInterop.ScalarToPercent(scalar), muted, available);
        }
        catch (Exception ex)
        {
            Logging.Log.Warn("Core Audio 读取异常: " + ex.Message);
            return null;
        }
    }

    private bool EnsureInitialized()
    {
        if (_enumerator is not null) return true;
        try
        {
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            _notification = new AudioNotificationClient(
                onDefaultChanged: OnDefaultDeviceChanged,
                onDeviceRemoved: OnDeviceRemoved,
                onDeviceStateChanged: OnDeviceStateChanged);
            _enumerator.RegisterEndpointNotificationCallback(_notification);
            return true;
        }
        catch (Exception ex)
        {
            Logging.Log.Warn("音频端点枚举器初始化失败: " + ex.Message);
            ReleaseAll();
            return false;
        }
    }

    private bool EnsureEndpointFor(string endpointId, out string? error)
    {
        error = null;
        if (!EnsureInitialized())
        {
            error = "系统音频服务不可用";
            return false;
        }
        if (_volume is null || _device is null || !IsDefaultCurrent())
            RefreshEndpoint();
        if (_volume is null || _device is null)
        {
            error = "未检测到可用的音频输出设备";
            return false;
        }
        if (!string.Equals(_endpointId, endpointId, StringComparison.OrdinalIgnoreCase))
        {
            error = "默认音频设备已变化，未对旧设备执行操作";
            return false;
        }
        return true;
    }

    private bool IsDefaultCurrent()
    {
        if (_enumerator is null) return false;
        IMMDevice? dev = null;
        try
        {
            var hr = _enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out dev);
            if (hr != 0 || dev is null) return false;
            hr = dev.GetId(out var id);
            return hr == 0 && !string.IsNullOrEmpty(id) &&
                   string.Equals(id, _endpointId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseCom(dev);
        }
    }

    private void RefreshEndpoint()
    {
        if (_enumerator is null) return;
        IMMDevice? device = null;
        IAudioEndpointVolume? volume = null;
        try
        {
            var hr = _enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
            if (hr != 0 || device is null)
            {
                ReleaseEndpoint();
                return;
            }

            var iid = CoreAudioInterop.IID_IAudioEndpointVolume;
            hr = device.Activate(ref iid, CoreAudioInterop.ClsctxAll, IntPtr.Zero, out var instance);
            if (hr != 0 || instance is not IAudioEndpointVolume endpointVolume)
            {
                Logging.Log.Warn($"激活音频端点失败（HRESULT 0x{hr:X8}）");
                ReleaseEndpoint();
                return;
            }
            volume = endpointVolume;

            hr = device.GetId(out var id);
            if (hr != 0 || string.IsNullOrEmpty(id))
            {
                Logging.Log.Warn("读取音频端点 ID 失败");
                ReleaseCom(volume);
                ReleaseCom(device);
                ReleaseEndpoint();
                return;
            }
            var name = ReadFriendlyName(device) ?? "默认音频设备";

            // 先释放旧端点（含撤销旧回调），再接管新端点
            ReleaseEndpoint();
            _device = device;
            _volume = volume;
            _endpointId = id;
            _endpointName = name;
            _volumeCallback = new AudioEndpointVolumeCallback(id, OnVolumeNotify);
            var reg = volume.RegisterControlChangeNotify(_volumeCallback);
            if (reg != 0)
                Logging.Log.Warn($"注册音量变化回调失败（HRESULT 0x{reg:X8}），外部调节同步可能延迟");
        }
        catch (Exception ex)
        {
            Logging.Log.Warn("刷新默认音频端点失败: " + ex.Message);
            ReleaseCom(volume);
            ReleaseCom(device);
            ReleaseEndpoint();
        }
    }

    private static string? ReadFriendlyName(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(CoreAudioInterop.StgmRead, out store) != 0 || store is null)
                return null;
            var key = CoreAudioInterop.PkeyDeviceFriendlyName;
            if (store.GetValue(ref key, out var value) != 0) return null;
            try
            {
                return value.Vt == CoreAudioInterop.VtLpwstr
                    ? Marshal.PtrToStringUni(value.Pointer)
                    : null;
            }
            finally
            {
                CoreAudioInterop.PropVariantClear(ref value);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseCom(store);
        }
    }

    private void OnVolumeNotify(string endpointId)
    {
        if (!string.Equals(endpointId, _endpointId, StringComparison.OrdinalIgnoreCase)) return;
        Changed?.Invoke();
    }

    private void OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? deviceId)
    {
        if (flow != EDataFlow.eRender || role != ERole.eMultimedia) return;
        _worker.Post(() =>
        {
            RefreshEndpoint();
            Changed?.Invoke();
        });
    }

    private void OnDeviceRemoved(string deviceId)
    {
        if (!string.Equals(deviceId, _endpointId, StringComparison.OrdinalIgnoreCase)) return;
        _worker.Post(() =>
        {
            RefreshEndpoint();
            Changed?.Invoke();
        });
    }

    private void OnDeviceStateChanged(string deviceId, uint newState)
    {
        if (!string.Equals(deviceId, _endpointId, StringComparison.OrdinalIgnoreCase)) return;
        _worker.Post(() =>
        {
            RefreshEndpoint();
            Changed?.Invoke();
        });
    }

    private void ReleaseEndpoint()
    {
        if (_volume is not null && _volumeCallback is not null)
        {
            try { _volume.UnregisterControlChangeNotify(_volumeCallback); } catch { }
        }
        _volumeCallback = null;
        ReleaseCom(_volume);
        _volume = null;
        ReleaseCom(_device);
        _device = null;
        _endpointId = "";
        _endpointName = "";
    }

    private void ReleaseAll()
    {
        ReleaseEndpoint();
        if (_enumerator is not null && _notification is not null)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(_notification); } catch { }
        }
        _notification = null;
        ReleaseCom(_enumerator);
        _enumerator = null;
    }

    private static void ReleaseCom(object? value)
    {
        if (value is null) return;
        try
        {
            if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
        catch { /* 释放失败不影响退出 */ }
    }

    /// <summary>
    /// 释放（重复/并发调用安全，AUD-02）。
    /// COM 注销与释放尽量在工作线程内完成（符合其线程模型）；
    /// 工作线程已卡死时不强制释放仍可能被其使用的对象——资源随进程回收。
    /// </summary>
    public void Dispose()
    {
        MtaWorker worker;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            worker = _worker;
        }
        try
        {
            if (worker.IsRunning) worker.Invoke(ReleaseAll, 3000);
        }
        catch (Exception ex)
        {
            Logging.Log.Warn("音频 COM 资源注销未完成（退出阶段尽力而为）: " + ex.Message);
        }
        try { worker.Dispose(); } catch { /* 退出阶段尽力而为 */ }
    }
}

/// <summary>音量/静音变化回调：只上报端点 ID，具体读取仍由服务层重新读回。</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class AudioEndpointVolumeCallback : IAudioEndpointVolumeCallback
{
    private readonly string _endpointId;
    private readonly Action<string> _onChanged;

    public AudioEndpointVolumeCallback(string endpointId, Action<string> onChanged)
    {
        _endpointId = endpointId;
        _onChanged = onChanged;
    }

    public int OnNotify(IntPtr notifyData)
    {
        try
        {
            if (notifyData != IntPtr.Zero)
            {
                // AUDIO_VOLUME_NOTIFICATION_DATA：GUID(16) + BOOL(4) + float(4) + UINT(4) + …
                // 这里只需知道「发生了变化」，真实值由服务层读回，避免在回调里做重活。
                _ = Marshal.ReadInt32(notifyData, 16);
            }
            _onChanged(_endpointId);
        }
        catch
        {
            // 回调不得向 COM 抛异常
        }
        return 0;
    }
}

/// <summary>设备变化通知：默认端点切换、当前端点移除/状态变化。</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class AudioNotificationClient : IMMNotificationClient
{
    private readonly Action<EDataFlow, ERole, string?> _onDefaultChanged;
    private readonly Action<string> _onDeviceRemoved;
    private readonly Action<string, uint> _onDeviceStateChanged;

    public AudioNotificationClient(
        Action<EDataFlow, ERole, string?> onDefaultChanged,
        Action<string> onDeviceRemoved,
        Action<string, uint> onDeviceStateChanged)
    {
        _onDefaultChanged = onDefaultChanged;
        _onDeviceRemoved = onDeviceRemoved;
        _onDeviceStateChanged = onDeviceStateChanged;
    }

    public int OnDeviceStateChanged(string deviceId, uint newState)
    {
        try { _onDeviceStateChanged(deviceId, newState); } catch { }
        return 0;
    }

    public int OnDeviceAdded(string deviceId) => 0;

    public int OnDeviceRemoved(string deviceId)
    {
        try { _onDeviceRemoved(deviceId); } catch { }
        return 0;
    }

    public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId)
    {
        try { _onDefaultChanged(flow, role, defaultDeviceId); } catch { }
        return 0;
    }

    public int OnPropertyValueChanged(string deviceId, PROPERTYKEY key) => 0;
}
