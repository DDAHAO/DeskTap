package com.desktap.app.ui

import androidx.compose.foundation.background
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
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.outlined.Add
import androidx.compose.material.icons.outlined.Delete
import androidx.compose.material.icons.outlined.GridView
import androidx.compose.material.icons.outlined.Keyboard
import androidx.compose.material.icons.outlined.MoreHoriz
import androidx.compose.material.icons.outlined.QrCodeScanner
import androidx.compose.material.icons.outlined.Star
import androidx.compose.material.icons.outlined.StarOutline
import androidx.compose.material.icons.outlined.Wifi
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.desktap.app.DeskTapApp
import com.desktap.app.control.DeviceLink
import com.desktap.app.core.net.PcAddress
import com.desktap.app.core.store.PairedPc
import com.desktap.app.ui.design.DeskCard
import com.desktap.app.ui.design.EmptyState
import com.desktap.app.ui.design.IconAction
import com.desktap.app.ui.design.PageHeader
import com.desktap.app.ui.design.PrimaryButton
import com.desktap.app.ui.design.QuietButton
import com.desktap.app.ui.design.SecondaryButton
import com.desktap.app.ui.design.SectionLabel
import com.desktap.app.ui.design.Separator
import com.desktap.app.ui.design.SettingRow
import com.desktap.app.ui.design.StatusPill
import com.desktap.app.ui.design.Tone
import com.desktap.app.ui.design.toneColor
import com.desktap.app.ui.theme.DeskTapTheme
import com.desktap.app.ui.theme.MonoStyle
import com.desktap.app.ui.theme.Radius
import com.desktap.app.ui.theme.Space
import kotlinx.coroutines.launch

/**
 * 设备管理：多电脑列表 / 默认电脑 / 排序 / 删除记录 / 手动连接 / 自动发现 / 磁贴范围。
 * 技术信息（IP、指纹、设备 ID）只在这里的「设备详情」里出现，首页保持克制。
 */
