using DeskTap.Core.Brightness;
using DeskTap.Core.Logging;
using DeskTap.Core.Privacy;

namespace DeskTap.Core.State;

/// <summary>
/// 升级期状态迁移。
///
/// V1.0.2 及以前：DDC 显示器 ID 由 GDI 设备名（`\\.\DISPLAY1`）派生。
/// V1.1.0：ID 改由 EDID/PnP 硬件签名签发，同一块屏的 ID 会变。
/// 若磁盘上仍有以旧 ID 记录的「原始亮度待恢复」快照而不做迁移，这条记录将永远命中不了
/// 任何显示器（既不会恢复，也不会被清除），等于把用户的原始亮度锁死在一个孤儿键上。
/// 因此启动时按「旧 ID 公式重算 + 当前枚举」把旧 ID 改写为新稳定 ID。
/// </summary>
public static class StateMigration
{
    /// <param name="legacyToStable">旧显示器 ID → 当前稳定 ID（无法解析返回 null，保持原值）</param>
    /// <returns>被改写的条目数</returns>
    public static int MigrateMonitorIds(string dataDir, Func<string, string?> legacyToStable)
    {
        var changed = 0;
        changed += MigrateBrightnessSnapshot(dataDir, legacyToStable);
        changed += MigratePrivacyState(dataDir, legacyToStable);
        if (changed > 0)
            Log.Info($"升级迁移：{changed} 条待恢复亮度记录的显示器 ID 已更新为稳定 ID");
        return changed;
    }

    private static int MigrateBrightnessSnapshot(string dataDir, Func<string, string?> legacyToStable)
    {
        var path = Path.Combine(dataDir, "brightness-snapshot.json");
        var snap = JsonFile.Load<BrightnessSnapshot>(path);
        if (snap is null || snap.Values.Count == 0) return 0;

        var migrated = snap.Values
            .Select(v => legacyToStable(v.MonitorId) is { } newId && newId != v.MonitorId
                ? v with { MonitorId = newId }
                : v)
            .ToList();
        var changed = migrated.Where((v, i) => v.MonitorId != snap.Values[i].MonitorId).Count();
        if (changed == 0) return 0;

        JsonFile.Save(path, snap with { Values = migrated });
        return changed;
    }

    private static int MigratePrivacyState(string dataDir, Func<string, string?> legacyToStable)
    {
        var path = Path.Combine(dataDir, "privacy-state.json");
        var state = JsonFile.Load<PrivacyPersistedState>(path);
        if (state is null || state.Snapshot.Count == 0) return 0;

        var migrated = state.Snapshot
            .Select(v => legacyToStable(v.MonitorId) is { } newId && newId != v.MonitorId
                ? v with { MonitorId = newId }
                : v)
            .ToList();
        var changed = migrated.Where((v, i) => v.MonitorId != state.Snapshot[i].MonitorId).Count();
        if (changed == 0) return 0;

        JsonFile.Save(path, state with { Snapshot = migrated });
        return changed;
    }
}
