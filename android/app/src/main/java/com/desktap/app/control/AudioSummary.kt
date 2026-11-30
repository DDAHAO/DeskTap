package com.desktap.app.control

import com.desktap.app.core.protocol.AudioInfo

/**
 * 多目标音量聚合（纯函数，可 JVM 单测）。
 *
 * 语义约束（规格 §9.4）：
 *  - 只有**全部目标**都拿到真实可用的音频状态且全部静音时，才允许说「全部静音」；
 *  - 各台音量不同必须如实标记 mixed，不得用平均值或任一台冒充全部；
 *  - 离线/未知目标计入 targetCount，但不参与 known 状态判断。
 */
data class AudioSummary(
    val targetCount: Int,
    val knownCount: Int,
    val volumes: List<Int>,
    val mutedStates: List<Boolean>,
) {
    val commonVolume: Int? get() = volumes.distinct().singleOrNull()
    val volumeMixed: Boolean get() = volumes.distinct().size > 1
    val muteMixed: Boolean get() = mutedStates.distinct().size > 1
    val anyMuted: Boolean get() = mutedStates.any { it }

    /** 只有全部目标都已知且均已静音才为 true；部分离线/未知绝不显示为全部静音 */
    val allMuted: Boolean get() = knownCount > 0 && knownCount == targetCount && mutedStates.all { it }

    val mixed: Boolean get() = knownCount > 0 && (volumeMixed || muteMixed)

    /** 面向界面的简短状态（不暴露平均值；部分已知绝不声称「全部」） */
    val label: String
        get() = when {
            knownCount == 0 -> "音量未知"
            volumeMixed -> "音量不同"
            muteMixed -> "静音状态不同"
            allMuted -> (if (targetCount == 1) "已静音" else "全部静音") + " · ${commonVolume ?: 0}%"
            // AND-05：只有全部目标都已知时才允许「全部 X%」；部分已知如实标注未知数量
            commonVolume != null && knownCount == targetCount ->
                if (targetCount == 1) "$commonVolume%" else "全部 $commonVolume%"
            commonVolume != null -> "$knownCount 台 $commonVolume% · ${targetCount - knownCount} 台未知"
            else -> "音量不同"
        }
}

fun summarizeAudio(states: List<AudioInfo?>): AudioSummary {
    val known = states.filterNotNull().filter { it.available }
    return AudioSummary(
        targetCount = states.size,
        knownCount = known.size,
        volumes = known.mapNotNull { it.volume },
        mutedStates = known.map { it.muted },
    )
}

/**
 * 单个目标的音频能力/可用性分类（AND-03 / AND-06）。
 * 必须区分：支持且可用 / 支持但设备不可用 / 不支持（旧 Agent）/ 离线 / 尚未探测。
 * 「不支持」与「离线」绝不混淆。
 */
enum class AudioTargetCategory { KNOWN, UNAVAILABLE, UNSUPPORTED, OFFLINE, UNKNOWN }

fun audioTargetCategory(link: DeviceLink, audio: AudioInfo?): AudioTargetCategory = when {
    link != DeviceLink.ONLINE ->
        if (link == DeviceLink.UNKNOWN) AudioTargetCategory.UNKNOWN else AudioTargetCategory.OFFLINE
    audio == null -> AudioTargetCategory.UNSUPPORTED
    !audio.available -> AudioTargetCategory.UNAVAILABLE
    else -> AudioTargetCategory.KNOWN
}
