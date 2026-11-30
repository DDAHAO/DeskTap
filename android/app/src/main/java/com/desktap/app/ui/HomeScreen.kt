package com.desktap.app.ui

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.outlined.Add
import androidx.compose.material.icons.outlined.Computer
import androidx.compose.material.icons.outlined.DarkMode
import androidx.compose.material.icons.outlined.DesktopWindows
import androidx.compose.material.icons.outlined.Check
import androidx.compose.material.icons.outlined.CheckCircle
import androidx.compose.material.icons.outlined.ErrorOutline
import androidx.compose.material.icons.outlined.ExpandMore
import androidx.compose.material.icons.outlined.Keyboard
import androidx.compose.material.icons.outlined.LaptopMac
import androidx.compose.material.icons.outlined.QrCodeScanner
import androidx.compose.material.icons.outlined.Refresh
import androidx.compose.material.icons.outlined.Restore
import androidx.compose.material.icons.outlined.Settings
import androidx.compose.material.icons.outlined.SettingsBackupRestore
import androidx.compose.material.icons.outlined.Star
import androidx.compose.material.icons.outlined.StarOutline
import androidx.compose.material.icons.outlined.Visibility
import androidx.compose.material.icons.outlined.VisibilityOff
import androidx.compose.material.icons.outlined.VolumeOff
import androidx.compose.material.icons.outlined.VolumeUp
import androidx.compose.material.icons.outlined.WarningAmber
import androidx.compose.material.icons.outlined.WbSunny
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.desktap.app.DeskTapApp
import com.desktap.app.control.BatchCommand
import com.desktap.app.control.BatchOutcome
import com.desktap.app.control.ControlState
import com.desktap.app.control.DeviceExecState
import com.desktap.app.control.DeviceLink
import com.desktap.app.control.DeviceRuntime
import com.desktap.app.control.TargetMode
import com.desktap.app.control.Verdict
import com.desktap.app.control.summarizeAudio
import com.desktap.app.core.store.PairedPc
import com.desktap.app.ui.design.ActionTile
import com.desktap.app.ui.design.BrandLockup
import com.desktap.app.ui.design.BrandMark
import com.desktap.app.ui.design.DeskCard
import com.desktap.app.ui.design.IconAction
import com.desktap.app.ui.design.InlineBanner
import com.desktap.app.ui.design.LoadingLine
import com.desktap.app.ui.design.MonitorBrightnessRow
import com.desktap.app.ui.design.MultiAudioControl
import com.desktap.app.ui.design.NumericText
import com.desktap.app.ui.design.PageHeader
import com.desktap.app.ui.design.PcAudioControl
import com.desktap.app.ui.design.PrimaryButton
import com.desktap.app.ui.design.QuietButton
import com.desktap.app.ui.design.SecondaryButton
import com.desktap.app.ui.design.SectionLabel
import com.desktap.app.ui.design.SegmentedControl
import com.desktap.app.ui.design.Separator
import com.desktap.app.ui.design.SettingRow
import com.desktap.app.ui.design.StatusPill
import com.desktap.app.ui.design.Tone
import com.desktap.app.ui.design.pendingSummary
import com.desktap.app.ui.theme.DeskTapTheme
import com.desktap.app.ui.theme.Radius
import com.desktap.app.ui.theme.Space

// ============ 主页：局域网控制中心 ============

@Composable
fun HomeScreen(
    app: DeskTapApp,
    onScan: () -> Unit,
    onSettings: () -> Unit,
    onDetail: (String) -> Unit,
) {
    val state by app.control.state.collectAsState()

    // 进入主页刷新一次真实状态；不做常驻轮询
    LaunchedEffect(Unit, state.devices.size) { app.control.refreshAll() }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState()),
    ) {
        HomeTopBar(state, app, onSettings)

        if (state.devices.isEmpty()) {
            OnboardingContent(onScan = onScan)
        } else {
            Spacer(Modifier.height(Space.xs))
            TargetHero(state, app, onDetail)
            Spacer(Modifier.height(Space.md))

            QuickActionsSection(state, app)
            Spacer(Modifier.height(Space.sm))

            PendingRestoreSection(state, app)
            BatchResultSection(state, app)
            if (state.batch != null) Spacer(Modifier.height(Space.sm))

            if (state.singlePcFlow) {
                SingleDeviceSection(state, app, onDetail)
            } else {
                MultiAudioSection(state, app)
                DeviceListSection(state, app, onDetail, onScan)
            }

            Spacer(Modifier.height(Space.lg))
        }
    }
}

