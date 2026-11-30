package com.desktap.app

import com.desktap.app.control.ExecResult
import com.desktap.app.control.OperationOutcome
import com.desktap.app.control.Verdict
import com.desktap.app.core.protocol.AudioData
import com.desktap.app.core.protocol.BrightnessData
import com.desktap.app.core.protocol.BrightnessResult
import com.desktap.app.core.protocol.DesktopData
import com.desktap.app.core.protocol.PrivacyEnterData
import com.desktap.app.core.protocol.PrivacyExitData
import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * V1.0.2 统一操作结果解释测试（I-05；audit-round2 N-08/N-09）。
 * 覆盖全部成功 / 部分成功 / 全部失败 / NO_OP / 旧服务端兼容场景——
 * 修复前 Android 只看 HTTP 200 + partialFailure，会把这些场景展示为成功文案。
 */
class OperationOutcomeTest {

    private fun r(id: String, name: String, success: Boolean, message: String? = null) =
        BrightnessResult(id = id, name = name, success = success, message = message)

    // ============ 亮度 ============

    @Test
    fun brightness_allFailed_mustNotLookLikeSuccess() {
        // N-08：全部显示器失败（旧服务端甚至 partialFailure=false）→ 必须失败文案
        val data = BrightnessData(
            results = listOf(r("A", "显示器A", false, "写入被拒绝")),
            partialFailure = false, // 旧服务端缺陷值
            outcome = "failed",
        )
        val (ok, msg) = OperationOutcome.interpret("已调至最低亮度", data)
        assertFalse(ok)
        assertTrue("文案应包含失败原因: $msg", msg.contains("亮度调节失败") && msg.contains("显示器A"))
    }

    @Test
    fun brightness_partialSuccess_reportsPartial() {
        val data = BrightnessData(
            results = listOf(r("A", "显示器A", true), r("B", "显示器B", false, "离线")),
            partialFailure = true,
            outcome = "partial_success",
        )
        val (ok, msg) = OperationOutcome.interpret("已调至最低亮度", data)
        assertTrue(ok)
        assertTrue(msg.contains("部分显示器调节失败"))
        assertTrue(msg.contains("显示器B"))
    }

    @Test
    fun brightness_success_reportsOk() {
        val data = BrightnessData(
            results = listOf(r("A", "显示器A", true)),
            outcome = "success",
        )
        val (ok, msg) = OperationOutcome.interpret("已调至最低亮度", data)
        assertTrue(ok)
        assertEquals("已调至最低亮度", msg)
    }

    @Test
    fun brightness_noOp_reportsHonest() {
        val data = BrightnessData(results = emptyList(), outcome = "no_op")
        val (ok, msg) = OperationOutcome.interpret("已恢复原始亮度", data)
        assertTrue(ok)
        assertTrue(msg.contains("无需操作"))
    }

    @Test
    fun brightness_legacyServer_anyFailure_mustNotLookLikeSuccess() {
        // 旧服务端（无 outcome）：存在失败项即不得展示纯成功文案
        val data = BrightnessData(
            results = listOf(r("A", "显示器A", true), r("B", "显示器B", false, "离线")),
            partialFailure = true,
        )
        val (ok, msg) = OperationOutcome.interpret("已调至最低亮度", data)
        assertTrue(ok)
        assertTrue(msg.contains("部分显示器调节失败"))
    }

    // ============ 隐私进入 ============

    @Test
    fun privacyEnter_idle_mustNotSayOpened() {
        // N-09：旧服务端 enter 失败仍 200+ok=true+state=idle → 不得提示「已开启」
        val data = PrivacyEnterData(
            state = "idle", brightnessSaved = false, desktopShown = false,
            results = emptyList(),
        )
        val (ok, msg) = OperationOutcome.interpret("隐私模式已开启", data)
        assertFalse(ok)
        assertTrue(msg.contains("隐私模式未能开启"))
    }

    @Test
    fun privacyEnter_active_allDimFailed_mustNotSayFullyOn() {
        val data = PrivacyEnterData(
            state = "active", brightnessSaved = true, desktopShown = true,
            results = listOf(r("A", "显示器A", false, "写入被拒绝")),
            outcome = "failed",
        )
        val (ok, msg) = OperationOutcome.interpret("隐私模式已开启", data)
        assertFalse(ok)
        assertTrue(msg.contains("隐私模式未完全生效"))
        assertTrue(msg.contains("显示器A"))
    }

