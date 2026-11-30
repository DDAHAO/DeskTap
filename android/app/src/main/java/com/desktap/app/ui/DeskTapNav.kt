package com.desktap.app.ui

import androidx.activity.compose.BackHandler
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInHorizontally
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutHorizontally
import androidx.compose.animation.slideOutVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.asPaddingValues
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Computer
import androidx.compose.material.icons.outlined.GridView
import androidx.compose.material.icons.outlined.Settings
import androidx.compose.material.icons.outlined.SpaceDashboard
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.NavigationBarItemDefaults
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.ExperimentalComposeUiApi
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import androidx.compose.ui.unit.dp
import com.desktap.app.DeskTapApp
import com.desktap.app.ui.design.FeedbackToast
import com.desktap.app.ui.theme.DeskTapTheme

/** 一级页面（底部导航） */
enum class MainTab { CONTROL, DEVICES, SETTINGS }

/** 覆盖在一级页面之上的流程页 */
private enum class Overlay { NONE, SCAN, DETAIL }

@OptIn(ExperimentalComposeUiApi::class)
@Composable
fun DeskTapNav(
    app: DeskTapApp,
    pendingQr: com.desktap.app.core.protocol.PairQr?,
    onQrConsumed: () -> Unit,
) {
    val state by app.control.state.collectAsState()
    // 用 rememberSaveable 保存导航状态：系统深浅色切换会重建 Activity，
    // 不应把用户从设置页/设备详情踢回首页。
    var tabName by rememberSaveable { mutableStateOf(MainTab.CONTROL.name) }
    var overlayName by rememberSaveable { mutableStateOf(Overlay.NONE.name) }
    var detailId by rememberSaveable { mutableStateOf<String?>(null) }
    val tab = runCatching { MainTab.valueOf(tabName) }.getOrDefault(MainTab.CONTROL)
    val overlay = runCatching { Overlay.valueOf(overlayName) }.getOrDefault(Overlay.NONE)

    // P3-01：外部扫码器经 desktap://pair 深链打开 APP 时，自动进入扫码配对页
    androidx.compose.runtime.LaunchedEffect(pendingQr) {
        if (pendingQr != null) overlayName = Overlay.SCAN.name
    }

    BackHandler(enabled = overlay != Overlay.NONE || tab != MainTab.CONTROL) {
        when {
            overlay == Overlay.SCAN -> overlayName = Overlay.NONE.name
            overlay == Overlay.DETAIL -> overlayName = Overlay.NONE.name
            tab != MainTab.CONTROL -> tabName = MainTab.CONTROL.name
        }
    }

    Box(
        Modifier
            .fillMaxSize()
            .background(DeskTapTheme.colors.background)
            .semantics { testTagsAsResourceId = true },
    ) {
        when (overlay) {
            Overlay.SCAN -> ScanScreen(
                app = app,
                pendingQr = pendingQr,
                onQrConsumed = onQrConsumed,
                onBack = { overlayName = Overlay.NONE.name },
            )

            Overlay.DETAIL -> DeviceDetailScreen(
                app = app,
                pcId = detailId,
                onBack = { overlayName = Overlay.NONE.name },
            )

            Overlay.NONE -> Scaffold(
                containerColor = DeskTapTheme.colors.background,
                contentWindowInsets = WindowInsets(0, 0, 0, 0),
                bottomBar = {
                    DeskTapNavigationBar(tab) { selected ->
                        tabName = selected.name
                    }
                },
            ) { padding ->
                Box(
                    Modifier
                        .fillMaxSize()
                        .padding(padding)
                        .statusBarsPadding(),
                ) {
                    androidx.compose.animation.AnimatedContent(
                        targetState = tab,
                        transitionSpec = {
                            (fadeIn(tween(220)) + slideInHorizontally(tween(220)) { it / 24 })
                                .togetherWith(fadeOut(tween(160)) + slideOutHorizontally(tween(160)) { -it / 24 })
                        },
                        label = "tab",
                    ) { current ->
                        when (current) {
                            MainTab.CONTROL -> HomeScreen(
                                app = app,
                                onScan = { overlayName = Overlay.SCAN.name },
                                onSettings = { tabName = MainTab.SETTINGS.name },
                                onDetail = { id ->
                                    detailId = id
                                    overlayName = Overlay.DETAIL.name
                                },
                            )

                            MainTab.DEVICES -> DevicesScreen(
                                app = app,
                                onScan = { overlayName = Overlay.SCAN.name },
                                onDetail = { id ->
                                    detailId = id
                                    overlayName = Overlay.DETAIL.name
                                },
                                onStartPairing = { overlayName = Overlay.SCAN.name },
                            )

                            MainTab.SETTINGS -> SettingsScreen(
                                app = app,
                                onDevices = { tabName = MainTab.DEVICES.name },
                                onScan = { overlayName = Overlay.SCAN.name },
                            )
                        }
                    }
                }
            }
        }

        // 全局操作反馈：浮在底部导航之上，不遮挡内容
        AnimatedVisibility(
            visible = state.feedback != null && overlay == Overlay.NONE,
            enter = slideInVertically(tween(220)) { it } + fadeIn(tween(160)),
            exit = slideOutVertically(tween(180)) { it } + fadeOut(tween(120)),
            modifier = Modifier
                .align(Alignment.BottomCenter)
                .navigationBarsPadding()
                .padding(bottom = 76.dp),
        ) {
            state.feedback?.let { fb ->
                FeedbackToast(fb, onDismiss = { app.control.dismissFeedback() })
            }
        }
    }
}

@Composable
private fun DeskTapNavigationBar(selected: MainTab, onSelect: (MainTab) -> Unit) {
    val c = DeskTapTheme.colors
    NavigationBar(
        containerColor = c.surface,
        contentColor = c.textSecondary,
        tonalElevation = 0.dp,
    ) {
        val items = listOf(
            Triple(MainTab.CONTROL, "控制", Icons.Outlined.GridView),
            Triple(MainTab.DEVICES, "设备", Icons.Outlined.Computer),
            Triple(MainTab.SETTINGS, "设置", Icons.Outlined.Settings),
        )
        items.forEach { (tab, label, icon) ->
            NavigationBarItem(
                selected = selected == tab,
                onClick = { onSelect(tab) },
                icon = { Icon(icon, contentDescription = null) },
                label = { Text(label, style = MaterialTheme.typography.labelSmall) },
                colors = NavigationBarItemDefaults.colors(
                    selectedIconColor = c.accent,
                    selectedTextColor = c.accent,
                    unselectedIconColor = c.textTertiary,
                    unselectedTextColor = c.textTertiary,
                    indicatorColor = c.accentSoft,
                ),
                modifier = Modifier.testTag(
                    when (tab) {
                        MainTab.CONTROL -> "tab-control"
                        MainTab.DEVICES -> "tab-devices"
                        MainTab.SETTINGS -> "tab-settings"
                    },
                ),
            )
        }
    }
}