@Composable
private fun HomeTopBar(state: ControlState, app: DeskTapApp, onSettings: () -> Unit) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(start = Space.lg, end = Space.md, top = Space.md, bottom = Space.xs),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        BrandLockup(modifier = Modifier.weight(1f))
        if (state.batchRunning) {
            CircularProgressIndicator(
                modifier = Modifier.size(16.dp),
                strokeWidth = 2.dp,
                color = DeskTapTheme.colors.textTertiary,
            )
            Spacer(Modifier.width(Space.xs))
        }
        IconAction(
            Icons.Outlined.Refresh,
            description = "刷新全部电脑状态",
            testTag = "home-refresh",
            onClick = { app.control.refreshAll() },
        )
        IconAction(
            Icons.Outlined.Settings,
            description = "设置",
            testTag = "home-settings",
            onClick = onSettings,
        )
    }
}

// ============ 当前控制目标 ============

@Composable
private fun TargetHero(state: ControlState, app: DeskTapApp, onDetail: (String) -> Unit) {
    val focus = state.devices.firstOrNull { it.pcId == state.activeTargets.firstOrNull() }
    val rt = focus?.let { state.runtime[it.pcId] } ?: DeviceRuntime()

    if (state.singlePcFlow && focus != null) {
        DeskCard(
            modifier = Modifier
                .padding(horizontal = Space.lg)
                .testTag("target-hero")
                .clickable { onDetail(focus.pcId) },
            elevated = true,
        ) {
            Row(Modifier.padding(Space.md), verticalAlignment = Alignment.CenterVertically) {
                DeviceTypeBadge(focus, rt.link, size = 50)
                Spacer(Modifier.width(Space.sm))
                Column(Modifier.weight(1f)) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text(
                            focus.displayName,
                            style = MaterialTheme.typography.titleLarge,
                            color = DeskTapTheme.colors.textPrimary,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        if (focus.pcId == state.defaultId) {
                            Spacer(Modifier.width(4.dp))
                            Icon(
                                Icons.Outlined.Star,
                                contentDescription = "默认电脑",
                                tint = DeskTapTheme.colors.accent,
                                modifier = Modifier.size(14.dp),
                            )
                        }
                    }
                    Spacer(Modifier.height(4.dp))
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        LinkPill(rt.link)
                        Spacer(Modifier.width(Space.xs))
                        Text(
                            "${rt.status?.monitors?.size ?: focus.monitorCount} 台显示器",
                            style = MaterialTheme.typography.labelSmall,
                            color = DeskTapTheme.colors.textTertiary,
                        )
                    }
                }
                Icon(
                    Icons.AutoMirrored.Filled.KeyboardArrowRight,
                    contentDescription = null,
                    tint = DeskTapTheme.colors.textTertiary,
                    modifier = Modifier.size(20.dp),
                )
            }
            if (rt.privacyActive) {
                Separator()
                Row(
                    Modifier.fillMaxWidth().padding(horizontal = Space.md, vertical = 10.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Icon(
                        Icons.Outlined.VisibilityOff,
                        contentDescription = null,
                        tint = DeskTapTheme.colors.accent,
                        modifier = Modifier.size(16.dp),
                    )
                    Spacer(Modifier.width(Space.xs))
                    Text(
                        "隐私模式进行中",
                        style = MaterialTheme.typography.bodySmall,
                        color = DeskTapTheme.colors.accent,
                        modifier = Modifier.weight(1f),
                    )
                    QuietButton("恢复现场") {
                        app.control.runBatch(BatchCommand.RESTORE_SCENE, listOf(focus.pcId))
                    }
                }
            }
        }
        return
    }

    DeskCard(modifier = Modifier.padding(horizontal = Space.lg).testTag("target-hero"), elevated = true) {
        Column(Modifier.padding(Space.md)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(
                        "控制目标",
                        style = MaterialTheme.typography.labelSmall,
                        color = DeskTapTheme.colors.textTertiary,
                    )
                    Spacer(Modifier.height(2.dp))
                    Text(
                        text = when (state.mode) {
                            TargetMode.SINGLE -> focus?.displayName ?: "未选择电脑"
                            TargetMode.MULTI -> "已选 ${state.activeTargets.size} 台电脑"
                            TargetMode.ALL -> "全部电脑"
                        },
                        style = MaterialTheme.typography.titleLarge,
                        color = DeskTapTheme.colors.textPrimary,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                }
                StatusPill(
                    text = "在线 ${state.onlineCount} / ${state.devices.size}",
                    tone = if (state.onlineCount > 0) Tone.SUCCESS else Tone.NEUTRAL,
                )
            }
            Spacer(Modifier.height(Space.sm))
            SegmentedControl(
                options = listOf("单台", "多选", "全部"),
                selectedIndex = when (state.mode) {
                    TargetMode.SINGLE -> 0
                    TargetMode.MULTI -> 1
                    TargetMode.ALL -> 2
                },
                testTagPrefix = "mode",
                onSelect = { index ->
                    app.control.setMode(
                        when (index) {
                            0 -> TargetMode.SINGLE
                            1 -> TargetMode.MULTI
                            else -> TargetMode.ALL
                        },
                    )
                },
            )
            if (state.mode == TargetMode.MULTI) {
                Spacer(Modifier.height(Space.xs))
                Row(verticalAlignment = Alignment.CenterVertically) {
                    QuietButton("全选") { app.control.selectAll() }
                    QuietButton("清空") { app.control.clearSelection() }
                    Spacer(Modifier.weight(1f))
                    Text(
                        "已选 ${state.activeTargets.size} 台",
                        style = MaterialTheme.typography.labelSmall,
                        color = DeskTapTheme.colors.textSecondary,
                    )
                }
            }
            if (state.mode == TargetMode.ALL) {
                Spacer(Modifier.height(Space.xs))
                Text(
                    "离线电脑会被跳过",
                    style = MaterialTheme.typography.bodySmall,
                    color = DeskTapTheme.colors.warning,
                )
            }
        }
    }
}

