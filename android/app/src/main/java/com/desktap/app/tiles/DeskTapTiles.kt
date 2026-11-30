package com.desktap.app.tiles

import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import android.widget.Toast
import com.desktap.app.DeskTapApp
import com.desktap.app.control.AudioSummary
import com.desktap.app.control.BatchCommand
import com.desktap.app.control.DeviceLink
import com.desktap.app.control.summarizeAudio
import com.desktap.app.core.store.DeviceRepository
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch

/**
 * 快捷磁贴基类（V1.1.0 多电脑）。
 *
 * 规则（规格 §10）：
 *  - 控制目标来自 APP 内的「快捷入口目标」配置；未配置时**只作用于默认电脑**，
 *    绝不在用户未明确配置的情况下直接控制全部电脑；
 *  - 磁贴副标题必须展示本次操作对应的电脑/设备组，用户点下去之前就知道影响范围；
 *  - 所有动作都经过真实认证并等待真实结果；部分完成/失败以 Toast 如实反馈；
 *  - 离线电脑直接跳过，不排队等待上线后自动执行。
 *
 * TileService 生命周期短：按需使用 ControlCenter 单例，无常驻资源。
 */
abstract class DeskTapTile : TileService() {

    protected val tileScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    /** 子类定义：默认执行哪条白名单指令 */
    protected open val command: BatchCommand = BatchCommand.SHOW_DESKTOP

    /**
     * 点击时按真实状态决定指令（隐私磁贴需要在进入/退出之间切换）。
     * AND-02：[clickTargets] 是本次点击同步快照的目标集合，
     * 命令选择必须基于同一集合，绝不允许与执行目标不同步。
     */
    protected open suspend fun commandFor(app: DeskTapApp, clickTargets: List<com.desktap.app.core.store.PairedPc>): BatchCommand = command

    /** 磁贴是否应显示为激活态（瞬时动作磁贴保持 false；隐私磁贴按真实状态） */
    protected open suspend fun isActive(app: DeskTapApp): Boolean = false

    override fun onStartListening() {
        super.onStartListening()
        tileScope.launch { refreshTile() }
    }

    // N-28：TileService 实例销毁时取消协程，避免泄漏
    override fun onDestroy() {
        tileScope.cancel()
        super.onDestroy()
    }

    override fun onClick() {
        super.onClick()
        val app = runCatching { DeskTapApp.instance() }.getOrNull()
        if (app == null) {
            setUnavailable()
            return
        }
        tileScope.launch {
            app.repo.awaitLoaded()
            val targets = targets(app)
            if (targets.isEmpty()) {
                toast("尚未配对电脑，请先在 APP 中添加电脑")
                refreshTile()
                return@launch
            }
            val cmd = commandFor(app, targets)
            val outcome = app.control.batchNow(cmd, targets.map { it.pcId })
            if (outcome.verdict != com.desktap.app.control.Verdict.SUCCESS) {
                toast(outcome.summary() + " " + outcome.outcomes.joinToString("；") { o ->
                    "${o.name}：${o.detail}"
                }.take(120))
            } else {
                toast("${cmd.okMessage}（${outcome.outcomes.size} 台）")
            }
            refreshTile()
        }
    }

    /** 本磁贴的目标电脑集合 */
    protected fun targets(app: DeskTapApp) =
        app.repo.resolveTargets(app.repo.tileTargets.value)

    protected suspend fun refreshTile() {
        val app = runCatching { DeskTapApp.instance() }.getOrNull()
        val tile = qsTile ?: return
        if (app == null) {
            tile.state = Tile.STATE_UNAVAILABLE
            tile.updateTile()
            return
        }
        app.repo.awaitLoaded() // P2-08：等待仓库加载，消除冷启动误判「未配对」
        val pcs = targets(app)
        if (pcs.isEmpty()) {
            tile.state = Tile.STATE_UNAVAILABLE
            tile.subtitle = "未配对电脑"
            tile.updateTile()
            return
        }
        val active = isActive(app)
        val online = pcs.count { app.control.state.value.runtime[it.pcId]?.link == DeviceLink.ONLINE }
        tile.subtitle = labelFor(pcs)
        tile.state = if (active) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        // 全部离线时明确标注，避免用户以为已生效
        if (online == 0) tile.subtitle = "${labelFor(pcs)} · 全部离线"
        tile.updateTile()
    }

