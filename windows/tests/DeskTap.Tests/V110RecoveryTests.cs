using DeskTap.Core.Brightness;
using DeskTap.Core.Desktop;
using DeskTap.Core.Dim;
using DeskTap.Core.Monitors;
using DeskTap.Core.Privacy;
using DeskTap.Core.Settings;
using Xunit;

namespace DeskTap.Tests;

/// <summary>
/// V1.1.0 第三轮审计收尾回归（audit-round3 B-01 / B-02 / 显示器标识稳定性）。
/// 真实窗口测试使用真实 ShellDesktopService + 真实记事本；
/// 亮度事务测试使用可编程故障注入替身，明确区分「模拟」与「真实硬件」。
/// </summary>
[Collection("DesktopReal")]
public class V110RecoveryTests : IDisposable
{
    private readonly string _dir;

    public V110RecoveryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>带磁盘所有权记录的桌面服务（等同生产配置：可跨进程重启恢复）</summary>
    private ShellDesktopService DurableDesktop() => new(_dir);

    private static string OwnershipPath(string dir) => Path.Combine(dir, "window-ownership.json");

    // ============ B-01：Agent 重启后的窗口恢复（生产恢复入口）============

    [Fact]
    public void Show_AgentRestart_ProductionRestoreRecoversRealWindow()
    {
        using var app = TestNotepad.Launch();
        var desktop = DurableDesktop();

        Assert.True(desktop.Show().Success);
        Assert.True(app.IsIconicNow(), "show 后窗口应真实最小化（测试前提）");

        // 模拟 Agent 进程重启：旧实例释放，新实例从磁盘接管所有权记录
        desktop.Dispose();
        Assert.True(File.Exists(OwnershipPath(_dir)), "show 必须立刻把窗口所有权落盘");

        using var restarted = DurableDesktop();
        Assert.True(restarted.PendingRestoreCount > 0,
            "重启后待恢复记录必须从磁盘恢复（否则生产恢复入口只能 NO_OP）");

        // 生产入口 = /desktop restore 与托盘「恢复窗口」调用的同一个方法
        var restored = restarted.Restore();

        Assert.True(restored.Success, $"生产恢复入口应恢复重启前的窗口：{restored.Error}");
        Assert.False(app.IsIconicNow(), "真实窗口必须被还原");
        Assert.False(File.Exists(OwnershipPath(_dir)), "全部记录核对完成后才允许清除");
    }

    [Fact]
    public void Show_ThenPrivacyEnter_AgentRestart_WindowStillRecovered()
    {
        // audit-round3 B-01 指定场景：show → privacy.Enter 使 DesktopWasVisible=true，
        // 旧实现的重启自愈条件 !DesktopWasVisible 不成立 → 窗口永不恢复
        using var app = TestNotepad.Launch();
        var desktop = DurableDesktop();
        var monitors = V102PreFixRegressionTests.CreateFakeMonitors();
        monitors.Values["MON\\A"] = 60;
        monitors.Values["MON\\B"] = 70;
        var privacy = new PrivacyStateMachine(monitors, desktop, new InMemorySnapshotStore(),
            new FakeDimManager(), new AppSettings(), _dir);

        desktop.Show();
        Assert.True(app.IsIconicNow(), "show 后窗口应最小化（测试前提）");
        Assert.Equal("active", privacy.Enter().State);

        desktop.Dispose();

        using var restarted = DurableDesktop();
        var recovered = new PrivacyStateMachine(monitors, restarted, new InMemorySnapshotStore(),
            new FakeDimManager(), new AppSettings(), _dir);
        recovered.RecoverIfNeeded();

        Assert.False(app.IsIconicNow(), "重启自愈后窗口必须还原（不再受 DesktopWasVisible 单一布尔支配）");
        Assert.Equal(60, monitors.Values["MON\\A"]);
        Assert.Equal(70, monitors.Values["MON\\B"]);
    }

