using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DeskTap.Core.Interop;
using DeskTap.Core.Logging;

namespace DeskTap.Core.Monitors;

/// <summary>
/// 显示器枚举与亮度读写实现：
///   - 外接屏：Monitor Configuration API（dxva2，DDC/CI 官方封装）
///   - 内置屏：WMI root/wmi（WmiMonitorBrightness / WmiSetBrightness）
///   - DDC 探测失败的显示器自动尝试 WMI 兜底；两者都不可用 → method=none 明确展示
/// DDC 物理句柄每次操作即时打开/关闭（GetPhysicalMonitorsFromHMONITOR 开销仅毫秒级），
/// 从根本上避免句柄悬垂/泄漏与热插拔竞态。单台显示器操作失败绝不阻塞其他显示器。
/// </summary>
public sealed class MonitorService : IMonitorService, IMonitorWriteVerification, IMonitorIdentity
{
    private sealed class Entry
    {
        public required MonitorInfo Info;
        public required string GdiDevice;   // 如 \\.\DISPLAY1（DDC 通道定位用）
        public required string Desc;        // 物理监视器描述（DDC 通道定位用）
        public int PhysIndex;               // 同一 HMONITOR 下的物理监视器序号
        public string? WmiInstanceName;     // WMI 实例路径（WMI 通道显示器）
        public DateTime ReadCacheAt;
        public int ReadCacheValue;
    }

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly List<Entry> _entries = new();
    private DateTime _enumerateAt = DateTime.MinValue;
    private long _hotplugEpoch;
    private readonly MonitorAliasRegistry _aliases;

    public event Action? MonitorsChanged;

    /// <summary>
    /// dataDir 为空时身份登记表仅驻内存（供无磁盘依赖的探针/单测使用）；
    /// 生产入口必须传入数据目录，否则显示器 ID 无法跨重启保持。
    /// </summary>
    public MonitorService(string? dataDir = null) => _aliases = new MonitorAliasRegistry(dataDir);

    /// <inheritdoc />
    public IReadOnlyList<MonitorIdentity> Identities
    {
        get
        {
            Refresh();
            lock (_gate)
                return _entries
                    .Where(e => e.Info.Signature is not null)
                    .Select(e => new MonitorIdentity(e.Info.Id, e.Info.Signature!, e.Info.IdentitySource))
                    .ToList();
        }
    }

    /// <inheritdoc />
    public string? SignatureOf(string monitorId)
    {
        Refresh();
        lock (_gate)
            return _entries.FirstOrDefault(e => e.Info.Id == monitorId)?.Info.Signature;
    }

    /// <summary>
    /// 旧版（V1.0.2 及以前）显示器 ID → 当前稳定 ID 的迁移解析。
    /// 升级时磁盘上可能已有以旧 ID 记录的原始亮度/隐私快照，必须找回同一块屏的新 ID，
    /// 否则待恢复记录会变成永远命中不了的孤儿。
    /// </summary>
    public string? ResolveLegacyMonitorId(string legacyId)
    {
        if (string.IsNullOrWhiteSpace(legacyId)) return null;
        Refresh();
        lock (_gate)
        {
            foreach (var e in _entries)
            {
                var old = new List<string>();
                if (e.WmiInstanceName is not null) old.Add(MakeId("WMI", e.WmiInstanceName, 0));
                if (!string.IsNullOrEmpty(e.GdiDevice)) old.Add(MakeId(e.GdiDevice, e.Desc, e.PhysIndex));
                if (old.Any(c => string.Equals(c, legacyId, StringComparison.OrdinalIgnoreCase)))
                    return e.Info.Id;
            }
        }
        return null;
    }

    /// <summary>通知显示器集合可能已变化（热插拔等），立即重新枚举。</summary>
    public void Invalidate()
    {
        lock (_gate) _enumerateAt = DateTime.MinValue;
        Refresh();
    }

