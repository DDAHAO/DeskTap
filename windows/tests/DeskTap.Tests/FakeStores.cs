using DeskTap.Core.Audio;
using DeskTap.Core.Brightness;
using DeskTap.Core.Dim;
using DeskTap.Core.State;

namespace DeskTap.Tests;

public sealed class InMemoryAudioStore : IAudioRecoveryStore
{
    public AudioRecoveryState? State;
    public bool SaveFails;
    public bool ClearFails;

    /// <summary>故障注入（AUD-01）：模拟损坏/不可读/版本不兼容/备份不可信等存储异常。</summary>
    public StateFileStatus? FaultStatus;
    public string? FaultDetail;
    public int ResetCount;

    public AudioRecoveryState? Load()
    {
        lock (this)
            return State is null ? null : new AudioRecoveryState { Values = new List<AudioSnapshotValue>(State.Values) };
    }

    public StateLoadResult<AudioRecoveryState> LoadWithStatus()
    {
        lock (this)
        {
            if (FaultStatus is not null)
                return new StateLoadResult<AudioRecoveryState>(FaultStatus.Value, null, FaultDetail ?? "模拟存储异常");
            return new StateLoadResult<AudioRecoveryState>(
                State is null ? StateFileStatus.Missing : StateFileStatus.Valid, Load());
        }
    }

    public void Save(AudioRecoveryState state)
    {
        lock (this)
        {
            if (SaveFails) throw new IOException("模拟音频恢复记录写入失败");
            State = new AudioRecoveryState { Values = new List<AudioSnapshotValue>(state.Values) };
        }
    }

    public bool Clear()
    {
        lock (this)
        {
            if (ClearFails) return false;
            State = null;
            return true;
        }
    }

    public string? FaultMessage
    {
        get { lock (this) return FaultStatus is null ? null : "模拟存储异常：" + FaultStatus; }
    }

    public string? ResetFaultedState()
    {
        lock (this)
        {
            if (FaultStatus is null) return null;
            FaultStatus = null;
            State = null;
            ResetCount++;
            return "模拟隔离完成";
        }
    }
}

public sealed class FakeAudioBackend : IAudioBackend
{
    public AudioDeviceState State { get; set; } = new("ep-1", "扬声器", 65, false, true);
    public bool WriteVolumeFails;
    public bool WriteMuteFails;
    public bool ReadFails;

    public event Action? Changed;

    public AudioDeviceState? Read() => ReadFails ? null : State;

    public bool TrySetVolume(string endpointId, int volume, out string? error)
    {
        error = null;
        if (WriteVolumeFails) { error = "模拟写入失败"; return false; }
        if (endpointId != State.EndpointId) { error = "端点不匹配"; return false; }
        State = State with { Volume = volume };
        Changed?.Invoke();
        return true;
    }

    public bool TrySetMute(string endpointId, bool muted, out string? error)
    {
        error = null;
        if (WriteMuteFails) { error = "模拟静音失败"; return false; }
        if (endpointId != State.EndpointId) { error = "端点不匹配"; return false; }
        State = State with { Muted = muted };
        Changed?.Invoke();
        return true;
    }

    public void Dispose() { }
}

public sealed class InMemorySnapshotStore : ISnapshotStore
{
    public BrightnessSnapshot? Snapshot;
    public int SaveCount, ClearCount;

    /// <summary>故障注入（AUD-01 同源）：模拟快照存储异常。</summary>
    public StateFileStatus? FaultStatus;
    public int ResetCount;

    public BrightnessSnapshot? Load()
    {
        lock (this) return Snapshot;
    }

    public StateLoadResult<BrightnessSnapshot> LoadWithStatus()
    {
        lock (this)
        {
            if (FaultStatus is not null)
                return new StateLoadResult<BrightnessSnapshot>(FaultStatus.Value, null, "模拟快照存储异常");
            return new StateLoadResult<BrightnessSnapshot>(
                Snapshot is null ? StateFileStatus.Missing : StateFileStatus.Valid, Snapshot);
        }
    }

    public void Save(BrightnessSnapshot snapshot)
    {
        lock (this)
        {
            Snapshot = snapshot;
            SaveCount++;
        }
    }

    public void Clear()
    {
        lock (this)
        {
            Snapshot = null;
            ClearCount++;
        }
    }

    public string? FaultMessage
    {
        get { lock (this) return FaultStatus is null ? null : "模拟快照存储异常：" + FaultStatus; }
    }

    public string? ResetFaultedState()
    {
        lock (this)
        {
            if (FaultStatus is null) return null;
            FaultStatus = null;
            Snapshot = null;
            ResetCount++;
            return "模拟隔离完成";
        }
    }
}

public sealed class FakeDimManager : IDimManager
{
    public Dictionary<string, int> Levels { get; } = new();
    public int ClearCount;

    /// <summary>设为 false 可模拟覆盖层创建失败（SetLevel 返回 false）</summary>
    public bool SucceedOnSetLevel = true;

    public bool SetLevel(string monitorId, int level)
    {
        Levels[monitorId] = level;
        return SucceedOnSetLevel;
    }
    public void Remove(string monitorId) => Levels.Remove(monitorId);
    public void ClearAll()
    {
        ClearCount++;
        Levels.Clear();
    }
    public bool HasActive => Levels.Count > 0;
    public IReadOnlyList<(string Id, int Level)> ActiveLevels => Levels.Select(kv => (kv.Key, kv.Value)).ToList();
    public void Dispose() { }
}