@Composable
fun DevicesScreen(
    app: DeskTapApp,
    onScan: () -> Unit,
    onDetail: (String) -> Unit,
    onStartPairing: () -> Unit,
) {
    val state by app.control.state.collectAsState()
    val devices = state.devices
    val scope = rememberCoroutineScope()
    var showManual by remember { mutableStateOf(false) }
    var confirmRemove by remember { mutableStateOf<String?>(null) }
    var showTileTargets by remember { mutableStateOf(false) }
    val tileTargets by app.repo.tileTargets.collectAsState()
    val discovered by app.discovery.found.collectAsState()

    Column(
        modifier = Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState()),
    ) {
        PageHeader(
            title = "设备",
            // 空态已经说明「还没有配对电脑」，不再重复 0 台 / 0 台
            subtitle = if (devices.isEmpty()) null
            else "已配对 ${devices.size} 台 · 在线 ${state.onlineCount} 台",
            actions = {
                IconAction(
                    Icons.Outlined.Add,
                    description = "添加电脑",
                    testTag = "devices-add",
                    onClick = onStartPairing,
                )
            },
        )

        if (devices.isEmpty()) {
            EmptyState(
                icon = Icons.Outlined.Wifi,
                title = "还没有配对电脑",
                message = "在电脑上启动 DeskTap，然后扫码或输入 IP。",
                primaryLabel = "扫码添加电脑",
                secondaryLabel = "手动输入 IP",
                onPrimary = onStartPairing,
                onSecondary = { showManual = true },
                primaryTag = "devices-scan",
                secondaryTag = "devices-manual",
            )
        } else {
            Column(
                modifier = Modifier.fillMaxWidth().padding(horizontal = Space.lg),
                verticalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                devices.forEachIndexed { index, device ->
                    ManagedDeviceCard(
                        app = app,
                        pc = device,
                        isDefault = device.pcId == state.defaultId,
                        canMoveUp = index > 0,
                        canMoveDown = index < devices.lastIndex,
                        onDetail = { onDetail(device.pcId) },
                        onRemove = { confirmRemove = device.pcId },
                    )
                }
            }
        }

        if (discovered.isNotEmpty()) {
            SectionLabel("同一局域网内发现")
            Column(
                modifier = Modifier.fillMaxWidth().padding(horizontal = Space.lg),
                verticalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                discovered.forEach { d ->
                    val paired = devices.any { it.pcId == d.machineId }
                    DeskCard {
                        Row(
                            Modifier.padding(horizontal = Space.md, vertical = 12.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Box(
                                Modifier.size(38.dp).clip(RoundedCornerShape(12.dp))
                                    .background(DeskTapTheme.colors.surfaceSunken),
                                contentAlignment = Alignment.Center,
                            ) {
                                Icon(
                                    Icons.Outlined.Wifi,
                                    contentDescription = null,
                                    tint = DeskTapTheme.colors.textSecondary,
                                    modifier = Modifier.size(18.dp),
                                )
                            }
                            Spacer(Modifier.width(Space.sm))
                            Column(Modifier.weight(1f)) {
                                Text(d.name, style = MaterialTheme.typography.titleSmall, color = DeskTapTheme.colors.textPrimary)
                            }
                            if (paired) {
                                StatusPill("已配对", Tone.NEUTRAL)
                            } else {
                                QuietButton("配对", onClick = onStartPairing)
                            }
                        }
                    }
                }
            }
        }

        SectionLabel("快捷入口")
        QuickTargetCard(
            devices = devices,
            targets = tileTargets,
            defaultId = state.defaultId,
            onOpen = { showTileTargets = true },
        )

        Spacer(Modifier.height(Space.xxl))
    }

    if (showManual) {
        ManualPairDialog(app, onDismiss = { showManual = false })
    }
    if (showTileTargets) {
        TileTargetDialog(
            app = app,
            devices = devices,
            current = tileTargets,
            onDismiss = { showTileTargets = false },
        )
    }

    confirmRemove?.let { pcId ->
        val target = devices.firstOrNull { it.pcId == pcId }
        AlertDialog(
            onDismissRequest = { confirmRemove = null },
            containerColor = DeskTapTheme.colors.surface,
            shape = RoundedCornerShape(Radius.panel),
            title = {
                Text(
                    "删除「${target?.displayName ?: "这台电脑"}」的记录？",
                    style = MaterialTheme.typography.titleLarge,
                    color = DeskTapTheme.colors.textPrimary,
                )
            },
            text = {
                Text(
                    "只删除本机保存的凭据与指纹；其他电脑与电脑端授权不受影响。",
                    style = MaterialTheme.typography.bodyMedium,
                    color = DeskTapTheme.colors.textSecondary,
                )
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        scope.launch {
                            app.control.unpair(pcId)
                            confirmRemove = null
                        }
                    },
                    modifier = Modifier.testTag("confirm-remove"),
                ) {
                    Text("确认删除", color = DeskTapTheme.colors.error, fontWeight = FontWeight.SemiBold)
                }
            },
            dismissButton = {
                TextButton(onClick = { confirmRemove = null }) {
                    Text("取消", color = DeskTapTheme.colors.textSecondary)
                }
            },
        )
    }
}

