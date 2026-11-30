package com.desktap.app.core.net

import com.desktap.app.core.protocol.CertFpData
import com.desktap.app.core.protocol.Envelope
import com.desktap.app.core.protocol.Signer
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.builtins.serializer
import okhttp3.OkHttpClient
import okhttp3.Request
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

/**
 * 手动 IP 配对第一步：证书指纹探测（P1-06 修复）。
 *
 * 旧实现用「全零占位指纹」做 pin，TLS 校验必然失败 → 手动配对 100% 不可用。
 * 新流程（TOFU + 人工核对）：
 *   1. 本探测器以「记录指纹」的信任管理器调用**匿名**端点 /pair/cert-fp；
 *      该阶段不携带任何凭据（无 apiKey/无配对码/无令牌），即使遇到伪造证书也无泄密面。
 *   2. 服务端自报指纹与链上真实指纹必须一致（不一致视为中间人，立即中止）。
 *   3. UI 向用户展示指纹，用户与电脑端「配对新设备」窗口核对一致后，
 *      才用该真实指纹建立 pin 通道执行配对（配对码在 pin 通道内交换）。
 */
object FingerprintProbe {

    /** 探测结果：info 为服务端自报信息，fingerprint 为链上捕获的真实指纹（小写 hex） */
    data class Result(val info: CertFpData, val fingerprint: String)

    private class RecordingTrustManager : X509TrustManager {
        @Volatile
        var fingerprintHex: String? = null

        override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) {
            throw CertificateException("探测客户端不提供客户端证书")
        }

        override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
            val leaf = chain.firstOrNull() ?: throw CertificateException("服务器证书链为空")
            fingerprintHex = MessageDigest.getInstance("SHA-256")
                .digest(leaf.encoded)
                .joinToString("") { "%02x".format(it) }
            // TOFU：此处不 pin（首次接触正是为了取得指纹）；安全性由
            // 「匿名端点 + 指纹一致性校验 + 用户人工核对 + pin 后再传凭据」共同保证。
        }

        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }

    suspend fun probe(host: String, port: Int): Result = withContext(Dispatchers.IO) {
        require(PcAddress.isValidHost(host)) { "主机地址非法" }
        require(PcAddress.isValidPort(port)) { "端口非法" }

        val recorder = RecordingTrustManager()
        val ssl = SSLContext.getInstance("TLS").apply {
            init(null, arrayOf<TrustManager>(recorder), SecureRandom())
        }
        val client = OkHttpClient.Builder()
            .sslSocketFactory(ssl.socketFactory, recorder)
            .hostnameVerifier { _, _ -> true } // 自签证书：仅指纹校验（与 PinnedTls 同策略）
            .connectTimeout(3, TimeUnit.SECONDS)
            .callTimeout(8, TimeUnit.SECONDS)
            .build()

        val url = PcAddress.url(host, port, "/api/v1/pair/cert-fp")
        val response = try {
            client.newCall(Request.Builder().url(url).get().build()).execute()
        } catch (e: CertificateException) {
            throw PcNetworkException("证书握手失败", e)
        } catch (e: java.io.IOException) {
            throw PcNetworkException("无法连接电脑", e)
        }

        response.use { resp ->
            val text = resp.body?.string() ?: ""
            if (!resp.isSuccessful) throw PcException("HTTP_ERROR", "请求失败（${resp.code}）", resp.code)
            val envelope = try {
                HttpCore.json.decodeFromString(Envelope.serializer(CertFpData.serializer()), text)
            } catch (e: Exception) {
                throw PcNetworkException("响应解析失败", e)
            }
            val info = envelope.data ?: throw PcNetworkException("响应缺少数据")
            if (!envelope.ok) {
                throw PcException(
                    envelope.error?.code ?: "UNKNOWN",
                    envelope.error?.message ?: "未知错误",
                )
            }

            val captured = recorder.fingerprintHex
                ?: throw PcNetworkException("未能捕获服务器证书指纹")
            // 双重校验：链上指纹必须与服务端自报一致，否则视为中间人
            if (!captured.equals(info.fp, ignoreCase = true)) {
                throw PcNetworkException(
                    "证书指纹与服务端上报不一致（可能存在中间人），已中止配对。" +
                        "链上=${captured.take(16)}… 服务端=${info.fp.take(16)}…",
                )
            }
            Result(info, captured.lowercase())
        }
    }

    /** 供测试使用：与 Signer 一致的 SHA-256 hex 编码 */
    internal fun sha256Hex(bytes: ByteArray): String = Signer.sha256Hex(bytes)
}