    private fun labelFor(pcs: List<com.desktap.app.core.store.PairedPc>): String = when {
        pcs.size == 1 -> pcs[0].displayName
        pcs.size == appDeviceCount(pcs) -> "全部电脑（${pcs.size} 台）"
        else -> "${pcs.size} 台电脑：${pcs.take(2).joinToString("、") { it.displayName }}" +
            (if (pcs.size > 2) " 等" else "")
    }

    private fun appDeviceCount(pcs: List<com.desktap.app.core.store.PairedPc>): Int = runCatching {
        DeskTapApp.instance().repo.devices.value.size
    }.getOrDefault(pcs.size)

    private fun setUnavailable() {
        val tile = qsTile ?: return
        tile.state = Tile.STATE_UNAVAILABLE
        tile.updateTile()
    }

    private fun toast(text: String) =
        Toast.makeText(applicationContext, text, Toast.LENGTH_LONG).show()
}

/** 显示桌面（瞬时动作：不高亮） */
class ShowDesktopTile : DeskTapTile() {
    override val command = BatchCommand.SHOW_DESKTOP
}

/** 恢复窗口（N-02：独立恢复入口） */
class RestoreWindowsTile : DeskTapTile() {
    override val command = BatchCommand.RESTORE_WINDOWS
}

/** 最低亮度（瞬时动作：不高亮） */
class MinBrightnessTile : DeskTapTile() {
    override val command = BatchCommand.MIN_BRIGHTNESS
}

/** 隐私模式（开关：目标集合全部处于隐私模式才高亮；点击按真实状态进入/退出） */
class PrivacyModeTile : DeskTapTile() {
    override val command = BatchCommand.PRIVACY_ENTER

    override suspend fun commandFor(app: DeskTapApp, clickTargets: List<com.desktap.app.core.store.PairedPc>): BatchCommand =
        if (clickTargets.isNotEmpty() &&
            clickTargets.all { app.control.state.value.runtime[it.pcId]?.privacyActive == true }
        ) BatchCommand.PRIVACY_EXIT else BatchCommand.PRIVACY_ENTER

    override suspend fun isActive(app: DeskTapApp): Boolean {
        val pcs = app.repo.resolveTargets(app.repo.tileTargets.value)
        if (pcs.isEmpty()) return false
        // 只有真实探测到隐私模式进行中才高亮；探测失败按未激活处理
        return pcs.all { app.control.state.value.runtime[it.pcId]?.privacyActive == true }
    }
}

/** 恢复现场：退出隐私 + 亮度恢复重试 + 音量恢复重试 + 窗口恢复重试（I-06） */
class RestoreSceneTile : DeskTapTile() {
    override val command = BatchCommand.RESTORE_SCENE
}

/**
 * 系统静音（v1.2.0）：按真实状态表达激活态，点击使用**明确目标状态**：
 * 全部目标已静音 → 明确取消静音；否则 → 明确静音（绝不盲目 toggle）。
 * 多台静音状态不一致或任一目标不可用时不高亮，避免虚报「全部已静音」。
 * AND-02：摘要缓存按目标集合键控——切换目标后绝不复用上一组的静音结论。
 */
class MuteAudioTile : DeskTapTile() {
    override val command = BatchCommand.MUTE

    private val cache = com.desktap.app.control.TileAudioCache()

    private suspend fun summary(
        app: DeskTapApp,
        pcs: List<com.desktap.app.core.store.PairedPc>,
        force: Boolean = false,
    ): AudioSummary {
        val ids = pcs.map { it.pcId }
        return cache.get(ids, force = force) {
            val states = app.control.probeAudioStates(ids)
            summarizeAudio(pcs.map { states[it.pcId] })
        }
    }

    override suspend fun commandFor(app: DeskTapApp, clickTargets: List<com.desktap.app.core.store.PairedPc>): BatchCommand {
        val s = summary(app, clickTargets)
        return if (s.allMuted) BatchCommand.UNMUTE else BatchCommand.MUTE
    }

    override suspend fun isActive(app: DeskTapApp): Boolean = summary(app, targets(app)).allMuted
}
