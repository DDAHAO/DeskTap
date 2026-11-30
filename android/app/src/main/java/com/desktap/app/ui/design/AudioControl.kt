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
import androidx.compose.material.icons.outlined.VolumeDown
import androidx.compose.material.icons.outlined.VolumeMute
import androidx.compose.material.icons.outlined.VolumeOff
import androidx.compose.material.icons.outlined.VolumeUp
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
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.desktap.app.DeskTapApp
import com.desktap.app.control.BatchCommand
import com.desktap.app.control.ControlState
import com.desktap.app.control.summarizeAudio
import com.desktap.app.core.protocol.AudioInfo
import com.desktap.app.core.store.PairedPc
import com.desktap.app.ui.theme.DeskTapTheme
import com.desktap.app.ui.theme.Space
import kotlinx.coroutines.launch

/** 按真实音量级别选择扬声器图标；静音与「音量为 0」使用不同图标。 */
@Composable
fun AudioSpeakerIcon(
    audio: AudioInfo?,
    modifier: Modifier = Modifier,
    size: Dp = 18.dp,
    tint: Color? = null,
) {
    val c = DeskTapTheme.colors
    val muted = audio?.muted == true
    val volume = audio?.volume
    val image = when {
        muted -> Icons.Outlined.VolumeOff
        volume == null -> Icons.Outlined.VolumeMute
        volume == 0 -> Icons.Outlined.VolumeMute
        volume < 50 -> Icons.Outlined.VolumeDown
        else -> Icons.Outlined.VolumeUp
    }
    Icon(image, contentDescription = null, tint = tint ?: c.textSecondary, modifier = modifier.size(size))
}

@Composable
private fun AudioVolumePill(muted: Boolean) {
    if (muted) {
        StatusPill("已静音", Tone.WARNING, showDot = false)
    }
}

