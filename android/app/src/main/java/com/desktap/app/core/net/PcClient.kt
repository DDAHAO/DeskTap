package com.desktap.app.core.net

import com.desktap.app.core.protocol.AudioData
import com.desktap.app.core.protocol.BrightnessData
import com.desktap.app.core.protocol.CertFpData
import com.desktap.app.core.protocol.DesktopData
import com.desktap.app.core.protocol.PairCompleteData
import com.desktap.app.core.protocol.PairCompleteRequest
import com.desktap.app.core.protocol.PrivacyEnterData
import com.desktap.app.core.protocol.PrivacyExitData
import com.desktap.app.core.protocol.StatusData
import com.desktap.app.core.store.PairedPc
import kotlinx.serialization.KSerializer

/**
 * PC 控制客户端门面：所有传输逻辑经 HttpCore（参数化校验）执行。
 * 端点路径为编译期字面量白名单；请求体由序列化器生成。
 * 认证凭据使用强类型 [AuthCredentials]（P0-01 结构性防回归：类型不可互换），
 * 全客户端仅构造一次并透传——不存在可错位的参数顺序。
 */
class PcClient internal constructor(
    private val host: String,
    private val port: Int,
    private val fingerprint: String,
    private val deviceId: DeviceId,
    private val apiKey: ApiKey,
) {
    companion object {
        /** 校验并创建客户端（重新配对后 apiKey 变化 → 新建实例） */
        fun forDevice(device: PairedPc, deviceId: String): PcClient {
            requireAuthIdentity(deviceId)
            return PcClient(
                host = device.host,
                port = device.port,
                fingerprint = device.fingerprint,
                deviceId = DeviceId(deviceId),
                apiKey = ApiKey(device.apiKey()),
            )
        }

        /**
         * 配对阶段专用（尚无 apiKey；pairComplete/certFp 为匿名端点，不构造认证头）。
         * device_id 是配对请求体的必填字段：深链干净冷启动时若仓库尚未加载完成，
         * 空串会被服务端按非法参数拒绝——这里结构性拦住，而不是留下莫名失败。
         */
        fun forPairing(host: String, port: Int, fingerprint: String, deviceId: String): PcClient {
            requireAuthIdentity(deviceId)
            return PcClient(host, port, fingerprint, DeviceId(deviceId), ApiKey(""))
        }

        private fun requireAuthIdentity(deviceId: String) {
            require(deviceId.isNotBlank()) { "本机设备标识尚未就绪（正在加载配对数据，请稍候重试）" }
        }
    }

    /** 已配对凭据（配对完成前的调用点必须显式传 null，不得误用） */
    private val credentials: AuthCredentials = AuthCredentials(deviceId, apiKey)

    // ============ 公开 API ============

    /** 配对：一次性令牌换取 apiKey（匿名端点，无认证头） */
    suspend fun pairComplete(token: String, deviceName: String): PairCompleteData =
        execute("/api/v1/pair/complete", bodyToken(token, deviceName), null, PairCompleteData.serializer())

    /** 配对：6 位数字配对码（无法扫码的手动场景）换 apiKey */
    suspend fun pairCompleteByCode(code: String, deviceName: String): PairCompleteData =
        execute("/api/v1/pair/complete", bodyCode(code, deviceName), null, PairCompleteData.serializer())

    private fun bodyToken(token: String, deviceName: String): String = HttpCore.json.encodeToString(
        PairCompleteRequest.serializer(),
        PairCompleteRequest(token = token, deviceId = deviceId.value, deviceName = deviceName, code = null),
    )

    private fun bodyCode(code: String, deviceName: String): String = HttpCore.json.encodeToString(
        PairCompleteRequest.serializer(),
        PairCompleteRequest(token = null, deviceId = deviceId.value, deviceName = deviceName, code = code),
    )

    /** 配对前核对：匿名获取 PC 指纹（手动 IP 连接场景） */
    suspend fun certFp(): CertFpData =
        execute("/api/v1/pair/cert-fp", null, null, CertFpData.serializer())

    suspend fun status(): StatusData =
        execute("/api/v1/status", null, credentials, StatusData.serializer())

    suspend fun desktop(action: String): DesktopData {
        require(action in setOf("show", "restore", "toggle")) { "非法桌面指令" }
        val body = HttpCore.json.encodeToString(DesktopActionBody.serializer(), DesktopActionBody(action))
        return execute("/api/v1/desktop", body, credentials, DesktopData.serializer())
    }

    suspend fun brightnessGet(): BrightnessData = postBrightnessAction("get")

    suspend fun brightnessSet(target: String, value: Int): BrightnessData = execute(
        "/api/v1/brightness",
        HttpCore.json.encodeToString(
            BrightnessSetBody.serializer(),
            BrightnessSetBody("set", target, value.coerceIn(0, 100)),
        ),
        credentials,
        BrightnessData.serializer(),
    )

    suspend fun brightnessMinimum(): BrightnessData = postBrightnessAction("minimum")

    suspend fun brightnessRestore(): BrightnessData = postBrightnessAction("restore")

    // ============ 系统音量（v1.2.0）============

    suspend fun audioGet(): AudioData = postAudioAction("get")

    suspend fun audioSet(volume: Int): AudioData = execute(
        "/api/v1/audio",
        HttpCore.json.encodeToString(
            AudioSetBody.serializer(),
            AudioSetBody("set", volume.coerceIn(0, 100)),
        ),
        credentials,
        AudioData.serializer(),
    )

    suspend fun audioMute(): AudioData = postAudioAction("mute")

    suspend fun audioUnmute(): AudioData = postAudioAction("unmute")

    suspend fun audioMinimum(): AudioData = postAudioAction("minimum")

    suspend fun audioRestore(): AudioData = postAudioAction("restore")

    private suspend fun postAudioAction(action: String): AudioData = execute(
        "/api/v1/audio",
        HttpCore.json.encodeToString(AudioActionBody.serializer(), AudioActionBody(action)),
        credentials,
        AudioData.serializer(),
    )

    suspend fun privacyEnter(): PrivacyEnterData = execute(
        "/api/v1/privacy",
        HttpCore.json.encodeToString(PrivacyActionBody.serializer(), PrivacyActionBody("enter")),
        credentials,
        PrivacyEnterData.serializer(),
    )

    suspend fun privacyExit(): PrivacyExitData = execute(
        "/api/v1/privacy",
        HttpCore.json.encodeToString(PrivacyActionBody.serializer(), PrivacyActionBody("exit")),
        credentials,
        PrivacyExitData.serializer(),
    )

    private suspend fun postBrightnessAction(action: String): BrightnessData = execute(
        "/api/v1/brightness",
        HttpCore.json.encodeToString(BrightnessActionBody.serializer(), BrightnessActionBody(action)),
        credentials,
        BrightnessData.serializer(),
    )

    /**
     * 统一传输入口：credentials 为 null 即匿名请求。
     * 认证端点全部经此处（单点构造 Authorization 头），杜绝逐调用点手写参数。
     */
    private suspend fun <T : Any> execute(
        path: String,
        body: String?,
        credentials: AuthCredentials?,
        serializer: KSerializer<T>,
    ): T = HttpCore.executeJson(
        host = host,
        port = port,
        fingerprint = fingerprint,
        path = path,
        method = if (body == null) "GET" else "POST",
        body = body,
        credentials = credentials,
        serializer = serializer,
    )
}

// ============ 请求体模型（白名单字段，序列化受控）============

@kotlinx.serialization.Serializable
private data class BrightnessActionBody(val action: String)

@kotlinx.serialization.Serializable
private data class BrightnessSetBody(
    val action: String,
    val target: String,
    val value: Int,
)

@kotlinx.serialization.Serializable
private data class DesktopActionBody(val action: String)

@kotlinx.serialization.Serializable
private data class PrivacyActionBody(val action: String)

@kotlinx.serialization.Serializable
private data class AudioActionBody(val action: String)

@kotlinx.serialization.Serializable
private data class AudioSetBody(
    val action: String,
    val volume: Int,
)
