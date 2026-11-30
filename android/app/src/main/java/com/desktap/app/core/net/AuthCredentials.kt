package com.desktap.app.core.net

/**
 * 强类型认证凭据（P0-01 结构性防回归）：
 * 第一轮审计发现 PcClient 六处调用点把 (apiKey, deviceId) 按相反顺序传给 HttpCore，
 * 导致配对后全部请求 401。这里把两者声明为不同类型并打包成单一凭据对象——
 * 传参顺序错误从「运行时静默失败」变成「编译期错误」，且无序可错。
 * 值对象不做格式校验（配对前的占位 apiKey 也要能构造），签名时才由服务端裁决。
 */
@JvmInline
value class DeviceId(val value: String)

@JvmInline
value class ApiKey(val value: String)

data class AuthCredentials(
    val deviceId: DeviceId,
    val apiKey: ApiKey,
) {
    companion object {
        /** 从已存储的凭据构造（deviceId/apiKey 均为 String 的存储层边界用） */
        fun of(deviceId: String, apiKey: String): AuthCredentials =
            AuthCredentials(DeviceId(deviceId), ApiKey(apiKey))
    }
}
