using DeskTap.Core.Audio;

namespace DeskTap.Tests;

/// <summary>
/// 系统音量专项测试（V1.2.0）。
/// 覆盖真实语义：音量与静音分离、目标状态幂等、先记录后修改、恢复读回确认、
/// 端点归属、默认设备切换、持久化失败与外部事件同步。
/// </summary>
public class AudioServiceTests
{
    private sealed class FakeBackend : IAudioBackend
    {
        public AudioDeviceState State { get; set; } = new("ep-1", "扬声器", 40, false, true);
        public bool ReadFails;
        public bool SetVolumeFails;
        public bool SetMuteFails;
        public bool VolumeWriteHasNoEffect;
        public bool MuteWriteHasNoEffect;
        public bool SwitchEndpointOnWrite;
        public int VolumeWrites;
        public int MuteWrites;
        public int Reads;

        public event Action? Changed;

        public AudioDeviceState? Read()
        {
            Reads++;
            return ReadFails ? null : State;
        }

        public bool TrySetVolume(string endpointId, int volume, out string? error)
        {
            VolumeWrites++;
            error = null;
            if (SetVolumeFails)
            {
                error = "写入被拒绝";
                return false;
            }
            if (!string.Equals(endpointId, State.EndpointId, StringComparison.OrdinalIgnoreCase))
            {
                error = "端点不匹配";
                return false;
            }
            if (SwitchEndpointOnWrite)
            {
                State = State with { EndpointId = "ep-2", EndpointName = "另一个设备" };
                return true;
            }
            if (!VolumeWriteHasNoEffect) State = State with { Volume = volume };
            Changed?.Invoke();
            return true;
        }

        public bool TrySetMute(string endpointId, bool muted, out string? error)
        {
            MuteWrites++;
            error = null;
            if (SetMuteFails)
            {
                error = "静音写入被拒绝";
                return false;
            }
            if (!string.Equals(endpointId, State.EndpointId, StringComparison.OrdinalIgnoreCase))
            {
                error = "端点不匹配";
                return false;
            }
            if (SwitchEndpointOnWrite)
            {
                State = State with { EndpointId = "ep-2", EndpointName = "另一个设备" };
                return true;
            }
            if (!MuteWriteHasNoEffect) State = State with { Muted = muted };
            Changed?.Invoke();
            return true;
        }

        public void RaiseChanged() => Changed?.Invoke();

        public void Dispose() { }
    }

    private sealed class FakeStore : IAudioRecoveryStore
    {
        public AudioRecoveryState? State;
        public bool LoadFails;
        public bool SaveFails;
        public bool ClearFails;
        public int Saves;
        public DeskTap.Core.State.StateFileStatus? FaultStatus;

        public AudioRecoveryState? Load()
        {
            if (LoadFails) throw new IOException("模拟读取失败");
            return State is null ? null : new AudioRecoveryState { Values = new List<AudioSnapshotValue>(State.Values) };
        }

        public DeskTap.Core.State.StateLoadResult<AudioRecoveryState> LoadWithStatus()
        {
            if (LoadFails) throw new IOException("模拟读取失败");
            if (FaultStatus is not null)
                return new DeskTap.Core.State.StateLoadResult<AudioRecoveryState>(
                    FaultStatus.Value, null, "模拟存储异常");
            return new DeskTap.Core.State.StateLoadResult<AudioRecoveryState>(
                State is null ? DeskTap.Core.State.StateFileStatus.Missing : DeskTap.Core.State.StateFileStatus.Valid,
                Load());
        }

        public void Save(AudioRecoveryState state)
        {
            Saves++;
            if (SaveFails) throw new IOException("模拟写入失败");
            State = new AudioRecoveryState { Values = new List<AudioSnapshotValue>(state.Values) };
        }

        public bool Clear()
        {
            if (ClearFails) return false;
            State = null;
            return true;
        }

        public string? FaultMessage => FaultStatus is null ? null : "模拟存储异常：" + FaultStatus;

