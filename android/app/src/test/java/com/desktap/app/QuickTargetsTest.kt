package com.desktap.app

import com.desktap.app.core.store.DeviceRepository
import com.desktap.app.core.store.PairedPc
import com.desktap.app.core.store.QuickTargets
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 快捷入口目标解析测试（规格 §10 的安全默认值：未配置绝不广播到全部电脑）。
 */
class QuickTargetsTest {

    private fun pc(id: String, label: String = id) = PairedPc(
        pcId = id, pcName = label, host = "10.0.0.1", port = 48317,
        fingerprint = "f".repeat(64), apiKeyEncrypted = "enc-$id",
    )

    private val devices = listOf(pc("A", "主力机"), pc("B", "笔记本"), pc("C", "工作站"))

    @Test
    fun emptyConfig_controlsOnlyDefaultDevice() {
        val r = QuickTargets.resolve(devices, emptyList(), "B")
        assertEquals(listOf("B"), r.map { it.pcId })
    }

    @Test
    fun emptyConfigAndNoDefault_fallsBackToFirstDevice_notAll() {
        val r = QuickTargets.resolve(devices, emptyList(), null)
        assertEquals("未配置时不得控制全部电脑", listOf("A"), r.map { it.pcId })
    }

    @Test
    fun explicitAll_sentinel_controlsEveryDevice() {
        val r = QuickTargets.resolve(devices, DeviceRepository.ALL_TARGETS, "A")
        assertEquals(3, r.size)
    }

    @Test
    fun selectedIds_resolveByIdentityIgnoringOrderDuplicates() {
        val r = QuickTargets.resolve(devices, listOf("C", "A", "C"), "B")
        assertEquals(listOf("C", "A"), r.map { it.pcId })
    }

    @Test
    fun unpairedId_isDroppedWithoutAffectingOthers() {
        val r = QuickTargets.resolve(devices, listOf("A", "GONE"), "B")
        assertEquals(listOf("A"), r.map { it.pcId })
    }

    @Test
    fun noDevices_yieldsEmpty_notCrash() {
        assertTrue(QuickTargets.resolve(emptyList(), DeviceRepository.ALL_TARGETS, null).isEmpty())
        assertTrue(QuickTargets.resolve(emptyList(), emptyList(), "A").isEmpty())
    }
}
