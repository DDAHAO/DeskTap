package com.desktap.app.core.protocol

import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * 请求签名器：Authorization: DeskTap <deviceId>:<ts>:<nonce>:<sig>
 * 签名串 = deviceId \n ts \n nonce \n SHA256(body)，HMAC-SHA256(apiKey)。
 * 与 Windows 端 AuthService.ComputeSignature 逐字节一致（测试用例对齐）。
 */
object Signer {

    fun authHeader(apiKey: String, deviceId: String, body: ByteArray): String {
        val ts = System.currentTimeMillis().toString()
        val nonce = ByteArray(16).also { SecureRandom().nextBytes(it) }.toHex()
        val bodyHash = MessageDigest.getInstance("SHA-256").digest(body).toHex()
        return "DeskTap $deviceId:$ts:$nonce:${computeSignature(apiKey, deviceId, ts, nonce, bodyHash)}"
    }

    /** 供单元测试验证与 C# 端一致 */
    fun computeSignature(
        apiKey: String,
        deviceId: String,
        timestampMs: String,
        nonceHex: String,
        bodySha256Hex: String,
    ): String {
        val payload = "$deviceId\n$timestampMs\n$nonceHex\n$bodySha256Hex"
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(hexToBytes(apiKey), "HmacSHA256"))
        return mac.doFinal(payload.toByteArray(Charsets.UTF_8)).toHex()
    }

    fun sha256Hex(body: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(body).toHex()

    /** hex → bytes（不依赖实验性 stdlib API） */
    fun hexToBytes(hex: String): ByteArray {
        val clean = hex.trim()
        require(clean.length % 2 == 0) { "hex 长度必须为偶数" }
        val out = ByteArray(clean.length / 2)
        for (i in out.indices) {
            out[i] = ((Character.digit(clean[i * 2], 16) shl 4)
                or Character.digit(clean[i * 2 + 1], 16)).toByte()
        }
        return out
    }

    private fun ByteArray.toHex(): String = joinToString("") { "%02x".format(it) }
}