@Composable
private fun ManagedDeviceCard(
    app: DeskTapApp,
    pc: PairedPc,
    isDefault: Boolean,
    canMoveUp: Boolean,
    canMoveDown: Boolean,
    onDetail: () -> Unit,
    onRemove: () -> Unit,
) {
    val c = DeskTapTheme.colors
    val state by app.control.state.collectAsState()
    val rt = state.runtime[pc.pcId]
    val scope = rememberCoroutineScope()
    var menu by remember { mutableStateOf(false) }

    DeskCard {
        Row(
            Modifier.padding(start = Space.md, end = Space.xs, top = 13.dp, bottom = 13.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Box {
                DeviceTypeBadge(pc, rt?.link ?: DeviceLink.UNKNOWN, size = 44)
            }
            Spacer(Modifier.width(Space.sm))
            Column(
                Modifier.weight(1f).clickable(onClick = onDetail),
            ) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text(
                        pc.displayName,
                        style = MaterialTheme.typography.titleSmall,
                        color = c.textPrimary,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                    if (isDefault) {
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
                    linkLine(rt ?: com.desktap.app.control.DeviceRuntime(), pc),
                    style = MaterialTheme.typography.labelSmall,
                    color = when (rt?.link) {
                        DeviceLink.ONLINE -> c.textSecondary
                        DeviceLink.UNAUTHORIZED, DeviceLink.CERT_ERROR -> c.error
                        else -> c.textTertiary
                    },
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                )
                if (rt?.hasPending == true || pc.lastKnown.hasPending) {
                    Spacer(Modifier.height(4.dp))
                    StatusPill("待恢复", Tone.WARNING, showDot = false)
                }
            }
            Box {
                IconAction(
                    Icons.Outlined.MoreHoriz,
                    description = "管理 ${pc.displayName}",
                    testTag = "device-more-${pc.pcId}",
                    onClick = { menu = true },
                )
                DropdownMenu(
                    expanded = menu,
                    onDismissRequest = { menu = false },
                    containerColor = c.surfaceElevated,
                    shape = RoundedCornerShape(Radius.card),
                ) {
                    DropdownMenuItem(
                        text = { Text("查看详情") },
                        onClick = {
                            menu = false
                            onDetail()
                        },
                    )
                    if (!isDefault) {
                        DropdownMenuItem(
                            text = { Text("设为默认电脑") },
                            modifier = Modifier.testTag("device-default-${pc.pcId}"),
                            onClick = {
                                menu = false
                                scope.launch { app.control.setDefault(pc.pcId) }
                            },
                        )
                    }
                    DropdownMenuItem(
                        text = { Text("上移") },
                        enabled = canMoveUp,
                        onClick = {
                            menu = false
                            scope.launch { app.control.moveDevice(pc.pcId, up = true) }
                        },
                    )
                    DropdownMenuItem(
                        text = { Text("下移") },
                        enabled = canMoveDown,
                        onClick = {
                            menu = false
                            scope.launch { app.control.moveDevice(pc.pcId, up = false) }
                        },
                    )
                    DropdownMenuItem(
                        text = { Text("删除记录", color = c.error) },
                        modifier = Modifier.testTag("device-remove-${pc.pcId}"),
                        onClick = {
                            menu = false
                            onRemove()
                        },
                    )
                }
            }
            Icon(
                Icons.AutoMirrored.Filled.KeyboardArrowRight,
                contentDescription = null,
                tint = c.textTertiary,
                modifier = Modifier.padding(end = Space.sm).size(18.dp).clickable(onClick = onDetail),
            )
        }
    }
}

// ============ 快捷入口目标 ============

@Composable
private fun QuickTargetCard(
    devices: List<PairedPc>,
    targets: List<String>,
    defaultId: String?,
    onOpen: () -> Unit,
) {
    val label = when {
        targets == com.desktap.app.core.store.DeviceRepository.ALL_TARGETS ->
            "全部电脑（${devices.size} 台）"

        targets.isEmpty() -> "默认电脑：" +
            (devices.firstOrNull { it.pcId == defaultId }?.displayName ?: "尚未设置")

        else -> targets.mapNotNull { id -> devices.firstOrNull { it.pcId == id }?.displayName }
            .joinToString("、").ifBlank { "默认电脑" }
    }
    DeskCard(
        modifier = Modifier.padding(horizontal = Space.lg).testTag("tile-targets"),
    ) {
        Row(
            Modifier.clickable(onClick = onOpen).padding(Space.md),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Box(
                Modifier.size(38.dp).clip(RoundedCornerShape(12.dp))
                    .background(DeskTapTheme.colors.surfaceSunken),
                contentAlignment = Alignment.Center,
            ) {
                Icon(
                    Icons.Outlined.GridView,
                    contentDescription = null,
                    tint = DeskTapTheme.colors.textSecondary,
                    modifier = Modifier.size(18.dp),
                )
            }
            Spacer(Modifier.width(Space.sm))
            Column(Modifier.weight(1f)) {
                Text(
                    "下拉磁贴控制的电脑",
                    style = MaterialTheme.typography.titleSmall,
                    color = DeskTapTheme.colors.textPrimary,
                )
                Text(
                    label,
                    style = MaterialTheme.typography.bodySmall,
                    color = DeskTapTheme.colors.textSecondary,
                )
            }
            Icon(
                Icons.AutoMirrored.Filled.KeyboardArrowRight,
                contentDescription = null,
                tint = DeskTapTheme.colors.textTertiary,
                modifier = Modifier.size(18.dp),
            )
        }
    }
}

@Composable
internal fun TileTargetDialog(
    app: DeskTapApp,
    devices: List<PairedPc>,
    current: List<String>,
    onDismiss: () -> Unit,
) {
    val scope = rememberCoroutineScope()
    var all by remember { mutableStateOf(current == com.desktap.app.core.store.DeviceRepository.ALL_TARGETS) }
    var picked by remember { mutableStateOf(current.filterNot { it == "__all__" }.toSet()) }
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = DeskTapTheme.colors.surface,
        shape = RoundedCornerShape(Radius.panel),
        title = {
            Text(
                "磁贴控制哪些电脑？",
                style = MaterialTheme.typography.titleLarge,
                color = DeskTapTheme.colors.textPrimary,
            )
        },
        text = {
            Column {
                Text(
                    "5 个磁贴共用这组目标。",
                    style = MaterialTheme.typography.bodySmall,
                    color = DeskTapTheme.colors.textSecondary,
                )
                Spacer(Modifier.height(Space.sm))
                Row(horizontalArrangement = Arrangement.spacedBy(Space.xs)) {
                    FilterChipLike("全部电脑", all) { all = true }
                    FilterChipLike("指定 / 默认", !all) {
                        all = false
                        if (picked.isEmpty()) picked = emptySet()
                    }
                }
                Spacer(Modifier.height(Space.xs))
                if (all) {
                    Text(
                        "全部 ${devices.size} 台电脑",
                        style = MaterialTheme.typography.bodyMedium,
                        color = DeskTapTheme.colors.textPrimary,
                    )
                } else {
                    Text(
                        "不勾选则只控制默认电脑。",
                        style = MaterialTheme.typography.labelSmall,
                        color = DeskTapTheme.colors.textTertiary,
                    )
                    devices.forEach { pc ->
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            androidx.compose.material3.Checkbox(
                                checked = pc.pcId in picked,
                                onCheckedChange = { on ->
                                    picked = if (on) picked + pc.pcId else picked - pc.pcId
                                },
                            )
                            Text(
                                pc.displayName,
                                style = MaterialTheme.typography.bodyMedium,
                                color = DeskTapTheme.colors.textPrimary,
                            )
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(
                onClick = {
                    val targets = when {
                        all -> com.desktap.app.core.store.DeviceRepository.ALL_TARGETS
                        else -> picked.toList()
                    }
                    scope.launch { app.repo.setTileTargets(targets) }
                    onDismiss()
                },
            ) { Text("保存", fontWeight = FontWeight.SemiBold) }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("取消", color = DeskTapTheme.colors.textSecondary) }
        },
    )
}

@Composable
private fun FilterChipLike(label: String, selected: Boolean, onClick: () -> Unit) {
    val c = DeskTapTheme.colors
    Box(
        Modifier
            .clip(RoundedCornerShape(Radius.pill))
            .background(if (selected) c.accent else c.surfaceSunken)
            .clickable(onClick = onClick)
            .padding(horizontal = 14.dp, vertical = 8.dp),
    ) {
        Text(
            label,
            style = MaterialTheme.typography.labelMedium,
            color = if (selected) c.onAccent else c.textSecondary,
        )
    }
}

// ============ 手动连接 ============

@Composable
private fun ManualPairDialog(app: DeskTapApp, onDismiss: () -> Unit) {
    var host by remember { mutableStateOf("") }
    var port by remember { mutableStateOf("48317") }
    var step by remember { mutableStateOf(0) } // 0 输入 → 1 核对指纹 + 配对码
    var message by remember { mutableStateOf<String?>(null) }
    var fingerprint by remember { mutableStateOf("") }
    var pcName by remember { mutableStateOf("") }
    var code by remember { mutableStateOf("") }
    var confirmed by remember { mutableStateOf(false) }
    var busy by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    val c = DeskTapTheme.colors

    AlertDialog(
        onDismissRequest = { if (!busy) onDismiss() },
        containerColor = c.surface,
        shape = RoundedCornerShape(Radius.panel),
        title = {
            Text(
                if (step == 0) "手动连接电脑" else "核对电脑身份",
                style = MaterialTheme.typography.titleLarge,
                color = c.textPrimary,
            )
        },
        text = {
            Column {
                if (step == 0) {
                    // 两个输入框的标签已说明含义与默认端口，不再加一段重复说明
                    OutlinedTextField(
                        value = host,
                        onValueChange = { host = it },
                        label = { Text("电脑 IP 地址") },
                        singleLine = true,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
                        modifier = Modifier.fillMaxWidth().testTag("manual-host"),
                    )
                    Spacer(Modifier.height(Space.xs))
                    OutlinedTextField(
                        value = port,
                        onValueChange = { port = it.filter { ch -> ch.isDigit() }.take(5) },
                        label = { Text("端口（默认 48317）") },
                        singleLine = true,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                        modifier = Modifier.fillMaxWidth().testTag("manual-port"),
                    )
                } else {
                    Text(
                        "已连接到 ${pcName.ifBlank { "电脑" }}。请在电脑端「配对新设备」窗口逐字核对下方证书指纹：",
                        style = MaterialTheme.typography.bodySmall,
                        color = c.textSecondary,
                    )
                    Spacer(Modifier.height(Space.xs))
                    Box(
                        Modifier.fillMaxWidth().clip(RoundedCornerShape(Radius.control))
                            .background(c.surfaceSunken).padding(Space.sm),
                    ) {
                        Text(
                            fingerprint.chunked(16).joinToString("\n"),
                            style = MonoStyle,
                            color = c.accent,
                        )
                    }
                    Spacer(Modifier.height(Space.xs))
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        androidx.compose.material3.Checkbox(
                            checked = confirmed,
                            onCheckedChange = { confirmed = it },
                        )
                        Text(
                            "我已核对电脑端显示的指纹与本页一致",
                            style = MaterialTheme.typography.bodySmall,
                            color = c.textPrimary,
                            modifier = Modifier.weight(1f),
                        )
                    }
                    Spacer(Modifier.height(Space.xs))
                    OutlinedTextField(
                        value = code,
                        onValueChange = { code = it.filter { ch -> ch.isDigit() }.take(6) },
                        label = { Text("电脑端显示的 6 位配对码") },
                        singleLine = true,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword),
                        modifier = Modifier.fillMaxWidth().testTag("manual-code"),
                    )
                }
                message?.let {
                    Spacer(Modifier.height(Space.xs))
                    Text(it, style = MaterialTheme.typography.bodySmall, color = c.error)
                }
            }
        },
        confirmButton = {
            TextButton(
                enabled = !busy && when (step) {
                    0 -> PcAddress.isValidHost(host.trim()) && (port.toIntOrNull() ?: 0) in 1..65535
                    else -> code.length == 6 && confirmed
                },
                onClick = {
                    busy = true
                    message = null
                    scope.launch {
                        if (step == 0) {
                            val probed = app.control.probePc(host.trim(), port.toInt())
                            probed
                                .onSuccess { result ->
                                    fingerprint = result.fingerprint
                                    pcName = result.info.name
                                    step = 1
                                }
                                .onFailure {
                                    message = "连接失败：".plus(it.message ?: "电脑不在线")
                                }
                        } else {
                            app.control.completePairingByCode(
                                host.trim(), port.toInt(), fingerprint, code,
                                android.os.Build.MODEL.ifBlank { "我的手机" },
                            )
                                .onSuccess { onDismiss() }
                                .onFailure { message = "配对失败：".plus(it.message ?: "请检查配对码") }
                        }
                        busy = false
                    }
                },
                modifier = Modifier.testTag("manual-confirm"),
            ) {
                if (busy) {
                    CircularProgressIndicator(modifier = Modifier.size(16.dp), strokeWidth = 2.dp)
                } else {
                    Text(
                        if (step == 0) "连接" else "完成配对",
                        fontWeight = FontWeight.SemiBold,
                        color = if (busy) c.textTertiary else c.accent,
                    )
                }
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("取消", color = c.textSecondary) }
        },
    )
}