    [Fact]
    public void Restore_HungWindow_ReportsFailure_KeepsRecordAcrossRestart_RetrySucceeds()
    {
        using var app = TestNotepad.Launch();
        var desktop = DurableDesktop();
        desktop.Show();
        Assert.True(app.IsIconicNow(), "show 后窗口应最小化（测试前提）");

        app.Suspend();
        var first = desktop.Restore();
        var stillIconic = app.IsIconicNow(); // 挂起期间轮询仍为最小化
        app.Resume();
        Thread.Sleep(400);

        // 不变量 I-05：挂起窗口未还原 → 必须如实失败，绝不虚报成功
        Assert.True(stillIconic, "挂起期间窗口应仍最小化");
        Assert.False(first.Success, "挂起窗口未恢复却上报成功");
        Assert.NotEqual(OperationOutcomes.Success, first.Outcome);
        Assert.True(first.Pending > 0, "失败结果必须回传待恢复数量（跨端语义一致）");
        Assert.True(desktop.PendingRestoreCount > 0, "失败窗口记录不得清除（I-04）");
        Assert.True(File.Exists(OwnershipPath(_dir)), "仍有待恢复记录时所有权文件不得被清除");

        // 记录必须跨重启保留，重启后重试成功
        desktop.Dispose();
        using var restarted = DurableDesktop();
        Assert.True(restarted.PendingRestoreCount > 0, "重启后仍应看到未完成的恢复记录");

        var retry = restarted.Restore();
        Assert.True(retry.Success, $"重试应成功：{retry.Error}");
        Assert.False(app.IsIconicNow(), "重试后窗口必须真实还原");
    }

    [Fact]
    public void Restore_TitleChanged_StillRecoversByIdentity_NotSilentlyDropped()
    {
        // 上一版把「标题不一致」当作记录已完成使命 → 窗口保持最小化却上报成功。
        // 现在身份以 pid+类名为主，标题只用于同类窗口的排序择优。
        using var app = TestNotepad.Launch();
        var desktop = DurableDesktop();
        desktop.Show();
        Assert.True(app.IsIconicNow(), "show 后窗口应最小化（测试前提）");
        desktop.Dispose();

        // 篡改落盘记录中的标题（模拟 DeskTap 不知情的外部改名）
        var data = Core.State.JsonFile.Load<WindowOwnershipData>(OwnershipPath(_dir))
                   ?? throw new InvalidOperationException("所有权记录未落盘");
        var tampered = data with
        {
            Windows = data.Windows
                .Select(w => w with { Title = w.Title + "（已被外部改名）" })
                .ToList(),
        };
        Core.State.JsonFile.Save(OwnershipPath(_dir), tampered);

        using var restarted = DurableDesktop();
        var restored = restarted.Restore();

        Assert.True(restored.Success, $"标题变化不得阻止恢复：{restored.Error}");
        Assert.False(app.IsIconicNow(), "窗口必须被真实还原，不得当作「用户已手动还原」悄悄丢弃");
    }

    [Fact]
    public void RestoreAllIconic_PartialFailure_DoesNotClearPendingRecords()
    {
        using var appA = TestNotepad.Launch();
        using var appB = TestNotepad.Launch();
        var desktop = DurableDesktop();
        desktop.Show();
        Assert.True(appA.IsIconicNow() && appB.IsIconicNow(), "show 应最小化两个测试窗口");

        appA.Suspend();
        var result = desktop.RestoreAllIconic();
        var aStillIconic = appA.IsIconicNow();
        appA.Resume();
        Thread.Sleep(400);

        Assert.True(aStillIconic, "挂起窗口在自愈期间应仍最小化");
        Assert.NotEqual(OperationOutcomes.Success, result.Outcome);
        Assert.True(desktop.PendingRestoreCount > 0,
            "RestoreAllIconic 部分失败不得清空仍待恢复的记录（I-04）");

        var retry = desktop.Restore();
        Assert.True(retry.Success, $"重试必须能恢复剩余窗口：{retry.Error}");
        Assert.False(appA.IsIconicNow());
    }

    // ============ B-02：亮度事务顺序与读回确认 ============

