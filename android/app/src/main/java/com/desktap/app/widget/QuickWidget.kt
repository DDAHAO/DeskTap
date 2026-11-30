package com.desktap.app.widget

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.res.Configuration
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Check
import androidx.compose.material.icons.outlined.Computer
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.DpSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.glance.GlanceId
import androidx.glance.GlanceModifier
import androidx.glance.GlanceTheme
import androidx.glance.Image
import androidx.glance.ImageProvider
import androidx.glance.LocalSize
import androidx.glance.action.actionParametersOf
import androidx.glance.action.actionStartActivity
import androidx.glance.action.clickable
import androidx.glance.appwidget.GlanceAppWidget
import androidx.glance.appwidget.GlanceAppWidgetManager
import androidx.glance.appwidget.GlanceAppWidgetReceiver
import androidx.glance.appwidget.SizeMode
import androidx.glance.appwidget.action.ActionCallback
import androidx.glance.appwidget.action.actionRunCallback
import androidx.glance.appwidget.cornerRadius
import androidx.glance.appwidget.provideContent
import androidx.glance.background
import androidx.glance.layout.Alignment as GlanceAlignment
import androidx.glance.layout.Box
import androidx.glance.layout.Column as GlanceColumn
import androidx.glance.layout.Row as GlanceRow
import androidx.glance.layout.Spacer as GlanceSpacer
import androidx.glance.layout.fillMaxSize as glanceFillMaxSize
import androidx.glance.layout.fillMaxWidth as glanceFillMaxWidth
import androidx.glance.layout.height as glanceHeight
import androidx.glance.layout.padding as glancePadding
import androidx.glance.layout.size as glanceSize
import androidx.glance.layout.width as glanceWidth
import androidx.glance.text.FontWeight as GlanceFontWeight
import androidx.glance.text.Text as GlanceText
import androidx.glance.text.TextStyle
import androidx.glance.unit.ColorProvider
import com.desktap.app.DeskTapApp
import com.desktap.app.MainActivity
import com.desktap.app.R
import com.desktap.app.control.BatchCommand
import com.desktap.app.control.DeviceLink
import com.desktap.app.control.Verdict
import com.desktap.app.control.summarizeAudio
import com.desktap.app.core.store.DeviceRepository
import com.desktap.app.core.store.PairedPc
import com.desktap.app.ui.design.BrandMark
import com.desktap.app.ui.design.DeskCard
import com.desktap.app.ui.design.PrimaryButton
import com.desktap.app.ui.design.QuietButton
import com.desktap.app.ui.design.SectionLabel
import com.desktap.app.ui.design.SegmentedControl
import com.desktap.app.ui.design.Separator
import com.desktap.app.ui.theme.DeskTapTheme
import com.desktap.app.ui.theme.Radius
import com.desktap.app.ui.theme.Space
import kotlinx.coroutines.launch

/**
 * 桌面小组件（V1.1.0 多电脑）。
 *
 * 每个实例拥有独立目标配置（按 appWidgetId 保存），未配置时只控制默认电脑；
 * 支持 2×1 与 3×2 两种布局；所有按钮都等待真实结果并按聚合语义反馈。
 */
class QuickWidget : GlanceAppWidget() {

    override val sizeMode = SizeMode.Responsive(
        setOf(
            DpSize(150.dp, 64.dp),
            DpSize(250.dp, 118.dp),
        ),
    )