    @Test
    fun privacyEnter_active_partial_reportsPartial() {
        val data = PrivacyEnterData(
            state = "active", brightnessSaved = true, desktopShown = true,
            results = listOf(r("A", "显示器A", true), r("B", "显示器B", false, "离线")),
            outcome = "partial_success",
        )
        val (ok, msg) = OperationOutcome.interpret("隐私模式已开启", data)
        assertTrue(ok)
        assertTrue(msg.contains("部分显示器未能调暗"))
        assertTrue(msg.contains("显示器B"))
    }

    @Test
    fun privacyEnter_active_success_reportsOk() {
        val data = PrivacyEnterData(
            state = "active", brightnessSaved = true, desktopShown = true,
            results = listOf(r("A", "显示器A", true)),
            outcome = "success",
        )
        val (ok, msg) = OperationOutcome.interpret("隐私模式已开启", data)
        assertTrue(ok)
        assertEquals("隐私模式已开启", msg)
    }

    // ============ 隐私退出（恢复现场）============

    @Test
    fun privacyExit_failed_mustNotSayRestored() {
        val data = PrivacyExitData(
            state = "active", brightnessRestored = false, windowsRestored = false,
            results = listOf(r("A", "显示器A", false, "写入失败；原始亮度记录已保留")),
            outcome = "failed",
        )
        val (ok, msg) = OperationOutcome.interpret("已恢复现场", data)
        assertFalse(ok)
        assertTrue(msg.contains("恢复未完成"))
        assertTrue(msg.contains("记录已保留") || msg.contains("显示器A"))
    }

    @Test
    fun privacyExit_windowsNotRestored_promptsRetry() {
        val data = PrivacyExitData(
            state = "idle", brightnessRestored = true, windowsRestored = false,
            results = emptyList(), outcome = "partial_success",
        )
        val (ok, msg) = OperationOutcome.interpret("已恢复现场", data)
        assertTrue(ok)
        assertTrue(msg.contains("部分恢复未完成") && msg.contains("重试"))
    }

    @Test
    fun privacyExit_success_reportsSceneRestored() {
        val data = PrivacyExitData(
            state = "idle", brightnessRestored = true, windowsRestored = true,
            results = listOf(r("A", "显示器A", true)), outcome = "success",
        )
        val (ok, msg) = OperationOutcome.interpret("已恢复现场", data)
        assertTrue(ok)
        assertEquals("已恢复现场", msg)
    }

    // ============ 桌面 ============

    @Test
    fun desktop_restore_noOp_reportsHonest() {
        val data = DesktopData(action = "restore", success = true, desktopVisible = false, outcome = "no_op")
        val (ok, msg) = OperationOutcome.interpret("已恢复窗口", data)
        assertTrue(ok)
        assertTrue(msg.contains("没有待恢复的窗口"))
    }

    @Test
    fun desktop_failure_reportsFailure() {
        val data = DesktopData(action = "show", success = false, desktopVisible = false, message = "Shell 调用失败")
        val (ok, msg) = OperationOutcome.interpret("已显示桌面", data)
        assertFalse(ok)
        assertTrue(msg.contains("显示桌面失败") || msg.contains("Shell 调用失败"))
    }

    @Test
    fun desktop_success_reportsOk() {
        val data = DesktopData(action = "restore", success = true, desktopVisible = false, outcome = "success")
        val (ok, msg) = OperationOutcome.interpret("已恢复窗口", data)
        assertTrue(ok)
        assertEquals("已恢复窗口", msg)
    }

    // ============ 新协议字段解析 ============

    /** 与网络层一致：ignoreUnknownKeys（HttpCore.json 同配置） */
    private val json = Json { ignoreUnknownKeys = true }

    @Test
    fun statusJson_withPendingRestore_parsesCorrectly() {
        val text = """
            {"pc_name":"PC","pc_id":"id","protocol":1,
             "privacy":{"state":"idle"},
             "pending_restore":{"windows":2,"brightness":true},
             "monitors":[]}
        """.trimIndent()
        val data = json.decodeFromString<com.desktap.app.core.protocol.StatusData>(text)
        assertEquals(2, data.windowsPending)
        assertTrue(data.brightnessPending)
    }

