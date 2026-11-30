package com.desktap.app.control

import com.desktap.app.core.protocol.AudioInfo
import com.desktap.app.core.protocol.StatusData
import com.desktap.app.core.store.PairedPc
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withTimeout
import java.util.Collections
import java.util.concurrent.ConcurrentHashMap

/**
 * 单台电脑的在线/授权状态。
 * 语义必须区分（产品要求：离线 ≠ 未授权 ≠ 证书异常），否则用户不知道该重试还是该重新配对。
 */
enum class DeviceLink {
    /** 尚未探测 */
    UNKNOWN,

    /** 连接并认证成功 */
    ONLINE,

    /** 网络不可达 / 超时 */
    OFFLINE,

    /** 可达但凭据被撤销或失效（重试无用，需重新配对） */
    UNAUTHORIZED,

    /** 可达但证书指纹与已记录不一致（中间人或电脑端证书重装） */
    CERT_ERROR,
    ;

    /** 能否建立会话（证书异常/未授权都是「能连上但用不了」） */
    val reachable: Boolean get() = this == ONLINE || this == UNAUTHORIZED || this == CERT_ERROR
}

/** 一台电脑的运行时状态（按 pcId 隔离，绝不跨设备共享） */
data class DeviceRuntime(
    val link: DeviceLink = DeviceLink.UNKNOWN,
    val status: StatusData? = null,
    val lastProbeAt: Long = 0,
    val lastError: String? = null,
    val busy: Boolean = false,
) {
    val privacyActive: Boolean get() = status?.privacy?.state == "active"
    val windowsPending: Int get() = status?.windowsPending ?: 0
    val brightnessPending: Boolean get() = status?.brightnessPending == true
    val audioPending: Boolean get() = status?.audioPending == true
    val audio: AudioInfo? get() = status?.audio
    val audioUnsupported: Boolean get() = status != null && status.audio == null
    val hasPending: Boolean get() = windowsPending > 0 || brightnessPending || audioPending
}

/** 批量指令种类（白名单，与协议一致；不含任何远程命令执行能力） */
enum class BatchCommand(val key: String, val label: String, val okMessage: String) {
    SHOW_DESKTOP("show", "显示桌面", "已显示桌面"),
    RESTORE_WINDOWS("restore-windows", "恢复窗口", "已恢复窗口"),
    MIN_BRIGHTNESS("min-brightness", "最低亮度", "已调至最低亮度"),
    RESTORE_BRIGHTNESS("restore-brightness", "恢复亮度", "已恢复原始亮度"),
    PRIVACY_ENTER("privacy-enter", "进入隐私模式", "隐私模式已开启"),
    PRIVACY_EXIT("privacy-exit", "退出隐私模式", "已退出隐私模式"),
    RESTORE_SCENE("restore-scene", "恢复现场", "已恢复现场"),

    // v1.2.0 系统音量（显式目标状态，不使用 toggle）
    SET_VOLUME("set-volume", "设置音量", "已设置音量"),
    MUTE("audio-mute", "静音", "已静音"),
    UNMUTE("audio-unmute", "取消静音", "已取消静音"),
    MIN_VOLUME("min-volume", "最低音量", "已调至最低音量"),
    RESTORE_VOLUME("restore-volume", "恢复音量", "已恢复原始音量"),
    ;

    val isAudio: Boolean get() = this == SET_VOLUME || this == MUTE || this == UNMUTE ||
        this == MIN_VOLUME || this == RESTORE_VOLUME
}

/** 单台设备的执行结论 */
enum class DeviceExecState {
    SUCCESS, PARTIAL_SUCCESS, FAILED, NO_OP,

    /** 已知离线：未发起请求直接跳过，不阻塞其他设备 */
    SKIPPED_OFFLINE,

    /** 电脑端版本不支持该指令（如旧 Agent 无音量控制）：明确标记并跳过，不发送无效请求 */
    SKIPPED_UNSUPPORTED,

    /** 并发保护（同批同指令仍在执行）或目标已不在本批集合中 */
    NOT_ATTEMPTED,
    ;

    val countsAsDone: Boolean get() = this == SUCCESS || this == NO_OP
}

/** 批量结果 → 反馈条语义 */
fun BatchOutcome.toFeedback(): Feedback = Feedback(summary(), when (verdict) {
    Verdict.SUCCESS -> Feedback.Kind.OK
    Verdict.PARTIAL -> Feedback.Kind.WARN
    Verdict.FAILED -> Feedback.Kind.ERROR
    Verdict.NO_OP -> Feedback.Kind.INFO
})

