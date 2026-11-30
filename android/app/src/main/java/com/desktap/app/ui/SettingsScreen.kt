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
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Computer
import androidx.compose.material.icons.outlined.Contrast
import androidx.compose.material.icons.outlined.GridView
import androidx.compose.material.icons.outlined.HelpOutline
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material.icons.outlined.Refresh
import androidx.compose.material.icons.outlined.Star
import androidx.compose.material.icons.outlined.StarOutline
import androidx.compose.material.icons.outlined.Wifi
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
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
import androidx.compose.ui.unit.dp
import com.desktap.app.BuildConfig
import com.desktap.app.DeskTapApp
import com.desktap.app.ui.design.BrandMark
import com.desktap.app.ui.design.DeskCard
import com.desktap.app.ui.design.PageHeader
import com.desktap.app.ui.design.QuietButton
import com.desktap.app.ui.design.SectionLabel
import com.desktap.app.ui.design.SegmentedControl
import com.desktap.app.ui.design.Separator
import com.desktap.app.ui.design.SettingRow
import com.desktap.app.ui.theme.DeskTapTheme
import com.desktap.app.ui.theme.Radius
import com.desktap.app.ui.theme.Space
import kotlinx.coroutines.launch

/**
 * 设置：外观、默认电脑、快捷入口、设备管理、局域网与帮助。
 * 只保留与日常使用有关的选项，不提供技术调参面板。
 */
@Composable
fun SettingsScreen(
    app: DeskTapApp,
    onDevices: () -> Unit,
    onScan: () -> Unit,
) {
    val state by app.control.state.collectAsState()
    val themeMode by app.repo.themeMode.collectAsState()
    val tileTargets by app.repo.tileTargets.collectAsState()
    val discoveryBusy by app.discovery.busy.collectAsState()
    val discovered by app.discovery.found.collectAsState()
    var showHelp by remember { mutableStateOf(false) }
    var showAbout by remember { mutableStateOf(false) }
    var showTile by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    val c = DeskTapTheme.colors

    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState())) {
        PageHeader(title = "设置")

        SectionLabel("外观")
        DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
            Column(Modifier.padding(Space.md)) {
                SegmentedControl(
                    options = listOf("跟随系统", "浅色", "深色"),
                    selectedIndex = when (themeMode) {
                        "light" -> 1
                        "dark" -> 2
                        else -> 0
                    },
                    testTagPrefix = "theme",
                    onSelect = { index ->
                        app.control.launchTheme(
                            when (index) {
                                1 -> "light"
                                2 -> "dark"
                                else -> "system"
                            },
                        )
                    },
                )
            }
        }

        if (state.devices.isNotEmpty()) {
            SectionLabel("默认电脑")
            DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
                Column {
                    state.devices.forEachIndexed { index, pc ->
                        if (index > 0) Separator(Modifier.padding(start = 60.dp))
                        SettingRow(
                            icon = if (pc.pcId == state.defaultId) Icons.Outlined.Star else Icons.Outlined.StarOutline,
                            title = pc.displayName,
                            subtitle = if (pc.pcId == state.defaultId) "启动时优先控制" else null,
                            value = null,
                            showChevron = false,
                            testTag = "set-default-${pc.pcId}",
                            onClick = {
                                scope.launch { app.control.setDefault(pc.pcId) }
                            },
                        )
                    }
                    if (state.devices.isEmpty()) {
                        Text(
                            "还没有配对电脑",
                            style = MaterialTheme.typography.bodySmall,
                            color = c.textTertiary,
                            modifier = Modifier.padding(Space.md),
                        )
                    }
                }
            }

            SectionLabel("控制方式")
            DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
                Column {
                    SettingRow(
                        icon = Icons.Outlined.GridView,
                        title = "下拉磁贴控制的电脑",
                        subtitle = tileScopeLabel(state.devices, tileTargets, state.defaultId),
                        showChevron = true,
                        testTag = "settings-tile-targets",
                        onClick = { showTile = true },
                    )
                    Separator(Modifier.padding(start = 60.dp))
                    SettingRow(
                        icon = Icons.Outlined.Computer,
                        title = "设备管理",
                        showChevron = true,
                        testTag = "settings-devices",
                        onClick = onDevices,
                    )
                    Separator(Modifier.padding(start = 60.dp))
                    SettingRow(
                        icon = Icons.Outlined.Refresh,
                        title = "重新发现局域网电脑",
                        subtitle = if (discoveryBusy) "正在搜索…"
                        else if (discovered.isEmpty()) "尚未发现新电脑"
                        else "已发现 ${discovered.size} 台",
                        value = null,
                        showChevron = false,
                        testTag = "settings-refresh-discovery",
                        onClick = { app.discovery.refresh() },
                    )
                }
            }
        } else {
            SectionLabel("开始使用")
            DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
                Column(Modifier.padding(Space.md)) {
                    Text(
                        "还没有配对电脑",
                        style = MaterialTheme.typography.titleMedium,
                        color = c.textPrimary,
                    )
                    Spacer(Modifier.height(Space.sm))
                    com.desktap.app.ui.design.PrimaryButton(
                        "去配对",
                        modifier = Modifier.fillMaxWidth(),
                        onClick = onScan,
                    )
                }
            }
        }

        SectionLabel("帮助")
        DeskCard(modifier = Modifier.padding(horizontal = Space.lg)) {
            Column {
                SettingRow(
                    icon = Icons.Outlined.HelpOutline,
                    title = "使用帮助",
                    showChevron = true,
                    testTag = "settings-help",
                    onClick = { showHelp = true },
                )
                Separator(Modifier.padding(start = 60.dp))
                SettingRow(
                    icon = Icons.Outlined.Info,
                    title = "关于 DeskTap",
                    showChevron = true,
                    testTag = "settings-about",
                    onClick = { showAbout = true },
                )
            }
        }

        Spacer(Modifier.height(Space.xxl))
    }

    if (showTile) {
        TileTargetDialog(
            app = app,
            devices = state.devices,
            current = tileTargets,
            onDismiss = { showTile = false },
        )
    }
    if (showHelp) HelpDialog(onDismiss = { showHelp = false })
    if (showAbout) AboutDialog(onDismiss = { showAbout = false })
}

