package com.desktap.app.ui

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.foundation.background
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
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.outlined.DarkMode
import androidx.compose.material.icons.outlined.Delete
import androidx.compose.material.icons.outlined.DesktopWindows
import androidx.compose.material.icons.outlined.Edit
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material.icons.outlined.Link
import androidx.compose.material.icons.outlined.Refresh
import androidx.compose.material.icons.outlined.Restore
import androidx.compose.material.icons.outlined.SettingsBackupRestore
import androidx.compose.material.icons.outlined.Star
import androidx.compose.material.icons.outlined.StarOutline
import androidx.compose.material.icons.outlined.Visibility
import androidx.compose.material.icons.outlined.VisibilityOff
import androidx.compose.material.icons.outlined.WarningAmber
import androidx.compose.material.icons.outlined.WbSunny
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.desktap.app.DeskTapApp
import com.desktap.app.control.BatchCommand
import com.desktap.app.control.DeviceLink
import com.desktap.app.core.net.PcAddress
import com.desktap.app.core.store.PairedPc
import com.desktap.app.ui.design.ActionTile
import com.desktap.app.ui.design.DeskCard
import com.desktap.app.ui.design.IconAction
import com.desktap.app.ui.design.InfoRow
import com.desktap.app.ui.design.InlineBanner
import com.desktap.app.ui.design.LoadingLine
import com.desktap.app.ui.design.MonitorBrightnessRow
import com.desktap.app.ui.design.PcAudioControl
import com.desktap.app.ui.design.QuietButton
import com.desktap.app.ui.design.SectionLabel
import com.desktap.app.ui.design.Separator
import com.desktap.app.ui.design.SettingRow
import com.desktap.app.ui.design.StatusPill
import com.desktap.app.ui.design.Tone
import com.desktap.app.ui.design.pendingSummary
import com.desktap.app.ui.theme.DeskTapTheme
import com.desktap.app.ui.theme.MonoStyle
import com.desktap.app.ui.theme.Radius
import com.desktap.app.ui.theme.Space
import kotlinx.coroutines.launch

/**
 * 设备详情：身份、真实状态、待恢复、单机控制、逐屏亮度、连接信息与设备管理。
 * 所有操作都以该设备的 pcId 为界，不会波及其他电脑。
 */