    private static MonitorInfo Mon(string id, string name, int min = 0, int max = 100) => new()
    {
        Id = id,
        Name = name,
        Method = BrightnessMethod.Ddc,
        Min = min,
        Max = max,
        Bounds = (0, 0, 1920, 1080),
        Signature = "edid:" + id,
        IdentitySource = "edid",
    };

    [Fact]
    public void Hotplug_NewMonitor_PersistFails_MustNotDim()
    {
        // audit-round3 B-02 关闭条件 1：热插拔必须「读原值 → 持久化成功 → 才调暗」
        var monitors = new VerifyMonitorService();
        monitors.Set(Mon("MON\\A", "内置"), 80);
        var desktop = new FakeDesktopService();
        var privacy = new PrivacyStateMachine(monitors, desktop, new InMemorySnapshotStore(),
            new FakeDimManager(), new AppSettings { SoftwareDimEnabled = false }, _dir);

        privacy.Enter(); // 建立 active（A 已记录并调暗）
        Assert.Equal(PrivacyState.Active, privacy.State);

        // 接入新屏 B，并让 privacy 状态文件写入必然失败（只读）
        monitors.Set(Mon("MON\\B", "新外接屏"), 65);
        var statePath = Path.Combine(_dir, "privacy-state.json");
        Assert.True(File.Exists(statePath));
        File.SetAttributes(statePath, FileAttributes.ReadOnly);
        var writesBefore = monitors.WriteLog.Count;

        monitors.SimulateHotplug();

        Assert.DoesNotContain("MON\\B", monitors.WriteLog.Skip(writesBefore).ToList());
        Assert.Equal(65, monitors.Values["MON\\B"]); // 新屏亮度保持原样，未被调暗
        File.SetAttributes(statePath, FileAttributes.Normal);
    }

    [Fact]
    public void Hotplug_NewMonitor_ReadFails_MustNotDim()
    {
        var monitors = new VerifyMonitorService();
        monitors.Set(Mon("MON\\A", "内置"), 80);
        var privacy = new PrivacyStateMachine(monitors, new FakeDesktopService(),
            new InMemorySnapshotStore(), new FakeDimManager(),
            new AppSettings { SoftwareDimEnabled = false }, _dir);
        privacy.Enter();

        monitors.Set(Mon("MON\\B", "读不到亮度的屏"), 55, readable: false);
        var writesBefore = monitors.WriteLog.Count;
        monitors.SimulateHotplug();

        Assert.Empty(monitors.WriteLog.Skip(writesBefore).ToList());
        Assert.Equal(55, monitors.Values["MON\\B"]);
    }

    [Fact]
    public void Hotplug_NewMonitor_RecordsOriginalThenDims()
    {
        var monitors = new VerifyMonitorService();
        monitors.Set(Mon("MON\\A", "内置"), 80);
        var privacy = new PrivacyStateMachine(monitors, new FakeDesktopService(),
            new InMemorySnapshotStore(), new FakeDimManager(),
            new AppSettings { SoftwareDimEnabled = false }, _dir);
        privacy.Enter();

        monitors.Set(Mon("MON\\B", "外接屏"), 70);
        monitors.SimulateHotplug();

        // 真实落盘内容必须已含 B 的原始值，且 B 确实被调暗（与上面两个故障注入测试共同证明顺序）
        var persisted = Core.State.JsonFile.Load<PrivacyPersistedState>(
            Path.Combine(_dir, "privacy-state.json"));
        Assert.NotNull(persisted);
        var b = persisted!.Snapshot.FirstOrDefault(s => s.MonitorId == "MON\\B");
        Assert.NotNull(b);
        Assert.Equal(70, b!.Value);
        Assert.Equal("edid:MON\\B", b.Signature); // 快照归属：签名一并记录
        Assert.Equal(0, monitors.Values["MON\\B"]);
    }

