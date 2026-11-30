package com.desktap.app.core.protocol

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable

/**
 * 协议模型（与 protocol/PROTOCOL.md 对齐，字段 snake_case）。
 */
@Serializable
data class ApiError(val code: String, val message: String, val detail: String? = null)

@Serializable
data class Envelope<T>(
    val ok: Boolean,
    val data: T? = null,
    val error: ApiError? = null,
)

@Serializable
data class PrivacyInfo(val state: String, val enteredAt: String? = null)

@Serializable
data class BrightnessInfo(
    val current: Int? = null,
    val min: Int = 0,
    val max: Int = 100,
    val supported: Boolean = false,
    val method: String = "none",
)

@Serializable
data class MonitorInfo(
    val id: String,
    val name: String,
    val internal: Boolean = false,
    val primary: Boolean = false,
    val brightness: BrightnessInfo,
)

@Serializable
data class StatusData(
    @SerialName("pc_name") val pcName: String,
    @SerialName("pc_id") val pcId: String,
    val protocol: Int,
    val privacy: PrivacyInfo,
    /** v1.0.2：待恢复状态（窗口数/亮度可恢复），支撑独立恢复入口与持续提示（I-06） */
    @SerialName("pending_restore") val pendingRestore: PendingRestoreInfo? = null,
    val monitors: List<MonitorInfo> = emptyList(),
    /** v1.1.0：电脑主机名（多台电脑自定义名称重复时用于辨识） */
    val hostname: String? = null,
    /** v1.1.0：Agent 稳定实例身份（等于 pc_id，显式字段便于排障） */
    @SerialName("agent_id") val agentId: String? = null,
    /** v1.1.0：Agent 版本（含构建提交号） */
    @SerialName("agent_version") val agentVersion: String? = null,
    /** v1.2.0：当前默认音频输出；字段缺失 = 电脑端版本不支持音量控制 */
    val audio: AudioInfo? = null,
) {
    val windowsPending: Int get() = pendingRestore?.windows ?: 0
    val brightnessPending: Boolean get() = pendingRestore?.brightness == true
    val audioPending: Boolean get() = pendingRestore?.audio == true
}

@Serializable
data class PendingRestoreInfo(
    val windows: Int = 0,
    val brightness: Boolean = false,
    /** v1.2.0：是否存在待恢复的系统音量记录 */
    val audio: Boolean = false,
)

/** 当前默认音频输出端点（v1.2.0；字段整体缺失 = 该电脑端不支持音量控制） */
@Serializable
data class AudioInfo(
    @SerialName("endpoint_id") val endpointId: String = "",
    @SerialName("endpoint_name") val endpointName: String = "",
    /** 0–100；读回失败/不可用时为 null */
    val volume: Int? = null,
    val muted: Boolean = false,
    val available: Boolean = false,
    val verified: Boolean = true,
    @SerialName("pending_restore") val pendingRestore: Boolean = false,
    /** v1.2.0-rc.2：恢复记录存储异常说明；非 null 时最低音量/隐私静音被电脑端拒绝 */
    @SerialName("store_fault") val storeFault: String? = null,
)

/** 音频操作结果（/audio），语义与 Windows 端 AudioOperationResult 对齐 */
@Serializable
data class AudioData(
    val action: String? = null,
    @SerialName("endpoint_id") val endpointId: String = "",
    @SerialName("endpoint_name") val endpointName: String = "",
    val available: Boolean = false,
    val success: Boolean = false,
    val verified: Boolean = true,
    val volume: Int? = null,
    val muted: Boolean? = null,
    @SerialName("previous_volume") val previousVolume: Int? = null,
    @SerialName("previous_muted") val previousMuted: Boolean? = null,
    @SerialName("original_saved") val originalSaved: Boolean = false,
    @SerialName("restore_available") val restoreAvailable: Boolean = false,
    val outcome: String? = null,
    val message: String? = null,
    /** v1.2.0-rc.2：恢复记录存储异常说明（AUD-01）；非 null 时客户端必须提示用户 */
    @SerialName("store_fault") val storeFault: String? = null,
)

@Serializable
data class CertFpData(
    val v: Int,
    val id: String,
    val name: String,
    val fp: String,
    val os: String,
    val paired: Boolean = false,
    /** v1.1.0：电脑主机名（多台电脑同名时仍可辨识） */
    val hostname: String? = null,
    /** v1.1.0：Agent 版本（配对前即可提示版本不兼容） */
    @SerialName("agent_version") val agentVersion: String? = null,
)