@Composable
fun DeviceDetailScreen(app: DeskTapApp, pcId: String?, onBack: () -> Unit) {
    val state by app.control.state.collectAsState()
    val pc = state.devices.firstOrNull { it.pcId == pcId }
    val scope = rememberCoroutineScope()
    var showRename by remember { mutableStateOf(false) }
    var showUnpair by remember { mutableStateOf(false) }
    var showAddress by remember { mutableStateOf(false) }
    var showAdvanced by rememberSaveable { mutableStateOf(false) }

    LaunchedEffect(pcId) { pcId?.let { app.control.refreshDevice(it) } }

    if (pc == null) {
        Column(
            modifier = Modifier.fillMaxSize().statusBarsPadding(),
            verticalArrangement = Arrangement.Center,
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            Text("该电脑已不在配对列表中", style = MaterialTheme.typography.bodyLarge, color = DeskTapTheme.colors.textSecondary)
            Spacer(Modifier.height(Space.sm))
            QuietButton("返回") { onBack() }
        }
        return
    }

    val rt = state.runtimeOf(pc.pcId)
    val c = DeskTapTheme.colors
    val online = rt.link == DeviceLink.ONLINE

    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).statusBarsPadding()) {
        // 顶部栏
        Row(
            Modifier.fillMaxWidth().padding(start = Space.xs, end = Space.md, top = Space.xs, bottom = Space.xs),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            IconAction(
                Icons.AutoMirrored.Filled.ArrowBack,
                description = "返回",
                testTag = "detail-back",
                onClick = onBack,
            )
            Spacer(Modifier.width(Space.xxs))
            Column(Modifier.weight(1f)) {
                Text(
                    pc.displayName,
                    style = MaterialTheme.typography.headlineSmall,
                    color = c.textPrimary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
        }

        // 身份与实时状态
        DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
            Column(Modifier.padding(Space.md)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    DeviceTypeBadge(pc, rt.link, size = 52)
                    Spacer(Modifier.width(Space.sm))
                    Column(Modifier.weight(1f)) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Text(
                                when (rt.link) {
                                    DeviceLink.ONLINE -> "已连接"
                                    DeviceLink.UNAUTHORIZED -> "未授权"
                                    DeviceLink.CERT_ERROR -> "证书异常"
                                    DeviceLink.OFFLINE -> "离线"
                                    else -> "正在检测"
                                },
                                style = MaterialTheme.typography.titleMedium,
                                color = when (rt.link) {
                                    DeviceLink.ONLINE -> c.textPrimary
                                    DeviceLink.UNAUTHORIZED, DeviceLink.CERT_ERROR -> c.error
                                    DeviceLink.OFFLINE -> c.textSecondary
                                    else -> c.textTertiary
                                },
                            )
                            if (pc.pcId == state.defaultId) {
                                Spacer(Modifier.width(6.dp))
                                Icon(
                                    Icons.Outlined.Star,
                                    contentDescription = "默认电脑",
                                    tint = c.accent,
                                    modifier = Modifier.size(14.dp),
                                )
                            }
                        }
                        Text(
                            buildString {
                                append("${rt.status?.monitors?.size ?: pc.monitorCount} 台显示器")
                                if (pc.userLabel.isNotBlank() && pc.pcName.isNotBlank()) append(" · ${pc.pcName}")
                            },
                            style = MaterialTheme.typography.bodySmall,
                            color = c.textSecondary,
                        )
                    }
                }
                if (rt.lastError != null && !online) {
                    Spacer(Modifier.height(Space.xs))
                    Text(rt.lastError!!, style = MaterialTheme.typography.bodySmall, color = c.error)
                }
                if (rt.privacyActive) {
                    Spacer(Modifier.height(Space.sm))
                    InlineBanner(
                        tone = Tone.ACCENT,
                        title = "隐私模式进行中",
                        message = "窗口已隐藏、亮度已调暗",
                        actionLabel = "恢复现场",
                        actionEnabled = !state.batchRunning,
                        onAction = { app.control.runBatch(BatchCommand.RESTORE_SCENE, listOf(pc.pcId)) },
                    )
                }
            }
        }

        // 待恢复（只针对这台电脑）
        val windows = rt.windowsPending.takeIf { rt.status != null } ?: pc.lastKnown.windowsPending
        val brightness = rt.brightnessPending.takeIf { rt.status != null } ?: pc.lastKnown.brightnessPending
        val audio = rt.audioPending.takeIf { rt.status != null } ?: pc.lastKnown.audioPending
        val privacy = rt.status?.privacy?.state ?: pc.lastKnown.privacy
        if (windows > 0 || brightness || audio || privacy == "active") {
            Spacer(Modifier.height(Space.sm))
            InlineBanner(
                tone = Tone.WARNING,
                title = "存在未恢复现场",
                message = pendingSummary(windows, brightness, privacy == "active", audio),
                actionLabel = "恢复本机",
                actionEnabled = online && !state.batchRunning,
                testTag = "detail-pending",
                onAction = { app.control.runBatch(BatchCommand.RESTORE_SCENE, listOf(pc.pcId)) },
                modifier = Modifier.padding(horizontal = Space.lg),
            )
        }

        // 单机控制
        SectionLabel("仅控制这台电脑")
        Column(
            Modifier.fillMaxWidth().padding(horizontal = Space.lg),
            verticalArrangement = Arrangement.spacedBy(10.dp),
        ) {
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                ActionTile(
                    Icons.Outlined.DesktopWindows, "显示桌面",
                    enabled = online && !state.batchRunning,
                    testTag = "detail-show",
                    modifier = Modifier.weight(1f),
                ) { app.control.runBatch(BatchCommand.SHOW_DESKTOP, listOf(pc.pcId)) }
                ActionTile(
                    Icons.Outlined.Restore, "恢复窗口",
                    enabled = online && !state.batchRunning,
                    testTag = "detail-restore-windows",
                    modifier = Modifier.weight(1f),
                ) { app.control.runBatch(BatchCommand.RESTORE_WINDOWS, listOf(pc.pcId)) }
            }
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                ActionTile(
                    Icons.Outlined.DarkMode, "最低亮度",
                    enabled = online && !state.batchRunning,
                    testTag = "detail-min-brightness",
                    modifier = Modifier.weight(1f),
                ) { app.control.runBatch(BatchCommand.MIN_BRIGHTNESS, listOf(pc.pcId)) }
                ActionTile(
                    Icons.Outlined.WbSunny, "恢复亮度",
                    enabled = online && !state.batchRunning,
                    testTag = "detail-restore-brightness",
                    modifier = Modifier.weight(1f),
                ) { app.control.runBatch(BatchCommand.RESTORE_BRIGHTNESS, listOf(pc.pcId)) }
            }
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                ActionTile(
                    if (rt.privacyActive) Icons.Outlined.Visibility else Icons.Outlined.VisibilityOff,
                    if (rt.privacyActive) "退出隐私" else "隐私模式",
                    tone = Tone.ACCENT,
                    enabled = online && !state.batchRunning,
                    testTag = "detail-privacy",
                    modifier = Modifier.weight(1f),
                ) {
                    app.control.runBatch(
                        if (rt.privacyActive) BatchCommand.PRIVACY_EXIT else BatchCommand.PRIVACY_ENTER,
                        listOf(pc.pcId),
                    )
                }
                ActionTile(
                    Icons.Outlined.SettingsBackupRestore, "恢复现场",
                    tone = if (windows > 0 || brightness || audio) Tone.WARNING else Tone.NEUTRAL,
                    enabled = online && !state.batchRunning,
                    testTag = "detail-restore-scene",
                    modifier = Modifier.weight(1f),
                ) { app.control.runBatch(BatchCommand.RESTORE_SCENE, listOf(pc.pcId)) }
            }
            if (!online) {
                Text(
                    text = when (rt.link) {
                        DeviceLink.UNAUTHORIZED -> "凭据已失效：重试无效，请在电脑端撤销后重新配对。"
                        DeviceLink.CERT_ERROR -> "证书与已记录指纹不一致：请核对电脑端指纹后重新配对。"
                        DeviceLink.OFFLINE -> "电脑离线：本机亮度与窗口状态未被改动，指令也不会排队。"
                        else -> "正在检测电脑状态…"
                    },
                    style = MaterialTheme.typography.bodySmall,
                    color = c.textTertiary,
                )
            }
        }

        // 逐屏亮度
        SectionLabel("显示器")
        DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
            when {
                rt.status == null && (rt.link == DeviceLink.UNKNOWN || rt.busy) -> LoadingLine()
                rt.status == null -> Column(Modifier.padding(Space.md)) {
                    Text(
                        "电脑离线，暂时无法读取亮度。",
                        style = MaterialTheme.typography.bodySmall,
                        color = c.textSecondary,
                    )
                    if (pc.lastKnown.monitorNames.isNotEmpty()) {
                        Spacer(Modifier.height(4.dp))
                        Text(
                            "上次已知：" + pc.lastKnown.monitorNames.joinToString("、"),
                            style = MaterialTheme.typography.labelSmall,
                            color = c.textTertiary,
                        )
                    }
                }

                rt.status!!.monitors.isEmpty() -> Text(
                    "未检测到显示器",
                    style = MaterialTheme.typography.bodySmall,
                    color = c.textTertiary,
                    modifier = Modifier.padding(Space.md),
                )

                else -> Column(Modifier.padding(horizontal = Space.md, vertical = Space.xs)) {
                    rt.status!!.monitors.forEachIndexed { index, monitor ->
                        if (index > 0) Separator(Modifier.padding(vertical = 4.dp))
                        MonitorBrightnessRow(pc, monitor, app, Modifier.padding(vertical = 8.dp))
                    }
                }
            }
        }

        // 系统音量
        SectionLabel("系统音量")
        DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
            if (rt.status == null && (rt.link == DeviceLink.UNKNOWN || rt.busy)) {
                LoadingLine()
            } else {
                Column {
                    PcAudioControl(
                        pc = pc,
                        audio = rt.status?.audio,
                        unsupported = rt.status != null && rt.status?.audio == null,
                        app = app,
                        modifier = Modifier.padding(Space.md),
                    )
                    if (rt.status == null && pc.lastKnown.audioEndpointName.isNotBlank()) {
                        Text(
                            "上次已知：${pc.lastKnown.audioEndpointName} · " +
                                "${pc.lastKnown.audioVolume?.let { "$it%" } ?: "--"}" +
                                if (pc.lastKnown.audioMuted) " · 已静音" else "",
                            style = MaterialTheme.typography.labelSmall,
                            color = c.textTertiary,
                            modifier = Modifier.padding(start = Space.md, end = Space.md, bottom = Space.md),
                        )
                    }
                }
            }
        }

        // 连接信息（折叠）：卡片首行已说明内容，不再叠一个重复的区域标题
        Spacer(Modifier.height(Space.lg))
        DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
            Column {
                Row(
                    Modifier.fillMaxWidth().padding(Space.md),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Icon(Icons.Outlined.Info, contentDescription = null, tint = c.textSecondary, modifier = Modifier.size(17.dp))
                    Spacer(Modifier.width(Space.sm))
                    Text(
                        "设备 ID、证书指纹与协议版本",
                        style = MaterialTheme.typography.bodyMedium,
                        color = c.textPrimary,
                        modifier = Modifier.weight(1f),
                    )
                    QuietButton(if (showAdvanced) "收起" else "展开") { showAdvanced = !showAdvanced }
                }
                AnimatedVisibility(
                    visible = showAdvanced,
                    enter = fadeIn(tween(180)) + expandVertically(tween(200)),
                    exit = fadeOut(tween(120)) + shrinkVertically(tween(180)),
                ) {
                    Column(Modifier.padding(start = Space.md, end = Space.md, bottom = Space.md)) {
                        Separator()
                        Spacer(Modifier.height(Space.xs))
                        InfoRow("连接地址", pc.addressLabel)
                        InfoRow("电脑名称", pc.pcName.ifBlank { "—" })
                        if (pc.hostname.isNotBlank()) InfoRow("主机名", pc.hostname)
                        InfoRow("设备 ID", pc.pcId, monospace = true)
                        InfoRow(
                            "证书指纹",
                            pc.fingerprint.chunked(32).joinToString("\n"),
                            monospace = true,
                        )
                        InfoRow("协议版本", "v${pc.protocol}")
                        if (pc.agentVersion.isNotBlank()) InfoRow("电脑端版本", pc.agentVersion)
                        InfoRow(
                            "最近连接",
                            if (pc.lastConnectedAt > 0) {
                                java.text.SimpleDateFormat("MM-dd HH:mm", java.util.Locale.getDefault())
                                    .format(java.util.Date(pc.lastConnectedAt))
                            } else "从未",
                        )
                        InfoRow(
                            "显示器",
                            "${rt.status?.monitors?.size ?: pc.monitorCount} 台" +
                                (if (pc.capabilities.isNotEmpty()) " · 通道 ${pc.capabilities.joinToString("/")}" else ""),
                        )
                    }
                }
            }
        }

        // 管理
        SectionLabel("管理")
        DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
            Column {
                SettingRow(
                    icon = Icons.Outlined.Edit,
                    title = "自定义名称",
                    showChevron = true,
                    testTag = "detail-rename",
                    onClick = { showRename = true },
                )
                Separator(Modifier.padding(start = 60.dp))
                SettingRow(
                    icon = Icons.Outlined.Link,
                    title = "修改连接地址",
                    subtitle = pc.addressLabel,
                    showChevron = true,
                    testTag = "detail-address",
                    onClick = { showAddress = true },
                )
                Separator(Modifier.padding(start = 60.dp))
                SettingRow(
                    icon = Icons.Outlined.Refresh,
                    title = "重新连接",
                    showChevron = false,
                    testTag = "detail-reconnect",
                    onClick = { app.control.refreshDevice(pc.pcId) },
                )
                Separator(Modifier.padding(start = 60.dp))
                SettingRow(
                    icon = if (pc.pcId == state.defaultId) Icons.Outlined.Star else Icons.Outlined.StarOutline,
                    title = if (pc.pcId == state.defaultId) "已是默认电脑" else "设为默认电脑",
                    showChevron = false,
                    testTag = "detail-set-default",
                    onClick = {
                        if (pc.pcId != state.defaultId) {
                            scope.launch { app.control.setDefault(pc.pcId) }
                        }
                    },
                )
                Separator(Modifier.padding(start = 60.dp))
                SettingRow(
                    icon = Icons.Outlined.Delete,
                    title = "解除配对",
                    showChevron = true,
                    testTag = "detail-unpair",
                    onClick = { showUnpair = true },
                )
            }
        }

        Spacer(Modifier.height(Space.xxl))
    }

    if (showRename) RenameDialog(pc, app, onDismiss = { showRename = false })
    if (showAddress) AddressDialog(pc, app, onDismiss = { showAddress = false })
    if (showUnpair) {
        UnpairDialog(
            pc = pc,
            app = app,
            onDismiss = { showUnpair = false },
            onDone = {
                showUnpair = false
                onBack()
            },
        )
    }
}

