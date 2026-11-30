package com.desktap.app.control

import com.desktap.app.core.protocol.AudioData
import com.desktap.app.core.protocol.BrightnessData
import com.desktap.app.core.protocol.BrightnessResult
import com.desktap.app.core.protocol.DesktopData
import com.desktap.app.core.protocol.PrivacyEnterData
import com.desktap.app.core.protocol.PrivacyExitData

/**
 * 统一操作结论（I-05：异常不得伪装成功）。
 * 服务端返回 HTTP 200 只代表请求被正常处理，业务结论必须逐项检查
 * outcome / results / verified / state / windowsRestored。
 */
enum class Verdict {
    /** 全部目标真实完成且已确认 */
    SUCCESS,

    /** 部分完成（含「已下发但未读回确认」）——可继续重试，绝不呈现为全部成功 */
    PARTIAL,

    /** 未完成，需重试或排查 */
    FAILED,

    /** 幂等空操作：目标状态本就满足 */
    NO_OP,
    ;

    /** 兼容既有 (ok, message) 解构语义：仅 FAILED 视为不 ok */
    val ok: Boolean get() = this != FAILED
}

/**
 * 指令解释结果。支持 `val (ok, message) = ...` 解构（ok = 非硬失败）。
 * 多设备批量聚合按 [verdict] 逐台汇总，绝不用「任一台成功」冒充整体成功。
 */
class ExecResult(val verdict: Verdict, val message: String) {
    val ok: Boolean get() = verdict.ok

    operator fun component1(): Boolean = ok
    operator fun component2(): String = message

    companion object {
        fun of(verdict: Verdict, message: String) = ExecResult(verdict, message)
    }
}

/**
 * 操作结果解释器（纯函数、无 Android 依赖，可 JVM 单测覆盖全部成功/部分成功/失败/空操作场景）。
 */
object OperationOutcome {

    /** 解释任意指令结果 */
    fun interpret(okMessage: String?, result: Any?): ExecResult {
        return when (result) {
            is DesktopData -> desktop(okMessage, result)
            is BrightnessData -> brightness(okMessage, result)
            is AudioData -> audio(okMessage, result)
            is PrivacyEnterData -> privacyEnter(okMessage, result)
            is PrivacyExitData -> privacyExit(okMessage, result)
            else -> ExecResult(Verdict.SUCCESS, okMessage ?: "操作成功")
        }
    }

    private fun desktop(okMessage: String?, d: DesktopData): ExecResult {
        if (!d.success && d.outcome != "partial_success") {
            return ExecResult(Verdict.FAILED, d.message ?: "${actionLabel(d.action)}失败（电脑端执行未成功）")
        }
        return when (d.outcome) {
            "no_op" -> ExecResult(Verdict.NO_OP, noOpLabel(d.action))
            "partial_success" -> ExecResult(
                Verdict.PARTIAL,
                "${actionLabel(d.action)}部分完成：${d.pending?.let { "仍有 $it 个" } ?: "部分"}" +
                    "窗口未能最小化/还原，记录已保留可再次执行",
            )

            "failed" -> ExecResult(Verdict.FAILED, d.message ?: "${actionLabel(d.action)}失败")
            else -> ExecResult(Verdict.SUCCESS, okMessage ?: "操作成功")
        }
    }