data class DeviceOutcome(
    val pcId: String,
    val name: String,
    val state: DeviceExecState,
    val detail: String,
)

/**
 * 一次批量操作的完整结果。
 * [targets] 是本次操作**开始时固定的目标设备集合**，执行期间用户切换选择不影响本批结果。
 */
data class BatchOutcome(
    val id: Long,
    val command: BatchCommand,
    val targets: List<String>,
    val outcomes: List<DeviceOutcome>,
    /** v1.2.0：设置统一音量时的目标值（用于结果文案与定向重试） */
    val volume: Int? = null,
    val finishedAt: Long = System.currentTimeMillis(),
) {
    /**
     * 聚合语义（规格 §7）：
     *   全部成功 → SUCCESS；全部空操作 → NO_OP；全部失败/跳过 → FAILED；
     *   其余任何混合（含成功 + 离线跳过）→ PARTIAL_SUCCESS。
     * 绝不用「任一台成功」冒充整体全部成功。
     */
    val verdict: Verdict
        get() {
            if (outcomes.isEmpty()) return Verdict.NO_OP
            val states = outcomes.map { it.state }
            return when {
                states.all { it == DeviceExecState.SUCCESS } -> Verdict.SUCCESS
                states.all { it == DeviceExecState.NO_OP } -> Verdict.NO_OP
                states.all {
                    it == DeviceExecState.FAILED || it == DeviceExecState.SKIPPED_OFFLINE ||
                        it == DeviceExecState.SKIPPED_UNSUPPORTED || it == DeviceExecState.NOT_ATTEMPTED
                } -> Verdict.FAILED

                else -> Verdict.PARTIAL
            }
        }

    /**
     * 需要定向重试的设备：失败、部分完成（AND-07：音频未确认必须可直接重试）、
     * 离线跳过、未执行。不支持的设备升级电脑端后重试同样有效，一并纳入。
     */
    val retryableIds: List<String>
        get() = outcomes.filter {
            it.state == DeviceExecState.FAILED || it.state == DeviceExecState.PARTIAL_SUCCESS ||
                it.state == DeviceExecState.SKIPPED_OFFLINE || it.state == DeviceExecState.SKIPPED_UNSUPPORTED ||
                it.state == DeviceExecState.NOT_ATTEMPTED
        }.map { it.pcId }

    val skippedOffline: List<DeviceOutcome>
        get() = outcomes.filter { it.state == DeviceExecState.SKIPPED_OFFLINE }

    fun summary(): String {
        val ok = outcomes.count { it.state.countsAsDone }
        val partial = outcomes.count { it.state == DeviceExecState.PARTIAL_SUCCESS }
        val failed = outcomes.count { it.state == DeviceExecState.FAILED }
        val skipped = outcomes.count { it.state == DeviceExecState.SKIPPED_OFFLINE }
        val unsupported = outcomes.count { it.state == DeviceExecState.SKIPPED_UNSUPPORTED }
        return buildString {
            append(command.label)
            if (command == BatchCommand.SET_VOLUME && volume != null) append(" $volume%")
            append("：共 ${outcomes.size} 台")
            if (ok > 0) append("，成功 $ok")
            if (partial > 0) append("，部分完成 $partial")
            if (failed > 0) append("，失败 $failed")
            if (skipped > 0) append("，离线跳过 $skipped")
            if (unsupported > 0) append("，不支持跳过 $unsupported")
        }
    }

    fun detailFor(pcId: String): DeviceOutcome? = outcomes.firstOrNull { it.pcId == pcId }
}

/**
 * 多设备指令调度。
 *
 * 约束（规格 §6）：
 *  - 不同电脑**并行**执行，全局并发上限 [maxParallel]，设备数增长不会线性增加线程；
 *  - 同一电脑的指令**串行**（per-pc Mutex），避免亮度/窗口/隐私互相踩踏；
 *  - 每台电脑独立超时；单台失败/超时不影响其他台；
 *  - 已知离线或探活失败的设备立即跳过，绝不长时间阻塞整批；
 *  - 同一指令 + 同一目标集合重复点击时被拒绝（防任务堆积）；
 *  - 目标集合在进入批次时快照固定。
 *
 * 纯调度逻辑、无 Android 依赖：探活与执行通过参数注入，可由 JVM 单测完整覆盖。
 */