    @Test
    fun statusJson_withoutPendingRestore_defaults() {
        // 旧服务端无 pending_restore 字段 → 默认无待恢复
        val text = """
            {"pc_name":"PC","pc_id":"id","protocol":1,
             "privacy":{"state":"idle"},"monitors":[]}
        """.trimIndent()
        val data = json.decodeFromString<com.desktap.app.core.protocol.StatusData>(text)
        assertEquals(0, data.windowsPending)
        assertFalse(data.brightnessPending)
    }

    // ============ V1.1.0 跨端语义一致性（audit-round3 收尾）============

    @Test
    fun desktop_partialRestoreWithPending_reportsPartialAndKeepsRetryHint() {
        // 新协议：部分恢复走 200 + outcome=partial_success + pending，不再被 HTTP 500 抹平
        val data = DesktopData(
            action = "restore", success = false, desktopVisible = false,
            outcome = "partial_success", pending = 2, message = "2 个窗口未能恢复",
        )
        val r = OperationOutcome.interpret("已恢复窗口", data)
        assertEquals(Verdict.PARTIAL, r.verdict)
        assertTrue(r.ok)
        assertTrue("文案应体现待恢复数量与可重试: ${r.message}",
            r.message.contains("2 个") && r.message.contains("可再次执行"))
    }

    @Test
    fun brightness_unverified_isNotConfirmedSuccess() {
        // B-02：已下发但读回失败 → 不得呈现为已确认成功
        val data = BrightnessData(
            results = listOf(
                BrightnessResult("A", "显示器A", success = true, verified = true),
                BrightnessResult("B", "显示器B", success = true, verified = false, message = "读回失败"),
            ),
            outcome = "partial_success",
        )
        val r = OperationOutcome.interpret("已调至最低亮度", data)
        assertEquals(Verdict.PARTIAL, r.verdict)
        assertTrue("应说明未确认: "+r.message, r.message.contains("未"))
        assertTrue("应点名显示器B: "+r.message, r.message.contains("显示器B"))
    }

    @Test
    fun privacyEnter_notFullyHidden_reportsPartial() {
        val data = PrivacyEnterData(
            state = "active", brightnessSaved = true, desktopShown = true,
            results = listOf(BrightnessResult("A", "显示器A", success = true, verified = true)),
            outcome = "success", desktopFullyHidden = false,
        )
        val r = OperationOutcome.interpret("隐私模式已开启", data)
        assertEquals(Verdict.PARTIAL, r.verdict)
        assertTrue("应说明窗口未全部隐藏: "+r.message, r.message.contains("仍有窗口未被隐藏"))
    }

    @Test
    fun privacyExit_windowsPending_reportsPartialWithCount() {
        val data = PrivacyExitData(
            state = "idle", brightnessRestored = true, windowsRestored = true,
            results = emptyList(), outcome = "success", windowsPending = 3,
        )
        val r = OperationOutcome.interpret("已恢复现场", data)
        assertEquals(Verdict.PARTIAL, r.verdict)
        assertTrue("应说明仍有 3 个窗口: "+r.message, r.message.contains("3 个窗口仍待恢复"))
    }

    // ============ 批量聚合（多设备 / 恢复现场共用）============

    private fun exec(v: Verdict, m: String = v.name) = ExecResult(v, m)

    @Test
    fun aggregate_allSuccess_isSuccess() {
        val r = OperationOutcome.aggregate(
            listOf(exec(Verdict.SUCCESS), exec(Verdict.SUCCESS)), "全部完成", "未完成：",
        )
        assertEquals(Verdict.SUCCESS, r.verdict)
    }

    @Test
    fun aggregate_allNoOp_isNoOp() {
        val r = OperationOutcome.aggregate(
            listOf(exec(Verdict.NO_OP), exec(Verdict.NO_OP)), "全部完成", "未完成：",
        )
        assertEquals(Verdict.NO_OP, r.verdict)
    }

    @Test
    fun aggregate_allFailed_isFailed() {
        val r = OperationOutcome.aggregate(
            listOf(exec(Verdict.FAILED, "A失败"), exec(Verdict.FAILED, "B失败")), "全部完成", "未完成：",
        )
        assertEquals(Verdict.FAILED, r.verdict)
        assertTrue(r.message.contains("A失败") && r.message.contains("B失败"))
    }