    override suspend fun provideGlance(context: Context, id: GlanceId) {
        val app = context.applicationContext as DeskTapApp
        app.repo.awaitLoaded()
        val stored = app.repo.widgetTargetsOf(widgetKey(context, id))
        val mode = app.repo.widgetModeOf(widgetKey(context, id))
        val targets = app.repo.resolveTargets(stored)
        val runtime = app.control.state.value.runtime
        val online = targets.count { runtime[it.pcId]?.link == DeviceLink.ONLINE }
        val pending = targets.filter {
            runtime[it.pcId]?.hasPending == true || it.lastKnown.hasPending
        }
        val privacyActive = targets.isNotEmpty() &&
            targets.all { runtime[it.pcId]?.privacyActive == true }
        val audioSummary = summarizeAudio(targets.map { runtime[it.pcId]?.status?.audio })
        // AND-03：全部目标都是旧 Agent（不支持）时明确标注，不得显示为「音量未知」
        val audioCategories = targets.map {
            com.desktap.app.control.audioTargetCategory(
                runtime[it.pcId]?.link ?: DeviceLink.UNKNOWN,
                runtime[it.pcId]?.status?.audio,
            )
        }
        val allAudioUnsupported = audioCategories.isNotEmpty() &&
            audioCategories.all { it == com.desktap.app.control.AudioTargetCategory.UNSUPPORTED }
        val audioLabel = if (allAudioUnsupported) "不支持音量控制" else audioSummary.label
        val dark = (context.resources.configuration.uiMode and
            Configuration.UI_MODE_NIGHT_MASK) == Configuration.UI_MODE_NIGHT_YES

        provideContent {
            GlanceTheme {
                val size = LocalSize.current
                val compact = size.width < 200.dp
                WidgetContent(
                    compact = compact,
                    audioMode = mode == DeviceRepository.WIDGET_MODE_AUDIO,
                    targetLabel = labelOf(targets, app.repo.devices.value.size),
                    unconfigured = stored.isEmpty() && app.repo.devices.value.size > 1,
                    paired = targets.isNotEmpty(),
                    online = online,
                    total = targets.size,
                    privacyActive = privacyActive,
                    hasPending = pending.isNotEmpty(),
                    audioLabel = audioLabel,
                    allMuted = audioSummary.allMuted,
                    dark = dark,
                )
            }
        }
    }

    private fun labelOf(targets: List<PairedPc>, totalDevices: Int): String = when {
        targets.isEmpty() -> "未配对电脑"
        targets.size == 1 -> targets[0].displayName
        targets.size == totalDevices -> "全部电脑（${targets.size}）"
        else -> "${targets.size} 台电脑"
    }
}

private class WidgetPalette(
    val bg: androidx.compose.ui.graphics.Color,
    val card: androidx.compose.ui.graphics.Color,
    val fg: androidx.compose.ui.graphics.Color,
    val sub: androidx.compose.ui.graphics.Color,
    val accent: androidx.compose.ui.graphics.Color,
    val accentSoft: androidx.compose.ui.graphics.Color,
    val warning: androidx.compose.ui.graphics.Color,
    val success: androidx.compose.ui.graphics.Color,
    val danger: androidx.compose.ui.graphics.Color,
)

private val LightWidget = WidgetPalette(
    bg = androidx.compose.ui.graphics.Color(0xFFF7F8FA),
    card = androidx.compose.ui.graphics.Color(0xFFFFFFFF),
    fg = androidx.compose.ui.graphics.Color(0xFF14161A),
    sub = androidx.compose.ui.graphics.Color(0xFF5C6370),
    accent = androidx.compose.ui.graphics.Color(0xFF2C5FD8),
    accentSoft = androidx.compose.ui.graphics.Color(0xFFE8EEFC),
    warning = androidx.compose.ui.graphics.Color(0xFFB26A0F),
    success = androidx.compose.ui.graphics.Color(0xFF1F9D63),
    danger = androidx.compose.ui.graphics.Color(0xFFCF3B3B),
)

private val DarkWidget = WidgetPalette(
    bg = androidx.compose.ui.graphics.Color(0xFF131519),
    card = androidx.compose.ui.graphics.Color(0xFF1E2127),
    fg = androidx.compose.ui.graphics.Color(0xFFF0F2F5),
    sub = androidx.compose.ui.graphics.Color(0xFFA6ADBA),
    accent = androidx.compose.ui.graphics.Color(0xFF8FB0FF),
    accentSoft = androidx.compose.ui.graphics.Color(0xFF22304C),
    warning = androidx.compose.ui.graphics.Color(0xFFE0A64A),
    success = androidx.compose.ui.graphics.Color(0xFF4BC08A),
    danger = androidx.compose.ui.graphics.Color(0xFFF0756B),
)