    private fun brightness(okMessage: String?, b: BrightnessData): ExecResult {
        val failures = b.results.filter { !it.success }
        val unverified = b.results.filter { it.success && !it.verified }
        return when {
            b.outcome == "no_op" || (b.results.isEmpty() && b.outcome == null) ->
                ExecResult(Verdict.NO_OP, noOpLabel("brightness"))

            b.outcome == "failed" || (failures.size == b.results.size && b.results.isNotEmpty()) ->
                ExecResult(Verdict.FAILED, failureDetail("亮度调节失败", failures))

            // 未确认项必须与失败项一起进入 PARTIAL，不得展示为纯成功文案（B-02）
            failures.isNotEmpty() || unverified.isNotEmpty() || b.outcome == "partial_success" -> {
                val parts = buildList {
                    if (failures.isNotEmpty()) {
                        add("部分显示器调节失败：" + failureDetail("失败原因", failures).substringAfter("："))
                    }
                    if (unverified.isNotEmpty()) {
                        add("${unverified.size} 台已下发但未能读回确认：" +
                            unverified.joinToString("、") { it.name.ifEmpty { it.id } })
                    }
                }
                ExecResult(Verdict.PARTIAL, parts.joinToString("；"))
            }

            else -> {
                // 兼容旧服务端（无 outcome 字段）：存在失败项即部分
                if (failures.isNotEmpty()) {
                    ExecResult(Verdict.PARTIAL, "部分显示器调节失败：" +
                        failureDetail("失败原因", failures).substringAfter("："))
                } else {
                    ExecResult(Verdict.SUCCESS, okMessage ?: "操作成功")
                }
            }
        }
    }

    /**
     * 系统音量（v1.2.0）：区分「不可用 / 硬失败 / 未确认 / 空操作 / 成功」。
     * 静音与音量是独立状态；静音成功不代表音量显示为 0。
     */
    private fun audio(okMessage: String?, a: AudioData): ExecResult {
        if (!a.available) {
            return ExecResult(Verdict.FAILED, a.message ?: "电脑端未检测到可用的音频输出设备")
        }
        if (!a.success) {
            return ExecResult(Verdict.FAILED, a.message ?: "音量操作失败")
        }
        return when {
            a.outcome == "no_op" -> ExecResult(Verdict.NO_OP, a.message ?: noOpLabel("audio"))
            a.outcome == "partial_success" || !a.verified -> ExecResult(
                Verdict.PARTIAL,
                a.message ?: "已下发但未能读回确认（记录已保留，可重试）",
            )
            else -> ExecResult(Verdict.SUCCESS, okMessage ?: "已设置系统音量")
        }
    }

    private fun privacyEnter(okMessage: String?, e: PrivacyEnterData): ExecResult {
        // enter 未达到 active = 关键目标未实现（服务端此时直接返回失败信封，
        // 此分支兜底处理旧服务端 200 + state=idle 的响应）
        if (e.state != "active") {
            val reason = e.results.firstOrNull { !it.success }?.message
            return ExecResult(Verdict.FAILED, reason?.let { "隐私模式未能开启：$it" }
                ?: "隐私模式未能开启（显示桌面或亮度调节失败）")
        }
        val failures = e.results.filter { !it.success }
        val unverified = e.results.filter { it.success && !it.verified }
        val audio = e.audio
        val audioFailed = audio != null && (!audio.available || !audio.success)
        val audioUnverified = audio != null && audio.success && !audio.verified
        return when {
            e.outcome == "failed" || (failures.size == e.results.size && e.results.isNotEmpty()) ->
                ExecResult(Verdict.FAILED, "隐私模式未完全生效：全部显示器调暗失败。" +
                    failureDetail("失败原因", failures))

            failures.isNotEmpty() || unverified.isNotEmpty() || e.outcome == "partial_success" ||
                e.desktopFullyHidden == false || audioFailed || audioUnverified -> {
                val parts = buildList {
                    if (failures.isNotEmpty()) {
                        add("部分显示器未能调暗：" + failureDetail("失败原因", failures).substringAfter("："))
                    }
                    if (unverified.isNotEmpty()) {
                        add("${unverified.size} 台调暗未读回确认")
                    }
                    if (e.desktopFullyHidden == false) {
                        add("仍有窗口未被隐藏（桌面未完全遮蔽）")
                    }
                    if (audioFailed) add("系统音频静音失败：" + (audio?.message ?: "未确认"))
                    if (audioUnverified) add("系统音频已静音但未读回确认")
                }
                ExecResult(Verdict.PARTIAL, "隐私模式已开启，但" + parts.joinToString("；"))
            }

            else -> ExecResult(Verdict.SUCCESS, okMessage ?: "隐私模式已开启")
        }
    }

