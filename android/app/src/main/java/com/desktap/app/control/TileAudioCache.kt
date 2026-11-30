package com.desktap.app.control

/**
 * 磁贴音频摘要缓存（从 MuteAudioTile 提取的纯逻辑，可 JVM 单测）。
 * 缓存命中条件由 [keyOf] 决定；TTL 内重复查询复用摘要，避免频繁探活。
 */
class TileAudioCache(private val ttlMs: Long = 5_000) {

    private var cachedKey: String? = null
    private var cachedAt = 0L
    private var cached: AudioSummary? = null

    /** 缓存键：目标集合（排序后拼接）。AND-02：A 的摘要绝不能用于 B 的静音决策。 */
    private fun keyOf(targetIds: List<String>): String = targetIds.sorted().joinToString(",")

    suspend fun get(
        targetIds: List<String>,
        now: Long = System.currentTimeMillis(),
        force: Boolean = false,
        loader: suspend () -> AudioSummary,
    ): AudioSummary {
        val key = keyOf(targetIds)
        val hit = cached
        if (!force && hit != null && key == cachedKey && now - cachedAt < ttlMs) return hit
        val value = loader()
        cachedKey = key
        cachedAt = now
        cached = value
        return value
    }
}