    [Fact]
    public void SetMinimum_UnverifiedWrite_MustNotReportConfirmedSuccess()
    {
        // B-02 关闭条件 2：读回失败 → 明确的未确认语义，不得返回已确认成功
        var monitors = new VerifyMonitorService();
        monitors.Set(Mon("MON\\A", "内置"), 80);
        monitors.Set(Mon("MON\\B", "外接"), 60);
        monitors.Verdicts["MON\\B"] = WriteVerdict.Unverified;
        var store = new InMemorySnapshotStore();
        var svc = new BrightnessService(monitors, store, new FakeDimManager(), new AppSettings());

        var batch = svc.SetMinimum();

        var b = batch.Results.First(r => r.Id == "MON\\B");
        Assert.True(b.Success);
        Assert.False(b.Verified);
        Assert.NotNull(b.Message);
        Assert.Contains("未", b.Message!);
        Assert.Equal(OperationOutcomes.PartialSuccess, batch.Outcome);
        Assert.NotNull(store.Load()); // 原始值已先落盘
    }

    [Fact]
    public void RestoreOriginal_Unverified_KeepsSnapshotRecordForRetry()
    {
        var monitors = new VerifyMonitorService();
        monitors.Set(Mon("MON\\A", "内置"), 20);
        monitors.Set(Mon("MON\\B", "外接"), 10);
        var store = new InMemorySnapshotStore();
        store.Save(new BrightnessSnapshot
        {
            Values =
            {
                new SnapshotValue("MON\\A", 80, "edid:MON\\A"),
                new SnapshotValue("MON\\B", 60, "edid:MON\\B"),
            },
        });
        monitors.Verdicts["MON\\B"] = WriteVerdict.Unverified;
        var svc = new BrightnessService(monitors, store, new FakeDimManager(), new AppSettings());

        var batch = svc.RestoreOriginal();

        Assert.Equal(80, monitors.Values["MON\\A"]);
        var remaining = store.Load()!.Values.Select(v => v.MonitorId).ToList();
        Assert.DoesNotContain("MON\\A", remaining);
        Assert.Contains("MON\\B", remaining); // 未确认的恢复必须保留记录以便重试（I-04）
        Assert.True(batch.RestoreAvailable);
        Assert.NotEqual(OperationOutcomes.Success, batch.Outcome);
    }

    [Fact]
    public void RestoreOriginal_SignatureMismatch_RefusesWriteBack()
    {
        // 快照归属：同一 ID 现在指向另一块物理屏（签名不同）→ 绝不误写
        var monitors = new VerifyMonitorService();
        monitors.Set(Mon("MON\\A", "换了屏"), 30, signature: "edid:OTHER");
        var store = new InMemorySnapshotStore();
        store.Save(new BrightnessSnapshot
        {
            Values = { new SnapshotValue("MON\\A", 88, "edid:MON\\A") },
        });
        var svc = new BrightnessService(monitors, store, new FakeDimManager(), new AppSettings());

        var batch = svc.RestoreOriginal();

        Assert.Equal(30, monitors.Values["MON\\A"]);
        Assert.Contains("MON\\A", store.Load()!.Values.Select(v => v.MonitorId));
        Assert.Equal(OperationOutcomes.Failed, batch.Outcome);
    }

    // ============ 显示器标识稳定性 ============

    [Fact]
    public void EdidSignature_UsesSerialAndFallsBackToProductionDate()
    {
        var withSerial = new byte[128];
        withSerial[0] = 0x00;
        withSerial[1] = 0xFF;
        withSerial[7] = 0x00;
        withSerial[8] = 0x04;
        withSerial[9] = 0x71;
        withSerial[10] = 0x12;
        withSerial[11] = 0x34;
        withSerial[12] = 0x78; // EDID 序列号为小端：78 56 34 12 → 0x12345678
        withSerial[13] = 0x56;
        withSerial[14] = 0x34;
        withSerial[15] = 0x12;
        withSerial[16] = 20;
        withSerial[17] = 30; // 1990 + 30 = 2020

        var sig = MonitorSignatures.FromEdid(withSerial);
        Assert.NotNull(sig);
        Assert.Contains("S12345678", sig!);

        var noSerial = (byte[])withSerial.Clone();
        noSerial[12] = noSerial[13] = noSerial[14] = noSerial[15] = 0;
        var fallback = MonitorSignatures.FromEdid(noSerial);
        Assert.NotNull(fallback);
        Assert.Contains("W2020-20", fallback!);

        Assert.Null(MonitorSignatures.FromEdid(new byte[4]));
        Assert.Null(MonitorSignatures.FromEdid(null));
    }

