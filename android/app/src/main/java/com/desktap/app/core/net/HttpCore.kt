package com.desktap.app.core.net

import com.desktap.app.core.protocol.Envelope
import com.desktap.app.core.protocol.Signer
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.serialization.KSerializer
import kotlinx.serialization.builtins.serializer
import kotlinx.serialization.json.Json
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import java.net.URL
import java.security.cert.CertificateException
import java.util.concurrent.TimeUnit

/** 传输层异常 */
class TransportException(message: String, cause: Throwable? = null) : Exception(message, cause)

/**
 * HTTP 传输核心（参数化设计：host/port/指纹均以参数传入并显式校验，
 * 不持有可变状态；URL 由 PcAddress.url 校验后构造）。
 * 请求体由调用方序列化器生成（白名单字段）。
 */
internal object HttpCore {

    val json = Json { ignoreUnknownKeys = true }
    private val jsonMedia = "application/json; charset=utf-8".toMediaType()

    private val clients = java.util.concurrent.ConcurrentHashMap<String, OkHttpClient>()

    /** 按「指纹」复用客户端（连接池/TLS 会话复用；指纹相同即同一台电脑） */
    private fun clientFor(fp: String): OkHttpClient = clients.computeIfAbsent(fp) {
        OkHttpClient.Builder()
            .sslSocketFactory(
                PinnedTrustManager.sslContext(fp).socketFactory,
                PinnedTrustManager(fp),
            )
            .hostnameVerifier { _, _ -> true } // 自签证书：仅指纹校验
            .connectTimeout(3, TimeUnit.SECONDS)
            .callTimeout(8, TimeUnit.SECONDS)
            .build()
    }

    /** 签名请求头（P0-01：apiKey/deviceId 为不同类型，Signer 调用使用命名参数锁定顺序） */
    internal fun authHeaderFor(credentials: AuthCredentials, body: String): String =
        Signer.authHeader(
            apiKey = credentials.apiKey.value,
            deviceId = credentials.deviceId.value,
            body = body.toByteArray(Charsets.UTF_8),
        )

    suspend fun <T : Any> executeJson(
        host: String,
        port: Int,
        fingerprint: String,
        path: String,
        method: String,
        body: String?,
        credentials: AuthCredentials?,
        serializer: KSerializer<T>,
    ): T = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { executeJsonIO(
        host, port, fingerprint, path, method, body, credentials, serializer,
    ) }

    private suspend fun <T : Any> executeJsonIO(
        host: String,
        port: Int,
        fingerprint: String,
        path: String,
        method: String,
        body: String?,
        credentials: AuthCredentials?,
        serializer: KSerializer<T>,
    ): T {
        // 显式校验（未经验证的输入不进入请求构造）
        require(PcAddress.isValidHost(host)) { "主机地址非法" }
        require(PcAddress.isValidPort(port)) { "端口非法" }
        require(fingerprint.length == 64) { "证书指纹格式非法" }

        val url = PcAddress.url(host, port, path)
        val builder = Request.Builder().url(url)
        val bodyBytes = body?.toByteArray(Charsets.UTF_8) ?: ByteArray(0)
        if (body != null) {
            builder.post(bodyBytes.toRequestBody(jsonMedia))
        } else {
            builder.get()
        }
        if (credentials != null) {
            builder.header("Authorization", authHeaderFor(credentials, body ?: ""))
        }

        val response = try {
            suspendCancellableCoroutine<okhttp3.Response> { cont ->
                val call = clientFor(fingerprint).newCall(builder.build())
                call.enqueue(object : okhttp3.Callback {
                    override fun onResponse(call: okhttp3.Call, response: okhttp3.Response) {
                        cont.resumeWith(Result.success(response))
                    }

                    override fun onFailure(call: okhttp3.Call, e: java.io.IOException) {
                        cont.resumeWith(Result.failure(e))
                    }
                })
                cont.invokeOnCancellation { call.cancel() }
            }
        } catch (e: CertificateException) {
            throw PcNetworkException("证书校验失败", e)
        } catch (e: java.io.IOException) {
            // 指纹不匹配在 TLS 握手层表现为 SSLException（IOException 子类），需归类为证书失败
            if (isTlsFailure(e)) throw PcNetworkException("证书校验失败", e)
            throw PcNetworkException("无法连接电脑", e)
        }

        response.use { resp ->
            val text = resp.body?.string() ?: ""
            if (!resp.isSuccessful) {
                val error = runCatching {
                    json.decodeFromString(Envelope.serializer(String.serializer()), text)
                }.getOrNull()?.error
                throw PcException(
                    error?.code ?: "HTTP_ERROR",
                    error?.message ?: "请求失败",
                    resp.code,
                )
            }
            val envelope = try {
                json.decodeFromString(Envelope.serializer(serializer), text)
            } catch (e: Exception) {
                throw PcNetworkException("响应解析失败", e)
            }
            if (!envelope.ok) {
                throw PcException(
                    envelope.error?.code ?: "UNKNOWN",
                    envelope.error?.message ?: "未知错误",
                )
            }
            return envelope.data ?: throw PcNetworkException("响应缺少数据")
        }
    }

    /** 判断异常链中是否含 TLS 层失败（握手/证书/对端校验） */
    private fun isTlsFailure(e: Throwable): Boolean {
        var t: Throwable? = e
        while (t != null) {
            if (t is javax.net.ssl.SSLException) return true
            t = t.cause
        }
        return false
    }
}
