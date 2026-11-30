package com.desktap.app.control

import com.desktap.app.core.net.PcClient
import com.desktap.app.core.net.PcException
import com.desktap.app.core.net.PcNetworkException
import com.desktap.app.core.protocol.AudioInfo
import com.desktap.app.core.protocol.PairQr
import com.desktap.app.core.protocol.StatusData
import com.desktap.app.core.store.DeviceRepository
import com.desktap.app.core.store.PairedPc
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withTimeout
import java.util.concurrent.ConcurrentHashMap

/** 控制模式：单电脑 / 多选 / 全部电脑（规格 §5） */
enum class TargetMode(val label: String) { SINGLE("单台"), MULTI("多选"), ALL("全部") }

/** 操作反馈 */
data class Feedback(
    val message: String,
    val kind: Kind,
    val at: Long = System.currentTimeMillis(),
    /** 瞬时连接错误（设备恢复在线后可自动清除）；业务结果反馈绝不因设备在线而被抹掉 */
    val transientConnection: Boolean = false,
) {
    enum class Kind { OK, WARN, ERROR, INFO }
}

/** 结论 → 反馈条语义（PARTIAL 用琥珀色：既不是成功也不是失败） */
internal fun ExecResult.toFeedback(): Feedback = when (verdict) {
    Verdict.SUCCESS, Verdict.NO_OP -> Feedback(message, Feedback.Kind.OK)
    Verdict.PARTIAL -> Feedback(message, Feedback.Kind.WARN)
    Verdict.FAILED -> Feedback(message, Feedback.Kind.ERROR)
}

data class ControlState(
    val devices: List<PairedPc> = emptyList(),
    val runtime: Map<String, DeviceRuntime> = emptyMap(),
    val mode: TargetMode = TargetMode.SINGLE,
    val selected: Set<String> = emptySet(),
    val defaultId: String? = null,
    val batch: BatchOutcome? = null,
    val batchRunning: Boolean = false,
    val busy: Boolean = false,
    val feedback: Feedback? = null,
) {
    val onlineCount: Int get() = devices.count { runtime[it.pcId]?.link == DeviceLink.ONLINE }

    /** 只有一台电脑时保持原有轻量体验：不强迫用户先做选择（规格 §9） */
    val singlePcFlow: Boolean get() = devices.size <= 1

    /** 本次控制目标（按模式解析；单选模式回退默认电脑） */
    val activeTargets: List<String>
        get() = when (mode) {
            TargetMode.ALL -> devices.map { it.pcId }
            TargetMode.MULTI -> selected.filter { id -> devices.any { it.pcId == id } }
            TargetMode.SINGLE -> listOfNotNull(
                selected.firstOrNull { id -> devices.any { it.pcId == id } } ?: defaultId
                ?: devices.firstOrNull()?.pcId,
            )
        }

    fun targetPcs(): List<PairedPc> = activeTargets.mapNotNull { id -> devices.firstOrNull { it.pcId == id } }

    fun pendingRestore(): List<PairedPc> = devices.filter {
        it.lastKnown.hasPending || (runtime[it.pcId]?.hasPending == true)
    }
}

/**
 * 控制中心（V1.1.0 多电脑）。
 *
 * 隔离原则（规格 §8）：
 *  - 一切状态以 **pcId 为键**：客户端实例、TLS pin、apiKey、在线状态、执行结果、缓存；
 *  - 不存在「当前唯一电脑」这种全局可变量，因此不存在跨电脑凭据串用；
 *  - 主机名相同、端口相同、甚至先后拿到同一个 IP，都不会让两台电脑共用凭据——
 *    身份永远是电脑端的 machineId；
 *  - 某台电脑证书校验失败只影响它自己的 runtime，其他电脑继续正常工作。
 */