// ============ 快捷控制 ============

@Composable
private fun QuickActionsSection(state: ControlState, app: DeskTapApp) {
    val targets = state.targetPcs()
    val anyOnline = targets.any { state.runtime[it.pcId]?.link == DeviceLink.ONLINE }
    val enabled = anyOnline && !state.batchRunning
    val privacyActive = targets.isNotEmpty() &&
        targets.all { state.runtime[it.pcId]?.privacyActive == true }
    val hasPending = targets.any {
        state.runtime[it.pcId]?.hasPending == true || it.lastKnown.hasPending
    }
    val audioSummary = summarizeAudio(targets.map { state.runtime[it.pcId]?.status?.audio })
    val allMuted = audioSummary.allMuted
    // AND-03：能力四态——全部目标都不支持音量时禁用音频快捷操作；混合时保留并如实提示
    val audioCategories = targets.map {
        com.desktap.app.control.audioTargetCategory(
            state.runtime[it.pcId]?.link ?: DeviceLink.UNKNOWN,
            state.runtime[it.pcId]?.status?.audio,
        )
    }
    val allUnsupported = audioCategories.isNotEmpty() &&
        audioCategories.all { it == com.desktap.app.control.AudioTargetCategory.UNSUPPORTED }
    val audioEnabled = enabled && !allUnsupported
    val scopeLabel = if (state.mode == TargetMode.ALL) "全部 ${targets.size} 台" else "已选 ${targets.size} 台"
    val c = DeskTapTheme.colors

    SectionLabel("快捷控制", trailing = {
        if (state.mode != TargetMode.SINGLE) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Box(Modifier.size(5.dp).clip(CircleShape).background(if (anyOnline) c.success else c.textTertiary))
                Spacer(Modifier.width(5.dp))
                Text(
                    scopeLabel,
                    style = MaterialTheme.typography.labelSmall,
                    color = if (state.mode == TargetMode.ALL) c.warning else c.textSecondary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
        }
    })

    Column(
        modifier = Modifier.fillMaxWidth().padding(horizontal = Space.lg),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            ActionTile(
                Icons.Outlined.DesktopWindows, "显示桌面",
                enabled = enabled, testTag = "action-show",
                modifier = Modifier.weight(1f),
            ) { app.control.runBatch(BatchCommand.SHOW_DESKTOP) }
            ActionTile(
                Icons.Outlined.Restore, "恢复窗口",
                enabled = enabled, testTag = "action-restore-windows",
                modifier = Modifier.weight(1f),
            ) { app.control.runBatch(BatchCommand.RESTORE_WINDOWS) }
        }
        Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            ActionTile(
                Icons.Outlined.DarkMode, "最低亮度",
                enabled = enabled, testTag = "action-min-brightness",
                modifier = Modifier.weight(1f),
            ) { app.control.runBatch(BatchCommand.MIN_BRIGHTNESS) }
            ActionTile(
                Icons.Outlined.WbSunny, "恢复亮度",
                enabled = enabled, testTag = "action-restore-brightness",
                modifier = Modifier.weight(1f),
            ) { app.control.runBatch(BatchCommand.RESTORE_BRIGHTNESS) }
        }
        Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            ActionTile(
                if (allMuted) Icons.Outlined.VolumeOff else Icons.Outlined.VolumeUp,
                if (allMuted) "取消静音" else "静音",
                enabled = audioEnabled,
                testTag = "action-audio-mute",
                modifier = Modifier.weight(1f),
            ) {
                app.control.runBatch(if (allMuted) BatchCommand.UNMUTE else BatchCommand.MUTE)
            }
            ActionTile(
                Icons.Outlined.VolumeOff, "最低音量",
                enabled = audioEnabled, testTag = "action-min-volume",
                modifier = Modifier.weight(1f),
            ) { app.control.runBatch(BatchCommand.MIN_VOLUME) }
        }
        Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            ActionTile(
                Icons.Outlined.VolumeUp, "恢复音量",
                enabled = audioEnabled,
                testTag = "action-restore-volume",
                modifier = Modifier.weight(1f),
            ) { app.control.runBatch(BatchCommand.RESTORE_VOLUME) }
            ActionTile(
                Icons.Outlined.SettingsBackupRestore, "恢复现场",
                tone = if (hasPending) Tone.WARNING else Tone.NEUTRAL,
                enabled = enabled,
                testTag = "action-restore-scene",
                modifier = Modifier.weight(1f),
            ) { app.control.runBatch(BatchCommand.RESTORE_SCENE) }
        }
        ActionTile(
            if (privacyActive) Icons.Outlined.Visibility else Icons.Outlined.VisibilityOff,
            if (privacyActive) "退出隐私" else "隐私模式",
            tone = Tone.ACCENT,
            enabled = enabled,
            testTag = "action-privacy",
            modifier = Modifier.fillMaxWidth(),
        ) {
            app.control.runBatch(
                if (privacyActive) BatchCommand.PRIVACY_EXIT else BatchCommand.PRIVACY_ENTER,
            )
        }
        if (targets.isEmpty()) {
            Text(
                "先选择一台电脑",
                style = MaterialTheme.typography.bodySmall,
                color = c.textTertiary,
            )
        } else if (allUnsupported) {
            Text(
                "电脑端不支持音量",
                style = MaterialTheme.typography.bodySmall,
                color = c.textTertiary,
            )
        } else if (!anyOnline) {
            Text(
                "目标全部离线，指令不会排队",
                style = MaterialTheme.typography.bodySmall,
                color = c.textTertiary,
            )
        }
    }
}

