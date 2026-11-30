package com.desktap.app

import com.desktap.app.core.protocol.AudioData
import com.desktap.app.core.protocol.StatusData
import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 协议兼容（v1.2.0）：旧 Agent 无 audio 字段时不得把电脑标记离线或解析失败；
 * 新版 Agent 的音频字段与未知增量字段都必须安全解析。
 */
class AudioProtocolTest {

    private val json = Json { ignoreUnknownKeys = true }

    @Test
    fun oldAgentStatus_withoutAudio_parsesAndKeepsOtherFields() {
        val raw = """
            {"pc_name":"OLD-PC","pc_id":"id-1","protocol":1,
             "privacy":{"state":"idle"},
             "pending_restore":{"windows":0,"brightness":false},
             "monitors":[]}
        """.trimIndent()
        val status = json.decodeFromString(StatusData.serializer(), raw)
        assertNull("旧 Agent 没有 audio 字段", status.audio)
        assertEquals("OLD-PC", status.pcName)
        assertFalse(status.audioPending)
    }

    @Test
    fun newAgentStatus_parsesAudioAndPreservesMutedVolume() {
        val raw = """
            {"pc_name":"NEW-PC","pc_id":"id-2","protocol":1,
             "privacy":{"state":"idle"},
             "pending_restore":{"windows":0,"brightness":false,"audio":true},
             "audio":{"endpoint_id":"ep-1","endpoint_name":"扬声器","volume":70,
                      "muted":true,"available":true,"verified":true,"pending_restore":true},
             "monitors":[],
             "future_field":{"x":1}}
        """.trimIndent()
        val status = json.decodeFromString(StatusData.serializer(), raw)
        assertEquals(70, status.audio?.volume)
        assertTrue(status.audio?.muted == true)
        assertTrue(status.audioPending)
        assertTrue(status.audio?.pendingRestore == true)
    }

    @Test
    fun audioResponse_unverified_keepsNullVolumeAndPartialOutcome() {
        val raw = """
            {"action":"set","endpoint_id":"ep-1","endpoint_name":"扬声器",
             "available":true,"success":true,"verified":false,"volume":null,
             "muted":false,"original_saved":false,"restore_available":false,
             "outcome":"partial_success","message":"已下发但未能读回确认"}
        """.trimIndent()
        val data = json.decodeFromString(AudioData.serializer(), raw)
        assertTrue(data.success)
        assertFalse(data.verified)
        assertNull(data.volume)
        assertEquals("partial_success", data.outcome)
    }

    @Test
    fun audioResponse_oldAgentMissingFields_usesSafeDefaults() {
        val data = json.decodeFromString(AudioData.serializer(), """{"action":"get"}""")
        assertFalse(data.available)
        assertFalse(data.success)
        assertEquals("", data.endpointId)
        assertNull(data.volume)
    }
}