@Composable
private fun RenameDialog(pc: PairedPc, app: DeskTapApp, onDismiss: () -> Unit) {
    var text by remember { mutableStateOf(pc.userLabel) }
    val scope = rememberCoroutineScope()
    val c = DeskTapTheme.colors
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = c.surface,
        shape = RoundedCornerShape(Radius.panel),
        title = { Text("自定义名称", style = MaterialTheme.typography.titleLarge, color = c.textPrimary) },
        text = {
            OutlinedTextField(
                value = text,
                onValueChange = { text = it.take(24) },
                label = { Text("备注名（留空则用电脑端名称）") },
                singleLine = true,
                modifier = Modifier.fillMaxWidth().testTag("rename-input"),
            )
        },
        confirmButton = {
            TextButton(
                onClick = {
                    scope.launch { app.control.renameDevice(pc.pcId, text) }
                    onDismiss()
                },
                modifier = Modifier.testTag("rename-save"),
            ) { Text("保存", fontWeight = FontWeight.SemiBold) }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("取消", color = c.textSecondary) } },
    )
}

@Composable
private fun AddressDialog(pc: PairedPc, app: DeskTapApp, onDismiss: () -> Unit) {
    var host by remember { mutableStateOf(pc.host) }
    var port by remember { mutableStateOf(pc.port.toString()) }
    var message by remember { mutableStateOf<String?>(null) }
    val scope = rememberCoroutineScope()
    val c = DeskTapTheme.colors
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = c.surface,
        shape = RoundedCornerShape(Radius.panel),
        title = { Text("修改连接地址", style = MaterialTheme.typography.titleLarge, color = c.textPrimary) },
        text = {
            Column {
                Text(
                    "电脑换 IP 时改这里，设备身份与配对凭据不变。",
                    style = MaterialTheme.typography.bodySmall,
                    color = c.textSecondary,
                )
                Spacer(Modifier.height(Space.sm))
                OutlinedTextField(
                    value = host,
                    onValueChange = { host = it },
                    label = { Text("IP 地址") },
                    singleLine = true,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
                    modifier = Modifier.fillMaxWidth().testTag("address-host"),
                )
                Spacer(Modifier.height(Space.xs))
                OutlinedTextField(
                    value = port,
                    onValueChange = { port = it.filter { ch -> ch.isDigit() }.take(5) },
                    label = { Text("端口") },
                    singleLine = true,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                    modifier = Modifier.fillMaxWidth().testTag("address-port"),
                )
                message?.let {
                    Spacer(Modifier.height(Space.xs))
                    Text(it, style = MaterialTheme.typography.bodySmall, color = c.error)
                }
            }
        },
        confirmButton = {
            TextButton(
                enabled = PcAddress.isValidHost(host.trim()) && (port.toIntOrNull() ?: 0) in 1..65535,
                onClick = {
                    scope.launch {
                        app.control.updateAddress(pc.pcId, host.trim(), port.toIntOrNull() ?: pc.port)
                        onDismiss()
                    }
                },
                modifier = Modifier.testTag("address-save"),
            ) { Text("保存并重连", fontWeight = FontWeight.SemiBold) }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("取消", color = c.textSecondary) } },
    )
}

@Composable
private fun UnpairDialog(
    pc: PairedPc,
    app: DeskTapApp,
    onDismiss: () -> Unit,
    onDone: () -> Unit,
) {
    val scope = rememberCoroutineScope()
    val c = DeskTapTheme.colors
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = c.surface,
        shape = RoundedCornerShape(Radius.panel),
        icon = { Icon(Icons.Outlined.WarningAmber, contentDescription = null, tint = c.warning) },
        title = {
            Text(
                "解除与「${pc.displayName}」的配对？",
                style = MaterialTheme.typography.titleLarge,
                color = c.textPrimary,
            )
        },
        text = {
            Text(
                "删除本机保存的凭据与证书指纹。其他电脑不受影响；电脑端授权仍在，彻底撤销需在电脑端操作。",
                style = MaterialTheme.typography.bodyMedium,
                color = c.textSecondary,
            )
        },
        confirmButton = {
            TextButton(
                onClick = {
                    scope.launch {
                        app.control.unpair(pc.pcId)
                        onDone()
                    }
                },
                modifier = Modifier.testTag("unpair-confirm"),
            ) { Text("解除配对", color = c.error, fontWeight = FontWeight.SemiBold) }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("取消", color = c.textSecondary) } },
    )
}