// ============ 待恢复 ============

@Composable
private fun PendingRestoreSection(state: ControlState, app: DeskTapApp) {
    val pending = state.pendingRestore()
    if (pending.isEmpty()) return
    Spacer(Modifier.height(Space.md))
    InlineBanner(
        tone = Tone.WARNING,
        title = "${pending.size} 台电脑存在未恢复现场",
        actionLabel = "全部恢复",
        actionEnabled = !state.batchRunning,
        testTag = "pending-restore",
        onAction = { app.control.runBatch(BatchCommand.RESTORE_SCENE, pending.map { it.pcId }) },
        modifier = Modifier.padding(horizontal = Space.lg),
    ) {
        pending.forEachIndexed { index, pc ->
            if (index > 0) Spacer(Modifier.height(6.dp))
            val rt = state.runtime[pc.pcId]
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(
                        pc.displayName,
                        style = MaterialTheme.typography.bodyMedium,
                        color = DeskTapTheme.colors.textPrimary,
                    )
                    Text(
                        pendingSummary(
                            windows = rt?.windowsPending ?: pc.lastKnown.windowsPending,
                            brightness = rt?.brightnessPending ?: pc.lastKnown.brightnessPending,
                            privacyActive = rt?.privacyActive ?: (pc.lastKnown.privacy == "active"),
                            audio = rt?.audioPending ?: pc.lastKnown.audioPending,
                        ),
                        style = MaterialTheme.typography.labelSmall,
                        color = DeskTapTheme.colors.textSecondary,
                    )
                }
                QuietButton(
                    "恢复",
                    color = DeskTapTheme.colors.warning,
                ) { app.control.runBatch(BatchCommand.RESTORE_SCENE, listOf(pc.pcId)) }
            }
        }
    }
}