    private fun privacyExit(okMessage: String?, e: PrivacyExitData): ExecResult {
        val failures = e.results.filter { !it.success }
        val unverified = e.results.filter { it.success && !it.verified }
        val pendingWindows = e.windowsPending ?: 0
        val audio = e.audio
        val audioFailed = audio != null && (!audio.available || !audio.success)
        val audioUnverified = audio != null && audio.success && !audio.verified
        return when {
            // I-06：窗口/亮度未恢复必须如实提示并引导重试，不得虚报「已恢复现场」
            e.outcome == "failed" -> ExecResult(Verdict.FAILED, "恢复未完成：" +
                failureDetail("失败原因", failures.ifEmpty {
                    listOf(BrightnessResult("", "", false, message = audio?.message ?: "窗口未能恢复，记录已保留可重试"))
                }))

            !e.windowsRestored || e.outcome == "partial_success" ||
                failures.isNotEmpty() || unverified.isNotEmpty() || pendingWindows > 0 ||
                audioFailed || audioUnverified -> {
                val parts = buildList {
                    if (failures.isNotEmpty()) add(failureDetail("失败项", failures).substringAfter("："))
                    if (unverified.isNotEmpty()) add("${unverified.size} 台恢复未读回确认")
                    if (pendingWindows > 0) add("$pendingWindows 个窗口仍待恢复")
                    else if (!e.windowsRestored) add("窗口未能全部恢复")
                    if (audioFailed) add("系统音频未恢复：" + (audio?.message ?: "未确认"))
                    if (audioUnverified) add("系统音频恢复未读回确认")
                }
                ExecResult(
                    Verdict.PARTIAL,
                    "部分恢复未完成（窗口/亮度记录已保留，可通过「恢复现场」重试）：" +
                        parts.joinToString("；").ifEmpty { "详见电脑端日志" },
                )
            }

            else -> ExecResult(Verdict.SUCCESS, okMessage ?: "已恢复现场")
        }
    }

    /**
     * 子任务结论聚合。
     * 语义（跨端一致，多设备批量与「恢复现场」共用）：
     *   全部 NO_OP → NO_OP；全部 SUCCESS → SUCCESS；全部 FAILED → FAILED；
     *   其余任何混合（含成功+失败、成功+部分、部分+跳过）→ PARTIAL。
     * 绝不用「任一台成功」冒充整体成功。
     */
    fun aggregate(results: List<ExecResult>, okMessage: String, detailPrefix: String): ExecResult {
        if (results.isEmpty()) return ExecResult(Verdict.NO_OP, "没有可执行的目标")
        val notOk = results.filter { it.verdict == Verdict.FAILED || it.verdict == Verdict.PARTIAL }
        return when {
            results.all { it.verdict == Verdict.NO_OP } -> ExecResult(Verdict.NO_OP, okMessage)
            results.all { it.verdict == Verdict.SUCCESS } -> ExecResult(Verdict.SUCCESS, okMessage)
            results.all { it.verdict == Verdict.FAILED } ->
                ExecResult(Verdict.FAILED, "$detailPrefix" + notOk.joinToString("；") { it.message }.take(400))

            else -> ExecResult(
                Verdict.PARTIAL,
                "$detailPrefix" + notOk.joinToString("；") { it.message }.take(400),
            )
        }
    }

    private fun failureDetail(prefix: String, failures: List<BrightnessResult>): String {
        if (failures.isEmpty()) return "$prefix：无"
        val first = failures.first()
        return "$prefix ${failures.size} 项 — ${first.name.ifEmpty { first.id }}: ${first.message ?: "未知原因"}" +
            (if (failures.size > 1) " 等" else "")
    }

    private fun actionLabel(action: String) = when (action) {
        "show" -> "显示桌面"
        "restore" -> "恢复窗口"
        "toggle" -> "切换桌面"
        else -> "桌面操作"
    }

    private fun noOpLabel(action: String) = when (action) {
        "show" -> "桌面已处于显示状态（无可最小化窗口）"
        "restore" -> "没有待恢复的窗口"
        "brightness" -> "无需操作（目标状态已满足）"
        "audio" -> "无需操作（目标状态已满足）"
        else -> "无需操作"
    }
}
