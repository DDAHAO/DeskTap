package com.desktap.app

import com.desktap.app.control.summarizeAudio
import com.desktap.app.core.protocol.AudioInfo
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 多目标音量聚合（v1.2.0）。
 * 关键约束：不允许用平均值或任一台冒充全部；部分离线/未知绝不能显示为「全部静音」。
 */
class AudioSummaryTest {

    private fun audio(volume: Int?, muted: Boolean, available: Boolean = true) = AudioInfo(
        endpointId = "ep-$volume-$muted",
        endpointName = "扬声器",
        volume = volume,
        muted = muted,
        available = available,
    )

    @Test
    fun differentVolumes_areMixed_neverAveraged() {
        val s = summarizeAudio(listOf(audio(70, false), audio(25, false)))
        assertTrue(s.volumeMixed)
        assertTrue(s.mixed)
        assertNull(s.commonVolume)
        assertEquals("音量不同", s.label)
        assertFalse(s.allMuted)
    }

    @Test
    fun allMuted_sameVolume_reportsAllMutedWithVolume() {
        val s = summarizeAudio(listOf(audio(65, true), audio(65, true)))
        assertTrue(s.allMuted)
        assertEquals(65, s.commonVolume)
        assertTrue(s.label.contains("全部静音"))
        assertTrue(s.label.contains("65%"))
    }

    @Test
    fun mixedMuteStates_areMixed() {
        val s = summarizeAudio(listOf(audio(50, true), audio(50, false)))
        assertFalse(s.allMuted)
        assertTrue(s.mixed)
        assertEquals("静音状态不同", s.label)
    }

    @Test
    fun oneOffline_preventsAllMutedClaim() {
        val s = summarizeAudio(listOf(audio(65, true), null))
        assertEquals(2, s.targetCount)
        assertEquals(1, s.knownCount)
        assertFalse("部分离线绝不能声称全部静音", s.allMuted)
    }

    @Test
    fun unavailableEndpoint_isNotCountedAsKnown() {
        val s = summarizeAudio(listOf(audio(65, true), audio(30, false, available = false)))
        assertEquals(1, s.knownCount)
        assertFalse(s.allMuted)
    }

    @Test
    fun noKnownTargets_reportsUnknown() {
        val s = summarizeAudio(listOf(null, null))
        assertEquals(0, s.knownCount)
        assertEquals("音量未知", s.label)
        assertFalse(s.allMuted)
    }

    @Test
    fun singleTarget_reportsItsRealVolume() {
        val s = summarizeAudio(listOf(audio(42, false)))
        assertEquals(42, s.commonVolume)
        assertFalse(s.mixed)
        assertFalse(s.allMuted)
        assertEquals("42%", s.label)
    }
}