// ============ 批量结果 ============

@Composable
private fun BatchResultSection(state: ControlState, app: DeskTapApp) {
    val batch = state.batch ?: return
    val tone = when (batch.verdict) {
        Verdict.SUCCESS -> Tone.SUCCESS
        Verdict.PARTIAL -> Tone.WARNING
        Verdict.FAILED -> Tone.ERROR
        Verdict.NO_OP -> Tone.NEUTRAL
    }
    val icon = when (batch.verdict) {
        Verdict.SUCCESS -> Icons.Outlined.CheckCircle
        Verdict.FAILED -> Icons.Outlined.ErrorOutline
        else -> Icons.Outlined.WarningAmber
    }
    val problems = batch.outcomes.filter {
        it.state == DeviceExecState.FAILED ||
            it.state == DeviceExecState.PARTIAL_SUCCESS ||
            it.state == DeviceExecState.SKIPPED_OFFLINE ||
            it.state == DeviceExecState.SKIPPED_UNSUPPORTED ||
            it.state == DeviceExecState.NOT_ATTEMPTED
    }
    var expanded by rememberSaveable(batch.id) { mutableStateOf(false) }
    val rotation by animateFloatAsState(
        targetValue = if (expanded) 180f else 0f,
        animationSpec = tween(200),
        label = "batch-chevron",
    )
    val c = DeskTapTheme.colors

    DeskCard(modifier = Modifier.padding(horizontal = Space.lg).testTag("batch-result")) {
        Column {
            Row(
                Modifier
                    .fillMaxWidth()
                    .clickable { expanded = !expanded }
                    .padding(Space.md),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Icon(icon, contentDescription = null, tint = com.desktap.app.ui.design.toneColor(tone), modifier = Modifier.size(19.dp))
                Spacer(Modifier.width(Space.xs))
                Text(
                    batch.summary(),
                    style = MaterialTheme.typography.titleSmall,
                    color = if (tone == Tone.NEUTRAL) c.textPrimary else com.desktap.app.ui.design.toneColor(tone),
                    modifier = Modifier.weight(1f).testTag("batch-summary"),
                )
                Icon(
                    Icons.Outlined.ExpandMore,
                    contentDescription = if (expanded) "收起明细" else "展开明细",
                    tint = c.textTertiary,
                    modifier = Modifier.size(20.dp).graphicsLayer { rotationZ = rotation },
                )
            }

            // 失败/跳过项始终可见，绝不因折叠而隐藏问题
            if (problems.isNotEmpty() || expanded) {
                Separator()
                Column(Modifier.padding(horizontal = Space.md, vertical = Space.xs)) {
                    val rows = if (expanded) batch.outcomes else problems
                    rows.forEach { o ->
                        Row(
                            Modifier.fillMaxWidth().padding(vertical = 5.dp),
                            verticalAlignment = Alignment.Top,
                        ) {
                            StatusPill(
                                text = execStateLabel(o.state),
                                tone = execStateTone(o.state),
                                showDot = false,
                                modifier = Modifier.width(78.dp),
                            )
                            Spacer(Modifier.width(Space.xs))
                            Column(Modifier.weight(1f)) {
                                Text(o.name, style = MaterialTheme.typography.bodyMedium, color = c.textPrimary)
                                Text(o.detail, style = MaterialTheme.typography.bodySmall, color = c.textSecondary)
                            }
                        }
                    }
                    if (batch.retryableIds.isNotEmpty()) {
                        Spacer(Modifier.height(Space.xs))
                        SecondaryButton(
                            "仅重试 ${batch.retryableIds.size} 台未完成设备",
                            modifier = Modifier.fillMaxWidth(),
                            enabled = !state.batchRunning,
                            testTag = "batch-retry",
                        ) { app.control.retryFailed() }
                    }
                }
            }
        }
    }
}

private fun execStateLabel(s: DeviceExecState): String = when (s) {
    DeviceExecState.SUCCESS -> "成功"
    DeviceExecState.PARTIAL_SUCCESS -> "部分完成"
    DeviceExecState.FAILED -> "失败"
    DeviceExecState.NO_OP -> "无需操作"
    DeviceExecState.SKIPPED_OFFLINE -> "离线跳过"
    DeviceExecState.SKIPPED_UNSUPPORTED -> "不支持"
    DeviceExecState.NOT_ATTEMPTED -> "未执行"
}