    @Test
    fun aggregate_mixedSuccessAndFailure_isPartial_notSuccess() {
        // 规格 §7：任一台成功不得把整批显示为全部成功
        val r = OperationOutcome.aggregate(
            listOf(exec(Verdict.SUCCESS), exec(Verdict.PARTIAL), exec(Verdict.FAILED)),
            "全部完成", "部分未完成：",
        )
        assertEquals(Verdict.PARTIAL, r.verdict)
        assertTrue(r.message.startsWith("部分未完成："))
        assertTrue(r.message.contains("FAILED") || r.message.contains("PARTIAL"))
    }

    @Test
    fun aggregate_empty_isNoOp() {
        assertEquals(Verdict.NO_OP, OperationOutcome.aggregate(emptyList(), "全部完成", "未完成：").verdict)
    }

    // ============ 系统音量（v1.2.0）============

    private fun audio(
        available: Boolean = true,
        success: Boolean = true,
        verified: Boolean = true,
        volume: Int? = 65,
        muted: Boolean? = false,
        outcome: String? = "success",
        message: String? = null,
    ) = AudioData(
        action = "set", endpointId = "ep-1", endpointName = "扬声器",
        available = available, success = success, verified = verified,
        volume = volume, muted = muted, outcome = outcome, message = message,
    )

    @Test
    fun audio_unavailable_isFailedWithReason() {
        val (ok, msg) = OperationOutcome.interpret(
            "已静音",
            audio(available = false, success = false, volume = null, muted = null,
                outcome = "failed", message = "未检测到可用的音频输出设备"),
        )
        assertFalse(ok)
        assertEquals(Verdict.FAILED, OperationOutcome.interpret("已静音", audio(
            available = false, success = false, volume = null, muted = null, outcome = "failed",
        )).verdict)
        assertTrue(msg.contains("未检测到"))
    }

    @Test
    fun audio_unverified_isPartial_notSuccess() {
        val r = OperationOutcome.interpret(
            "已设置音量",
            audio(verified = false, volume = null, outcome = "partial_success",
                message = "已下发但未能读回确认（不报告为已确认成功）"),
        )
        assertEquals(Verdict.PARTIAL, r.verdict)
        assertTrue(r.message.contains("未能读回确认"))
    }

    @Test
    fun audio_noOp_reportsNoOp() {
        val r = OperationOutcome.interpret("已静音", audio(outcome = "no_op"))
        assertEquals(Verdict.NO_OP, r.verdict)
        assertTrue(r.ok)
    }

    @Test
    fun audio_muted_success_keepsRealVolume() {
        val r = OperationOutcome.interpret("已静音", audio(volume = 70, muted = true, outcome = "success"))
        assertEquals(Verdict.SUCCESS, r.verdict)
        assertTrue(r.ok)
    }

    @Test
    fun audio_failed_isFailed() {
        val r = OperationOutcome.interpret(
            "已设置音量",
            audio(success = false, volume = null, muted = null, outcome = "failed",
                message = "系统拒绝设置音量"),
        )
        assertEquals(Verdict.FAILED, r.verdict)
        assertTrue(r.message.contains("系统拒绝"))
    }

    @Test
    fun privacyEnter_audioFailure_isPartialButPrivacyStillActive() {
        val data = PrivacyEnterData(
            state = "active",
            brightnessSaved = true,
            desktopShown = true,
            desktopFullyHidden = true,
            results = listOf(r("A", "显示器A", true)),
            partialFailure = true,
            outcome = "partial_success",
            audio = audio(available = false, success = false, volume = null, muted = null,
                outcome = "failed", message = "当前音频端点不可用，隐私模式未能静音"),
        )
        val res = OperationOutcome.interpret(null, data)
        assertEquals(Verdict.PARTIAL, res.verdict)
        assertTrue(res.message.contains("隐私模式已开启"))
        assertTrue(res.message.contains("系统音频静音失败"))
    }

    @Test
    fun privacyExit_audioFailure_isPartialAndRetryable() {
        val data = PrivacyExitData(
            state = "idle",
            brightnessRestored = true,
            windowsRestored = true,
            results = emptyList(),
            partialFailure = true,
            outcome = "partial_success",
            windowsPending = 0,
            audio = audio(success = false, verified = false, volume = null, muted = null,
                outcome = "failed", message = "原始音量恢复失败（记录已保留）"),
        )
        val res = OperationOutcome.interpret(null, data)
        assertEquals(Verdict.PARTIAL, res.verdict)
        assertTrue(res.message.contains("系统音频未恢复"))
    }
}
