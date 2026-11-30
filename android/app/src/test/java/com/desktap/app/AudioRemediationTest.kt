package com.desktap.app

import com.desktap.app.control.AudioTargetCategory
import com.desktap.app.control.BatchCommand
import com.desktap.app.control.BatchOutcome
import com.desktap.app.control.DeviceExecState
import com.desktap.app.control.DeviceLink
import com.desktap.app.control.DeviceOutcome
import com.desktap.app.control.TileAudioCache
import com.desktap.app.control.audioTargetCategory
import com.desktap.app.control.summarizeAudio
import com.desktap.app.core.protocol.AudioData
import com.desktap.app.core.protocol.AudioInfo
import com.desktap.app.core.protocol.StatusData
import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * V1.2.0-rc.2 音频专项修复回归（独立验收 AND-02 / AND-03 / AND-05 / AND-06 / AND-07 + AUD-01 跨端）。
 * 这些用例在修复前必须失败，修复后通过；不弱化既有断言。
 */
class AudioRemediationTest {

    private fun audio(volume: Int?, muted: Boolean, available: Boolean = true) = AudioInfo(
        endpointId = "ep-$volume-$muted",
        endpointName = "扬声器",
        volume = volume,
        muted = muted,
        available = available,
    )

    // ============ AND-05：部分已知不得声称「全部」 ============

    @Test
    fun oneKnownOneUnknown_mustNotClaimAllSameVolume() {
        val s = summarizeAudio(listOf(audio(65, false), null))
        assertEquals(2, s.targetCount)
        assertEquals(1, s.knownCount)
        assertFalse("一台已知、一台未知绝不能显示「全部 65%」", s.label.contains("全部"))
        assertTrue("必须如实呈现已知那台的真实音量: ${s.label}", s.label.contains("65%"))
        assertTrue("必须表达仍有未知目标: ${s.label}", s.label.contains("未知"))
    }

    @Test
    fun oneKnownOneUnavailable_mustNotClaimAll() {
        val s = summarizeAudio(listOf(audio(40, true), audio(0, false, available = false)))
        assertFalse(s.label.contains("全部"))
        assertFalse(s.allMuted)
    }

    @Test
    fun allKnownSameVolume_stillSaysAll() {
        val s = summarizeAudio(listOf(audio(65, false), audio(65, false)))
        assertTrue("全部已知且一致时保留原有「全部」语义", s.label.contains("全部 65%"))
    }

    // ============ AND-07：部分完成必须可从批量结果直接重试 ============

    @Test
    fun partialSuccess_isIncludedInRetryableIds() {
        val out = BatchOutcome(
            id = 1,
            command = BatchCommand.RESTORE_VOLUME,
            targets = listOf("A", "B"),
            outcomes = listOf(
                DeviceOutcome("A", "电脑A", DeviceExecState.SUCCESS, "已恢复原始音量"),
                DeviceOutcome("B", "电脑B", DeviceExecState.PARTIAL_SUCCESS, "已下发但未能读回确认（记录已保留）"),
            ),
        )
        assertTrue(
            "部分完成（音频未确认）必须能直接从批量结果重试",
            out.retryableIds.contains("B"),
        )
        assertFalse("已确认成功的设备不应重复重试", out.retryableIds.contains("A"))
    }

    // ============ AND-02：磁贴缓存必须绑定目标集合 ============

    @Test
    fun tileCache_differentTargets_mustNotReusePreviousSummary() = kotlinx.coroutines.runBlocking {
        val cache = TileAudioCache(ttlMs = 5_000)
        val summaryA = summarizeAudio(listOf(audio(65, true)))   // A 全部静音
        val summaryB = summarizeAudio(listOf(audio(30, false)))  // B 未静音

        val first = cache.get(listOf("A"), now = 1_000) { summaryA }
        assertTrue(first.allMuted)

        // 切换到 B：绝不能把 A 的「全部静音」结论用于 B 的 UNMUTE 决策
        val second = cache.get(listOf("B"), now = 2_000) { summaryB }
        assertFalse("A 的缓存不得影响 B 的静音判断", second.allMuted)
        assertEquals(30, second.commonVolume)
    }