private fun execStateTone(s: DeviceExecState): Tone = when (s) {
    DeviceExecState.SUCCESS -> Tone.SUCCESS
    DeviceExecState.PARTIAL_SUCCESS -> Tone.WARNING
    DeviceExecState.FAILED -> Tone.ERROR
    DeviceExecState.SKIPPED_OFFLINE -> Tone.NEUTRAL
    else -> Tone.NEUTRAL
}

// ============ 设备列表 ============

@Composable
private fun DeviceListSection(
    state: ControlState,
    app: DeskTapApp,
    onDetail: (String) -> Unit,
    onScan: () -> Unit,
) {
    SectionLabel("我的电脑", trailing = {
        QuietButton("添加", testTag = "home-add-device", onClick = onScan)
    })
    Column(
        modifier = Modifier.fillMaxWidth().padding(horizontal = Space.lg),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        state.devices.forEach { pc ->
            DeviceCard(state, app, pc, onDetail)
        }
    }
}

@Composable
private fun DeviceCard(
    state: ControlState,
    app: DeskTapApp,
    pc: PairedPc,
    onDetail: (String) -> Unit,
) {
    val c = DeskTapTheme.colors
    val rt = state.runtime[pc.pcId] ?: DeviceRuntime()
    val selected = pc.pcId in state.activeTargets
    val checkable = state.mode == TargetMode.MULTI
    val pending = rt.hasPending || pc.lastKnown.hasPending

    DeskCard(
        modifier = Modifier
            .testTag("device-card-${pc.pcId}")
            .clickable {
                if (checkable) {
                    app.control.toggleSelect(pc.pcId)
                } else {
                    app.control.selectOnly(pc.pcId)
                }
            },
    ) {
        Row(Modifier.padding(horizontal = Space.md, vertical = 13.dp), verticalAlignment = Alignment.CenterVertically) {
            DeviceTypeBadge(pc, rt.link, size = 44)
            Spacer(Modifier.width(Space.sm))
            Column(Modifier.weight(1f)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text(
                        pc.displayName,
                        style = MaterialTheme.typography.titleSmall,
                        color = c.textPrimary,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                    if (pc.pcId == state.defaultId) {
                        Spacer(Modifier.width(4.dp))
                        Icon(
                            Icons.Outlined.Star,
                            contentDescription = "默认电脑",
                            tint = c.accent,
                            modifier = Modifier.size(13.dp),
                        )
                    }
                }
                Spacer(Modifier.height(2.dp))
                Text(
                    linkLine(rt, pc),
                    style = MaterialTheme.typography.labelSmall,
                    color = when (rt.link) {
                        DeviceLink.ONLINE -> c.textSecondary
                        DeviceLink.UNAUTHORIZED, DeviceLink.CERT_ERROR -> c.error
                        else -> c.textTertiary
                    },
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                if (pending) {
                    Spacer(Modifier.height(3.dp))
                    StatusPill(
                        "待恢复",
                        Tone.WARNING,
                        showDot = false,
                    )
                }
            }
            Spacer(Modifier.width(Space.xs))
            if (checkable) {
                SelectionMark(checked = pc.pcId in state.selected)
            } else if (selected) {
                Box(
                    Modifier.size(22.dp).clip(CircleShape).background(c.accent),
                    contentAlignment = Alignment.Center,
                ) {
                    Icon(Icons.Outlined.Check, contentDescription = "当前控制目标", tint = c.onAccent, modifier = Modifier.size(14.dp))
                }
            }
            IconAction(
                Icons.AutoMirrored.Filled.KeyboardArrowRight,
                description = "查看 ${pc.displayName} 详情",
                testTag = "device-detail-${pc.pcId}",
                onClick = { onDetail(pc.pcId) },
            )
        }
    }
}

@Composable
private fun SelectionMark(checked: Boolean) {
    val c = DeskTapTheme.colors
    Box(
        Modifier
            .size(22.dp)
            .clip(RoundedCornerShape(7.dp))
            .background(if (checked) c.accent else Color.Transparent)
            .then(
                if (checked) Modifier else Modifier.background(c.surfaceSunken, RoundedCornerShape(7.dp)),
            )
            .border(1.dp, if (checked) c.accent else c.hairline, RoundedCornerShape(7.dp)),
        contentAlignment = Alignment.Center,
    ) {
        if (checked) {
            Icon(Icons.Outlined.Check, contentDescription = null, tint = c.onAccent, modifier = Modifier.size(14.dp))
        }
    }
}

// ============ 单电脑：首页直入亮度与状态 ============

@Composable
private fun SingleDeviceSection(state: ControlState, app: DeskTapApp, onDetail: (String) -> Unit) {
    val pc = state.devices.firstOrNull() ?: return
    val rt = state.runtime[pc.pcId] ?: DeviceRuntime()
    Spacer(Modifier.height(Space.md))
    SectionLabel("显示器亮度", trailing = {
        QuietButton("设备详情", onClick = { onDetail(pc.pcId) })
    })
    DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
        if (rt.status == null) {
            if (rt.link == DeviceLink.UNKNOWN || rt.busy) {
                LoadingLine()
            } else {
                Text(
                    rt.lastError ?: "电脑离线，暂时无法读取显示器亮度",
                    style = MaterialTheme.typography.bodySmall,
                    color = DeskTapTheme.colors.textSecondary,
                    modifier = Modifier.padding(Space.md),
                )
            }
        } else {
            Column(Modifier.padding(horizontal = Space.md, vertical = Space.xs)) {
                rt.status!!.monitors.forEachIndexed { index, monitor ->
                    if (index > 0) Separator(Modifier.padding(vertical = 4.dp))
                    MonitorBrightnessRow(pc, monitor, app, Modifier.padding(vertical = 8.dp))
                }
                if (rt.status!!.monitors.isEmpty()) {
                    Text(
                        "未检测到显示器",
                        style = MaterialTheme.typography.bodySmall,
                        color = DeskTapTheme.colors.textTertiary,
                        modifier = Modifier.padding(Space.md),
                    )
                }
            }
        }
    }

    Spacer(Modifier.height(Space.md))
    SectionLabel("系统音量", trailing = {
        QuietButton("设备详情", onClick = { onDetail(pc.pcId) })
    })
    DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
        PcAudioControl(
            pc = pc,
            audio = rt.status?.audio,
            unsupported = rt.status != null && rt.status?.audio == null,
            app = app,
            modifier = Modifier.padding(Space.md),
        )
    }
}