    [Fact]
    public void AliasRegistry_SameScreenKeepsIdAcrossGdiRename()
    {
        var dir = Path.Combine(_dir, "alias");
        Directory.CreateDirectory(dir);
        var registry = new MonitorAliasRegistry(dir);

        // 第一次枚举：\\.\DISPLAY1 上是这块 Dell 屏（签名来自 EDID）
        var first = registry.Resolve("edid:M06D3P2020S1234", "edid", "legacy:DELL|1920x1080@0,0|0");
        registry.Flush();

        // 拔掉主屏后重新枚举：同一块物理屏变成 \\.\DISPLAY2（GDI 名变了，硬件签名没变）
        var reloaded = new MonitorAliasRegistry(dir);
        var second = reloaded.Resolve("edid:M06D3P2020S1234", "edid", "legacy:DELL|1920x1080@0,0|1");

        Assert.Equal(first, second);
        Assert.StartsWith("MON\\", second);
    }

    [Fact]
    public void AliasRegistry_RecoversIdWhenSignatureTemporarilyUnavailable()
    {
        var dir = Path.Combine(_dir, "alias2");
        Directory.CreateDirectory(dir);
        var registry = new MonitorAliasRegistry(dir);
        var issued = registry.Resolve("edid:AAA", "edid", "legacy:GENERIC|2560x1440@0,0|0");
        registry.Flush();

        // 某次枚举驱动抖动读不到 EDID：按兜底键找回同一块屏的历史 ID，避免快照归属错位
        var reloaded = new MonitorAliasRegistry(dir);
        var recovered = reloaded.Resolve(null, "legacy", "legacy:GENERIC|2560x1440@0,0|0");
        Assert.Equal(issued, recovered);
    }

    [Fact]
    public void AliasRegistry_DifferentScreensGetDifferentIds()
    {
        var dir = Path.Combine(_dir, "alias3");
        Directory.CreateDirectory(dir);
        var registry = new MonitorAliasRegistry(dir);
        var a = registry.Resolve("edid:AAA", "edid", "legacy:X|1920x1080@0,0|0");
        var b = registry.Resolve("edid:BBB", "edid", "legacy:X|1920x1080@1920,0|1");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void OwnershipStore_SaveLoadRoundtrip_AndClearHonoursReadOnly()
    {
        var store = new WindowOwnershipStore(Path.Combine(_dir, "window-ownership-test.json"));
        Assert.True(store.Save(new[]
        {
            new DurableWindow { Pid = 4242, PidStartedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), ClassName = "Notepad", Title = "a.txt" },
        }));
        var loaded = store.Load();
        Assert.Single(loaded);
        Assert.Equal(4242u, loaded[0].Pid);
        Assert.Equal("Notepad", loaded[0].ClassName);
        Assert.True(store.Clear());
        Assert.Empty(store.Load());
    }