class ControlCenter(
    private val repo: DeviceRepository,
) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val scheduler = BatchScheduler()

    /** 按 pcId 缓存客户端：凭据/指纹变化即重建（绝不跨设备复用同一实例） */
    private val clients = ConcurrentHashMap<String, PcClient>()

    /** 客户端代次：pcId → 该设备凭据指纹（host/port/fp/apiKey 密文） */
    private val clientKeys = ConcurrentHashMap<String, String>()

    private val _state = MutableStateFlow(ControlState())
    val state: StateFlow<ControlState> = _state

    // ============ 绑定仓库 ============

    fun bindRepository() {
        scope.launch { repo.devices.collect { syncDevices() } }
        scope.launch { repo.defaultPcId.collect { id ->
            _state.value = _state.value.copy(defaultId = id)
            syncDevices()
        } }
        scope.launch { repo.tileTargets.collect { /* 磁贴目标在磁贴侧按需读取 */ } }
    }

    private fun syncDevices() {
        val list = repo.sortedDevices
        val oldIds = _state.value.devices.map { it.pcId }.toSet()
        val newIds = list.map { it.pcId }.toSet()
        // 设备增删时收敛选中集与运行时状态，避免残留已删除设备的凭据/状态
        val prunedRuntime = _state.value.runtime.filterKeys { it in newIds }
        val prunedSelected = _state.value.selected.filter { it in newIds }.toSet()
        (oldIds - newIds).forEach { pcId ->
            clients.remove(pcId)
            clientKeys.remove(pcId)
        }
        _state.value = _state.value.copy(
            devices = list,
            runtime = prunedRuntime,
            selected = prunedSelected,
            defaultId = repo.defaultPcId.value,
        )
    }

    // ============ 设备客户端（逐台隔离）============

    /**
     * 取（或重建）某台电脑的客户端。
     * key 含 host/port/指纹/密文 apiKey：任一变化即换新实例，
     * 因此重新配对只影响该台电脑，不会波及其他电脑。
     */
    private fun clientFor(pc: PairedPc): PcClient? {
        if (repo.selfDeviceIdSync.isBlank()) return null
        val key = "${pc.host}:${pc.port}:${pc.fingerprint}:${pc.apiKeyEncrypted}"
        val cached = clients[pc.pcId]
        if (cached != null && clientKeys[pc.pcId] == key) return cached
        return runCatching { PcClient.forDevice(pc, repo.selfDeviceIdSync) }
            .getOrNull()
            ?.also {
                clients[pc.pcId] = it
                clientKeys[pc.pcId] = key
            }
    }

    /** 该设备凭据被外部修改（重新配对/改名后）时立即丢弃缓存客户端 */
    private fun invalidateClient(pcId: String) {
        clients.remove(pcId)
        clientKeys.remove(pcId)
    }

    // ============ 加载与探测 ============

    suspend fun ensureLoaded() = repo.awaitLoaded()

    /** 单台短超时探活（批量调度用；不做长时间等待） */
    private suspend fun probeOnce(pc: PairedPc): StatusData? {
        val client = clientFor(pc) ?: return null
        return runCatching { withTimeout(PROBE_TIMEOUT_MS) { client.status() } }.getOrNull()
    }

    /** 兼容既有调用点：默认电脑的真实状态 */
    suspend fun statusNow(): StatusData? {
        repo.awaitLoaded()
        val pc = _state.value.devices.firstOrNull { it.pcId == _state.value.defaultId }
            ?: repo.defaultDevice() ?: return null
        return statusOf(pc)
    }

    private suspend fun statusOf(pc: PairedPc): StatusData? {
        val client = clientFor(pc) ?: return null
        return runCatching { withTimeout(PROBE_TIMEOUT_MS) { client.status() } }.getOrNull()
    }

    /** 刷新单台电脑（写回 runtime + 持久化最近已知状态） */
    fun refreshDevice(pcId: String) {
        val pc = repo.deviceById(pcId) ?: return
        _state.value = patchRuntime(pcId) { it.copy(busy = true) }
        scope.launch {
            val client = clientFor(pc)
            if (client == null) {
                _state.value = patchRuntime(pcId) {
                    it.copy(busy = false, link = DeviceLink.OFFLINE, lastError = "凭据未就绪")
                }
                return@launch
            }
            try {
                val status = withTimeout(PROBE_TIMEOUT_MS) { client.status() }
                val now = System.currentTimeMillis()
                _state.value = patchRuntime(pcId) {
                    it.copy(link = DeviceLink.ONLINE, status = status, lastProbeAt = now, lastError = null)
                }
                persistKnown(pc, status, now)
                // 在线且证书异常恢复后清除旧的错误反馈（N-15 同源要求）
                clearErrorFeedbackIfOnline(pcId)
            } catch (e: Exception) {
                _state.value = patchRuntime(pcId) {
                    it.copy(busy = false, link = linkOf(e), status = null, lastError = feedbackText(e))
                }
            }
        }
    }

    /** 刷新全部已配对电脑（受限并行，避免设备增多时轮询风暴） */
    fun refreshAll() {
        scope.launch {
            repo.awaitLoaded()
            val devices = repo.sortedDevices
            if (devices.isEmpty()) {
                _state.value = _state.value.copy(runtime = emptyMap())
                return@launch
            }
            val gate = Semaphore(REFRESH_PARALLEL)
            devices.map { pc ->
                launch(Dispatchers.IO) {
                    gate.withPermit {
                        _state.value = patchRuntime(pc.pcId) { it.copy(busy = true) }
                        val client = clientFor(pc)
                        if (client == null) {
                            _state.value = patchRuntime(pc.pcId) {
                                it.copy(busy = false, link = DeviceLink.OFFLINE)
                            }
                            return@launch
                        }
                        try {
                            val status = withTimeout(PROBE_TIMEOUT_MS) { client.status() }
                            val now = System.currentTimeMillis()
                            _state.value = patchRuntime(pc.pcId) {
                                it.copy(
                                    link = DeviceLink.ONLINE, status = status,
                                    lastProbeAt = now, lastError = null, busy = false,
                                )
                            }
                            persistKnown(pc, status, now)
                        } catch (e: Exception) {
                            _state.value = patchRuntime(pc.pcId) {
                                it.copy(busy = false, link = linkOf(e), status = null, lastError = feedbackText(e))
                            }
                        }
                    }
                }
            }.forEach { it.join() }
        }
    }

    /**
     * 探测一组电脑的真实音频状态（磁贴高亮/智能静音按钮用）。
     * 只读取并更新这些电脑的 runtime，不改变任何系统状态。
     */
    suspend fun probeAudioStates(pcIds: List<String>): Map<String, AudioInfo?> {
        repo.awaitLoaded()
        val unique = pcIds.distinct()
        return coroutineScope {
            val gate = Semaphore(REFRESH_PARALLEL)
            unique.map { id ->
                async(Dispatchers.IO) {
                    gate.withPermit {
                        val pc = repo.deviceById(id) ?: return@withPermit id to null
                        val client = clientFor(pc) ?: return@withPermit id to null
                        try {
                            val status = withTimeout(PROBE_TIMEOUT_MS) { client.status() }
                            val now = System.currentTimeMillis()
                            _state.value = patchRuntime(id) {
                                it.copy(
                                    link = DeviceLink.ONLINE, status = status,
                                    lastProbeAt = now, lastError = null, busy = false,
                                )
                            }
                            persistKnown(pc, status, now)
                            id to status.audio
                        } catch (e: Exception) {
                            _state.value = patchRuntime(id) {
                                it.copy(
                                    busy = false, link = linkOf(e), status = null,
                                    lastError = feedbackText(e),
                                )
                            }
                            id to null
                        }
                    }
                }
            }.awaitAll().toMap()
        }
    }

    /** 多台电脑静音/音量混合状态（纯函数，可单测）。 */
    fun audioSummaryOf(states: List<AudioInfo?>): AudioSummary = summarizeAudio(states)

    /** 智能静音：目标全部已静音 → 明确取消静音；否则明确静音（绝不盲目 toggle）。 */
    suspend fun smartMuteCommand(pcIds: List<String>): BatchCommand {
        val statesMap = probeAudioStates(pcIds)
        val states = pcIds.map { statesMap[it] }
        return if (summarizeAudio(states).allMuted) BatchCommand.UNMUTE else BatchCommand.MUTE
    }

    /** 兼容既有 UI 入口：刷新默认电脑 */
    fun refresh() {
        val id = _state.value.defaultId ?: repo.defaultPcId.value ?: repo.devices.value.firstOrNull()?.pcId
        if (id == null) {
            _state.value = _state.value.copy(
                runtime = _state.value.runtime.mapValues { DeviceRuntime(DeviceLink.OFFLINE) },
            )
            return
        }
        refreshDevice(id)
    }

    private fun persistKnown(pc: PairedPc, status: StatusData, now: Long) {
        scope.launch {
            repo.recordStatus(pc.pcId) {
                it.copy(
                    lastConnectedAt = now,
                    hostname = status.hostname ?: it.hostname,
                    pcName = status.pcName.ifBlank { it.pcName },
                    protocol = status.protocol,
                    monitorCount = status.monitors.size,
                    capabilities = status.monitors.map { m -> m.brightness.method }.distinct()
                        .filter { it != "none" },
                    lastKnown = com.desktap.app.core.store.DeviceLastKnown(
                        privacy = status.privacy.state,
                        windowsPending = status.windowsPending,
                        brightnessPending = status.brightnessPending,
                        monitorNames = status.monitors.map { m -> m.name },
                        brightness = status.monitors.map { m -> m.brightness.current },
                        audioVolume = status.audio?.volume,
                        audioMuted = status.audio?.muted == true,
                        audioEndpointName = status.audio?.endpointName.orEmpty(),
                        audioPending = status.audioPending,
                        capturedAt = now,
                    ),
                )
            }
        }
    }

    private fun patchRuntime(pcId: String, block: (DeviceRuntime) -> DeviceRuntime): ControlState {
        val current = _state.value.runtime[pcId] ?: DeviceRuntime()
        return _state.value.copy(runtime = _state.value.runtime + (pcId to block(current)))
    }

    private fun clearErrorFeedbackIfOnline(pcId: String) {
        val fb = _state.value.feedback ?: return
        if (fb.kind != Feedback.Kind.ERROR) return
        // 只清除瞬时连接错误；业务失败（如恢复记录异常拒绝）必须保留给用户看到
        if (!fb.transientConnection) return
        // 仅当所有设备都不再处于错误态时才清掉全局错误条
        if (_state.value.runtime.values.none { it.link == DeviceLink.OFFLINE || it.link == DeviceLink.UNAUTHORIZED }) {
            _state.value = _state.value.copy(feedback = null)
        }
    }

    private fun linkOf(e: Exception): DeviceLink = when {
        e is PcNetworkException &&
            (e.message?.contains("证书") == true || e.message?.contains("指纹") == true) -> DeviceLink.CERT_ERROR

        e is PcException && e.code in AUTH_ERROR_CODES -> DeviceLink.UNAUTHORIZED
        else -> DeviceLink.OFFLINE
    }

    // ============ 控制模式与选择 ============

    fun setMode(mode: TargetMode) {
        _state.value = _state.value.copy(mode = mode)
    }

    fun toggleSelect(pcId: String) {
        val cur = _state.value.selected
        val next = if (pcId in cur) cur - pcId else cur + pcId
        _state.value = _state.value.copy(selected = next, mode = TargetMode.MULTI)
    }

    fun selectOnly(pcId: String) {
        _state.value = _state.value.copy(selected = setOf(pcId), mode = TargetMode.SINGLE)
    }

    fun selectAll() {
        _state.value = _state.value.copy(
            selected = _state.value.devices.map { it.pcId }.toSet(), mode = TargetMode.MULTI,
        )
    }

    fun clearSelection() {
        _state.value = _state.value.copy(selected = emptySet(), mode = TargetMode.SINGLE)
    }

    // ============ 批量执行 ============

    /**
     * 对「当前控制目标」执行批量指令。
     * AND-01：目标集合在**点击时同步快照固定**（不进协程后再解析），
     * 执行期间切换选择/默认电脑不影响本批。
     */
    fun runBatch(command: BatchCommand, targetIds: List<String>? = null, volume: Int? = null) {
        val ids = targetIds ?: _state.value.activeTargets
        scope.launch {
            val batch = batchNow(command, ids, volume)
            _state.value = _state.value.copy(batch = batch, batchRunning = false)
            _state.value = _state.value.copy(feedback = batch.toFeedback())
            // 结果刷新：只刷新本批涉及的设备，不做全量轮询
            batch.targets.forEach { refreshDevice(it) }
        }
    }

    /** suspend 版（小组件/磁贴等待真实结果用） */
    suspend fun batchNow(
        command: BatchCommand,
        targetIds: List<String>? = null,
        volume: Int? = null,
    ): BatchOutcome {
        repo.awaitLoaded()
        val ids = targetIds ?: _state.value.activeTargets
        val snapshot = ids.mapNotNull { id -> repo.deviceById(id) ?: _state.value.devices.firstOrNull { it.pcId == id } }
        if (snapshot.isEmpty()) {
            return BatchOutcome(
                -1, command, emptyList(),
                listOf(DeviceOutcome("", "未选择电脑", DeviceExecState.NOT_ATTEMPTED, "请先在设备列表中选择控制目标")),
                volume,
            )
        }
        _state.value = _state.value.copy(batchRunning = true, busy = true)
        return try {
            scheduler.run(
                command = command,
                targets = snapshot,
                // 前置检查：离线 / 未授权 / 证书异常 / 不支持 分开表述，绝不混为「离线跳过」
                precheck = { pc ->
                    val rt = _state.value.runtime[pc.pcId]
                    when (rt?.link) {
                        DeviceLink.ONLINE ->
                            if (command.isAudio && rt.audioUnsupported) skippedUnsupported(pc) else null
                        DeviceLink.OFFLINE -> skipped(pc, DeviceExecState.SKIPPED_OFFLINE,
                            "电脑离线，未执行（不会延后自动执行）")
                        DeviceLink.UNAUTHORIZED -> skipped(pc, DeviceExecState.FAILED,
                            "该电脑已撤销本机授权或凭据失效，请在电脑端重新配对（不影响其他电脑）")
                        DeviceLink.CERT_ERROR -> skipped(pc, DeviceExecState.FAILED,
                            "该电脑证书与已记录指纹不一致，请核对指纹后重新配对（不影响其他电脑）")
                        else -> {
                            val status = probeOnce(pc)
                            when {
                                status == null -> skipped(pc, DeviceExecState.SKIPPED_OFFLINE,
                                    "电脑无响应，已跳过（不会延后自动执行）")
                                command.isAudio && status.audio == null -> skippedUnsupported(pc)
                                else -> null
                            }
                        }
                    }
                },
                execute = { pc -> execOn(pc, command, volume) },
            ).copy(volume = volume)
        } finally {
            _state.value = _state.value.copy(batchRunning = false, busy = false)
        }
    }

    /** 仅重试上一批中失败/被跳过的设备（规格 §6/§7） */
    fun retryFailed() {
        val last = _state.value.batch ?: return
        val ids = last.retryableIds
        if (ids.isEmpty()) return
        runBatch(last.command, ids, last.volume)
    }

    private fun skipped(
        pc: PairedPc,
        state: DeviceExecState,
        reason: String,
    ) = DeviceOutcome(pc.pcId, pc.displayName, state, reason)

    /** AND-03：旧 Agent 不支持音量控制——明确标记并跳过，不发送无效音频请求，不误报离线。 */
    private fun skippedUnsupported(pc: PairedPc) = DeviceOutcome(
        pc.pcId, pc.displayName, DeviceExecState.SKIPPED_UNSUPPORTED,
        "该电脑端版本不支持音量控制，已跳过（升级电脑端后可用，不影响其他电脑）",
    )

    private suspend fun execOn(pc: PairedPc, command: BatchCommand, volume: Int? = null): ExecResult {
        val client = clientFor(pc) ?: return ExecResult(Verdict.FAILED, "凭据未就绪，请重新配对")
        // 新 APP 连接旧 Agent：audio 字段缺失 = 明确不支持，不能把整台电脑标记为离线
        val audioUnsupported = _state.value.runtime[pc.pcId]?.audioUnsupported == true
        if (command.isAudio && audioUnsupported) {
            return ExecResult(Verdict.FAILED, "该电脑端版本不支持音量控制，请升级电脑端（不影响其他电脑）")
        }
        if (command == BatchCommand.SET_VOLUME && volume == null) {
            return ExecResult(Verdict.FAILED, "缺少目标音量")
        }
        return try {
            val result: Any? = withTimeout(schedulerTimeoutMs()) {
                when (command) {
                    BatchCommand.SHOW_DESKTOP -> client.desktop("show")
                    BatchCommand.RESTORE_WINDOWS -> client.desktop("restore")
                    BatchCommand.MIN_BRIGHTNESS -> client.brightnessMinimum()
                    BatchCommand.RESTORE_BRIGHTNESS -> client.brightnessRestore()
                    BatchCommand.PRIVACY_ENTER -> client.privacyEnter()
                    BatchCommand.PRIVACY_EXIT -> client.privacyExit()
                    BatchCommand.RESTORE_SCENE -> restoreSceneOn(client, audioSupported = !audioUnsupported)
                    BatchCommand.SET_VOLUME -> client.audioSet(volume!!)
                    BatchCommand.MUTE -> client.audioMute()
                    BatchCommand.UNMUTE -> client.audioUnmute()
                    BatchCommand.MIN_VOLUME -> client.audioMinimum()
                    BatchCommand.RESTORE_VOLUME -> client.audioRestore()
                }
            }
            if (command == BatchCommand.RESTORE_SCENE && result is ExecResult) {
                result
            } else {
                OperationOutcome.interpret(command.okMessage, result)
            }
        } catch (e: Exception) {
            if (command.isAudio && e is PcException && e.httpStatus == 404) {
                ExecResult(Verdict.FAILED, "该电脑端版本不支持音量控制，请升级电脑端")
            } else {
                ExecResult(Verdict.FAILED, feedbackText(e))
            }
        }
    }

    private fun schedulerTimeoutMs(): Long = BatchScheduler.DEFAULT_COMMAND_TIMEOUT_MS - 1000

    /** 恢复现场（单台）：退出隐私 + 亮度重试 + 窗口重试，并以真实待恢复状态收尾核验 */
    private suspend fun restoreSceneOn(client: PcClient, audioSupported: Boolean = true): ExecResult {
        // 旧 Agent 不支持音量：跳过音频步骤，不发送无效请求，也不把 404 算作恢复失败
        val steps = buildList {
            add(callStep(client) { it.privacyExit() })
            add(callStep(client) { it.brightnessRestore() })
            if (audioSupported) add(callStep(client) { it.audioRestore() })
            add(callStep(client) { it.desktop("restore") })
        }
        val base = OperationOutcome.aggregate(steps, "已恢复现场", "部分恢复未完成（记录已保留可重试）：")
        if (base.verdict == Verdict.FAILED) return base
        val status = runCatching { withTimeout(PROBE_TIMEOUT_MS) { client.status() } }.getOrNull()
            ?: return base
        val windows = status.windowsPending
        val brightness = status.brightnessPending
        val audio = status.audioPending
        return if (windows == 0 && !brightness && !audio) {
            ExecResult(Verdict.SUCCESS, "已恢复现场")
        } else {
            ExecResult(
                Verdict.PARTIAL,
                buildString {
                    append("仍有未恢复项：")
                    if (windows > 0) append("$windows 个窗口")
                    if (brightness) append(if (windows > 0) "、" else "").append("亮度")
                    if (audio) append(if (windows > 0 || brightness) "、" else "").append("系统音量")
                    append("（记录已保留，可再次恢复）")
                },
            )
        }
    }

    private suspend fun callStep(client: PcClient, call: suspend (PcClient) -> Any?): ExecResult = try {
        OperationOutcome.interpret(null, call(client))
    } catch (e: Exception) {
        ExecResult(Verdict.FAILED, feedbackText(e))
    }

    // ============ 单台即时指令（详情页/滑杆用）============

    /**
     * 对指定电脑执行指令并等待真实结果。
     * 单台精确亮度调节只在设备详情页调用（规格 §5：避免跨电脑显示器错误映射）。
     */
    suspend fun execOnDevice(
        pcId: String,
        okMessage: String? = null,
        call: suspend (PcClient) -> Any?,
    ): ExecResult {
        repo.awaitLoaded()
        val pc = repo.deviceById(pcId) ?: return ExecResult(Verdict.FAILED, "设备不存在或已解除配对")
        val client = clientFor(pc) ?: return ExecResult(Verdict.FAILED, "凭据未就绪，请重新配对")
        return try {
            val result = withTimeout(COMMAND_TIMEOUT_MS) { call(client) }
            OperationOutcome.interpret(okMessage, result).also {
                _state.value = _state.value.copy(feedback = it.toFeedback())
            }
        } catch (e: Exception) {
            ExecResult(Verdict.FAILED, feedbackText(e)).also {
                _state.value = _state.value.copy(
                    feedback = it.toFeedback().copy(transientConnection = e is PcNetworkException),
                    runtime = _state.value.runtime + (pcId to (_state.value.runtime[pcId] ?: DeviceRuntime())
                        .copy(link = linkOf(e), lastError = feedbackText(e))),
                )
            }
        } finally {
            refreshDevice(pcId)
        }
    }

    /** 兼容旧入口：对默认电脑执行（磁贴/小组件在 V1.1.0 改走 [batchNow]） */
    suspend fun executeNow(
        okMessage: String? = null,
        call: suspend (PcClient) -> Any?,
    ): Pair<Boolean, String> {
        val id = _state.value.defaultId ?: repo.defaultDevice()?.pcId
            ?: return false to "尚未配对或未选择电脑"
        val r = execOnDevice(id, okMessage, call)
        return r.ok to r.message
    }

    /** 兼容旧入口：默认电脑的单条指令（主界面快捷按钮已改用批量通道） */
    fun sendToDefault(okMessage: String?, call: suspend (PcClient) -> Any?) {
        val id = _state.value.defaultId ?: repo.defaultDevice()?.pcId ?: return
        _state.value = _state.value.copy(busy = true)
        scope.launch {
            val r = execOnDevice(id, okMessage, call)
            _state.value = _state.value.copy(busy = false, feedback = r.toFeedback())
        }
    }

    // ============ 配对（新增电脑，不覆盖既有凭据）============

    suspend fun completePairingByQr(qr: PairQr, deviceName: String): Result<PairedPc> = runCatching {
        val selfId = repo.requireSelfDeviceId()
        val client = PcClient.forPairing(qr.host, qr.port, qr.fingerprint, selfId)
        val data = client.pairComplete(qr.token, deviceName)
        persistPaired(data.pcId, data.pcName, qr.host, qr.port, qr.fingerprint, data.apiKey, data.hostname)
    }

    suspend fun probePc(host: String, port: Int): Result<com.desktap.app.core.net.FingerprintProbe.Result> =
        runCatching { com.desktap.app.core.net.FingerprintProbe.probe(host, port) }

    suspend fun completePairingByCode(
        host: String,
        port: Int,
        fingerprint: String,
        code: String,
        deviceName: String,
    ): Result<PairedPc> = runCatching {
        val selfId = repo.requireSelfDeviceId()
        val client = PcClient.forPairing(host, port, fingerprint, selfId)
        val data = client.pairCompleteByCode(code, deviceName)
        persistPaired(data.pcId, data.pcName, host, port, fingerprint, data.apiKey, data.hostname)
    }

    /**
     * 落盘一台新配对电脑。
     *
     * 关键约束（规格 §4/§8）：
     *  - 身份 = pcId：同一台电脑 IP 变化后重新配对 → 更新地址，不新建重复设备；
     *  - 不同 pcId 即便共用同一 host:port → 各自独立保存凭据，互不覆盖；
     *  - 首次配对的电脑成为默认控制目标；后续新增电脑**不会**抢走默认位。
     */
    private suspend fun persistPaired(
        pcId: String,
        pcName: String,
        host: String,
        port: Int,
        fingerprint: String,
        apiKey: String,
        hostname: String?,
    ): PairedPc {
        val existing = repo.deviceById(pcId)
        val device = PairedPc(
            pcId = pcId,
            pcName = pcName,
            host = host,
            port = port,
            fingerprint = fingerprint,
            apiKeyEncrypted = com.desktap.app.core.security.SecretStore.encrypt(apiKey),
            userLabel = existing?.userLabel.orEmpty(),
            hostname = hostname ?: existing?.hostname.orEmpty(),
            sortIndex = existing?.sortIndex ?: repo.devices.value.size,
            lastConnectedAt = System.currentTimeMillis(),
        )
        repo.addDevice(device, makeDefault = repo.defaultPcId.value.isNullOrBlank())
        invalidateClient(pcId)
        _state.value = _state.value.copy(
            runtime = _state.value.runtime + (pcId to DeviceRuntime(
                link = DeviceLink.ONLINE, lastProbeAt = System.currentTimeMillis(),
            )),
        )
        refreshDevice(pcId)
        return device
    }

    // ============ 设备管理 ============

    suspend fun renameDevice(pcId: String, label: String) {
        repo.rename(pcId, label)
        syncDevices()
    }

    suspend fun setDefault(pcId: String) {
        repo.setDefault(pcId)
        _state.value = _state.value.copy(defaultId = pcId)
    }

    suspend fun moveDevice(pcId: String, up: Boolean) {
        val ordered = repo.sortedDevices.map { it.pcId }.toMutableList()
        val idx = ordered.indexOf(pcId)
        if (idx < 0) return
        val target = if (up) idx - 1 else idx + 1
        if (target < 0 || target >= ordered.size) return
        ordered[idx] = ordered[target].also { ordered[target] = ordered[idx] }
        repo.reorder(ordered)
        syncDevices()
    }

    /**
     * 解除配对：只删除本机保存的该台电脑记录与加密凭据。
     * 其他电脑的客户端实例、凭据与连接状态保持不变（规格 §8 验收点）。
     */
    suspend fun unpair(pcId: String) {
        repo.removeDevice(pcId)
        invalidateClient(pcId)
        _state.value = _state.value.copy(
            runtime = _state.value.runtime - pcId,
            selected = _state.value.selected - pcId,
        )
        syncDevices()
    }

    /** 更新连接地址（IP 变化时命中同一 pcId，不新建设备） */
    suspend fun updateAddress(pcId: String, host: String, port: Int) {
        repo.updateAddress(pcId, host, port)
        invalidateClient(pcId)
        syncDevices()
        refreshDevice(pcId)
    }

    // ============ 主题 ============

    fun launchTheme(mode: String) {
        scope.launch { repo.setThemeMode(mode) }
    }

    /** 关闭底部反馈条（结果明细仍在批量结果面板中保留） */
    fun dismissFeedback() {
        _state.value = _state.value.copy(feedback = null)
    }

    // ============ 工具 ============

    private fun feedbackText(e: Exception): String = when (e) {
        is PcNetworkException ->
            if (e.message?.contains("证书") == true || e.message?.contains("指纹") == true)
                "证书校验失败：${e.message}"
            else "连接失败：电脑不在线或网络不通（可在设备管理中检查 IP/端口）"

        is PcException -> when (e.code) {
            "UNAUTHORIZED" -> "电脑未授权本设备或凭据已失效，请在设备管理中解除绑定后重新配对"
            "DEVICE_REVOKED" -> "电脑已撤销本设备的授权，请重新配对"
            "BAD_SIGNATURE" -> "请求签名校验失败，请重新配对以更新凭据"
            "BAD_TIMESTAMP" -> "电脑时间与手机相差过大，请校时后重试"
            "REPLAY_DETECTED" -> "请求被判定为重放，请稍后重试"
            "NETWORK_BOUNDARY" -> "电脑判定请求来源不在允许的局域网内"
            "MONITOR_NOT_FOUND" -> "指定的显示器不存在"
            "DESKTOP_ACTION_FAILED" -> e.message ?: "桌面操作失败"
            else -> e.message ?: "请求失败"
        }

        is kotlinx.coroutines.TimeoutCancellationException -> "电脑响应超时"
        else -> "操作失败：".plus(e.message ?: "未知错误")
    }

    private companion object {
        const val PROBE_TIMEOUT_MS = 2500L
        const val COMMAND_TIMEOUT_MS = 9000L
        const val REFRESH_PARALLEL = 3
        val AUTH_ERROR_CODES = setOf("UNAUTHORIZED", "DEVICE_REVOKED", "BAD_SIGNATURE", "BAD_TIMESTAMP")
    }
}