    @Test
    fun tileCache_sameTargetsWithinTtl_reusesCache() = kotlinx.coroutines.runBlocking {
        val cache = TileAudioCache(ttlMs = 5_000)
        var loads = 0
        val s = summarizeAudio(listOf(audio(65, true)))
        cache.get(listOf("A"), now = 1_000) { loads++; s }
        cache.get(listOf("A"), now = 3_000) { loads++; s }
        assertEquals("同一目标 TTL 内应复用缓存", 1, loads)
    }

    @Test
    fun tileCache_targetOrderDoesNotMatter() = kotlinx.coroutines.runBlocking {
        val cache = TileAudioCache(ttlMs = 5_000)
        var loads = 0
        val s = summarizeAudio(listOf(audio(65, true), audio(65, true)))
        cache.get(listOf("A", "B"), now = 1_000) { loads++; s }
        cache.get(listOf("B", "A"), now = 2_000) { loads++; s }
        assertEquals("同一集合不同顺序应命中缓存", 1, loads)
    }

    // ============ AND-03 / AND-06：能力四态分类，不支持 ≠ 离线 ============

    @Test
    fun capabilityCategories_distinguishUnsupportedFromOffline() {
        assertEquals(AudioTargetCategory.KNOWN, audioTargetCategory(DeviceLink.ONLINE, audio(65, false)))
        assertEquals(
            "支持但设备不可用",
            AudioTargetCategory.UNAVAILABLE,
            audioTargetCategory(DeviceLink.ONLINE, audio(0, false, available = false)),
        )
        assertEquals(
            "在线但无 audio 字段 = 旧 Agent 不支持，绝不是离线",
            AudioTargetCategory.UNSUPPORTED,
            audioTargetCategory(DeviceLink.ONLINE, null),
        )
        assertEquals(AudioTargetCategory.OFFLINE, audioTargetCategory(DeviceLink.OFFLINE, null))
        assertEquals(AudioTargetCategory.UNKNOWN, audioTargetCategory(DeviceLink.UNKNOWN, null))
    }

    @Test
    fun batch_unsupportedDevice_isMarkedAndSkippedNotOffline() {
        val out = BatchOutcome(
            id = 1,
            command = BatchCommand.MUTE,
            targets = listOf("A", "B"),
            outcomes = listOf(
                DeviceOutcome("A", "新电脑", DeviceExecState.SUCCESS, "已静音"),
                DeviceOutcome("B", "旧电脑", DeviceExecState.SKIPPED_UNSUPPORTED,
                    "该电脑端版本不支持音量控制，已跳过（升级电脑端后可用，不影响其他电脑）"),
            ),
        )
        assertEquals(com.desktap.app.control.Verdict.PARTIAL, out.verdict)
        assertTrue(out.summary().contains("不支持跳过 1"))
        assertFalse("不支持不得混入离线跳过", out.summary().contains("离线跳过"))
        assertTrue(out.retryableIds.contains("B"))
    }

    // ============ AUD-01 跨端：store_fault 协议解析 ============

    private val json = Json { ignoreUnknownKeys = true }

    @Test
    fun audioResponse_storeFault_parses() {
        val raw = """
            {"action":"minimum","endpoint_id":"ep-1","available":true,"success":false,
             "verified":false,"outcome":"failed","message":"恢复记录文件损坏",
             "store_fault":"恢复记录文件损坏（主文件损坏且无备份），已拒绝执行可能丢失原始状态的操作"}
        """.trimIndent()
        val data = json.decodeFromString(AudioData.serializer(), raw)
        assertFalse(data.success)
        assertEquals("failed", data.outcome)
        assertTrue(data.storeFault?.contains("损坏") == true)
    }

    @Test
    fun statusAudio_storeFault_parsesAndAbsentMeansNormal() {
        val withFault = """
            {"pc_name":"P","pc_id":"id","protocol":1,"privacy":{"state":"idle"},"monitors":[],
             "audio":{"endpoint_id":"ep-1","volume":65,"muted":false,"available":true,
                      "store_fault":"恢复记录版本不兼容"}}
        """.trimIndent()
        val status = json.decodeFromString(StatusData.serializer(), withFault)
        assertEquals("恢复记录版本不兼容", status.audio?.storeFault)

        val normal = """
            {"pc_name":"P","pc_id":"id","protocol":1,"privacy":{"state":"idle"},"monitors":[],
             "audio":{"endpoint_id":"ep-1","volume":65,"muted":false,"available":true}}
        """.trimIndent()
        assertNull(json.decodeFromString(StatusData.serializer(), normal).audio?.storeFault)
    }
}