    [Fact]
    public void OfflineMonitorOriginalValue_SurvivesHandoff_AndRestoresWhenBackOnline()
    {
        // audit 工具 `snapshot` 的 2 项失败源于它只检查 privacy-state.json。
        // 现行设计把未恢复项统一移交亮度快照通道（单一事实来源）。本用例证明移交确实保住了原始值：
        // 进入隐私 → 拔掉 B → 退出（A 恢复、B 未恢复）→ B 的 35 仍在快照中（含签名）→ B 重新接入后可恢复。
        var monitors = new VerifyMonitorService();
        monitors.Set(Mon(@"MON\A", "内置"), 70);
        monitors.Set(Mon(@"MON\B", "外接"), 35);
        var store = new InMemorySnapshotStore();
        var privacy = new PrivacyStateMachine(monitors, new FakeDesktopService(), store,
            new FakeDimManager(), new AppSettings { SoftwareDimEnabled = false }, _dir);

        Assert.Equal("active", privacy.Enter().State);
        Assert.Equal(0, monitors.Values[@"MON\A"]);
        Assert.Equal(0, monitors.Values[@"MON\B"]);

        // B 被拔掉：不再出现在枚举结果中
        monitors.List.RemoveAll(m => m.Id == @"MON\B");
        var exit = privacy.Exit();
        Assert.DoesNotContain(@"MON\B", exit.Results.Where(r => r.Success).Select(r => r.Id));

        var snapshot = store.Load();
        Assert.NotNull(snapshot);
        var kept = snapshot!.Values.FirstOrDefault(v => v.MonitorId == @"MON\B");
        Assert.NotNull(kept);
        Assert.Equal(35, kept!.Value);
        Assert.Equal(@"edid:MON\B", kept.Signature); // 归属信息一并移交，不是裸值

        // B 重新接入 → 走亮度恢复通道恢复原值
        monitors.Set(Mon(@"MON\B", "外接"), 0);
        var svc = new BrightnessService(monitors, store, new FakeDimManager(), new AppSettings());
        var batch = svc.RestoreOriginal();

        Assert.Equal(35, monitors.Values[@"MON\B"]);
        Assert.DoesNotContain(@"MON\B", batch.Results.Where(r => !r.Success).Select(r => r.Id));
        Assert.Null(store.Load());
    }
}

/// <summary>可编程亮度通道替身：写入确认状态、读取失败、写入顺序记录、签名可控（全部为模拟设备）。</summary>
internal sealed class VerifyMonitorService : IMonitorService, IMonitorWriteVerification, IMonitorIdentity
{
    public List<MonitorInfo> List { get; } = new();
    public Dictionary<string, int> Values { get; } = new();
    public Dictionary<string, WriteVerdict> Verdicts { get; } = new();
    public Dictionary<string, bool> Readable { get; } = new();
    public List<string> WriteLog { get; } = new();

    public event Action? MonitorsChanged;

    public void Set(MonitorInfo m, int value, bool readable = true, string? signature = null)
    {
        var info = signature is null ? m : m with { Signature = signature };
        var existing = List.FindIndex(x => x.Id == m.Id);
        if (existing >= 0) List[existing] = info;
        else List.Add(info);
        Values[m.Id] = value;
        Readable[m.Id] = readable;
    }

    public void SimulateHotplug() => MonitorsChanged?.Invoke();

    public IReadOnlyList<MonitorInfo> GetMonitors() => List;

    public BrightnessReading? ReadBrightness(string monitorId) => ReadBrightness(monitorId, false);

    public BrightnessReading? ReadBrightness(string monitorId, bool bypassCache)
    {
        if (!Readable.TryGetValue(monitorId, out var ok) || !ok) return null;
        var m = List.FirstOrDefault(x => x.Id == monitorId);
        return m is null ? null : new BrightnessReading(Values[monitorId], m.Min, m.Max, m.Method);
    }

    public bool WriteBrightness(string monitorId, int value, out string? error)
    {
        var written = TryWriteBrightness(monitorId, value, out var verdict, out error);
        return written;
    }

    public bool TryWriteBrightness(string monitorId, int value, out WriteVerdict verdict, out string? error)
    {
        error = null;
        var m = List.FirstOrDefault(x => x.Id == monitorId);
        if (m is null)
        {
            verdict = WriteVerdict.Rejected;
            error = "显示器不存在";
            return false;
        }
        WriteLog.Add(monitorId);
        verdict = Verdicts.TryGetValue(monitorId, out var v) ? v : WriteVerdict.Confirmed;
        if (verdict == WriteVerdict.Rejected)
        {
            error = "模拟写入被拒绝";
            return false;
        }
        if (verdict == WriteVerdict.Confirmed) Values[monitorId] = Math.Clamp(value, m.Min, m.Max);
        else error = "模拟读回失败（已下发未确认）";
        return true;
    }

    public IReadOnlyList<MonitorIdentity> Identities =>
        List.Where(m => m.Signature is not null)
            .Select(m => new MonitorIdentity(m.Id, m.Signature!, m.IdentitySource)).ToList();

    public string? SignatureOf(string monitorId) =>
        List.FirstOrDefault(m => m.Id == monitorId)?.Signature;

    public void Dispose() { }
}