@Composable
private fun WidgetContent(
    compact: Boolean,
    audioMode: Boolean,
    targetLabel: String,
    unconfigured: Boolean,
    paired: Boolean,
    online: Int,
    total: Int,
    privacyActive: Boolean,
    hasPending: Boolean,
    audioLabel: String,
    allMuted: Boolean,
    dark: Boolean,
) {
    if (audioMode) {
        AudioWidgetContent(
            compact = compact,
            targetLabel = targetLabel,
            paired = paired,
            audioLabel = audioLabel,
            allMuted = allMuted,
            hasPending = hasPending,
            dark = dark,
        )
        return
    }
    val p = if (dark) DarkWidget else LightWidget
    val bg = ColorProvider(p.bg)
    val fg = ColorProvider(p.fg)
    val sub = ColorProvider(p.sub)
    val accent = ColorProvider(p.accent)
    val accentSoft = ColorProvider(p.accentSoft)
    val card = ColorProvider(p.card)
    val warning = ColorProvider(p.warning)
    val dot = ColorProvider(if (paired && online > 0) p.success else p.danger)

    if (compact) {
        GlanceRow(
            modifier = GlanceModifier
                .glanceFillMaxSize()
                .background(bg)
                .cornerRadius(22.dp)
                .glancePadding(12.dp)
                .clickable(actionStartActivity<MainActivity>()),
            verticalAlignment = GlanceAlignment.CenterVertically,
        ) {
            GlanceColumn(modifier = GlanceModifier.defaultWeight()) {
                GlanceRow(verticalAlignment = GlanceAlignment.CenterVertically) {
                    Box(GlanceModifier.glanceSize(7.dp).background(dot).cornerRadius(4.dp)) {}
                    GlanceSpacer(GlanceModifier.glanceWidth(6.dp))
                    GlanceText(
                        targetLabel,
                        style = TextStyle(color = fg, fontSize = 12.sp, fontWeight = GlanceFontWeight.Bold),
                        maxLines = 1,
                    )
                }
                GlanceSpacer(GlanceModifier.glanceHeight(2.dp))
                GlanceText(
                    when {
                        !paired -> "尚未配对电脑"
                        privacyActive -> "隐私模式进行中"
                        hasPending -> "有未恢复现场"
                        else -> if (total == 1) (if (online > 0) "在线" else "离线") else "在线 $online/$total"
                    },
                    style = TextStyle(color = if (hasPending) warning else sub, fontSize = 10.sp),
                    maxLines = 1,
                )
            }
            GlanceSpacer(GlanceModifier.glanceWidth(4.dp))
            WidgetIconButton(R.drawable.ic_tile_desktop, "显示桌面", WidgetAction.ACTION_DESKTOP_SHOW, accentSoft, accent, dark)
            GlanceSpacer(GlanceModifier.glanceWidth(4.dp))
            WidgetIconButton(
                if (privacyActive) R.drawable.ic_tile_privacy else R.drawable.ic_tile_restore,
                if (privacyActive) "退出隐私" else "恢复现场",
                if (privacyActive) WidgetAction.ACTION_PRIVACY_EXIT else WidgetAction.ACTION_RESTORE_SCENE,
                accentSoft, accent, dark,
            )
        }
        return
    }

    GlanceColumn(
        modifier = GlanceModifier
            .glanceFillMaxSize()
            .background(bg)
            .cornerRadius(24.dp)
            .glancePadding(14.dp),
    ) {
        GlanceRow(
            modifier = GlanceModifier.glanceFillMaxWidth().clickable(actionStartActivity<MainActivity>()),
            verticalAlignment = GlanceAlignment.CenterVertically,
        ) {
            Box(GlanceModifier.glanceSize(8.dp).background(dot).cornerRadius(4.dp)) {}
            GlanceSpacer(GlanceModifier.glanceWidth(7.dp))
            GlanceColumn(modifier = GlanceModifier.defaultWeight()) {
                GlanceText(
                    targetLabel,
                    style = TextStyle(color = fg, fontSize = 13.sp, fontWeight = GlanceFontWeight.Bold),
                    maxLines = 1,
                )
                GlanceText(
                    when {
                        !paired -> "尚未配对电脑"
                        unconfigured -> "仅默认电脑"
                        privacyActive -> "隐私模式进行中"
                        hasPending -> "有未恢复现场"
                        total == 1 -> if (online > 0) "在线" else "离线"
                        else -> "在线 $online / $total"
                    },
                    style = TextStyle(
                        color = if (hasPending || !paired) warning else sub,
                        fontSize = 10.sp,
                    ),
                    maxLines = 1,
                )
            }
            Image(
                provider = ImageProvider(R.drawable.ic_widget_mark),
                contentDescription = null,
                colorFilter = androidx.glance.ColorFilter.tint(accent),
                modifier = GlanceModifier.glanceSize(20.dp),
            )
        }
        GlanceSpacer(GlanceModifier.glanceHeight(10.dp))
        GlanceRow(modifier = GlanceModifier.glanceFillMaxWidth()) {
            WidgetButton(
                R.drawable.ic_tile_desktop, "显示桌面",
                WidgetAction.ACTION_DESKTOP_SHOW, card, fg, sub, dark,
                GlanceModifier.defaultWeight().glancePadding(end = 4.dp),
            )
            WidgetButton(
                R.drawable.ic_tile_restore, "恢复窗口",
                WidgetAction.ACTION_RESTORE_WINDOWS, card, fg, sub, dark,
                GlanceModifier.defaultWeight().glancePadding(start = 4.dp),
            )
        }
        GlanceSpacer(GlanceModifier.glanceHeight(8.dp))
        GlanceRow(modifier = GlanceModifier.glanceFillMaxWidth()) {
            WidgetButton(
                R.drawable.ic_tile_privacy,
                if (privacyActive) "退出隐私" else "隐私模式",
                if (privacyActive) WidgetAction.ACTION_PRIVACY_EXIT else WidgetAction.ACTION_PRIVACY_ENTER,
                accentSoft, fg, accent, dark,
                GlanceModifier.defaultWeight().glancePadding(end = 4.dp),
            )
            WidgetButton(
                R.drawable.ic_tile_restore, "恢复现场",
                WidgetAction.ACTION_RESTORE_SCENE, card, fg, sub, dark,
                GlanceModifier.defaultWeight().glancePadding(start = 4.dp),
            )
        }
    }
}

