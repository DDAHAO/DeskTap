package com.desktap.app.core.net

import java.net.InetAddress
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLContext
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

/**
 * 证书指纹 pin 信任管理器：只信任与配对指纹一致的证书。
 * 局域网自签证书场景下，这是唯一信任锚（二维码/mDNS TXT 中下发指纹）。
 */
class PinnedTrustManager(private val expectedFpHex: String) : X509TrustManager {

    override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) {
        throw CertificateException("DeskTap 客户端不提供客户端证书")
    }

    override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
        val leaf = chain.firstOrNull() ?: throw CertificateException("服务器证书链为空")
        val fp = MessageDigest.getInstance("SHA-256")
            .digest(leaf.encoded)
            .joinToString("") { "%02x".format(it) }
        if (!fp.equals(expectedFpHex, ignoreCase = true)) {
            throw CertificateException("证书指纹不匹配：期望 ${expectedFpHex.take(8)}…，实际 ${fp.take(8)}…")
        }
    }

    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()

    companion object {
        fun sslContext(fpHex: String): SSLContext =
            SSLContext.getInstance("TLS").apply {
                init(null, arrayOf<TrustManager>(PinnedTrustManager(fpHex)), null)
            }

        /** 供 HttpURLConnection 场景使用（小组件/磁贴的轻量路径） */
        fun configureConnection(connection: HttpsURLConnection, fpHex: String) {
            val context = sslContext(fpHex)
            connection.sslSocketFactory = context.socketFactory
            connection.hostnameVerifier = javax.net.ssl.HostnameVerifier { _, _ -> true } // 自签证书：仅指纹校验
        }

        fun resolve(host: String): InetAddress = InetAddress.getByName(host)
    }
}
