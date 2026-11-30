using System.Text.Json;

namespace DeskTap.Core.State;

/// <summary>
/// 状态文件加载结果（V1.2.0-rc.2，AUD-01）。
/// 必须严格区分以下状态，禁止把任何异常统一解释为「无记录」：
/// 文件不存在 / 有效 / 主文件损坏但备份有效 / 损坏 / 不可读 / 版本不兼容 / 备份不可信。
/// </summary>
public enum StateFileStatus
{
    /// <summary>主文件与备份均不存在（从未写入，或已被妥善清除）→ 无记录。</summary>
    Missing,

    /// <summary>主文件有效。</summary>
    Valid,

    /// <summary>主文件损坏，备份通过有效性与版本验证后被采用。</summary>
    ValidFromBackup,

    /// <summary>主文件损坏且备份不可用（缺失/损坏/不兼容）：内容无法确认。</summary>
    Corrupt,

    /// <summary>读取发生 IO 异常（权限/占用等）：内容无法确认。</summary>
    Unreadable,

    /// <summary>解析成功但版本或内容校验不兼容：不得按当前语义使用。</summary>
    IncompatibleVersion,

    /// <summary>
    /// 主文件缺失但备份携带记录：无法确认是「用户误删主文件」还是
    /// 「已完成事务残留的过期备份」——一律不得采用（防止过期备份复活已完成的恢复事务）。
    /// </summary>
    UntrustedBackup,
}

/// <summary>带状态的加载结果。Usable = 可作为业务依据；Faulted = 必须拒绝可逆事务并提示用户。</summary>
public sealed record StateLoadResult<T>(StateFileStatus Status, T? Value, string? Detail = null) where T : class
{
    public bool Usable => Status is StateFileStatus.Valid or StateFileStatus.ValidFromBackup;

    public bool Faulted => Status is StateFileStatus.Corrupt or StateFileStatus.Unreadable
        or StateFileStatus.IncompatibleVersion or StateFileStatus.UntrustedBackup;
}