// ============ 多电脑：音量混合状态与统一设置 ============

@Composable
private fun MultiAudioSection(state: ControlState, app: DeskTapApp) {
    Spacer(Modifier.height(Space.md))
    SectionLabel("控制目标音量")
    DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
        MultiAudioControl(state, app, Modifier.padding(Space.md))
    }
}

// ============ 首次使用 ============

@Composable
private fun OnboardingContent(onScan: () -> Unit) {
    val c = DeskTapTheme.colors
    Column(
        modifier = Modifier.fillMaxWidth().padding(horizontal = Space.xl, vertical = Space.lg),
        horizontalAlignment = Alignment.CenterHorizontally,
    ) {
        Spacer(Modifier.height(Space.lg))
        Box(
            modifier = Modifier
                .size(72.dp)
                .clip(RoundedCornerShape(22.dp))
                .background(c.accentSoft),
            contentAlignment = Alignment.Center,
        ) {
            BrandMark(size = 42.dp)
        }
        Spacer(Modifier.height(Space.lg))
        Text(
            "还没有添加电脑",
            style = MaterialTheme.typography.headlineSmall,
            color = c.textPrimary,
        )
        Spacer(Modifier.height(Space.xs))
        Text(
            "在电脑上启动 DeskTap，然后扫码或手动输入 IP。",
            style = MaterialTheme.typography.bodyMedium,
            color = c.textSecondary,
            textAlign = androidx.compose.ui.text.style.TextAlign.Center,
        )
        Spacer(Modifier.height(Space.lg))

        DeskCard {
            Column(Modifier.padding(vertical = Space.xs)) {
                OnboardStep(
                    icon = Icons.Outlined.DesktopWindows,
                    title = "在电脑上启动 DeskTap",
                )
                Separator(Modifier.padding(horizontal = Space.md))
                OnboardStep(
                    icon = Icons.Outlined.QrCodeScanner,
                    title = "手机扫码或输入电脑 IP",
                )
                Separator(Modifier.padding(horizontal = Space.md))
                OnboardStep(
                    icon = Icons.Outlined.CheckCircle,
                    title = "核对证书指纹，完成配对",
                )
            }
        }

        Spacer(Modifier.height(Space.lg))
        // 一个明确动作即可；手动输入 IP 在「设备」页空态中提供，不在引导页重复
        PrimaryButton(
            "扫码添加电脑",
            modifier = Modifier.fillMaxWidth(),
            icon = Icons.Outlined.QrCodeScanner,
            testTag = "onboarding-scan",
            onClick = onScan,
        )
    }
}

