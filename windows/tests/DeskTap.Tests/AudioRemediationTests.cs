using DeskTap.Core.Audio;
using DeskTap.Core.Brightness;
using DeskTap.Core.Monitors;
using DeskTap.Core.Privacy;
using DeskTap.Core.Settings;
using DeskTap.Core.State;

namespace DeskTap.Tests;

/// <summary>
/// V1.2.0-rc.2 音频专项修复回归（独立验收 AUD-01 / AUD-03 / AUD-04 + 亮度同源缺陷）。
/// 全部使用真实文件故障注入或记录调用顺序的替身；修复前这些用例必须失败。
/// 不改变真实系统音频/亮度状态。
/// </summary>
public class AudioRemediationTests : IDisposable
{
    private readonly string _dir;

    public AudioRemediationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", "audio-rem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string RecoveryPath => Path.Combine(_dir, "audio-recovery.json");
    private JsonAudioRecoveryStore NewStore() => new(_dir);

    /// <summary>记录每一次写入调用顺序的替身（AUD-04 顺序断言用），支持单次故障注入。</summary>
    private sealed class RecordingBackend : IAudioBackend
    {
        public AudioDeviceState State { get; set; } = new("ep-1", "扬声器", 0, false, true);
        public List<string> Calls { get; } = new();
        public bool FailNextMute;
        public bool FailNextVolume;
        /// <summary>令第 N 次（1 起）静音调用失败；0 = 不注入。</summary>
        public int FailMuteCallNumber;
        /// <summary>首次写入之后的读回全部失败（模拟写入后无法确认）。</summary>
        public bool FailReadsAfterWrite;
        public bool SwitchEndpointOnNextWrite;
        /// <summary>驱动谎报成功：调用返回 true 但真实状态不变（步骤间读回加固针对的场景）。</summary>
        public bool MuteWriteHasNoEffect;
        public bool VolumeWriteHasNoEffect;
        /// <summary>音量写入后真实值偏移（模拟标量量化偏差），用于容差边界测试。</summary>
        public int VolumeWriteOffset;
        private bool _written;
        private int _muteCalls;

        public event Action? Changed;

        public AudioDeviceState? Read()
        {
            if (FailReadsAfterWrite && _written) return null;
            return State;
        }

        public bool TrySetVolume(string endpointId, int volume, out string? error)
        {
            Calls.Add($"volume:{volume}");
            error = null;
            if (FailNextVolume) { FailNextVolume = false; error = "注入：音量写入被拒绝"; return false; }
            if (endpointId != State.EndpointId) { error = "端点不匹配"; return false; }
            if (SwitchEndpointOnNextWrite)
            {
                SwitchEndpointOnNextWrite = false;
                State = State with { EndpointId = "ep-2", EndpointName = "另一个设备" };
                return true;
            }
            _written = true;
            if (!VolumeWriteHasNoEffect)
                State = State with { Volume = Math.Clamp(volume + VolumeWriteOffset, 0, 100) };
            Changed?.Invoke();
            return true;
        }

        public bool TrySetMute(string endpointId, bool muted, out string? error)
        {
            Calls.Add($"mute:{muted}");
            _muteCalls++;
            error = null;
            if (FailNextMute) { FailNextMute = false; error = "注入：静音写入被拒绝"; return false; }
            if (FailMuteCallNumber > 0 && _muteCalls == FailMuteCallNumber)
            { error = "注入：静音写入被拒绝"; return false; }
            if (endpointId != State.EndpointId) { error = "端点不匹配"; return false; }
            if (SwitchEndpointOnNextWrite)
            {
                SwitchEndpointOnNextWrite = false;
                State = State with { EndpointId = "ep-2", EndpointName = "另一个设备" };
                return true;
            }
            _written = true;
            if (!MuteWriteHasNoEffect) State = State with { Muted = muted };
            Changed?.Invoke();
            return true;
        }

        public void Dispose() { }
    }

    private static AudioSnapshotValue Record(int volume, bool muted, string source = "minimum", string endpoint = "ep-1") =>
        new() { EndpointId = endpoint, EndpointName = "扬声器", Volume = volume, Muted = muted, Source = source };