/// <summary>
/// JSON 文件持久化（原子写入 + 备份回退）：
///   Save：临时文件 + File.Replace 原子替换，旧内容保留为 .bak；
///   Load：主文件损坏时回退读取 .bak —— 防止状态文件损坏导致原始亮度记录永久丢失。
/// </summary>
public static class JsonFile
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static T? Load<T>(string path) where T : class
    {
        T? Parse(string content)
        {
            try { return JsonSerializer.Deserialize<T>(content, Options); }
            catch (Exception ex)
            {
                Logging.Log.Warn($"解析 {Path.GetFileName(path)} 失败: {ex.Message}");
                return null;
            }
        }

        try
        {
            if (!File.Exists(path)) return null;
            var main = Parse(File.ReadAllText(path));
            if (main is not null) return main;
        }
        catch (Exception ex)
        {
            Logging.Log.Warn($"读取 {Path.GetFileName(path)} 失败: {ex.Message}");
        }

        // 主文件缺失/损坏 → 尝试上一次备份（亮度/隐私原始记录不可丢）
        var bak = path + ".bak";
        try
        {
            if (!File.Exists(bak)) return null;
            var restored = Parse(File.ReadAllText(bak));
            if (restored is not null)
                Logging.Log.Warn($"{Path.GetFileName(path)} 已损坏，已回退使用备份文件");
            return restored;
        }
        catch (Exception ex)
        {
            Logging.Log.Warn($"读取备份 {Path.GetFileName(bak)} 失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 带状态加载（V1.2.0-rc.2，AUD-01 修复核心）。
    ///
    /// 策略：
    ///  - 主文件存在：IO 异常 → Unreadable；解析成功且 <paramref name="isUsable"/> 通过 → Valid；
    ///    解析成功但不兼容 → IncompatibleVersion；解析失败 → 仅采用通过验证的备份（ValidFromBackup），
    ///    否则 Corrupt。损坏的主文件原样保留作为诊断证据，不自动删除。
    ///  - 主文件缺失：备份缺失 → Missing；备份损坏 → Corrupt；备份不可读 → Unreadable；
    ///    备份不兼容 → IncompatibleVersion；备份有效但携带内容（<paramref name="isEmpty"/> 判否）→
    ///    UntrustedBackup（过期备份可能复活已完成事务，拒绝采用）；备份为空 → Missing。
    /// </summary>
    /// <param name="isUsable">版本/内容有效性校验（null = 不校验）。解析失败与校验失败是两种不同状态。</param>
    /// <param name="isEmpty">判定值是否为「空记录」（用于主文件缺失时甄别备份是否为妥善清除后的残留）。</param>
    public static StateLoadResult<T> LoadWithStatus<T>(
        string path,
        Func<T, bool>? isUsable = null,
        Func<T, bool>? isEmpty = null) where T : class
    {
        var bak = path + ".bak";
        var name = Path.GetFileName(path);

        if (File.Exists(path))
        {
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                Logging.Log.Error($"读取 {name} 发生 IO 异常（内容无法确认，按异常处理）", ex);
                return new StateLoadResult<T>(StateFileStatus.Unreadable, null, $"文件读取失败：{ex.Message}");
            }

            var main = TryParse<T>(path, text);
            if (main is not null)
            {
                if (isUsable is not null && !isUsable(main))
                {
                    Logging.Log.Error($"{name} 版本或内容校验不兼容（不得按当前语义使用）");
                    return new StateLoadResult<T>(StateFileStatus.IncompatibleVersion, null, "记录版本或内容不兼容");
                }
                return new StateLoadResult<T>(StateFileStatus.Valid, main);
            }

            // 主文件解析失败 → 仅采用「有效且通过版本验证」的备份
            if (File.Exists(bak))
            {
                string bakText;
                try
                {
                    bakText = File.ReadAllText(bak);
                }
                catch (Exception ex)
                {
                    Logging.Log.Error($"{name} 主文件损坏且备份读取失败（内容无法确认）", ex);
                    return new StateLoadResult<T>(StateFileStatus.Corrupt, null,
                        $"主文件损坏且备份读取失败：{ex.Message}");
                }
                var fromBak = TryParse<T>(path, bakText);
                if (fromBak is not null && (isUsable is null || isUsable(fromBak)))
                {
                    Logging.Log.Warn($"{name} 主文件损坏，已采用通过验证的备份文件（损坏主文件已保留为诊断证据）");
                    return new StateLoadResult<T>(StateFileStatus.ValidFromBackup, fromBak,
                        "主文件损坏，已采用通过有效性及版本验证的备份");
                }
                Logging.Log.Error($"{name} 主文件与备份均损坏或不兼容（内容无法确认）");
                return new StateLoadResult<T>(StateFileStatus.Corrupt, null, "主文件与备份均损坏或不可用");
            }

            Logging.Log.Error($"{name} 主文件损坏且无备份（内容无法确认）");
            return new StateLoadResult<T>(StateFileStatus.Corrupt, null, "主文件损坏且无备份");
        }

        // 主文件不存在
        if (!File.Exists(bak))
            return new StateLoadResult<T>(StateFileStatus.Missing, null);

        string bakOnlyText;
        try
        {
            bakOnlyText = File.ReadAllText(bak);
        }
        catch (Exception ex)
        {
            Logging.Log.Error($"读取备份 {Path.GetFileName(bak)} 发生 IO 异常（内容无法确认）", ex);
            return new StateLoadResult<T>(StateFileStatus.Unreadable, null, $"备份读取失败：{ex.Message}");
        }
        var bakValue = TryParse<T>(path, bakOnlyText);
        if (bakValue is null)
        {
            Logging.Log.Error($"{name} 主文件缺失且备份损坏（内容无法确认）");
            return new StateLoadResult<T>(StateFileStatus.Corrupt, null, "主文件缺失且备份损坏");
        }
        if (isUsable is not null && !isUsable(bakValue))
            return new StateLoadResult<T>(StateFileStatus.IncompatibleVersion, null, "备份记录版本或内容不兼容");
        if (isEmpty is not null && isEmpty(bakValue))
            return new StateLoadResult<T>(StateFileStatus.Missing, null);

        Logging.Log.Error($"{name} 主文件缺失但备份携带记录：无法确认来源，拒绝采用（防止过期备份复活已完成事务）");
        return new StateLoadResult<T>(StateFileStatus.UntrustedBackup, null,
            "主文件缺失但备份携带记录，无法确认其来源，已拒绝采用");
    }

    private static T? TryParse<T>(string path, string content) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(content, Options);
        }
        catch (Exception ex)
        {
            Logging.Log.Warn($"解析 {Path.GetFileName(path)} 失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 隔离损坏文件（人工处置路径，AUD-01）：把主文件与备份重命名为
    /// <c>原文件名.corrupt-yyyyMMddHHmmss</c> 保留为诊断证据——不删除内容。
    /// 返回是否全部隔离成功（仍有文件残留时返回 false，调用方必须按未处置处理）。
    /// </summary>
    public static bool Quarantine(string path)
    {
        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        var ok = true;
        foreach (var file in new[] { path, path + ".bak" })
        {
            try
            {
                if (!File.Exists(file)) continue;
                var target = $"{file}.corrupt-{stamp}";
                File.Move(file, target);
                Logging.Log.Warn($"已隔离异常状态文件：{Path.GetFileName(file)} → {Path.GetFileName(target)}（内容保留）");
            }
            catch (Exception ex)
            {
                ok = false;
                Logging.Log.Error($"隔离 {Path.GetFileName(file)} 失败（文件仍保留）", ex);
            }
        }
        return ok;
    }

    public static void Save<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        var bak = path + ".bak";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        if (File.Exists(path))
            File.Replace(tmp, path, bak); // 原子替换
        else
            File.Move(tmp, path);
        // .bak 同步为最新已写入内容：主文件损坏时能恢复到最近一次有效值（而非更早版本）
        File.Copy(path, bak, overwrite: true);
    }

    /// <summary>
    /// 删除状态文件与备份。返回是否完全删除成功——调用方（如恢复记录清除）
    /// 必须检查结果：删除失败 = 记录仍在，不得视为已清除（I-04/N-27）。
    /// </summary>
    public static bool Delete(string path)
    {
        var ok = true;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                ok &= !File.Exists(path);
            }
        }
        catch (Exception ex)
        {
            ok = false;
            Logging.Log.Error($"删除 {Path.GetFileName(path)} 失败（记录仍存在，将保持可恢复状态）", ex);
        }
        try
        {
            var bak = path + ".bak";
            if (File.Exists(bak))
            {
                File.Delete(bak);
                ok &= !File.Exists(bak);
            }
        }
        catch (Exception ex)
        {
            ok = false;
            Logging.Log.Error($"删除备份 {Path.GetFileName(path + ".bak")} 失败", ex);
        }
        return ok;
    }
}
