using System.Runtime.InteropServices;
using DeskTap.Core.Interop;
using DeskTap.Core.Logging;
using Microsoft.Win32;

namespace DeskTap.Core.Monitors;

/// <summary>
/// 显示器硬件签名提取（B-02 / 显示器标识稳定性）。
///
/// 问题背景：上一版 DDC 显示器的 ID 由 `\\.\DISPLAY1|描述|序号` 哈希而来。
/// GDI 设备名在热插拔/桌面重排后会被系统重新分配（拔掉主屏，第二块屏可能变成 DISPLAY1），
/// 导致同一物理屏换 ID → 亮度快照归属错位 → 恢复时把 A 屏的原始值写到 B 屏。
///
/// 现在的取值链（从最稳定到最弱，逐级兜底）：
///   1. EDID 序列号 + 厂商码 + 产品码（唯一标识一块物理面板）
///   2. EDID 厂商码 + 产品码 + 生产周/年 + PnP 实例路径（无序列号的屏）
///   3. PnP 设备实例路径（DeviceKey，同物理接口同屏稳定）
///   4. 旧版哈希输入（描述 + 序号）——只作为兜底，并在诊断中如实标注来源
/// </summary>
public static class MonitorSignatures
{
    /// <summary>按 GDI 设备名（`\\.\DISPLAYn`）取硬件签名；取不到返回 null。</summary>
    public static (string Signature, string Source)? FromGdiDevice(string gdiDevice, int physIndex)
    {
        if (string.IsNullOrWhiteSpace(gdiDevice)) return null;
        try
        {
            var dev = new NativeMethods.DisplayDevice
            {
                Cb = Marshal.SizeOf<NativeMethods.DisplayDevice>(),
            };
            // 第 4 参必须为 0：EDD_GET_MONITOR_INFORMATION 在部分驱动上返回假数据
            if (!NativeMethods.EnumDisplayDevices(gdiDevice, 0, ref dev, 0)) return null;

            var deviceKey = dev.DeviceKey?.Trim();
            if (string.IsNullOrWhiteSpace(deviceKey)) return null;

            var edid = ReadEdid(deviceKey);
            var edidSig = FromEdid(edid);
            if (edidSig is not null)
            {
                // 同一 HMONITOR 可挂多个物理监视器（拆分屏/DP 菊花链）：带序号区分
                var suffix = physIndex > 0 ? $"#{physIndex}" : "";
                return ($"edid:{edidSig}{suffix}", "edid");
            }

            var normalized = NormalizeDeviceKey(deviceKey);
            if (normalized.Length > 0)
                return ($"pnpgdi:{normalized}{(physIndex > 0 ? $"#{physIndex}" : "")}", "pnp-gdi");
        }
        catch (Exception ex)
        {
            Log.Warn($"读取显示器硬件签名失败 {gdiDevice}: {ex.Message}");
        }
        return null;
    }

    /// <summary>WMI 通道显示器的签名：实例路径本身即含稳定 PnP 容器标识。</summary>
    public static (string Signature, string Source) FromWmiInstance(string instanceName) =>
        ($"wmi:{instanceName}", "wmi");

    /// <summary>解析 EDID 字节，返回「厂商-产品-序列号/生产期」组合签名；无有效数据返回 null。</summary>
    public static string? FromEdid(byte[]? edid)
    {
        if (edid is null || edid.Length < 18) return null;
        try
        {
            // 前置签名校验：00 FF FF FF FF FF FF 00
            if (edid[0] != 0x00 || edid[1] != 0xFF || edid[7] != 0x00) return null;

            var mfg = (uint)((edid[8] & 0x7C) >> 2) * 1024
                      + (uint)((edid[8] & 0x03) << 3 | (edid[9] & 0xE0) >> 5) * 32
                      + (uint)(edid[9] & 0x1F);
            var product = (ushort)(edid[10] | (edid[11] << 8));
            var serial = edid.Length >= 20 ? (uint)(edid[12] | (edid[13] << 8) | (edid[14] << 16) | (edid[15] << 24)) : 0u;
            var week = edid[16];
            var year = 1990 + edid[17];
            var base0 = $"M{mfg:X3}P{product:X4}";

            // 序列号为 0/0xFFFFFFFF 表示面板未写序列号（很常见），退化为生产期 + 设备路径
            if (serial != 0 && serial != 0xFFFFFFFF) return $"{base0}S{serial:X8}";
            return $"{base0}W{year:D4}-{week:D2}";
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ReadEdid(string deviceKey)
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine })
        {
            foreach (var control in new[] { @"Control\0001", @"Control\0000", "Control" })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                    using var key = baseKey.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Enum\{deviceKey}\{control}");
                    if (key?.GetValue("EDID") is byte[] { Length: >= 18 } edid) return edid;
                }
                catch
                {
                    // 控制性子键不存在/无权限是常态，继续尝试下一个
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 归一化 PnP 设备路径：保留「类\型号\实例」中的型号与实例尾段，
    /// 去掉 `ENUM\` 前缀与大小写差异，避免同一设备因写法不同被判定为两台。
    /// </summary>
    private static string NormalizeDeviceKey(string deviceKey)
    {
        var s = deviceKey.Replace('\\', '/');
        if (s.StartsWith("ENUM/", StringComparison.OrdinalIgnoreCase)) s = s[6..];
        return s.TrimEnd('/').ToUpperInvariant();
    }
}

/// <summary>已签发的显示器稳定身份（signature → id）</summary>
public sealed record MonitorAlias(string Signature, string Id, string Source, DateTime FirstSeenUtc)
{
    /// <summary>兜底匹配键（描述+分辨率）：签名暂时读不到时用它找回同一台屏的旧 ID</summary>
    public string? Fallback { get; init; }
}

/// <summary>显示器身份登记表持久化内容</summary>
public sealed record MonitorAliasData
{
    public int Version { get; init; } = 1;
    public List<MonitorAlias> Aliases { get; init; } = new();
}

/// <summary>
/// 显示器稳定身份登记表：一旦为某个硬件签名签发 ID，此后始终复用该 ID；
/// 当某次枚举读不到 EDID（驱动/权限抖动）时，按「描述 + 分辨率」兜底找回旧 ID，
/// 从而保证跨热插拔、跨重启、跨桌面重排的 ID 稳定性与快照归属正确性。
/// </summary>
public sealed class MonitorAliasRegistry
{
    private readonly string? _path;
    private readonly object _gate = new();
    private List<MonitorAlias> _aliases = new();
    private bool _dirty;

    public MonitorAliasRegistry(string? dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return;
        _path = Path.Combine(dataDir, "monitor-ids.json");
        _aliases = State.JsonFile.Load<MonitorAliasData>(_path)?.Aliases ?? new List<MonitorAlias>();
    }

    public IReadOnlyList<MonitorAlias> Aliases
    {
        get { lock (_gate) return _aliases.ToList(); }
    }

    /// <summary>
    /// 取（或签发）该硬件签名对应的稳定 ID。
    /// signature 为空时退化为 fallbackKey（仍需尽量找回历史 ID，避免快照归属错位）。
    /// </summary>
    public string Resolve(string? signature, string source, string fallbackKey)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(signature))
            {
                var hit = _aliases.FirstOrDefault(a =>
                    string.Equals(a.Signature, signature, StringComparison.Ordinal));
                if (hit is not null)
                {
                    // 首次带 fallback 记录，供后续签名读取失败时找回
                    if (hit.Fallback is null && !string.IsNullOrEmpty(fallbackKey))
                    {
                        _aliases[_aliases.IndexOf(hit)] = hit with { Fallback = fallbackKey };
                        _dirty = true;
                    }
                    return hit.Id;
                }
            }

            // 无签名（或签名未登记）：按兜底键找回历史 ID
            if (!string.IsNullOrEmpty(fallbackKey))
            {
                var byFallback = FindByFallback(fallbackKey);
                if (byFallback is not null && string.IsNullOrEmpty(signature))
                    return byFallback.Id;
            }

            var id = IssueId(signature ?? fallbackKey);
            if (!string.IsNullOrEmpty(signature))
            {
                _aliases.Add(new MonitorAlias(signature, id, source, DateTime.UtcNow)
                {
                    Fallback = string.IsNullOrEmpty(fallbackKey) ? null : fallbackKey,
                });
                _dirty = true;
            }
            return id;
        }
    }

    private MonitorAlias? FindByFallback(string fallbackKey) =>
        _aliases.FirstOrDefault(a => string.Equals(a.Fallback, fallbackKey, StringComparison.Ordinal));

    private static string IssueId(string key)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(key));
        return "MON\\" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>落盘登记表；失败必须留痕（下次启动 ID 可能重发，快照归属能力下降）。</summary>
    public void Flush()
    {
        if (_path is null) return;
        List<MonitorAlias> snapshot;
        lock (_gate)
        {
            if (!_dirty) return;
            snapshot = _aliases.ToList();
            _dirty = false;
        }
        try
        {
            State.JsonFile.Save(_path, new MonitorAliasData { Aliases = snapshot });
        }
        catch (Exception ex)
        {
            Log.Error("显示器身份登记表保存失败（下次启动可能重新签发显示器 ID）", ex);
        }
    }
}