    private void WriteRecoveryFile(string content) => File.WriteAllText(RecoveryPath, content);
    private void WriteBackupFile(string content) => File.WriteAllText(RecoveryPath + ".bak", content);

    private static string ValidJson(int volume = 65, bool muted = false, string source = "minimum", int version = 1) =>
        $$"""
        {"version":{{version}},"savedAtUtc":"2026-11-29T00:00:00Z","values":[
          {"recordId":"r1","endpointId":"ep-1","endpointName":"扬声器","volume":{{volume}},
           "muted":{{(muted ? "true" : "false")}},"source":"{{source}}","createdAtUtc":"2026-11-29T00:00:00Z"}]}
        """;

    // ============ AUD-01：损坏/异常恢复文件绝不解释为「无记录」 ============

    [Fact]
    public void CorruptMain_Truncated_RejectsMinimumWithoutAnyWrite()
    {
        WriteRecoveryFile("""{"version":1,"values":[{"recordId":"r1","endpointId":"ep-1","vol""");
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.Equal("failed", r.Outcome);
        Assert.NotNull(r.StoreFault);
        Assert.Empty(backend.Calls); // 绝不写硬件
        Assert.Equal(40, backend.State.Volume);
        Assert.True(File.Exists(RecoveryPath)); // 损坏文件保留为证据，不自动删除
    }