private fun tileScopeLabel(
    devices: List<com.desktap.app.core.store.PairedPc>,
    targets: List<String>,
    defaultId: String?,
): String = when {
    targets == com.desktap.app.core.store.DeviceRepository.ALL_TARGETS -> "全部电脑（${devices.size} 台）"
    targets.isEmpty() -> "默认电脑：" +
        (devices.firstOrNull { it.pcId == defaultId }?.displayName ?: "尚未设置")
    else -> targets.mapNotNull { id -> devices.firstOrNull { it.pcId == id }?.displayName }
        .joinToString("、").ifBlank { "默认电脑" }
}

@Composable
private fun HelpDialog(onDismiss: () -> Unit) {
    val c = DeskTapTheme.colors
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = c.surface,
        shape = RoundedCornerShape(Radius.panel),
        title = { Text("使用帮助", style = MaterialTheme.typography.titleLarge, color = c.textPrimary) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(Space.xs)) {
                HelpLine("1", "电脑上启动 DeskTap，与手机连同一 Wi-Fi。")
                HelpLine("2", "托盘「配对新设备」出二维码，手机扫码并核对指纹。")
                HelpLine("3", "首页轻触操作；需要还原时点「恢复现场」。")
                HelpLine("4", "电脑离线时指令直接跳过，不排队。")
            }
        },
        confirmButton = {
            TextButton(onClick = onDismiss) { Text("知道了", fontWeight = FontWeight.SemiBold) }
        },
    )
}

@Composable
private fun HelpLine(index: String, text: String) {
    Row {
        Box(
            Modifier.size(20.dp).clip(RoundedCornerShape(6.dp))
                .background(DeskTapTheme.colors.surfaceSunken),
            contentAlignment = Alignment.Center,
        ) {
            Text(index, style = MaterialTheme.typography.labelSmall, color = DeskTapTheme.colors.textSecondary)
        }
        Spacer(Modifier.width(Space.xs))
        Text(text, style = MaterialTheme.typography.bodySmall, color = DeskTapTheme.colors.textPrimary)
    }
}

@Composable
private fun AboutDialog(onDismiss: () -> Unit) {
    val c = DeskTapTheme.colors
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = c.surface,
        shape = RoundedCornerShape(Radius.panel),
        icon = { BrandMark(size = 40.dp) },
        title = { Text("DeskTap", style = MaterialTheme.typography.titleLarge, color = c.textPrimary) },
        text = {
            Column(horizontalAlignment = Alignment.CenterHorizontally, modifier = Modifier.fillMaxWidth()) {
                Text(
                    "版本 ${BuildConfig.VERSION_NAME}",
                    style = MaterialTheme.typography.bodySmall,
                    color = c.textSecondary,
                )
                Spacer(Modifier.height(Space.sm))
                Text(
                    "局域网直连 · 无账号 · 无云服务 · 无遥测",
                    style = MaterialTheme.typography.bodySmall,
                    color = c.textSecondary,
                )
            }
        },
        confirmButton = {
            TextButton(onClick = onDismiss) { Text("关闭", fontWeight = FontWeight.SemiBold) }
        },
    )
}