@Composable
private fun OnboardStep(icon: ImageVector, title: String) {
    val c = DeskTapTheme.colors
    Row(Modifier.fillMaxWidth().padding(horizontal = Space.md, vertical = 12.dp), verticalAlignment = Alignment.CenterVertically) {
        Box(
            modifier = Modifier.size(28.dp).clip(CircleShape).background(c.surfaceSunken),
            contentAlignment = Alignment.Center,
        ) {
            Icon(icon, contentDescription = null, tint = c.textSecondary, modifier = Modifier.size(15.dp))
        }
        Spacer(Modifier.width(Space.sm))
        Text(title, style = MaterialTheme.typography.titleSmall, color = c.textPrimary)
    }
}

// ============ 共用小件 ============

@Composable
internal fun LinkPill(link: DeviceLink) {
    val (text, tone) = when (link) {
        DeviceLink.ONLINE -> "在线" to Tone.SUCCESS
        DeviceLink.OFFLINE -> "离线" to Tone.NEUTRAL
        DeviceLink.UNAUTHORIZED -> "未授权" to Tone.ERROR
        DeviceLink.CERT_ERROR -> "证书异常" to Tone.WARNING
        DeviceLink.UNKNOWN -> "检测中" to Tone.NEUTRAL
    }
    StatusPill(text, tone)
}

@Composable
internal fun DeviceTypeBadge(pc: PairedPc, link: DeviceLink, size: Int = 44) {
    val c = DeskTapTheme.colors
    val isLaptop = remember(pc.displayName, pc.pcName) {
        val n = (pc.displayName + pc.pcName).lowercase()
        listOf("book", "laptop", "notebook", "portable", "笔记本", "mac").any { n.contains(it) }
    }
    Box(Modifier.size(size.dp)) {
        Box(
            modifier = Modifier
                .size(size.dp)
                .clip(RoundedCornerShape((size * 0.3f).dp))
                .background(c.surfaceSunken),
            contentAlignment = Alignment.Center,
        ) {
            Icon(
                if (isLaptop) Icons.Outlined.LaptopMac else Icons.Outlined.Computer,
                contentDescription = null,
                tint = c.textSecondary,
                modifier = Modifier.size((size * 0.48f).dp),
            )
        }
        val dotColor = when (link) {
            DeviceLink.ONLINE -> c.success
            DeviceLink.OFFLINE -> c.textTertiary
            DeviceLink.UNAUTHORIZED -> c.error
            DeviceLink.CERT_ERROR -> c.warning
            DeviceLink.UNKNOWN -> c.textTertiary
        }
        Box(
            modifier = Modifier
                .align(Alignment.BottomEnd)
                .size((size * 0.3f).dp)
                .clip(CircleShape)
                .background(c.surface)
                .padding(2.dp)
                .clip(CircleShape)
                .background(dotColor),
        )
    }
}

internal fun linkLine(rt: DeviceRuntime, pc: PairedPc): String = when (rt.link) {
    DeviceLink.ONLINE -> {
        val s = rt.status
        buildString {
            append("在线 · ${s?.monitors?.size ?: pc.monitorCount} 台显示器")
            if (s?.privacy?.state == "active") append(" · 隐私模式进行中")
        }
    }

    DeviceLink.OFFLINE -> "离线" + lastSeenSuffix(pc)
    DeviceLink.UNAUTHORIZED -> "未授权：凭据已失效，需重新配对"
    DeviceLink.CERT_ERROR -> "证书异常：与已记录指纹不一致"
    DeviceLink.UNKNOWN -> "检测中" + lastSeenSuffix(pc)
}

internal fun lastSeenSuffix(pc: PairedPc): String {
    if (pc.lastConnectedAt <= 0L) return ""
    val mins = (System.currentTimeMillis() - pc.lastConnectedAt) / 60000
    return when {
        mins < 1 -> " · 刚刚联系过"
        mins < 60 -> " · ${mins} 分钟前联系过"
        mins < 60 * 24 -> " · ${mins / 60} 小时前联系过"
        else -> " · ${mins / (60 * 24)} 天前联系过"
    }
}

/** 供设备详情页复用：读取某台电脑的真实运行状态 */
internal fun ControlState.runtimeOf(pcId: String): DeviceRuntime = runtime[pcId] ?: DeviceRuntime()