        public string? ResetFaultedState()
        {
            if (FaultStatus is null) return null;
            FaultStatus = null;
            State = null;
            return "模拟隔离完成";
        }
    }

    private static (AudioService Svc, FakeBackend Backend, FakeStore Store) Make()
    {
        var backend = new FakeBackend();
        var store = new FakeStore();
        return (new AudioService(backend, store), backend, store);
    }

    // ============ 基础控制 ============

    [Fact]
    public void Get_ReturnsRealVolumeAndMute()
    {
        var (svc, backend, _) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 72, true, true);

        var r = svc.Get();

        Assert.True(r.Success);
        Assert.True(r.Available);
        Assert.Equal(72, r.Volume);
        Assert.True(r.Muted);
        Assert.Equal("ep-1", r.EndpointId);
        Assert.Equal("success", r.Outcome);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    [InlineData(50)]
    [InlineData(75)]
    [InlineData(100)]
    public void SetVolume_AllNeededValues_ConfirmedByReadBack(int value)
    {
        var (svc, backend, store) = Make();

        var r = svc.SetVolume(value);

        Assert.True(r.Success);
        Assert.True(r.Verified);
        Assert.Equal(value, r.Volume);
        Assert.Equal(value, backend.State.Volume);
        Assert.Equal("success", r.Outcome);
        Assert.Null(store.State); // 普通调节不产生长期恢复记录
    }

    [Fact]
    public void SetVolume_SameValue_IsNoOpWithoutWrite()
    {
        var (svc, backend, _) = Make();
        backend.State = backend.State with { Volume = 50 };

        var r = svc.SetVolume(50);

        Assert.True(r.Success);
        Assert.Equal("no_op", r.Outcome);
        Assert.Equal(0, backend.VolumeWrites);
    }

    [Fact]
    public void ZeroVolume_And_Muted_AreDistinctStates()
    {
        var (svc, backend, _) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 0, false, true);

        var zero = svc.Get();
        Assert.Equal(0, zero.Volume);
        Assert.False(zero.Muted);

        backend.State = backend.State with { Volume = 70, Muted = true };
        var muted = svc.Get();
        Assert.Equal(70, muted.Volume);
        Assert.True(muted.Muted);