    [Fact]
    public void CorruptMain_InvalidJson_RejectsMinimumAndPrivacyMute()
    {
        WriteRecoveryFile("{broken-json");
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var min = svc.SetMinimum();
        var privacy = svc.MuteForPrivacy();

        Assert.False(min.Success);
        Assert.False(privacy.Success);
        Assert.NotNull(min.StoreFault);
        Assert.NotNull(privacy.StoreFault);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public void MissingRequiredField_RejectsRestore()
    {
        // endpointId 为 required 字段：缺失 → 解析失败 → 内容无法确认
        WriteRecoveryFile("""{"version":1,"values":[{"recordId":"r1","volume":65,"muted":false}]}""");
        var backend = new RecordingBackend();
        using var svc = new AudioService(backend, NewStore());

        var r = svc.RestoreOriginal();

        Assert.False(r.Success);
        Assert.NotNull(r.StoreFault);
        Assert.Empty(backend.Calls);
    }

    [Theory]
    [InlineData(150)]
    [InlineData(-5)]
    public void InvalidVolumeValue_RejectsMinimum(int badVolume)
    {
        WriteRecoveryFile(ValidJson(volume: badVolume));
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.NotNull(r.StoreFault);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public void IncompatibleVersion_RejectsMinimum()
    {
        WriteRecoveryFile(ValidJson(version: 99));
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.NotNull(r.StoreFault);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public void UnreadableFile_ExclusiveLock_RejectsMinimum()
    {
        WriteRecoveryFile(ValidJson());
        // 独占锁占用文件 → 读取 IO 异常（与 V102PreFixRegressionTests 同源注入手法）
        using var blocker = new FileStream(RecoveryPath, FileMode.Open, FileAccess.Read, FileShare.None);
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.NotNull(r.StoreFault);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public void DiskWriteFailure_RejectsMinimumWithoutAnyWrite()
    {
        // 主文件有效但无记录；写入时文件被独占锁定 → 落盘失败 → 拒绝修改硬件
        WriteRecoveryFile("""{"version":1,"values":[]}""");
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());
        using var blocker = new FileStream(RecoveryPath, FileMode.Open, FileAccess.Read, FileShare.None);

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.Empty(backend.Calls);
        Assert.Equal(40, backend.State.Volume);
    }

    [Fact]
    public void CorruptMain_ValidBackup_AdoptsVerifiedBackupRecord()
    {
        WriteRecoveryFile("{broken");
        WriteBackupFile(ValidJson(volume: 65));
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var r = svc.SetMinimum();

        // 备份通过验证 → 已有 ep-1 记录不覆盖，音量仍被调至 0
        Assert.True(r.Success);
        Assert.False(r.OriginalSaved);
        Assert.Equal(0, backend.State.Volume);
        var saved = NewStore().Load();
        Assert.Equal(65, saved!.Values.Single().Volume);
    }

    [Fact]
    public void BothMainAndBackupCorrupt_RejectsAndPreservesFiles()
    {
        WriteRecoveryFile("{broken-main");
        WriteBackupFile("{broken-bak");
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.NotNull(r.StoreFault);
        Assert.Empty(backend.Calls);
        Assert.True(File.Exists(RecoveryPath));
        Assert.True(File.Exists(RecoveryPath + ".bak"));
    }

    [Fact]
    public void StaleBackupAfterRestore_MainMissing_RejectsResurrection()
    {
        // 已完成的恢复事务清除了主文件，但旧备份残留 → 不得复活旧记录
        WriteBackupFile(ValidJson(volume: 65));
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var load = NewStore().LoadWithStatus();
        Assert.Equal(StateFileStatus.UntrustedBackup, load.Status);

        var r = svc.SetMinimum();
        Assert.False(r.Success);
        Assert.NotNull(r.StoreFault);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public void CrashLeftover_PartialTmp_MainValid_IgnoresTmp()
    {
        // 异常退出留下不完整 .tmp：主文件有效 → 以主文件为准
        WriteRecoveryFile(ValidJson(volume: 65));
        File.WriteAllText(RecoveryPath + ".tmp", """{"version":1,"values":[{"recordId":"x","endpointId":"ep-1","vol""");
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var r = svc.SetMinimum();

        Assert.True(r.Success);
        Assert.False(r.OriginalSaved); // 既有 65% 记录不被覆盖
        Assert.Equal(0, backend.State.Volume);
    }

    [Fact]
    public void CrashLeftover_TmpOnly_NoMainNoBackup_IsMissing()
    {
        // 首次保存途中崩溃（主文件尚未生成）：硬件从未被修改，无记录是真实状态
        File.WriteAllText(RecoveryPath + ".tmp", """{"version":1,"val""");
        var load = NewStore().LoadWithStatus();
        Assert.Equal(StateFileStatus.Missing, load.Status);
        Assert.False(load.Faulted);
    }

    [Fact]
    public void Rc1LegacyFile_WithoutVersion_StillUsable()
    {
        // RC1 遗留文件无 version 字段（反序列化缺省 0）→ 仍可按当前语义使用
        WriteRecoveryFile("""{"savedAtUtc":"2026-11-29T00:00:00Z","values":[{"recordId":"r1","endpointId":"ep-1","volume":65,"muted":false,"source":"minimum"}]}""");
        var load = NewStore().LoadWithStatus();
        Assert.True(load.Usable);
        Assert.Equal(65, load.Value!.Values.Single().Volume);
    }

    [Fact]
    public void FaultedStore_NormalSetAndMute_StillWorkAndNeverTouchStore()
    {
        WriteRecoveryFile("{broken");
        var before = File.ReadAllText(RecoveryPath);
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, NewStore());

        var set = svc.SetVolume(55);
        var mute = svc.SetMuted(true);

        // 普通调节与恢复事务语义区分：不受存储异常影响，也不触碰异常文件
        Assert.True(set.Success);
        Assert.True(mute.Success);
        Assert.Equal(55, backend.State.Volume);
        Assert.True(backend.State.Muted);
        Assert.Equal(before, File.ReadAllText(RecoveryPath));
    }

    [Fact]
    public void Quarantine_PreservesContentAndRestoresOperation()
    {
        WriteRecoveryFile("{broken-evidence");
        var store = NewStore();
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        using var svc = new AudioService(backend, store);

        Assert.False(svc.SetMinimum().Success);
        var message = svc.ResetStoreFault();

        Assert.NotNull(message);
        Assert.False(File.Exists(RecoveryPath));
        var quarantined = Directory.GetFiles(_dir, "audio-recovery.json.corrupt-*");
        Assert.Single(quarantined);
        Assert.Equal("{broken-evidence", File.ReadAllText(quarantined[0])); // 内容保留为诊断证据

        // 处置后可以从「无记录」状态重新开始
        var r = svc.SetMinimum();
        Assert.True(r.Success);
        Assert.True(r.OriginalSaved);
        Assert.Equal(0, backend.State.Volume);
    }

    [Fact]
    public void ResetFaultedState_NormalStore_DoesNothing()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(65, false) } });

