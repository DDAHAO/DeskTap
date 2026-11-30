package com.desktap.app.core.store

import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.Json

/**
 * V1.0.2（单电脑）→ V1.1.0（多电脑）存储迁移。
 *
 * 设计要点：
 *  - **纯函数**：输入存储里的原始字符串，输出新字符串，不碰 Android Context / DataStore，
 *    因此可被 JVM 单测完整覆盖（幂等性、异常恢复、字段保留）；
 *  - **永不破坏数据**：解析失败或结构不认识时原样返回（changed=false），
 *    调用方继续按老数据工作，绝不写空列表覆盖用户配对；
 *  - **保留凭据**：pcId / apiKeyEncrypted / fingerprint 逐字继承 → 用户无需重新配对；
 *  - **幂等**：对同一输入重复执行结果一致；对已迁移的数据再执行不产生变化。
 */
object LegacyMigration {

    const val TARGET_VERSION = 2L

    data class Result(
        val devicesJson: String?,
        val defaultId: String?,
        val changed: Boolean,
        val reason: String,
    )

    private val json = Json { ignoreUnknownKeys = true }
    private val listSerializer = ListSerializer(PairedPc.serializer())

    fun migrate(rawDevices: String?, rawDefault: String?): Result {
        if (rawDevices.isNullOrBlank()) {
            return Result(rawDevices, rawDefault?.takeIf { it.isNotBlank() }, false, "没有已配对设备，无需迁移")
        }
        val parsed = runCatching { json.decodeFromString(listSerializer, rawDevices) }
            .getOrElse {
                // 解析失败：保持原数据不动（下一次启动仍会重试迁移），绝不清空
                return Result(rawDevices, rawDefault, false, "设备数据无法解析，已保留原样：${it.message}")
            }
        if (parsed.isEmpty()) {
            return Result(rawDevices, null, rawDefault != null, "设备列表为空")
        }

        val normalized = parsed.mapIndexed { i, d -> d.copy(sortIndex = if (d.sortIndex >= 0) d.sortIndex else i) }
        val default = rawDefault?.takeIf { id -> id.isNotBlank() && normalized.any { it.pcId == id } }
            ?: normalized.firstOrNull()?.pcId
        val encoded = json.encodeToString(listSerializer, normalized)
        val changed = encoded != rawDevices || default != rawDefault
        return Result(
            devicesJson = if (changed) encoded else rawDevices,
            defaultId = default,
            changed = changed,
            reason = if (changed) "已补齐 ${normalized.size} 台电脑的排序与默认电脑" else "数据已是最新结构",
        )
    }
}