@Composable
private fun AudioWidgetContent(
    compact: Boolean,
    targetLabel: String,
    paired: Boolean,
    audioLabel: String,
    allMuted: Boolean,
    hasPending: Boolean,
    dark: Boolean,
) {
    val p = if (dark) DarkWidget else LightWidget
    val bg = ColorProvider(p.bg)
    val fg = ColorProvider(p.fg)
    val sub = ColorProvider(p.sub)
    val accent = ColorProvider(p.accent)
    val accentSoft = ColorProvider(p.accentSoft)
    val card = ColorProvider(p.card)
    val warning = ColorProvider(p.warning)
    val dot = ColorProvider(if (paired) p.success else p.danger)

    if (compact) {
        GlanceRow(
            modifier = GlanceModifier
                .glanceFillMaxSize()
                .background(bg)
                .cornerRadius(22.dp)
                .glancePadding(12.dp),
            verticalAlignment = GlanceAlignment.CenterVertically,
        ) {
            GlanceColumn(
                modifier = GlanceModifier.defaultWeight().clickable(actionStartActivity<MainActivity>()),
            ) {
                GlanceRow(verticalAlignment = GlanceAlignment.CenterVertically) {
                    Box(GlanceModifier.glanceSize(7.dp).background(dot).cornerRadius(4.dp)) {}
                    GlanceSpacer(GlanceModifier.glanceWidth(6.dp))
                    GlanceText(
                        targetLabel,
                        style = TextStyle(color = fg, fontSize = 12.sp, fontWeight = GlanceFontWeight.Bold),
                        maxLines = 1,
                    )
                }
                GlanceSpacer(GlanceModifier.glanceHeight(2.dp))
                GlanceText(
                    if (!paired) "尚未配对电脑" else audioLabel,
                    style = TextStyle(
                        color = if (!paired || hasPending) warning else sub,
                        fontSize = 10.sp,
                    ),
                    maxLines = 1,
                )
            }
            GlanceSpacer(GlanceModifier.glanceWidth(4.dp))
            WidgetIconButton(
                if (allMuted) R.drawable.ic_tile_volume_off else R.drawable.ic_tile_volume,
                if (allMuted) "取消静音" else "静音",
                WidgetAction.ACTION_AUDIO_MUTE_SMART,
                accentSoft, accent, dark,
            )
            GlanceSpacer(GlanceModifier.glanceWidth(4.dp))
            WidgetIconButton(
                R.drawable.ic_tile_restore, "恢复音量",
                WidgetAction.ACTION_AUDIO_RESTORE, card, accent, dark,
            )
        }
        return
    }

    GlanceColumn(
        modifier = GlanceModifier
            .glanceFillMaxSize()
            .background(bg)
            .cornerRadius(24.dp)
            .glancePadding(14.dp),
    ) {
        GlanceRow(
            modifier = GlanceModifier.glanceFillMaxWidth().clickable(actionStartActivity<MainActivity>()),
            verticalAlignment = GlanceAlignment.CenterVertically,
        ) {
            Box(GlanceModifier.glanceSize(8.dp).background(dot).cornerRadius(4.dp)) {}
            GlanceSpacer(GlanceModifier.glanceWidth(7.dp))
            GlanceColumn(modifier = GlanceModifier.defaultWeight()) {
                GlanceText(
                    targetLabel,
                    style = TextStyle(color = fg, fontSize = 13.sp, fontWeight = GlanceFontWeight.Bold),
                    maxLines = 1,
                )
                GlanceText(
                    when {
                        !paired -> "尚未配对电脑"
                        hasPending -> "$audioLabel · 有原始音量待恢复"
                        else -> audioLabel
                    },
                    style = TextStyle(
                        color = if (hasPending || !paired) warning else sub,
                        fontSize = 10.sp,
                    ),
                    maxLines = 1,
                )
            }
            Image(
                provider = ImageProvider(if (allMuted) R.drawable.ic_tile_volume_off else R.drawable.ic_tile_volume),
                contentDescription = null,
                colorFilter = androidx.glance.ColorFilter.tint(accent),
                modifier = GlanceModifier.glanceSize(20.dp),
            )
        }
        GlanceSpacer(GlanceModifier.glanceHeight(10.dp))
        GlanceRow(modifier = GlanceModifier.glanceFillMaxWidth()) {
            WidgetButton(
                R.drawable.ic_tile_volume, "静音",
                WidgetAction.ACTION_AUDIO_MUTE, card, fg, sub, dark,
                GlanceModifier.defaultWeight().glancePadding(end = 4.dp),
            )
            WidgetButton(
                R.drawable.ic_tile_volume_off, "取消静音",
                WidgetAction.ACTION_AUDIO_UNMUTE, card, fg, sub, dark,
                GlanceModifier.defaultWeight().glancePadding(start = 4.dp),
            )
        }
        GlanceSpacer(GlanceModifier.glanceHeight(8.dp))
        GlanceRow(modifier = GlanceModifier.glanceFillMaxWidth()) {
            WidgetButton(
                R.drawable.ic_tile_volume_off, "最低音量",
                WidgetAction.ACTION_AUDIO_MIN, card, fg, sub, dark,
                GlanceModifier.defaultWeight().glancePadding(end = 4.dp),
            )
            WidgetButton(
                R.drawable.ic_tile_restore, "恢复音量",
                WidgetAction.ACTION_AUDIO_RESTORE, accentSoft, fg, accent, dark,
                GlanceModifier.defaultWeight().glancePadding(start = 4.dp),
            )
        }
    }
}

