package com.desktap.app

import com.desktap.app.core.net.ApiKey
import com.desktap.app.core.net.DeviceId
import com.desktap.app.core.net.PcClient
import com.desktap.app.core.net.PcNetworkException
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.security.MessageDigest

/**
 * 多设备认证/网络隔离回归（规格 §8/§13）。
 *
 * 覆盖两个最容易出串扰的场景：
 *  1. 两台电脑**主机名、端口、IP 全部相同**（先后复用同一 IP）——凭据必须逐请求绑定，
 *     绝不允许 A 的 apiKey 签名被送到 B；
 *  2. 一台电脑证书变化——只有这台电脑报证书异常，另一台不受影响。
 */
class DeviceIsolationTest {

    private fun fingerprintOf(cert: HeldCertificate): String =
        MessageDigest.getInstance("SHA-256").digest(cert.certificate.encoded)
            .joinToString("") { "%02x".format(it) }

    private class Env(val server: MockWebServer, val fp: String)

    private fun startServer(): Env {
        val held = HeldCertificate.Builder().addSubjectAlternativeName("localhost").build()
        val certs = HandshakeCertificates.Builder().heldCertificate(held).build()
        val server = MockWebServer()
        server.useHttps(certs.sslSocketFactory(), false)
        server.start()
        return Env(server, fingerprintOf(held))
    }

    /** 记录每台「电脑」实际收到的 Authorization 头 */
    private fun recordingDispatcher(seen: MutableList<Pair<String, String>>): Dispatcher =
        object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val auth = request.getHeader("Authorization") ?: ""
                synchronized(seen) { seen.add((request.path ?: "") to auth) }
                return MockResponse()
                    .setResponseCode(200)
                    .setHeader("Content-Type", "application/json")
                    .setBody("""{"ok":true,"data":{"pc_name":"P","pc_id":"id","protocol":1,"privacy":{"state":"idle"},"monitors":[]}}""")
            }
        }

    @Test
    fun sameHostPortAndCert_stillUsesPerDeviceCredentials() {
        val env = startServer()
        val seen = mutableListOf<Pair<String, String>>()
        env.server.dispatcher = recordingDispatcher(seen)
        val port = env.server.port

        // 两台电脑：地址与证书指纹完全相同，只有身份与凭据不同
        val pcA = PcClient("localhost", port, env.fp, DeviceId("device-A"), ApiKey("a".repeat(64)))
        val pcB = PcClient("localhost", port, env.fp, DeviceId("device-B"), ApiKey("b".repeat(64)))

        runBlocking {
            pcA.status()
            pcB.status()
        }

        assertEquals(2, seen.size)
        val authA = seen[0].second
        val authB = seen[1].second
        assertNotEquals("两台电脑绝不能共用同一份认证头", authA, authB)
        assertTrue("A 的 deviceId 必须出现在 A 的请求里: $authA", authA.contains("device-A"))
        assertTrue("B 的 deviceId 必须出现在 B 的请求里: $authB", authB.contains("device-B"))
        assertTrue("A 的请求不得携带 B 的身份", !authA.contains("device-B"))
        assertTrue("B 的请求不得携带 A 的身份", !authB.contains("device-A"))

        env.server.shutdown()
    }

    @Test
    fun changedCert_onlyBreaksThatDevice() {
        val envOk = startServer()
        val envChanged = startServer() // 另一台电脑，证书正常
        val seen = mutableListOf<Pair<String, String>>()
        envOk.server.dispatcher = recordingDispatcher(seen)
        envChanged.server.dispatcher = recordingDispatcher(seen)

        // 健康电脑：pin 与自己实际连接的服务器证书一致
        val goodPin = envOk.fp
        // 「证书变化」的电脑：pin 记的是旧指纹，服务端已换成新证书
        val stalePin = envChanged.fp.reversed()

        val pcChanged = PcClient("localhost", envChanged.server.port, stalePin,
            DeviceId("device-X"), ApiKey("x".repeat(64)))
        val pcHealthy = PcClient("localhost", envOk.server.port, goodPin,
            DeviceId("device-Y"), ApiKey("y".repeat(64)))

        runBlocking {
            val failure = runCatching { pcChanged.status() }.exceptionOrNull()
            assertTrue(
                "证书不一致必须报证书异常，而不是静默连接",
                failure is PcNetworkException && failure.message?.contains("证书") == true,
            )
            // 另一台电脑完全不受影响
            val status = pcHealthy.status()
            assertEquals("P", status.pcName)
        }

        assertTrue("健康电脑的真实请求必须带上自己的身份", seen.any { it.second.contains("device-Y") })
        assertTrue("健康电脑请求里不得出现异常电脑的身份", seen.none { it.second.contains("device-X") })

        envOk.server.shutdown()
        envChanged.server.shutdown()
    }

    @Test
    fun blankSelfDeviceId_isRejectedBeforeAnyRequest() {
        val env = startServer()
        // 干净冷启动仓库未就绪时不得发出「空身份」配对请求（深链配对回归）
        val error = runCatching {
            PcClient.forPairing("localhost", env.server.port, env.fp, "")
        }.exceptionOrNull()
        assertTrue("必须拦住空 deviceId", error is IllegalArgumentException)
        env.server.shutdown()
    }
}