class BatchScheduler(
    private val maxParallel: Int = DEFAULT_PARALLEL,
    private val commandTimeoutMs: Long = DEFAULT_COMMAND_TIMEOUT_MS,
) {
    private val perPcLocks = ConcurrentHashMap<String, Mutex>()
    private val inFlight: MutableSet<String> = Collections.synchronizedSet(mutableSetOf())
    private val sequence = java.util.concurrent.atomic.AtomicLong(0)

    fun isInFlight(command: BatchCommand, targets: List<String>): Boolean =
        inFlight.contains(keyOf(command, targets))

    /**
     * 执行一批指令。
     *
     * @param precheck 执行前检查：返回非 null 表示该设备本轮**不执行**并直接采用该结论。
     *                 用于区分「离线跳过」「证书异常」「未授权」等不同原因（不得一概而论）。
     * @param execute  对单台电脑执行该指令并给出结论（调用方负责 per-device 认证）
     */
    suspend fun run(
        command: BatchCommand,
        targets: List<PairedPc>,
        precheck: suspend (PairedPc) -> DeviceOutcome? = { null },
        execute: suspend (PairedPc) -> ExecResult,
    ): BatchOutcome {
        // 目标集合快照固定（按 pcId 去重，保持调用方给出的顺序）
        val devices = targets.distinctBy { it.pcId }
        val snapshot = devices.map { it.pcId }
        val key = keyOf(command, snapshot)
        // 防连点：同一指令 + 同一目标集合仍在执行时，不重复下发
        if (!inFlight.add(key)) {
            return BatchOutcome(
                sequence.incrementAndGet(), command, snapshot,
                devices.map {
                    DeviceOutcome(it.pcId, it.displayName, DeviceExecState.NOT_ATTEMPTED, "上一条同指令仍在执行中，未重复下发")
                },
            )
        }
        return try {
            val outcomes = dispatch(devices, command, snapshot, precheck, execute)
            BatchOutcome(sequence.incrementAndGet(), command, snapshot, outcomes)
        } finally {
            inFlight.remove(key)
        }
    }

    private suspend fun dispatch(
        devices: List<PairedPc>,
        command: BatchCommand,
        snapshot: List<String>,
        precheck: suspend (PairedPc) -> DeviceOutcome?,
        execute: suspend (PairedPc) -> ExecResult,
    ): List<DeviceOutcome> = coroutineScope {
        val gate = Semaphore(maxParallel)
        devices.map { pc ->
            async(Dispatchers.IO) {
                gate.withPermit { outcomeFor(pc, snapshot, precheck, execute) }
            }
        }.awaitAll()
    }

    private suspend fun outcomeFor(
        pc: PairedPc,
        snapshot: List<String>,
        precheck: suspend (PairedPc) -> DeviceOutcome?,
        execute: suspend (PairedPc) -> ExecResult,
    ): DeviceOutcome {
        val name = pc.displayName
        if (!snapshot.contains(pc.pcId)) {
            return DeviceOutcome(pc.pcId, name, DeviceExecState.NOT_ATTEMPTED, "目标已不在本次批量集合中")
        }
        // 前置检查命中即跳过：不排队等待电脑上线后自动执行（现场状态类指令的安全底线）
        precheck(pc)?.let { return it }
        return try {
            perPcLocks.getOrPut(pc.pcId) { Mutex() }.withLock {
                val r = withTimeout(commandTimeoutMs) { execute(pc) }
                DeviceOutcome(pc.pcId, name, r.verdict.toDeviceState(), r.message)
            }
        } catch (e: kotlinx.coroutines.TimeoutCancellationException) {
            DeviceOutcome(pc.pcId, name, DeviceExecState.FAILED, "电脑响应超时（${commandTimeoutMs / 1000}s）")
        } catch (e: Exception) {
            DeviceOutcome(pc.pcId, name, DeviceExecState.FAILED, e.message ?: "执行失败")
        }
    }

    private fun Verdict.toDeviceState(): DeviceExecState = when (this) {
        Verdict.SUCCESS -> DeviceExecState.SUCCESS
        Verdict.PARTIAL -> DeviceExecState.PARTIAL_SUCCESS
        Verdict.NO_OP -> DeviceExecState.NO_OP
        Verdict.FAILED -> DeviceExecState.FAILED
    }

    private fun keyOf(command: BatchCommand, targets: List<String>) =
        command.key + "|" + targets.sorted().joinToString(",")

    companion object {
        /** 并发上限：日常 1–5 台在线控制足够，且设备数增长时不会造成线程堆积 */
        const val DEFAULT_PARALLEL = 4
        const val DEFAULT_COMMAND_TIMEOUT_MS = 12_000L
    }
}