        // 静音不会把已保存的音量改成 0
        var muteResult = svc.SetMuted(true);
        Assert.Equal(70, backend.State.Volume);
        Assert.Equal(70, muteResult.Volume);
        Assert.True(muteResult.Muted);
    }

    [Fact]
    public void MuteTwice_DoesNotToggleBack()
    {
        var (svc, backend, _) = Make();

        var first = svc.SetMuted(true);
        var second = svc.SetMuted(true);

        Assert.True(first.Muted);
        Assert.True(second.Muted);
        Assert.Equal("no_op", second.Outcome);
        Assert.True(backend.State.Muted);
        Assert.Equal(1, backend.MuteWrites);
    }

    [Fact]
    public void UnmuteTwice_DoesNotMuteAgain()
    {
        var (svc, backend, _) = Make();
        backend.State = backend.State with { Muted = true };

        var first = svc.SetMuted(false);
        var second = svc.SetMuted(false);

        Assert.False(first.Muted);
        Assert.False(second.Muted);
        Assert.Equal("no_op", second.Outcome);
        Assert.False(backend.State.Muted);
        Assert.Equal(1, backend.MuteWrites);
    }

    [Fact]
    public void Mute_WriteFailure_ReportsFailure()
    {
        var (svc, backend, _) = Make();
        backend.SetMuteFails = true;

        var r = svc.SetMuted(true);

        Assert.False(r.Success);
        Assert.Equal("failed", r.Outcome);
        Assert.False(backend.State.Muted);
    }

    [Fact]
    public void Mute_DoesNotCreateRecoveryRecord()
    {
        var (svc, _, store) = Make();

        svc.SetMuted(true);
        svc.SetMuted(false);

        Assert.Null(store.State);
    }

    // ============ 最低音量与恢复事务 ============

    [Fact]
    public void Minimum_SavesOriginalThenSetsZero_KeepsMuteState()
    {
        var (svc, backend, store) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 70, true, true);

        var r = svc.SetMinimum();

        Assert.True(r.Success);
        Assert.True(r.Verified);
        Assert.True(r.OriginalSaved);
        Assert.True(r.RestoreAvailable);
        Assert.Equal(0, backend.State.Volume);
        Assert.True(backend.State.Muted); // 最低音量不是取消静音
        Assert.NotNull(store.State);
        var record = Assert.Single(store.State!.Values);
        Assert.Equal(70, record.Volume);
        Assert.True(record.Muted);
        Assert.Equal("minimum", record.Source);
    }

    [Fact]
    public void Minimum_Twice_DoesNotOverwriteOriginalRecord()
    {
        var (svc, backend, store) = Make();
        backend.State = backend.State with { Volume = 65 };

        svc.SetMinimum();
        backend.State = backend.State with { Volume = 30 }; // 用户中途手动调整
        var second = svc.SetMinimum();

        Assert.False(second.OriginalSaved);
        var record = Assert.Single(store.State!.Values);
        Assert.Equal(65, record.Volume);
        Assert.Equal(0, backend.State.Volume);
    }

    [Fact]
    public void Minimum_WhenAlreadyZero_IsNoOpAndCreatesNoRecord()
    {
        var (svc, backend, store) = Make();
        backend.State = backend.State with { Volume = 0 };

        var r = svc.SetMinimum();

        Assert.Equal("no_op", r.Outcome);
        Assert.Null(store.State);
        Assert.Equal(0, backend.VolumeWrites);
    }

    [Fact]
    public void Minimum_ReadFailure_RejectsWithoutAnyWrite()
    {
        var (svc, backend, store) = Make();
        backend.ReadFails = true;

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.Equal("failed", r.Outcome);
        Assert.Equal(0, backend.VolumeWrites);
        Assert.Null(store.State);
    }

    [Fact]
    public void Minimum_SaveFailure_RejectsWithoutAnyWrite()
    {
        var (svc, backend, store) = Make();
        store.SaveFails = true;

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.Equal(0, backend.VolumeWrites);
        Assert.Null(store.State);
        Assert.Equal(40, backend.State.Volume);
    }

    [Fact]
    public void Minimum_WriteFailure_KeepsRecoveryRecord()
    {
        var (svc, backend, store) = Make();
        backend.SetVolumeFails = true;

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.True(r.RestoreAvailable);
        Assert.NotNull(store.State);
        Assert.Single(store.State!.Values);
    }

    [Fact]
    public void Restore_RestoresVolumeAndMuteExactly()
    {
        var (svc, backend, _) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 65, true, true);
        svc.SetMinimum();

        var r = svc.RestoreOriginal();

        Assert.True(r.Success);
        Assert.True(r.Verified);
        Assert.Equal(65, backend.State.Volume);
        Assert.True(backend.State.Muted);
        Assert.False(r.RestoreAvailable);
    }

    [Fact]
    public void Restore_Unverified_KeepsRecordAndReportsPartial()
    {
        var (svc, backend, store) = Make();
        backend.State = backend.State with { Volume = 65 };
        svc.SetMinimum();
        backend.VolumeWriteHasNoEffect = true;

        var r = svc.RestoreOriginal();

        Assert.False(r.Verified);
        Assert.Equal("partial_success", r.Outcome);
        Assert.True(r.RestoreAvailable);
        Assert.NotNull(store.State);
    }

    [Fact]
    public void Restore_ClearFailure_ReportsPartialAndKeepsRecord()
    {
        var (svc, backend, store) = Make();
        backend.State = backend.State with { Volume = 65 };
        svc.SetMinimum();
        store.ClearFails = true;

        var r = svc.RestoreOriginal();

        Assert.True(r.Success);
        Assert.False(r.Verified);
        Assert.Equal("partial_success", r.Outcome);
        Assert.True(r.RestoreAvailable);
        Assert.NotNull(store.State);
    }

    [Fact]
    public void Restore_NoRecord_IsNoOp()
    {
        var (svc, _, _) = Make();

        var r = svc.RestoreOriginal();

        Assert.Equal("no_op", r.Outcome);
        Assert.False(r.RestoreAvailable);
    }

    [Fact]
    public void Restart_RestoresFromPersistedRecord()
    {
        var backend = new FakeBackend();
        backend.State = backend.State with { Volume = 80 };
        var store = new FakeStore();
        var first = new AudioService(backend, store);
        first.SetMinimum();
        first.Dispose();

        // 模拟 Agent 重启：新服务实例、同一磁盘记录、系统中音量仍为 0
        var second = new AudioService(backend, store);
        var r = second.RestoreOriginal();

        Assert.True(r.Success);
        Assert.Equal(80, backend.State.Volume);
        Assert.Null(store.State);
    }

    // ============ 端点归属 ============

    [Fact]
    public void DefaultDeviceChange_DoesNotApplyOldRecordToNewDevice()
    {
        var (svc, backend, store) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 70, false, true);
        svc.SetMinimum();
        backend.State = new AudioDeviceState("ep-2", "耳机", 40, false, true);

        var r = svc.RestoreOriginal();

        Assert.Equal("no_op", r.Outcome);
        Assert.Equal(40, backend.State.Volume); // 新设备音量未被旧记录覆盖
        Assert.NotNull(store.State);
        Assert.Equal("ep-1", Assert.Single(store.State!.Values).EndpointId);
        Assert.True(r.RestoreAvailable);
    }

    [Fact]
    public void SameDeviceName_DifferentEndpointId_RefusesRestore()
    {
        var (svc, backend, store) = Make();
        backend.State = new AudioDeviceState("ep-a", "扬声器 (USB)", 70, false, true);
        svc.SetMinimum();
        backend.State = new AudioDeviceState("ep-b", "扬声器 (USB)", 40, false, true);

        var r = svc.RestoreOriginal();

        Assert.Equal("no_op", r.Outcome);
        Assert.Equal(40, backend.State.Volume);
        Assert.NotNull(store.State);
    }

    [Fact]
    public void MultipleEndpoints_RestoreOnlyCurrentEndpoint()
    {
        var (svc, backend, store) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 70, false, true);
        svc.SetMinimum();
        backend.State = new AudioDeviceState("ep-2", "耳机", 30, false, true);
        svc.SetMinimum();

        var first = svc.RestoreOriginal();
        Assert.True(first.Success);
        Assert.Equal(30, backend.State.Volume);
        Assert.Single(store.State!.Values);
        Assert.Equal("ep-1", Assert.Single(store.State.Values).EndpointId);

        backend.State = new AudioDeviceState("ep-1", "扬声器", 0, false, true);
        var second = svc.RestoreOriginal();
        Assert.True(second.Success);
        Assert.Equal(70, backend.State.Volume);
        Assert.Null(store.State);
    }

    // ============ 隐私联动 ============

    [Fact]
    public void PrivacyMute_OriginalMuted_RestoresStillMuted()
    {
        var (svc, backend, _) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 65, true, true);

        var enter = svc.MuteForPrivacy();
        Assert.True(enter.Success);
        Assert.True(enter.Muted);
        Assert.Equal(65, backend.State.Volume);

        var exit = svc.RestorePrivacy();
        Assert.True(exit.Success);
        Assert.Equal(65, backend.State.Volume);
        Assert.True(backend.State.Muted); // 进入前已静音 → 退出后仍然静音
    }

    [Fact]
    public void PrivacyUnmute_RestoresUnmuted()
    {
        var (svc, backend, _) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 70, false, true);

        svc.MuteForPrivacy();
        Assert.True(backend.State.Muted);

        var exit = svc.RestorePrivacy();
        Assert.True(exit.Success);
        Assert.Equal(70, backend.State.Volume);
        Assert.False(backend.State.Muted);
    }

    [Fact]
    public void PrivacyMute_SaveFailure_DoesNotMute()
    {
        var (svc, backend, store) = Make();
        store.SaveFails = true;

        var r = svc.MuteForPrivacy();

        Assert.False(r.Success);
        Assert.False(backend.State.Muted);
        Assert.Equal(0, backend.MuteWrites);
    }

    [Fact]
    public void PrivacyRestore_DoesNotConsumeMinimumRecord()
    {
        var (svc, backend, store) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 70, false, true);
        svc.SetMinimum(); // minimum 原始 70
        backend.State = backend.State with { Volume = 0, Muted = true };
        svc.MuteForPrivacy(); // privacy 记录 0/true

        var exit = svc.RestorePrivacy();

        Assert.True(exit.Success);
        Assert.Equal(0, backend.State.Volume);
        Assert.True(backend.State.Muted);
        var record = Assert.Single(store.State!.Values);
        Assert.Equal("minimum", record.Source);
        Assert.Equal(70, record.Volume);

        var restore = svc.RestoreOriginal();
        Assert.True(restore.Success);
        Assert.Equal(70, backend.State.Volume);
        Assert.False(backend.State.Muted);
        Assert.Null(store.State);
    }

    [Fact]
    public void PrivacyMute_WhenAlreadyMuted_SavesEntryStateForExactExit()
    {
        var (svc, backend, _) = Make();
        backend.State = new AudioDeviceState("ep-1", "扬声器", 65, true, true);

        var enter = svc.MuteForPrivacy();
        Assert.True(enter.OriginalSaved);
        Assert.Equal(0, backend.MuteWrites); // 已静音，无需重复写入

        var exit = svc.RestorePrivacy();
        Assert.True(exit.Success);
        Assert.True(backend.State.Muted);
    }

    // ============ 读取/事件/异常 ============

    [Fact]
    public void UnavailableDevice_AllOperationsFailHonestly()
    {
        var (svc, backend, _) = Make();
        backend.ReadFails = true;

        var get = svc.Get();
        var set = svc.SetVolume(40);
        var mute = svc.SetMuted(true);
        var minimum = svc.SetMinimum();
        var restore = svc.RestoreOriginal();

        foreach (var r in new[] { get, set, mute, minimum, restore })
        {
            Assert.False(r.Success);
            Assert.False(r.Available);
            Assert.Equal("failed", r.Outcome);
        }
    }

    [Fact]
    public void UnverifiedVolumeWrite_ReportsPartialNotSuccess()
    {
        var (svc, backend, _) = Make();
        backend.VolumeWriteHasNoEffect = true;

        var r = svc.SetVolume(80);

        Assert.True(r.Success);
        Assert.False(r.Verified);
        Assert.Null(r.Volume);
        Assert.Equal("partial_success", r.Outcome);
    }

    [Fact]
    public void UnverifiedMuteWrite_ReportsPartialNotSuccess()
    {
        var (svc, backend, _) = Make();
        backend.MuteWriteHasNoEffect = true;

        var r = svc.SetMuted(true);

        Assert.True(r.Success);
        Assert.False(r.Verified);
        Assert.Null(r.Muted);
        Assert.Equal("partial_success", r.Outcome);
    }

    [Fact]
    public void EndpointSwitchDuringWrite_ReportsUnverified()
    {
        var (svc, backend, _) = Make();
        backend.SwitchEndpointOnWrite = true;

        var r = svc.SetVolume(30);

        Assert.True(r.Success);
        Assert.False(r.Verified);
        Assert.Null(r.Volume);
        Assert.Equal("partial_success", r.Outcome);
    }

    [Fact]
    public void ExternalVolumeChange_RaisesServiceEvent()
    {
        var (svc, backend, _) = Make();
        var raised = 0;
        svc.Changed += () => raised++;

        backend.State = backend.State with { Volume = 33 };
        backend.RaiseChanged();

        Assert.Equal(1, raised);
    }

    [Fact]
    public void StoreReadFailure_RejectsMinimumWithoutWrite()
    {
        var (svc, backend, store) = Make();
        store.LoadFails = true;

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.Equal(0, backend.VolumeWrites);
        Assert.Equal(40, backend.State.Volume);
    }
}