/**
 * 单台电脑的系统音量控制。
 * 交互与亮度同源：拖动只更新本地预览，松手下发一次；结束后显示电脑端读回的真实值。
 * 静音时仍展示真实保存的音量（绝不把 70% 显示成 0%）。
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun PcAudioControl(
    pc: PairedPc,
    audio: AudioInfo?,
    unsupported: Boolean,
    app: DeskTapApp,
    modifier: Modifier = Modifier,
) {
    val c = DeskTapTheme.colors
    val scope = rememberCoroutineScope()
    val endpointKey = audio?.endpointId ?: "unknown"
    var value by remember(endpointKey) { mutableStateOf((audio?.volume ?: 0).toFloat()) }
    var sending by remember(endpointKey) { mutableStateOf(false) }
    var touched by remember(endpointKey) { mutableStateOf(false) }

    LaunchedEffect(audio?.volume, audio?.muted, audio?.endpointId, sending) {
        if (!sending && !touched && audio?.volume != null) value = audio.volume.toFloat()
    }

    fun send(call: suspend (com.desktap.app.core.net.PcClient) -> Any?) {
        scope.launch {
            sending = true
            app.control.execOnDevice(pc.pcId, null, call)
            sending = false
            touched = false
        }
    }

    Column(modifier = modifier.fillMaxWidth().testTag("audio-control-${pc.pcId}")) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            AudioSpeakerIcon(audio, size = 18.dp)
            Spacer(Modifier.width(Space.xs))
            Column(Modifier.weight(1f)) {
                Text(
                    audio?.endpointName?.takeIf { it.isNotBlank() } ?: "系统默认音频输出",
                    style = MaterialTheme.typography.titleSmall,
                    color = c.textPrimary,
                    maxLines = 1,
                )
                // 仅补充「数字与图标会读错」的一种状态：0% 但未静音
                if (audio != null && audio.available && !audio.muted && audio.volume == 0) {
                    Text(
                        "0% 未静音",
                        style = MaterialTheme.typography.labelSmall,
                        color = c.textTertiary,
                        maxLines = 1,
                    )
                }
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
                Row(verticalAlignment = Alignment.CenterVertically) {
                    NumericText(
                        text = audio?.volume?.let { "$it%" } ?: "--",
                        color = if (audio?.volume != null) c.textPrimary else c.textTertiary,
                        size = 14,
                    )
                    if (audio?.muted == true) {
                        Spacer(Modifier.width(6.dp))
                        AudioVolumePill(true)
                    }
                }
            }
        }

        if (audio?.storeFault != null) {
            Text(
                "恢复记录异常：${audio.storeFault}。请在电脑端处理。",
                style = MaterialTheme.typography.labelSmall,
                color = c.warning,
                modifier = Modifier.padding(top = Space.xs),
            )
        }

        when {
            unsupported -> Text(
                "电脑端不支持音量，升级后可用",
                style = MaterialTheme.typography.bodySmall,
                color = c.textTertiary,
                modifier = Modifier.padding(top = Space.xs),
            )

            audio == null -> Text(
                "离线，指令不会排队",
                style = MaterialTheme.typography.bodySmall,
                color = c.textTertiary,
                modifier = Modifier.padding(top = Space.xs),
            )

            !audio.available -> {
                Text(
                    "音频设备不可用，恢复记录已保留",
                    style = MaterialTheme.typography.bodySmall,
                    color = c.textTertiary,
                    modifier = Modifier.padding(top = Space.xs),
                )
                if (audio.pendingRestore) {
                    SecondaryButton(
                        "恢复原始音量",
                        modifier = Modifier.fillMaxWidth().padding(top = Space.xs),
                        onClick = { send { it.audioRestore() } },
                    )
                }
            }

            else -> {
                Slider(
                    value = value,
                    onValueChange = {
                        touched = true
                        value = it
                    },
                    onValueChangeFinished = {
                        val target = value.toInt()
                        touched = true
                        send { it.audioSet(target) }
                    },
                    valueRange = 0f..100f,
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
                        val fraction = (state.value / 100f).coerceIn(0f, 1f)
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

                Row(horizontalArrangement = Arrangement.spacedBy(Space.xs)) {
                    QuietButton(if (audio.muted) "取消静音" else "静音") {
                        send { if (audio.muted) it.audioUnmute() else it.audioMute() }
                    }
                    QuietButton("最低音量") { send { it.audioMinimum() } }
                    QuietButton(
                        "恢复原始音量",
                        color = if (audio.pendingRestore) c.warning else c.textTertiary,
                    ) { send { it.audioRestore() } }
                }

                if (audio.pendingRestore) {
                    Text(
                        "原始音量待恢复",
                        style = MaterialTheme.typography.labelSmall,
                        color = c.warning,
                    )
                }
            }
        }
    }
}

/**
 * 多目标音量：明确展示「音量不同 / 静音状态不同」，允许统一设置，也允许逐台恢复原始值。
 * 不使用平均值冒充全部电脑。
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun MultiAudioControl(
    state: ControlState,
    app: DeskTapApp,
    modifier: Modifier = Modifier,
) {
    val c = DeskTapTheme.colors
    val targets = state.targetPcs()
    val audios = targets.map { state.runtime[it.pcId]?.status?.audio }
    val summary = summarizeAudio(audios)
    // AND-06：离线 / 不支持 / 设备不可用 / 未知 分开计数，绝不把不支持算作离线
    val categories = targets.map {
        com.desktap.app.control.audioTargetCategory(
            state.runtime[it.pcId]?.link ?: com.desktap.app.control.DeviceLink.UNKNOWN,
            state.runtime[it.pcId]?.status?.audio,
        )
    }
    val offlineCount = categories.count { it == com.desktap.app.control.AudioTargetCategory.OFFLINE }
    val unsupportedCount = categories.count { it == com.desktap.app.control.AudioTargetCategory.UNSUPPORTED }
    val unavailableCount = categories.count { it == com.desktap.app.control.AudioTargetCategory.UNAVAILABLE }
    val unknownCount = categories.count { it == com.desktap.app.control.AudioTargetCategory.UNKNOWN }
    val breakdown = listOfNotNull(
        if (offlineCount > 0) "$offlineCount 台离线" else null,
        if (unsupportedCount > 0) "$unsupportedCount 台不支持" else null,
        if (unavailableCount > 0) "$unavailableCount 台设备不可用" else null,
        if (unknownCount > 0) "$unknownCount 台未知" else null,
    ).joinToString("，")
    val targetKey = targets.joinToString(",") { it.pcId }
    var value by remember(targetKey) {
        mutableStateOf((summary.commonVolume ?: summary.volumes.firstOrNull() ?: 0).toFloat())
    }
    var touched by remember(targetKey) { mutableStateOf(false) }
    val noOnline = summary.knownCount == 0
    val commonVolume = summary.commonVolume
    val storeFault = audios.firstNotNullOfOrNull { it?.storeFault }

    LaunchedEffect(commonVolume, targetKey, summary.knownCount) {
        if (!touched && commonVolume != null) value = commonVolume.toFloat()
    }
    // AND-04：批次结束（成功/失败/部分）后清除 touched，滑杆回写真实读回值，
    // 不再把未生效的目标值显示为「将统一设为」
    LaunchedEffect(state.batch?.id) { touched = false }

    Column(modifier = modifier.fillMaxWidth().testTag("audio-multi")) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            AudioSpeakerIcon(
                AudioInfo(
                    endpointName = "",
                    volume = summary.commonVolume,
                    muted = summary.allMuted,
                    available = !noOnline,
                ),
                size = 18.dp,
            )
            Spacer(Modifier.width(Space.xs))
            Column(Modifier.weight(1f)) {
                // 分组标题已由 SectionLabel 提供，这里只陈述真实状态
                Text(
                    when {
                        noOnline -> "暂无可读取音量的在线电脑" +
                            (if (breakdown.isNotEmpty()) "（$breakdown）" else "")
                        summary.volumeMixed -> "音量不同（${summary.knownCount} 台在线" +
                            (if (breakdown.isNotEmpty()) "，$breakdown" else "") + "）"
                        summary.muteMixed -> "静音状态不同（${summary.knownCount} 台在线" +
                            (if (breakdown.isNotEmpty()) "，$breakdown" else "") + "）"
                        breakdown.isNotEmpty() -> "${summary.knownCount} 台在线 · " +
                            (summary.commonVolume?.let { "$it%" } ?: "音量未知") + "（$breakdown）"
                        summary.allMuted -> "全部静音 · 各自音量已保留"
                        summary.commonVolume != null -> "全部 ${summary.commonVolume}%"
                        else -> "音量未知"
                    },
                    style = MaterialTheme.typography.titleSmall,
                    color = if (summary.mixed || summary.allMuted || breakdown.isNotEmpty()) {
                        c.warning
                    } else {
                        c.textPrimary
                    },
                    maxLines = 2,
                )
            }
        }

        if (storeFault != null) {
            Text(
                "恢复记录异常：$storeFault",
                style = MaterialTheme.typography.labelSmall,
                color = c.warning,
                modifier = Modifier.padding(top = Space.xs),
            )
        }

        if (!noOnline) {
            Slider(
                value = value,
                onValueChange = {
                    touched = true
                    value = it
                },
                onValueChangeFinished = {
                    touched = true
                    val target = value.toInt()
                    app.control.runBatch(
                        BatchCommand.SET_VOLUME,
                        targets.map { it.pcId },
                        volume = target,
                    )
                },
                valueRange = 0f..100f,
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
                track = { slider ->
                    val fraction = (slider.value / 100f).coerceIn(0f, 1f)
                    Box(
                        Modifier
                            .fillMaxWidth()
                            .height(6.dp)
                            .clip(RoundedCornerShape(3.dp))
                            .background(c.surfaceSunken),
                    ) {
                        Box(
                            Modifier.fillMaxWidth(fraction).height(6.dp).background(c.accent),
                        )
                    }
                },
                modifier = Modifier.fillMaxWidth().height(44.dp).padding(top = 2.dp),
            )
            if (touched) {
                Text(
                    "将统一设为 ${value.toInt()}%",
                    style = MaterialTheme.typography.labelSmall,
                    color = c.textTertiary,
                )
            }
        }

        Row(horizontalArrangement = Arrangement.spacedBy(Space.xs)) {
            QuietButton(if (summary.allMuted) "全部取消静音" else "全部静音") {
                app.control.runBatch(
                    if (summary.allMuted) BatchCommand.UNMUTE else BatchCommand.MUTE,
                    targets.map { it.pcId },
                )
            }
            QuietButton("全部最低音量") {
                app.control.runBatch(BatchCommand.MIN_VOLUME, targets.map { it.pcId })
            }
            QuietButton("恢复各台原始音量", color = if (summary.knownCount > 0) c.warning else c.textTertiary) {
                app.control.runBatch(BatchCommand.RESTORE_VOLUME, targets.map { it.pcId })
            }
        }
        Text(
            "每台按各自原始音量恢复；离线跳过",
            style = MaterialTheme.typography.labelSmall,
            color = c.textTertiary,
        )
    }
}