    /// <summary>热插拔事件源调用（由宿主窗口转发 WM_DISPLAYCHANGE / 设备通知）。</summary>
    public void OnDisplayChange()
    {
        Interlocked.Increment(ref _hotplugEpoch);
        Invalidate();
    }

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        Refresh();
        lock (_gate)
            return _entries.Select(e => e.Info).ToList();
    }

    // ============ 枚举 ============

    private void Refresh()
    {
        List<Entry> newList;
        lock (_gate)
        {
            if (DateTime.UtcNow - _enumerateAt < CacheTtl)
                return;
            _enumerateAt = DateTime.UtcNow;
        }

        newList = EnumerateAll();

        lock (_gate)
        {
            _entries.Clear();
            _entries.AddRange(newList);
        }
        _aliases.Flush();

        Log.Info($"显示器枚举完成：{newList.Count} 台 [ {string.Join(", ", newList.Select(e => $"{e.Info.Name}({e.Info.Method}/{e.Info.IdentitySource})"))} ]");
        MonitorsChanged?.Invoke();
    }

    private List<Entry> EnumerateAll()
    {
        var list = new List<Entry>();

        try
        {
            EnumerateDdc(list);
        }
        catch (Exception ex)
        {
            Log.Error("显示器 DDC 枚举失败", ex);
        }

        try
        {
            EnumerateWmi(list);
        }
        catch (Exception ex)
        {
            Log.Error("显示器 WMI 枚举失败", ex);
        }

        return list;
    }

    private void EnumerateDdc(List<Entry> list)
    {
        var hmonitors = new List<IntPtr>();
        NativeMethods.MonitorEnumProc proc = (IntPtr hMon, IntPtr hdc, ref NativeMethods.Rect rect, IntPtr data) =>
        {
            hmonitors.Add(hMon);
            return true;
        };
        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);

        foreach (var hMon in hmonitors)
        {
            var infoEx = new NativeMethods.MonitorInfoEx { CbSize = Marshal.SizeOf<NativeMethods.MonitorInfoEx>() };
            if (!NativeMethods.GetMonitorInfo(hMon, ref infoEx))
                continue;

            var primary = (infoEx.Flags & NativeMethods.MonitorinfofPrimary) != 0;
            var gdiDevice = infoEx.DeviceName;
            var bounds = (
                X: infoEx.Monitor.Left, Y: infoEx.Monitor.Top,
                Width: infoEx.Monitor.Right - infoEx.Monitor.Left,
                Height: infoEx.Monitor.Bottom - infoEx.Monitor.Top);

            var phys = OpenDdcMonitors(hMon);
            for (var i = 0; i < phys.Count; i++)
            {
                var (handle, desc) = phys[i];
                var name = CleanName(desc, $"显示器 {gdiDevice}");

                // 稳定身份：EDID/PnP 硬件签名优先，读不到时退化为「描述+矩形+序号」兜底键
                // （GDI 设备名会随热插拔重新分配，绝不能再作为 ID 输入）
                var sig = MonitorSignatures.FromGdiDevice(gdiDevice, i);
                var fallback =
                    $"legacy:{desc}|{bounds.Width}x{bounds.Height}@{bounds.X},{bounds.Y}|{i}";
                var id = sig is null
                    ? _aliases.Resolve(null, "legacy", fallback)
                    : _aliases.Resolve(sig.Value.Signature, sig.Value.Source, fallback);

                // 能力探测（只读，不改变状态）
                BrightnessReading? probe = null;
                try
                {
                    if (NativeMethods.GetMonitorBrightness(handle, out var min, out var cur, out var max))
                        probe = new BrightnessReading((int)cur, (int)min, (int)max, BrightnessMethod.Ddc);
                }
                catch { /* 探测失败 → 视为不支持 DDC 亮度 */ }
                finally
                {
                    // 零句柄不是 dxva2 分配的资源，销毁会被拒绝且可能污染 last-error
                    if (PhysicalMonitorPolicy.ShouldDestroy(handle))
                        NativeMethods.DestroyPhysicalMonitor(handle);
                }

                list.Add(new Entry
                {
                    Info = new MonitorInfo
                    {
                        Id = id,
                        Name = name,
                        Internal = false,
                        Primary = primary,
                        Method = probe is null ? BrightnessMethod.None : BrightnessMethod.Ddc,
                        Min = probe?.Min ?? 0,
                        Max = probe?.Max ?? 100,
                        Bounds = bounds,
                        Signature = sig?.Signature,
                        IdentitySource = sig?.Source ?? "legacy",
                    },
                    GdiDevice = gdiDevice,
                    Desc = desc,
                    PhysIndex = i,
                    ReadCacheAt = probe is null ? DateTime.MinValue : DateTime.UtcNow,
                    ReadCacheValue = probe?.Current ?? 0,
                });
            }
        }
    }

    private static List<(IntPtr handle, string desc)> OpenDdcMonitors(IntPtr hMon)
    {
        var result = new List<(IntPtr, string)>();
        try
        {
            uint count = 0;
            if (!NativeMethods.GetNumberOfPhysicalMonitorsFromHMonitor(hMon, ref count) || count == 0)
                return result;

            var arr = new NativeMethods.PhysicalMonitor[count];
            if (!NativeMethods.GetPhysicalMonitorsFromHMonitor(hMon, count, arr))
                return result;

            for (var i = 0; i < arr.Length; i++)
            {
                var handle = arr[i].Handle;
                // 零句柄仍可能是有效 DDC/CI 通道（本机实测可读亮度），不能丢弃整条物理监视器
                if (!PhysicalMonitorPolicy.ShouldKeep(handle)) continue;
                var desc = string.IsNullOrWhiteSpace(arr[i].Description) ? "" : arr[i].Description.Trim();
                result.Add((handle, desc));
            }
        }
        catch { /* 失败返回空 → 由 WMI 兜底 */ }
        return result;
    }

    private void EnumerateWmi(List<Entry> list)
    {
        var wmiList = QueryWmiBrightness();
        var rects = EnumerateDisplayRects();
        // 已被 DDC 条目占用的矩形不再分配（防止同一物理屏双重计入软件调暗）
        var claimed = new HashSet<(int X, int Y, int W, int H)>(
            list.Select(e => e.Info.Bounds).Where(b => b.Width > 0)
                .Select(b => (b.X, b.Y, b.Width, b.Height)));
        // 内置屏通常是主显示器：优先取主屏矩形，其次取未被占用的矩形
        var primaryRect = rects.FirstOrDefault(r => r.Primary).Rect;
        var wmiCount = 0;
        foreach (var w in wmiList)
        {
            var sig = MonitorSignatures.FromWmiInstance(w.InstanceName);
            var id = _aliases.Resolve(sig.Signature, sig.Source, $"legacy:wmi:{w.InstanceName}");
            if (list.Any(e => e.Info.Id == id)) continue;

            wmiCount++;
            var bounds = PickRectForWmi(rects, claimed, primaryRect);
            if (bounds.Width > 0) claimed.Add((bounds.X, bounds.Y, bounds.Width, bounds.Height));

            list.Add(new Entry
            {
                Info = new MonitorInfo
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(w.FriendlyName) ? $"内置显示器 {wmiCount}" : w.FriendlyName!,
                    Internal = true,
                    Primary = false,
                    Method = BrightnessMethod.Wmi,
                    Min = 0,
                    Max = 100,
                    Bounds = bounds,
                    Signature = sig.Signature,
                    IdentitySource = sig.Source,
                },
                GdiDevice = "",
                Desc = "",
                WmiInstanceName = w.InstanceName,
                ReadCacheAt = DateTime.MinValue,
                ReadCacheValue = w.Current,
            });
        }

        // 全部显示器都只有 WMI 通道时，把第一个 WMI 条目标记为主显示器
        if (list.Count > 0 && !list.Any(e => e.Info.Primary))
        {
            var first = list[0];
            first.Info = first.Info with { Primary = true };
        }
    }

    /// <summary>
    /// 为 WMI 内置屏选择显示矩形（P1-03：此前 Bounds=(0,0,0,0) 导致内置屏永远无法走软件降级）。
    /// 内置面板几乎总是主显示器 → 优先主屏矩形；多 WMI 屏时退而取未占用矩形；找不到则保持 (0,0,0,0)。
    /// </summary>
    private static (int X, int Y, int Width, int Height) PickRectForWmi(
        List<(string Device, NativeMethods.Rect Rect, bool Primary)> rects,
        HashSet<(int X, int Y, int W, int H)> claimed,
        NativeMethods.Rect primaryRect)
    {
        (int X, int Y, int Width, int Height) ToBounds(NativeMethods.Rect r) =>
            (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

        if (primaryRect.Right > primaryRect.Left)
        {
            var b = ToBounds(primaryRect);
            if (!claimed.Contains((b.X, b.Y, b.Width, b.Height))) return b;
        }
        foreach (var r in rects)
        {
            var b = ToBounds(r.Rect);
            if (b.Width > 0 && !claimed.Contains((b.X, b.Y, b.Width, b.Height))) return b;
        }
        return (0, 0, 0, 0);
    }

    private static List<(string Device, NativeMethods.Rect Rect, bool Primary)> EnumerateDisplayRects()
    {
        var result = new List<(string, NativeMethods.Rect, bool)>();
        try
        {
            NativeMethods.MonitorEnumProc proc = (IntPtr hMon, IntPtr hdc, ref NativeMethods.Rect rect, IntPtr data) =>
            {
                var infoEx = new NativeMethods.MonitorInfoEx { CbSize = Marshal.SizeOf<NativeMethods.MonitorInfoEx>() };
                if (NativeMethods.GetMonitorInfo(hMon, ref infoEx))
                    result.Add((infoEx.DeviceName, infoEx.Monitor,
                        (infoEx.Flags & NativeMethods.MonitorinfofPrimary) != 0));
                return true;
            };
            NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Warn($"枚举显示矩形失败: {ex.Message}");
        }
        return result;
    }

    private sealed record WmiEntry(string InstanceName, string? FriendlyName, int Current);

    private static List<WmiEntry> QueryWmiBrightness()
    {
        var list = new List<WmiEntry>();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // 友好名称来自 WmiMonitorID
            using var idSearcher = new System.Management.ManagementObjectSearcher(
                @"root\wmi", "SELECT InstanceName, UserFriendlyName FROM WmiMonitorID");
            foreach (var mo in idSearcher.Get())
            {
                try
                {
                    var inst = (string)mo["InstanceName"];
                    var friendly = DecodeWmiString(mo, "UserFriendlyName");
                    if (!string.IsNullOrWhiteSpace(friendly)) names[inst] = friendly;
                }
                catch { /* 单实例失败忽略 */ }
            }
        }
        catch { /* WmiMonitorID 不存在（老驱动）忽略 */ }

        using var searcher = new System.Management.ManagementObjectSearcher(
            @"root\wmi", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness WHERE Active=TRUE");
        foreach (var mo in searcher.Get())
        {
            try
            {
                var inst = (string)mo["InstanceName"];
                var cur = Convert.ToInt32(mo["CurrentBrightness"]);
                names.TryGetValue(inst, out var friendly);
                list.Add(new WmiEntry(inst, friendly, cur));
            }
            catch { /* 单实例失败忽略 */ }
        }
        return list;
    }

    private static string? DecodeWmiString(System.Management.ManagementBaseObject mo, string prop)
    {
        try
        {
            if (mo[prop] is not byte[] bytes) return null;
            var sb = new StringBuilder(bytes.Length);
            foreach (var b in bytes)
            {
                if (b == 0) break;
                sb.Append((char)b);
            }
            return sb.ToString();
        }
        catch { return null; }
    }

    private static string CleanName(string desc, string fallback)
    {
        // dxva2 描述常带后缀（如 "(Digital)"），清理后作为显示名
        var name = desc.Replace("(Digital)", "").Replace("(Analog)", "").Trim();
        return string.IsNullOrWhiteSpace(name) ? fallback : name;
    }

    private static string MakeId(string prefix, string unique, int index)
    {
        var raw = $"{prefix}|{unique}|{index}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return "MON\\" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    // ============ DDC 句柄即时解析 ============

    /// <summary>按 Entry 定位物理监视器句柄并执行操作，随后立即销毁句柄。</summary>
    private bool WithDdcHandle(Entry e, Func<IntPtr, bool> op)
    {
        var hmonitors = new List<IntPtr>();
        NativeMethods.MonitorEnumProc proc = (IntPtr hMon, IntPtr hdc, ref NativeMethods.Rect rect, IntPtr data) =>
        {
            hmonitors.Add(hMon);
            return true;
        };
        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);

        foreach (var hMon in hmonitors)
        {
            var infoEx = new NativeMethods.MonitorInfoEx { CbSize = Marshal.SizeOf<NativeMethods.MonitorInfoEx>() };
            if (!NativeMethods.GetMonitorInfo(hMon, ref infoEx))
                continue;
            if (!string.Equals(infoEx.DeviceName, e.GdiDevice, StringComparison.OrdinalIgnoreCase))
                continue;

            var phys = OpenDdcMonitors(hMon);
            try
            {
                if (e.PhysIndex >= phys.Count) continue;
                var (handle, desc) = phys[e.PhysIndex];
                // 描述一致才认定是同一台物理显示器（防止枚举顺序变化串位）
                if (!string.Equals(desc, e.Desc, StringComparison.Ordinal)) continue;
                // 零句柄由驱动自行解析目标面板：同一 HMONITOR 下出现多条零句柄时，
                // 无法保证写到的是本条目对应的屏 → 拒绝写入，如实报错（I-01/I-05）。
                if (handle == IntPtr.Zero && phys.Count(p => p.handle == IntPtr.Zero) > 1)
                {
                    Log.Warn($"DDC 零句柄歧义（{e.Info.Name}）：同一 HMONITOR 下多条零句柄，已拒绝写入");
                    return false;
                }
                return op(handle);
            }
            finally
            {
                PhysicalMonitorPolicy.ReleaseAll(phys.Select(p => p.handle), NativeMethods.DestroyPhysicalMonitor);
            }
        }
        return false;
    }

    // ============ 亮度 ============

    private Entry? Find(string id)
    {
        Refresh();
        lock (_gate)
            return _entries.FirstOrDefault(e => e.Info.Id == id);
    }

    public BrightnessReading? ReadBrightness(string monitorId) => ReadBrightness(monitorId, bypassCache: false);

    public BrightnessReading? ReadBrightness(string monitorId, bool bypassCache)
    {
        var e = Find(monitorId);
        if (e is null) return null;

        if (!bypassCache)
        {
            lock (_gate)
            {
                if (DateTime.UtcNow - e.ReadCacheAt < CacheTtl && e.ReadCacheAt != DateTime.MinValue)
                    return new BrightnessReading(e.ReadCacheValue, e.Info.Min, e.Info.Max, e.Info.Method);
            }
        }

        try
        {
            if (e.Info.Method == BrightnessMethod.Ddc)
            {
                BrightnessReading? result = null;
                WithDdcHandle(e, h =>
                {
                    if (!NativeMethods.GetMonitorBrightness(h, out var min, out var cur, out var max))
                        return false;
                    result = new BrightnessReading((int)cur, (int)min, (int)max, BrightnessMethod.Ddc);
                    lock (_gate)
                    {
                        e.ReadCacheAt = DateTime.UtcNow;
                        e.ReadCacheValue = (int)cur;
                    }
                    return true;
                });
                return result;
            }
            if (e.Info.Method == BrightnessMethod.Wmi && e.WmiInstanceName is not null)
            {
                var val = QueryWmiSingle(e.WmiInstanceName);
                if (val >= 0)
                {
                    lock (_gate)
                    {
                        e.ReadCacheAt = DateTime.UtcNow;
                        e.ReadCacheValue = val;
                    }
                    return new BrightnessReading(val, 0, 100, BrightnessMethod.Wmi);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"读取亮度失败 {e.Info.Name}: {ex.Message}");
        }
        return null;
    }

    private static int QueryWmiSingle(string instanceName)
    {
        var escaped = instanceName.Replace("\\", "\\\\").Replace("'", "''");
        using var searcher = new System.Management.ManagementObjectSearcher(
            @"root\wmi", $"SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE InstanceName='{escaped}'");
        foreach (var mo in searcher.Get())
        {
            try { return Convert.ToInt32(mo["CurrentBrightness"]); }
            catch { return -1; }
        }
        return -1;
    }

    /// <summary>
    /// 写入亮度并给出**真实确认状态**（B-02）。
    /// 读回失败不再等同于确认成功——调用方必须按 Unverified 如实上报。
    /// </summary>
    public bool TryWriteBrightness(string monitorId, int value, out WriteVerdict verdict, out string? error)
    {
        error = null;
        verdict = WriteVerdict.Rejected;
        var e = Find(monitorId);
        if (e is null)
        {
            error = "显示器不存在或刚刚断开";
            return false;
        }

        var clamped = Math.Clamp(value, e.Info.Min, e.Info.Max);
        try
        {
            if (e.Info.Method == BrightnessMethod.Ddc)
            {
                bool ok = false;
                string? ddcError = null;
                WithDdcHandle(e, h =>
                {
                    ok = NativeMethods.SetMonitorBrightness(h, (uint)clamped);
                    if (!ok)
                        ddcError = $"DDC/CI 写入失败（错误码 {Marshal.GetLastWin32Error()}）";
                    return ok;
                });
                if (!ok)
                {
                    verdict = WriteVerdict.Rejected;
                    error = ddcError;
                    Log.Warn($"写入亮度失败 {e.Info.Name}: {error}");
                    return false;
                }

                // 读回核对（I-01）：读不到 = 无法确认（Unverified），不再是「默认成功」。
                // 首次读回不符时等待 300ms 重读一次（部分面板生效有延迟），仍不符才判拒绝。
                if (!TryReadDdcDirect(e, out var actual))
                {
                    verdict = WriteVerdict.Unverified;
                    error = "DDC/CI 写入已接受，但读回亮度失败，无法确认实际生效";
                    Log.Warn($"亮度写入未确认 {e.Info.Name}: {error}");
                }
                else if (Math.Abs(actual - clamped) > ReadbackTolerance)
                {
                    Thread.Sleep(300);
                    if (!TryReadDdcDirect(e, out var retry))
                    {
                        verdict = WriteVerdict.Unverified;
                        error = $"DDC/CI 写入后读回亮度与目标 {clamped} 不符，且重读失败，无法确认";
                        Log.Warn($"亮度写入未确认 {e.Info.Name}: {error}");
                    }
                    else if (Math.Abs(retry - clamped) > ReadbackTolerance)
                    {
                        verdict = WriteVerdict.Rejected;
                        error = $"DDC/CI 写入后读回亮度 {retry} 与目标 {clamped} 不符";
                        Log.Warn($"写入亮度失败 {e.Info.Name}: {error}");
                        return false;
                    }
                    else verdict = WriteVerdict.Confirmed;
                }
                else verdict = WriteVerdict.Confirmed;
            }
            else if (e.Info.Method == BrightnessMethod.Wmi && e.WmiInstanceName is not null)
            {
                var escaped = e.WmiInstanceName.Replace("\\", "\\\\").Replace("'", "''");
                using var searcher = new System.Management.ManagementObjectSearcher(
                    @"root\wmi",
                    "SELECT * FROM WmiMonitorBrightnessMethods WHERE InstanceName='" + escaped + "'");
                var enumerator = searcher.Get().GetEnumerator();
                if (!enumerator.MoveNext())
                {
                    verdict = WriteVerdict.Rejected;
                    error = "WMI 亮度方法不可用";
                    Log.Warn($"写入亮度失败 {e.Info.Name}: {error}");
                    return false;
                }
                if (enumerator.Current is System.Management.ManagementObject obj)
                {
                    using (obj)
                    using (var inParams = obj.GetMethodParameters("WmiSetBrightness"))
                    {
                        inParams["Timeout"] = (uint)0;
                        inParams["Brightness"] = (byte)clamped;
                        // N-05：写入必须验证。两种手段：
                        //   a) ReturnValue（ret 非 null 时检查，非 0 = 固件/驱动拒绝写入）；
                        //   b) 读回校验（权威手段，I-01 实际状态优先）。
                        // 已知框架行为：.NET 10 System.Management 同步 InvokeMethod 实测返回 null
                        // （写入仍生效，本机探针证实），此时以读回校验为权威验证。
                        var ret = obj.InvokeMethod("WmiSetBrightness", inParams,
                            new System.Management.InvokeMethodOptions());
                        if (ret is not null)
                        {
                            var rv = Convert.ToInt32(ret["ReturnValue"]);
                            if (rv != 0)
                            {
                                verdict = WriteVerdict.Rejected;
                                error = $"WMI WmiSetBrightness 返回值 {rv}（非 0，写入被拒绝）";
                                Log.Warn($"写入亮度失败 {e.Info.Name}: {error}");
                                return false;
                            }
                        }
                    }
                }

                // 读回校验：读不到 = 无法确认；首次不符等待 300ms 重读一次，仍不符才判拒绝。
                var readback = QueryWmiSingle(e.WmiInstanceName);
                if (readback < 0)
                {
                    verdict = WriteVerdict.Unverified;
                    error = "WMI 写入已接受，但读回亮度失败，无法确认实际生效";
                    Log.Warn($"亮度写入未确认 {e.Info.Name}: {error}");
                }
                else if (Math.Abs(readback - clamped) > ReadbackTolerance)
                {
                    Thread.Sleep(300);
                    readback = QueryWmiSingle(e.WmiInstanceName);
                    if (readback < 0)
                    {
                        verdict = WriteVerdict.Unverified;
                        error = $"WMI 写入后读回亮度与目标 {clamped} 不符，且重读失败，无法确认";
                        Log.Warn($"亮度写入未确认 {e.Info.Name}: {error}");
                    }
                    else if (Math.Abs(readback - clamped) > ReadbackTolerance)
                    {
                        verdict = WriteVerdict.Rejected;
                        error = $"WMI 写入后读回亮度 {readback} 与目标 {clamped} 不符";
                        Log.Warn($"写入亮度失败 {e.Info.Name}: {error}");
                        return false;
                    }
                    else verdict = WriteVerdict.Confirmed;
                }
                else verdict = WriteVerdict.Confirmed;
            }
            else
            {
                verdict = WriteVerdict.Rejected;
                error = "显示器不支持真实硬件亮度调节";
                Log.Warn($"写入亮度失败 {e.Info.Name}: {error}");
                return false;
            }

            lock (_gate)
            {
                // R4：枚举重建会整体替换 _entries（Clear + AddRange），开头 Find 到的 e 可能
                // 已不在列表里；缓存必须落到当前列表中的那条记录，否则新 Entry 仍保留枚举探针
                // 读到的旧值和枚举时刻的时间戳，接下来约 2 秒 /status 会稳定返回旧亮度。
                // 这里不再调用 Find()：它会触发 Refresh() 在持锁期间重新枚举，代价更高。
                var live = _entries.FirstOrDefault(x => x.Info.Id == monitorId);
                if (live is not null)
                {
                    if (verdict == WriteVerdict.Confirmed)
                    {
                        live.ReadCacheAt = DateTime.UtcNow;
                        live.ReadCacheValue = clamped;
                    }
                    else
                    {
                        // 未确认：作废读缓存，下次 /status 重新向硬件取值，绝不把目标值当实际值上报
                        live.ReadCacheAt = DateTime.MinValue;
                        live.ReadCacheValue = 0;
                    }
                }
            }
            return verdict != WriteVerdict.Rejected;
        }
        catch (Exception ex)
        {
            verdict = WriteVerdict.Rejected;
            error = ex.Message;
            Log.Warn($"写入亮度失败 {e.Info.Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 设置单台显示器亮度（接口兼容签名）。
    /// 注意：Unverified（写入被接受但读回失败）在本签名下按「已下发」返回 true，
    /// 需要如实区分「确认/未确认」的调用方必须改用 <see cref="TryWriteBrightness"/>。
    /// </summary>
    public bool WriteBrightness(string monitorId, int value, out string? error)
    {
        var written = TryWriteBrightness(monitorId, value, out var verdict, out error);
        if (verdict == WriteVerdict.Unverified && error is not null)
            error = "未确认：" + error;
        return written;
    }


    /// <summary>读回校验容差（部分面板量化/延迟，±2 内视为一致）</summary>
    private const int ReadbackTolerance = 2;

    /// <summary>不经缓存直接读 DDC 亮度（写入后核对用）；失败返回 false。</summary>
    private bool TryReadDdcDirect(Entry e, out int current)
    {
        current = -1;
        try
        {
            var got = -1;
            var ok = WithDdcHandle(e, h =>
            {
                if (!NativeMethods.GetMonitorBrightness(h, out _, out var cur, out _))
                    return false;
                got = (int)cur;
                return true;
            });
            if (!ok) return false;
            current = got;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        // DDC 句柄即时开关，无长期资源需要释放
        lock (_gate) _entries.Clear();
    }
}
