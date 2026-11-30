package com.desktap.app.ui.design

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Contrast
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.unit.dp
import com.desktap.app.DeskTapApp
import com.desktap.app.core.protocol.MonitorInfo
import com.desktap.app.core.store.PairedPc
import com.desktap.app.ui.theme.DeskTapTheme
import com.desktap.app.ui.theme.Space
import kotlinx.coroutines.launch

/**
 * 单台显示器亮度控制。
 *
 * 真实性约束：
 *  - 只在松手/停止拖动后下发一次（不在每帧发送 DDC/CI）；
 *  - 写入期间显示「正在写入」，写入结束后回到电脑端读回的真实值；读不到就显示「--」，
 *    绝不把用户拖到的目标值当作已确认的硬件亮度；
 *  - 软件调暗与硬件亮度在标签、说明上明确区分。
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun MonitorBrightnessRow(
    pc: PairedPc,
    monitor: MonitorInfo,
    app: DeskTapApp,
    modifier: Modifier = Modifier,
) {
    val c = DeskTapTheme.colors
    val b = monitor.brightness
    val scope = rememberCoroutineScope()
    var value by remember(monitor.id) { mutableStateOf((b.current ?: b.min).toFloat()) }
    var sending by remember(monitor.id) { mutableStateOf(false) }
    var touched by remember(monitor.id) { mutableStateOf(false) }

    // 电脑端真实值变化时回写，除非用户正在操作
    LaunchedEffect(b.current) {
        if (!sending && !touched) value = (b.current ?: b.min).toFloat()
    }

    val isSoftware = b.method == "software"
    val channel = when (b.method) {
        "ddc" -> "硬件 · DDC/CI"
        "wmi" -> "硬件 · WMI"
        "software" -> "软件调暗"
        else -> "不支持硬件亮度"
    }

    Column(modifier = modifier.fillMaxWidth()) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Icon(
                Icons.Outlined.Contrast,
                contentDescription = null,
                tint = c.textSecondary,
                modifier = Modifier.size(18.dp),
            )
            Spacer(Modifier.width(Space.xs))
            Column(Modifier.weight(1f)) {
                Text(
                    monitor.name + if (monitor.primary) " · 主屏" else "",
                    style = MaterialTheme.typography.titleSmall,
                    color = c.textPrimary,
                )
                Text(
                    channel + if (isSoftware) "（覆盖层，非硬件亮度）" else "",
                    style = MaterialTheme.typography.labelSmall,
                    color = if (isSoftware) c.warning else c.textTertiary,
                )
            }
            if (sending) {
                CircularProgressIndicator(
                    modifier = Modifier.size(12.dp),
                    strokeWidth = 1.5.dp,
                    color = c.textTertiary,
                )
                Spacer(Modifier.width(6.dp))
                Text("写入中", style = MaterialTheme.typography.labelSmall, color = c.textTertiary)
            } else {
                NumericText(
                    text = if (b.current != null) "${b.current}%" else "--",
                    color = if (b.current != null) c.textPrimary else c.textTertiary,
                    size = 14,
                )
            }
        }

        if (b.supported || isSoftware) {
            Slider(
                value = value,
                onValueChange = {
                    touched = true
                    value = it
                },
                onValueChangeFinished = {
                    val target = value.toInt()
                    scope.launch {
                        sending = true
                        app.control.execOnDevice(pc.pcId, null) {
                            it.brightnessSet(monitor.id, target)
                        }
                        sending = false
                        touched = false
                        value = (b.current ?: b.min).toFloat()
                    }
                },
                valueRange = b.min.toFloat()..b.max.toFloat(),
                colors = SliderDefaults.colors(
                    thumbColor = c.accent,
                    activeTrackColor = c.accent,
                    inactiveTrackColor = c.surfaceSunken,
                ),
                thumb = {
                    Box(
                        Modifier
                            .size(20.dp)
                            .shadow(2.dp, CircleShape)
                            .clip(CircleShape)
                            .background(c.surface)
                            .border(2.dp, c.accent, CircleShape),
                    )
                },
                track = { state ->
                    val span = (b.max - b.min).coerceAtLeast(1)
                    val fraction = ((state.value - b.min) / span.toFloat()).coerceIn(0f, 1f)
                    Box(
                        Modifier
                            .fillMaxWidth()
                            .height(6.dp)
                            .clip(RoundedCornerShape(3.dp))
                            .background(c.surfaceSunken),
                    ) {
                        Box(
                            Modifier
                                .fillMaxWidth(fraction)
                                .height(6.dp)
                                .background(c.accent),
                        )
                    }
                },
                modifier = Modifier.fillMaxWidth().height(44.dp).padding(top = 2.dp),
            )
        } else {
            Text(
                "不支持硬件调光，可在电脑端启用软件调暗",
                style = MaterialTheme.typography.bodySmall,
                color = c.textTertiary,
                modifier = Modifier.padding(top = 2.dp),
            )
        }
    }
}

/** 把「待恢复」条目转成一句可读的说明，避免只给一个数字。 */
@Composable
fun pendingSummary(
    windows: Int,
    brightness: Boolean,
    privacyActive: Boolean,
    audio: Boolean = false,
): String {
    val parts = buildList {
        if (privacyActive) add("隐私模式进行中")
        if (windows > 0) add("$windows 个窗口待恢复")
        if (brightness) add("原始亮度待恢复")
        if (audio) add("原始音量待恢复")
    }
    return if (parts.isEmpty()) "现场已恢复" else parts.joinToString(" · ")
}