@Composable
private fun WidgetButton(
    iconRes: Int,
    label: String,
    action: String,
    bg: ColorProvider,
    fg: ColorProvider,
    iconTint: ColorProvider,
    dark: Boolean,
    modifier: GlanceModifier = GlanceModifier,
) {
    GlanceRow(
        modifier = modifier
            .glanceHeight(36.dp)
            .background(bg)
            .cornerRadius(11.dp)
            .clickable(actionRunCallback<WidgetAction>(actionParametersOf(WidgetAction.keyAction to action))),
        verticalAlignment = GlanceAlignment.CenterVertically,
        horizontalAlignment = GlanceAlignment.CenterHorizontally,
    ) {
        Image(
            provider = ImageProvider(iconRes),
            contentDescription = null,
            colorFilter = androidx.glance.ColorFilter.tint(iconTint),
            modifier = GlanceModifier.glanceSize(15.dp),
        )
        GlanceSpacer(GlanceModifier.glanceWidth(5.dp))
        GlanceText(
            label,
            style = TextStyle(color = fg, fontSize = 11.sp, fontWeight = GlanceFontWeight.Medium),
            maxLines = 1,
        )
    }
}

@Composable
private fun WidgetIconButton(
    iconRes: Int,
    description: String,
    action: String,
    bg: ColorProvider,
    tint: ColorProvider,
    dark: Boolean,
) {
    Box(
        modifier = GlanceModifier
            .glanceSize(38.dp)
            .background(bg)
            .cornerRadius(12.dp)
            .clickable(actionRunCallback<WidgetAction>(actionParametersOf(WidgetAction.keyAction to action))),
        contentAlignment = GlanceAlignment.Center,
    ) {
        Image(
            provider = ImageProvider(iconRes),
            contentDescription = description,
            colorFilter = androidx.glance.ColorFilter.tint(tint),
            modifier = GlanceModifier.glanceSize(17.dp),
        )
    }
}