        Assert.Null(store.ResetFaultedState());
        Assert.True(File.Exists(RecoveryPath)); // 正常记录绝不被借机删除
        Assert.Equal(65, store.Load()!.Values.Single().Volume);
    }

    [Fact]
    public void Save_ReadBackVerification_FailureRejectsHardwareWrite()
    {
        // 写入后回读校验：用独占锁使回读失败 → 拒绝修改硬件（持久化先行）
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 40, false, true) };
        var store = NewStore();
        using var svc = new AudioService(backend, store);
        // 先正常保存一条记录，随后锁定文件使下一次 Save 的回读失败
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue>() });
        using var blocker = new FileStream(RecoveryPath, FileMode.Open, FileAccess.Read, FileShare.None);

        var r = svc.SetMinimum();

        Assert.False(r.Success);
        Assert.Empty(backend.Calls);
    }

    // ============ AUD-03：部分恢复必须返回真实读回值 ============

    [Fact]
    public void PartialRestore_MuteFails_ResponseReflectsActualSystemValue()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(65, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            // 安全顺序：保护静音(1) → 音量 65 → 取消静音(2) 失败
            FailMuteCallNumber = 2,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        // 音量已恢复 65、取消静音失败：响应必须是真实 65/静音，不是操作前 0/未静音
        Assert.False(r.Success);
        Assert.Equal("failed", r.Outcome);
        Assert.Equal(65, r.Volume);
        Assert.True(r.Muted);
        Assert.True(r.RestoreAvailable); // 记录保留可重试
        Assert.Equal(65, store.Load()!.Values.Single().Volume);
    }

    [Fact]
    public void PartialRestore_FinalReadFails_ReturnsUnknownNotNullTarget()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(65, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            FailReadsAfterWrite = true,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.Null(r.Volume);
        Assert.Null(r.Muted);
        Assert.False(r.Verified);
        Assert.Contains("未知", r.Message);
    }

    [Fact]
    public void Restore_EndpointChangedMidway_ReturnsUnknown()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(65, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            SwitchEndpointOnNextWrite = true,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        // 端点已变化：不得以旧端点读回值或目标值冒充当前状态
        Assert.Null(r.Volume);
        Assert.Null(r.Muted);
        Assert.False(r.Verified);
    }

    // ============ AUD-04：恢复顺序不得产生瞬态意外出声 ============

    [Fact]
    public void Restore_MutedTarget_MutesBeforeVolume()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(65, true, "privacy") } });
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 0, false, true) };
        using var svc = new AudioService(backend, store);

        var r = svc.RestorePrivacy();

        Assert.True(r.Success);
        // 关键：先静音再恢复音量——绝不出现 65%/未静音 的瞬态窗口
        Assert.Equal(new[] { "mute:True", "volume:65" }, backend.Calls);
        Assert.Equal(65, backend.State.Volume);
        Assert.True(backend.State.Muted);
    }

    [Fact]
    public void Restore_UnmutedTarget_ProtectsDuringVolumeChange()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 0, false, true) };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.True(r.Success);
        // 过渡保护：静音 → 设音量 → 取消静音
        Assert.Equal(new[] { "mute:True", "volume:70", "mute:False" }, backend.Calls);
    }

    [Fact]
    public void Restore_UnmutedTarget_AlreadyMuted_NoProtectionNeeded()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 0, true, true) };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.True(r.Success);
        // 已静音时音量变化本身无声：直接设音量再取消静音
        Assert.Equal(new[] { "volume:70", "mute:False" }, backend.Calls);
    }

    [Fact]
    public void Restore_MutedTarget_AlreadyMutedSameVolume_NoWrites()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(65, true, "privacy") } });
        var backend = new RecordingBackend { State = new("ep-1", "扬声器", 65, true, true) };
        using var svc = new AudioService(backend, store);

        var r = svc.RestorePrivacy();

        Assert.True(r.Success);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public void Restore_ProtectionMuteFails_AbortsBeforeVolumeWrite()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            FailNextMute = true,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.False(r.Success);
        // 保护静音失败 → 绝不继续写音量（否则 0→70 全程未静音出声）
        Assert.Equal(new[] { "mute:True" }, backend.Calls);
        Assert.Equal(0, backend.State.Volume);
        Assert.True(store.Load()!.Values.Count > 0); // 记录保留
    }

    [Fact]
    public void Restore_VolumeFails_UnmutedTarget_StaysMuted()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            FailNextVolume = true,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.False(r.Success);
        // 音量写入失败 → 不得取消静音（保持静音保护，可重试）
        Assert.Equal(new[] { "mute:True", "volume:70" }, backend.Calls);
        Assert.True(backend.State.Muted);
    }

    [Fact]
    public void Restore_MuteFails_MutedTarget_DoesNotWriteVolume()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(65, true, "privacy") } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            FailNextMute = true,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestorePrivacy();

        Assert.False(r.Success);
        Assert.Equal(new[] { "mute:True" }, backend.Calls);
        Assert.Equal(0, backend.State.Volume);
    }

    [Fact]
    public void Restore_MultiRecord_FirstFails_SecondStillUsesProtection()
    {
        // privacy(65/静音) 较新先应用，minimum(70/未静音) 较旧后应用。
        // 第一条静音写入失败后状态未知：第二条绝不能假设已静音而跳过过渡保护。
        var store = NewStore();
        store.Save(new AudioRecoveryState
        {
            Values = new List<AudioSnapshotValue> { Record(70, false), Record(65, true, "privacy") },
        });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            FailNextMute = true, // 第一条记录的静音写入失败
        };
        using var svc = new AudioService(backend, store);

        svc.RestoreOriginal();

        // 第二条记录（70/未静音）必须重新建立静音保护后再写音量
        Assert.Equal(new[] { "mute:True", "mute:True", "volume:70", "mute:False" }, backend.Calls);
        Assert.Equal(70, backend.State.Volume);
        Assert.False(backend.State.Muted);
    }

    // ============ 步骤间读回加固：驱动返回成功但真实状态未改变 ============
    // 这些用例在「只信 TrySetMute/TrySetVolume 返回值」的旧实现上都会失败：
    // 旧实现会继续写音量或解除静音，制造 0→70 未静音的瞬态出声窗口。

    [Fact]
    public void Restore_ProtectionMuteLies_AbortsBeforeVolumeWrite()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            MuteWriteHasNoEffect = true, // SetMute 返回成功，但 GetMute 仍为 false
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.Equal(new[] { "mute:True" }, backend.Calls);
        Assert.Equal(0, backend.State.Volume);
        Assert.False(backend.State.Muted);
        Assert.False(r.Verified);
        Assert.Equal("partial_success", r.Outcome);
        Assert.True(r.RestoreAvailable);
        Assert.Single(store.Load()!.Values);
    }

    [Fact]
    public void Restore_VolumeLies_DoesNotUnmute()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            VolumeWriteHasNoEffect = true,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.Equal(new[] { "mute:True", "volume:70" }, backend.Calls);
        Assert.Equal(0, backend.State.Volume);
        Assert.True(backend.State.Muted); // 保持静音保护，绝不解除静音
        Assert.False(r.Verified);
        Assert.Equal("partial_success", r.Outcome);
        Assert.True(r.RestoreAvailable);
    }

    [Fact]
    public void Restore_MutedTarget_ProtectionMuteLies_AbortsBeforeVolume()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(65, true, "privacy") } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            MuteWriteHasNoEffect = true,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestorePrivacy();

        Assert.Equal(new[] { "mute:True" }, backend.Calls);
        Assert.Equal(0, backend.State.Volume);
        Assert.False(r.Verified);
        Assert.True(r.RestoreAvailable);
    }

    [Fact]
    public void Restore_StepReadbackUnavailable_AbortsAndKeepsRecord()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            FailReadsAfterWrite = true,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        // 保护静音后读不到真实状态：不得写音量，也不得解除静音
        Assert.Equal(new[] { "mute:True" }, backend.Calls);
        Assert.Null(r.Volume);
        Assert.Null(r.Muted);
        Assert.False(r.Verified);
        Assert.True(r.RestoreAvailable);
    }

    [Fact]
    public void Restore_EndpointChangedAtProtectionStep_AbortsBeforeVolume()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            SwitchEndpointOnNextWrite = true,
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.Equal(new[] { "mute:True" }, backend.Calls);
        Assert.Equal("ep-2", backend.State.EndpointId);
        Assert.False(r.Verified);
        Assert.True(r.RestoreAvailable);
    }

    [Fact]
    public void Restore_VolumeReadbackBeyondTolerance_DoesNotUnmute()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            VolumeWriteOffset = 2, // 实际 72，超出 ±1 容差
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.Equal(new[] { "mute:True", "volume:70" }, backend.Calls);
        Assert.Equal(72, backend.State.Volume);
        Assert.True(backend.State.Muted);
        Assert.False(r.Verified);
        Assert.True(r.RestoreAvailable);
    }

    [Fact]
    public void Restore_VolumeReadbackWithinTolerance_ProceedsButNotVerified()
    {
        var store = NewStore();
        store.Save(new AudioRecoveryState { Values = new List<AudioSnapshotValue> { Record(70, false) } });
        var backend = new RecordingBackend
        {
            State = new("ep-1", "扬声器", 0, false, true),
            VolumeWriteOffset = 1, // 实际 71，容差内，不应误中止
        };
        using var svc = new AudioService(backend, store);

        var r = svc.RestoreOriginal();

        Assert.Equal(new[] { "mute:True", "volume:70", "mute:False" }, backend.Calls);
        Assert.Equal(71, backend.State.Volume);
        Assert.False(backend.State.Muted);
        // 最终确认仍是精确相等：±1 偏差不会被报告为已确认成功
        Assert.False(r.Verified);
        Assert.Equal("partial_success", r.Outcome);
        Assert.True(r.RestoreAvailable);
    }

    // ============ 亮度同源缺陷（AUD-01 同源） ============

    private static FakeMonitorService MakeMonitors() => new()
    {
        Monitors = new List<MonitorInfo>
        {
            new()
            {
                Id = "MON\\A", Name = "显示器A", Primary = true,
                Method = BrightnessMethod.Ddc, Min = 0, Max = 100, Bounds = (0, 0, 1920, 1080),
            },
        },
    };

    [Fact]
    public void Brightness_CorruptSnapshot_RejectsMinimumWithoutHardwareWrite()
    {
        File.WriteAllText(Path.Combine(_dir, "brightness-snapshot.json"), "{broken");
        var mon = MakeMonitors();
        mon.Values["MON\\A"] = 60;
        var svc = new BrightnessService(mon, new JsonSnapshotStore(_dir), new FakeDimManager(), new AppSettings());

        var r = svc.SetMinimum();

        Assert.True(r.PartialFailure);
        Assert.All(r.Results, x => Assert.False(x.Success));
        Assert.Contains("异常", r.Results.First().Message);
        Assert.Equal(0, mon.WriteCallCount); // 绝不把已调暗值固化为新原值
        Assert.Equal(60, mon.Values["MON\\A"]);
    }

    [Fact]
    public void Brightness_CorruptSnapshot_RejectsRestore()
    {
        File.WriteAllText(Path.Combine(_dir, "brightness-snapshot.json"), "{broken");
        var mon = MakeMonitors();
        mon.Values["MON\\A"] = 20;
        var svc = new BrightnessService(mon, new JsonSnapshotStore(_dir), new FakeDimManager(), new AppSettings());

        var r = svc.RestoreOriginal();

        Assert.All(r.Results, x => Assert.False(x.Success));
        Assert.Equal(0, mon.WriteCallCount);
        Assert.False(svc.IsRestoreAvailable());
        Assert.NotNull(svc.StoreFaultMessage);
    }

    [Fact]
    public void Brightness_QuarantineRestoresOperation()
    {
        File.WriteAllText(Path.Combine(_dir, "brightness-snapshot.json"), "{broken");
        var mon = MakeMonitors();
        mon.Values["MON\\A"] = 60;
        var store = new JsonSnapshotStore(_dir);
        var svc = new BrightnessService(mon, store, new FakeDimManager(), new AppSettings());

        Assert.False(svc.SetMinimum().Results.All(x => x.Success));
        var message = svc.ResetStoreFault();
        Assert.NotNull(message);
        Assert.Contains("corrupt", message);

        var r = svc.SetMinimum();
        Assert.True(r.OriginalSaved);
        Assert.Equal(60, store.Load()!.Values.Single().Value);
    }

    // ============ 隐私状态文件同源缺陷（privacy-state.json） ============

    private PrivacyStateMachine MakePrivacy(FakeMonitorService mon, ISnapshotStore? snapshots = null) =>
        new(mon, new FakeDesktopService(), snapshots ?? new InMemorySnapshotStore(),
            new FakeDimManager(), new AppSettings(), _dir);

    private string PrivacyPath => Path.Combine(_dir, "privacy-state.json");

    [Fact]
    public void Privacy_CorruptState_RejectsEnterWithoutDimming()
    {
        File.WriteAllText(PrivacyPath, "{broken-privacy");
        var mon = MakeMonitors();
        mon.Values["MON\\A"] = 60;
        var privacy = MakePrivacy(mon);

        var r = privacy.Enter();

        Assert.Equal("idle", r.State);
        Assert.Equal("failed", r.Outcome);
        Assert.All(r.Results, x => Assert.False(x.Success));
        Assert.Equal(0, mon.WriteCallCount); // 绝不把已调暗值当新原值
        Assert.True(File.Exists(PrivacyPath)); // 异常文件保留
        Assert.NotNull(privacy.StoreFaultMessage);
    }

    [Fact]
    public void Privacy_CorruptState_RejectsExitAndPreservesFile()
    {
        File.WriteAllText(PrivacyPath, "{broken-privacy");
        var mon = MakeMonitors();
        mon.Values["MON\\A"] = 20;
        var privacy = MakePrivacy(mon);

        var r = privacy.Exit();

        Assert.Equal("failed", r.Outcome);
        Assert.Equal(0, mon.WriteCallCount);
        Assert.True(File.Exists(PrivacyPath)); // 绝不借退出清除损坏文件
    }

    [Fact]
    public void Privacy_CorruptState_RecoverIfNeededPreservesFile()
    {
        File.WriteAllText(PrivacyPath, "{broken-privacy");
        var privacy = MakePrivacy(MakeMonitors());

        Assert.False(privacy.RecoverIfNeeded());
        Assert.True(File.Exists(PrivacyPath));
        Assert.NotNull(privacy.StoreFaultMessage);
    }

    [Fact]
    public void Privacy_CorruptBrightnessSnapshot_RejectsEnter()
    {
        var mon = MakeMonitors();
        mon.Values["MON\\A"] = 60;
        var snapshots = new InMemorySnapshotStore { FaultStatus = StateFileStatus.Corrupt };
        var privacy = MakePrivacy(mon, snapshots);

        var r = privacy.Enter();

        Assert.Equal("idle", r.State);
        Assert.Equal(0, mon.WriteCallCount);
    }

    [Fact]
    public void Privacy_QuarantineRestoresOperation()
    {
        File.WriteAllText(PrivacyPath, "{broken-privacy");
        var mon = MakeMonitors();
        mon.Values["MON\\A"] = 60;
        var privacy = MakePrivacy(mon);

        Assert.Equal("failed", privacy.Enter().Outcome);
        var message = privacy.ResetStoreFault();
        Assert.NotNull(message);
        Assert.False(File.Exists(PrivacyPath));
        Assert.Single(Directory.GetFiles(_dir, "privacy-state.json.corrupt-*"));

        var r = privacy.Enter();
        Assert.Equal("active", r.State);
        var persisted = DeskTap.Core.State.JsonFile.Load<DeskTap.Core.Privacy.PrivacyPersistedState>(PrivacyPath);
        Assert.Equal(60, persisted!.Snapshot.Single(v => v.MonitorId == "MON\\A").Value);
        Assert.True(File.Exists(PrivacyPath));
    }

    [Fact]
    public void Privacy_NormalState_ResetDoesNothing()
    {
        var mon = MakeMonitors();
        mon.Values["MON\\A"] = 60;
        var privacy = MakePrivacy(mon);
        Assert.Equal("active", privacy.Enter().State);

        Assert.Null(privacy.ResetStoreFault());
        Assert.True(File.Exists(PrivacyPath)); // 正常记录绝不被借机删除
    }
}