@Serializable
data class PairCompleteRequest(
    val token: String? = null,
    @SerialName("device_id") val deviceId: String,
    @SerialName("device_name") val deviceName: String,
    /** 手动配对：PC 配对窗口显示的 6 位数字配对码（与 token 二选一） */
    val code: String? = null,
)

@Serializable
data class PairCompleteData(
    @SerialName("api_key") val apiKey: String,
    @SerialName("pc_name") val pcName: String,
    @SerialName("pc_id") val pcId: String,
    @SerialName("hostname") val hostname: String? = null,
    val protocol: Int = 1,
)

@Serializable
data class DesktopData(
    val action: String,
    val success: Boolean,
    @SerialName("desktop_visible") val desktopVisible: Boolean,
    /** v1.0.2：统一操作结果 success / partial_success / failed / no_op */
    val outcome: String? = null,
    val message: String? = null,
    /** v1.1.0：本次操作后仍待恢复的窗口数（跨端语义一致，不再靠错误文本猜） */
    val pending: Int? = null,
)

@Serializable
data class BrightnessResult(
    val id: String,
    val name: String,
    val success: Boolean,
    val current: Int? = null,
    val method: String = "none",
    val previous: Int? = null,
    val message: String? = null,
    /** v1.1.0：false = 驱动已接受但读回未确认，不得呈现为「已确认成功」（B-02） */
    val verified: Boolean = true,
)

@Serializable
data class BrightnessData(
    val results: List<BrightnessResult> = emptyList(),
    @SerialName("partial_failure") val partialFailure: Boolean = false,
    @SerialName("original_saved") val originalSaved: Boolean = false,
    @SerialName("restore_available") val restoreAvailable: Boolean = false,
    /** v1.0.2：统一操作结果（N-08：全部失败不得呈现为成功） */
    val outcome: String? = null,
)

@Serializable
data class PrivacyEnterData(
    val state: String,
    @SerialName("brightness_saved") val brightnessSaved: Boolean,
    @SerialName("desktop_shown") val desktopShown: Boolean,
    val results: List<BrightnessResult> = emptyList(),
    @SerialName("partial_failure") val partialFailure: Boolean = false,
    /** v1.0.2：统一操作结果 */
    val outcome: String? = null,
    /** v1.1.0：桌面内容是否真的全部隐藏（真实枚举结果，非指令执行布尔） */
    @SerialName("desktop_fully_hidden") val desktopFullyHidden: Boolean? = null,
    /** v1.2.0：隐私联动静音结果（未启用该选项时为 null） */
    val audio: AudioData? = null,
)

@Serializable
data class PrivacyExitData(
    val state: String,
    @SerialName("brightness_restored") val brightnessRestored: Boolean,
    @SerialName("windows_restored") val windowsRestored: Boolean,
    val results: List<BrightnessResult> = emptyList(),
    /** v1.0.2：统一操作结果 */
    @SerialName("partial_failure") val partialFailure: Boolean? = null,
    val outcome: String? = null,
    /** v1.1.0：退出后仍待恢复的窗口数（记录已持久化，可单独重试） */
    @SerialName("windows_pending") val windowsPending: Int? = null,
    /** v1.2.0：隐私联动静音的恢复结果 */
    val audio: AudioData? = null,
)

/** 配对二维码 desktap://pair 的解析结果 */
data class PairQr(
    val machineId: String,
    val machineName: String,
    val host: String,
    val port: Int,
    val fingerprint: String,
    val token: String,
    val exp: Long,
) {
    companion object {
        fun parse(text: String): PairQr? {
            if (!text.startsWith("desktap://pair?")) return null
            val params = text.substringAfter('?')
                .split('&')
                .mapNotNull {
                    val idx = it.indexOf('=')
                    if (idx <= 0) null else
                        it.substring(0, idx) to java.net.URLDecoder.decode(it.substring(idx + 1), "UTF-8")
                }
                .toMap()
            val v = params["v"] ?: return null
            if (v != "1") return null
            val fp = params["fp"] ?: return null
            if (fp.length != 64) return null
            return PairQr(
                machineId = params["id"] ?: return null,
                machineName = params["name"] ?: return null,
                host = params["host"] ?: return null,
                port = params["port"]?.toIntOrNull() ?: return null,
                fingerprint = fp.lowercase(),
                token = params["token"] ?: return null,
                exp = params["exp"]?.toLongOrNull() ?: 0L,
            )
        }
    }
}