/**
 * 小组件点击动作：对**本组件配置的目标电脑集合**批量下发白名单指令，
 * 等待真实结果并按聚合语义反馈（部分完成绝不显示为全部成功）。
 */
class WidgetAction : ActionCallback {

    override suspend fun onAction(
        context: Context,
        glanceId: GlanceId,
        parameters: androidx.glance.action.ActionParameters,
    ) {
        val app = context.applicationContext as DeskTapApp
        app.repo.awaitLoaded()
        val action = parameters[keyAction]
        val targets = app.repo.resolveTargets(app.repo.widgetTargetsOf(widgetKey(context, glanceId)))
        if (targets.isEmpty()) {
            toast(context, "尚未配对电脑，请先在 APP 中添加电脑")
            return
        }
        val ids = targets.map { it.pcId }
        val command = when (action) {
            ACTION_DESKTOP_SHOW -> BatchCommand.SHOW_DESKTOP
            ACTION_RESTORE_WINDOWS -> BatchCommand.RESTORE_WINDOWS
            ACTION_MIN_BRIGHTNESS -> BatchCommand.MIN_BRIGHTNESS
            ACTION_PRIVACY_ENTER -> BatchCommand.PRIVACY_ENTER
            ACTION_PRIVACY_EXIT -> BatchCommand.PRIVACY_EXIT
            ACTION_RESTORE_SCENE -> BatchCommand.RESTORE_SCENE
            ACTION_AUDIO_MUTE -> BatchCommand.MUTE
            ACTION_AUDIO_UNMUTE -> BatchCommand.UNMUTE
            ACTION_AUDIO_MIN -> BatchCommand.MIN_VOLUME
            ACTION_AUDIO_RESTORE -> BatchCommand.RESTORE_VOLUME
            ACTION_AUDIO_MUTE_SMART -> app.control.smartMuteCommand(ids)
            else -> null
        }
        if (command == null) {
            toast(context, "未知操作")
            return
        }
        val outcome = app.control.batchNow(command, ids)
        toast(
            context,
            if (outcome.verdict == Verdict.SUCCESS) "${command.okMessage}（${outcome.outcomes.size} 台）"
            else outcome.summary() + " " + outcome.outcomes
                .filter { it.state.countsAsDone.not() }
                .joinToString("；") { "${it.name}：${it.detail}" }.take(140),
        )
        QuickWidget().update(context, glanceId)
    }

    private fun toast(context: Context, text: String) =
        android.widget.Toast.makeText(context.applicationContext, text, android.widget.Toast.LENGTH_LONG).show()

    companion object {
        val keyAction = androidx.glance.action.ActionParameters.Key<String>("action")
        const val ACTION_DESKTOP_SHOW = "desktop_show"
        const val ACTION_RESTORE_WINDOWS = "restore_windows"
        const val ACTION_MIN_BRIGHTNESS = "min_brightness"
        const val ACTION_PRIVACY_ENTER = "privacy_enter"
        const val ACTION_PRIVACY_EXIT = "privacy_exit"
        const val ACTION_RESTORE_SCENE = "restore_scene"
        const val ACTION_AUDIO_MUTE = "audio_mute"
        const val ACTION_AUDIO_UNMUTE = "audio_unmute"
        const val ACTION_AUDIO_MIN = "audio_min"
        const val ACTION_AUDIO_RESTORE = "audio_restore"
        const val ACTION_AUDIO_MUTE_SMART = "audio_mute_smart"
    }
}

class QuickWidgetReceiver : GlanceAppWidgetReceiver() {
    override val glanceAppWidget: GlanceAppWidget = QuickWidget()
}

/** 小组件实例的稳定存储键（appWidgetId 才是系统给的稳定身份）。 */
internal suspend fun widgetKey(context: Context, id: GlanceId): String =
    "widget-" + runCatching { GlanceAppWidgetManager(context).getAppWidgetId(id) }
        .getOrDefault(id.hashCode())

// ============ 配置页 ============

/** 小组件配置页：为该实例选择控制目标（指定一台 / 指定多台 / 全部）。 */
class WidgetConfigActivity : ComponentActivity() {

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        val appWidgetId = intent?.extras?.getInt(
            android.appwidget.AppWidgetManager.EXTRA_APPWIDGET_ID,
            android.appwidget.AppWidgetManager.INVALID_APPWIDGET_ID,
        ) ?: android.appwidget.AppWidgetManager.INVALID_APPWIDGET_ID
        if (appWidgetId == android.appwidget.AppWidgetManager.INVALID_APPWIDGET_ID) {
            setResult(RESULT_CANCELED)
            finish()
            return
        }
        setResult(RESULT_OK, Intent().putExtra(
            android.appwidget.AppWidgetManager.EXTRA_APPWIDGET_ID, appWidgetId,
        ))
        setContent {
            DeskTapTheme("system") {
                WidgetConfigScreen(appWidgetId, onDone = { finish() })
            }
        }
    }
}

@Composable
private fun WidgetConfigScreen(appWidgetId: Int, onDone: () -> Unit) {
    val context = androidx.compose.ui.platform.LocalContext.current
    val app = context.applicationContext as DeskTapApp
    val devices by app.repo.devices.collectAsState()
    var glanceId by remember { mutableStateOf<GlanceId?>(null) }
    var selected by remember { mutableStateOf<Set<String>>(emptySet()) }
    var all by remember { mutableStateOf(false) }
    var mode by remember { mutableStateOf(DeviceRepository.WIDGET_MODE_CONTROL) }
    var busy by remember { mutableStateOf(true) }
    val scope = rememberCoroutineScope()
    val c = DeskTapTheme.colors

    LaunchedEffect(Unit) {
        app.repo.awaitLoaded()
        val manager = GlanceAppWidgetManager(context)
        val id = runCatching { manager.getGlanceIdBy(appWidgetId) }.getOrNull()
        glanceId = id
        if (id != null) {
            val key = widgetKey(context, id)
            val stored = app.repo.widgetTargetsOf(key)
            all = stored == DeviceRepository.ALL_TARGETS
            selected = stored.filterNot { it == DeviceRepository.ALL_TARGETS[0] }.toSet()
            mode = app.repo.widgetModeOf(key)
        }
        busy = false
    }

    Surface(modifier = Modifier.fillMaxSize().background(c.background), color = c.background) {
        Column(
            modifier = Modifier
                .fillMaxSize()
                .verticalScroll(rememberScrollState())
                .statusBarsPadding()
                .navigationBarsPadding()
                .padding(horizontal = Space.lg),
        ) {
            Spacer(Modifier.height(Space.xl))
            BrandMark(size = 30.dp)
            Spacer(Modifier.height(Space.sm))
            Text(
                "这个小组件控制哪些电脑？",
                style = MaterialTheme.typography.headlineSmall,
                color = c.textPrimary,
            )
            Spacer(Modifier.height(Space.xxs))
            Text(
                "可以放多个小组件，各自独立配置。",
                style = MaterialTheme.typography.bodySmall,
                color = c.textSecondary,
            )
            Spacer(Modifier.height(Space.lg))
            Text(
                "小组件用途",
                style = MaterialTheme.typography.labelMedium,
                color = c.textTertiary,
            )
            Spacer(Modifier.height(Space.xs))
            SegmentedControl(
                options = listOf("快捷控制", "音量控制"),
                selectedIndex = if (mode == DeviceRepository.WIDGET_MODE_AUDIO) 1 else 0,
                testTagPrefix = "widget-purpose",
                onSelect = { index ->
                    mode = if (index == 1) DeviceRepository.WIDGET_MODE_AUDIO
                    else DeviceRepository.WIDGET_MODE_CONTROL
                },
            )
            Spacer(Modifier.height(Space.lg))
            Text(
                "控制哪些电脑",
                style = MaterialTheme.typography.labelMedium,
                color = c.textTertiary,
            )
            Spacer(Modifier.height(Space.xs))
            SegmentedControl(
                options = listOf("全部电脑", "指定电脑"),
                selectedIndex = if (all) 0 else 1,
                testTagPrefix = "widget-mode",
                onSelect = { index ->
                    all = index == 0
                    if (all) selected = emptySet()
                },
            )
            Spacer(Modifier.height(Space.md))
            if (all) {
                DeskCard {
                    Text(
                        "全部 ${devices.size} 台电脑",
                        style = MaterialTheme.typography.bodyMedium,
                        color = c.textPrimary,
                        modifier = Modifier.padding(Space.md),
                    )
                }
            } else {
                DeskCard {
                    Column(Modifier.padding(vertical = Space.xs)) {
                        devices.forEachIndexed { index, pc ->
                            if (index > 0) Separator(Modifier.padding(start = 56.dp))
                            Row(
                                Modifier.fillMaxWidth().padding(horizontal = Space.md, vertical = 8.dp),
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Checkbox(
                                    checked = pc.pcId in selected,
                                    onCheckedChange = { on ->
                                        selected = if (on) selected + pc.pcId else selected - pc.pcId
                                    },
                                )
                                Spacer(Modifier.width(Space.xs))
                                Column(Modifier.weight(1f)) {
                                    Text(pc.displayName, style = MaterialTheme.typography.bodyLarge, color = c.textPrimary)
                                    Text(
                                        pc.addressLabel,
                                        style = MaterialTheme.typography.labelSmall,
                                        color = c.textTertiary,
                                    )
                                }
                            }
                        }
                        if (devices.isEmpty()) {
                            Text(
                                "还没有配对电脑，请先在 APP 中完成配对。",
                                style = MaterialTheme.typography.bodySmall,
                                color = c.textTertiary,
                                modifier = Modifier.padding(Space.md),
                            )
                        }
                    }
                }
                if (devices.isNotEmpty()) {
                    Spacer(Modifier.height(Space.xs))
                    Text(
                        "不勾选任何电脑时，该组件只控制默认电脑。",
                        style = MaterialTheme.typography.labelSmall,
                        color = c.textTertiary,
                    )
                }
            }

            Spacer(Modifier.height(Space.xl))
            PrimaryButton(
                "完成",
                modifier = Modifier.fillMaxWidth(),
                enabled = !busy && glanceId != null,
                testTag = "widget-config-done",
                onClick = {
                    val id = glanceId ?: return@PrimaryButton
                    val targets = when {
                        all -> DeviceRepository.ALL_TARGETS
                        else -> selected.toList()
                    }
                    scope.launch {
                        val key = widgetKey(context, id)
                        app.repo.setWidgetMode(key, mode)
                        app.repo.setWidgetTargets(key, targets)
                        QuickWidget().update(context, id)
                        onDone()
                    }
                },
            )
            Spacer(Modifier.height(Space.xs))
            QuietButton("取消", color = c.textSecondary, onClick = onDone)
            Spacer(Modifier.height(Space.xxl))
        }
    }
}
