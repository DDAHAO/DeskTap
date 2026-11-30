package com.desktap.app

import com.desktap.app.core.net.ApiKey
import com.desktap.app.core.net.AuthCredentials
import com.desktap.app.core.net.DeviceId
import com.desktap.app.core.net.HttpCore
import com.desktap.app.core.net.PcClient
import com.desktap.app.core.net.PcException
import com.desktap.app.core.net.PcNetworkException
import com.desktap.app.core.protocol.Signer
import kotlinx.coroutines.runBlocking
import okhttp3.OkHttpClient
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test
import java.security.MessageDigest
import java.util.concurrent.TimeUnit

/**
 * P0-01 回归测试（第一轮审计：apiKey 与 deviceId 实参互换 → 配对后全部 401）。
 * 真实全栈验证：MockWebServer 以自签 TLS 启动 → 客户端按指纹 pin →
 * 服务端断言 Authorization 头中 deviceId/apiKey 位置与 HMAC 签名顺序。
 */
class PcClientTest {

    private lateinit var server: MockWebServer
    private lateinit var client: PcClient
    private lateinit var fingerprint: String

    private val deviceId = "11111111-2222-3333-4444-555555555555"
    private val apiKey = "a".repeat(64)

    @Before
    fun setUp() {
        val held = HeldCertificate.Builder()
            .addSubjectAlternativeName("localhost")
            .build()
        val certs = HandshakeCertificates.Builder()
            .heldCertificate(held)
            .build()
        fingerprint = MessageDigest.getInstance("SHA-256")
            .digest(held.certificate.encoded)
            .joinToString("") { "%02x".format(it) }

        server = MockWebServer()
        server.useHttps(certs.sslSocketFactory(), false)
        server.start()

        client = PcClient.forPairing("localhost", server.port, fingerprint, deviceId)
    }

    @After
    fun tearDown() {
        server.shutdown()
    }

    /** 已配对客户端（携带真实凭据） */
    private fun pairedClient(): PcClient = PcClient.forPairing(
        "localhost", server.port, fingerprint, deviceId,
    ).let {
        // forPairing 无凭据；用反射同构造器造带凭据实例太绕，直接构造（internal 可见）
        PcClient("localhost", server.port, fingerprint, DeviceId(deviceId), ApiKey(apiKey))
    }

    private fun okBody(data: String): MockResponse = MockResponse()
        .setResponseCode(200)
        .setHeader("Content-Type", "application/json")
        .setBody("""{"ok":true,"data":$data}""")

    @Test
    fun authHeader_hasCorrectFieldOrder() {
        // P0-01 核心：deviceId 必须在「设备位」、HMAC 必须以 apiKey 为密钥。
        // 用两个内容可区分的值，任何互换都会断言失败。
        val dev = DeviceId("device-slot-value")
        val key = ApiKey("6161616161616161616161616161616161616161616161616161616161616161") // 64 个 'a' hex
        val header = HttpCore.authHeaderFor(AuthCredentials(dev, key), "BODY")

        assertTrue("前缀错误: $header", header.startsWith("DeskTap "))
        val parts = header.removePrefix("DeskTap ").split(":")
        assertEquals("Authorization 应为 4 段 device:ts:nonce:sig", 4, parts.size)
        assertEquals("deviceId 应在第 1 段（P0-01 曾在此传成 apiKey）", "device-slot-value", parts[0])
        assertTrue("ts 应为毫秒时间戳", parts[1].toLongOrNull() != null)
        assertEquals("nonce 应为 32 hex", 32, parts[2].length)
        val expectedSig = Signer.computeSignature(
            apiKey = key.value, deviceId = dev.value,
            timestampMs = parts[1], nonceHex = parts[2],
            bodySha256Hex = Signer.sha256Hex("BODY".toByteArray()),
        )
        assertEquals("HMAC 应以 apiKey 为密钥（P0-01 曾在此换位）", expectedSig, parts[3])
    }

    @Test
    fun status_sendsAuthHeaderToDeviceSlot_andParsesResponse() = runBlocking {
        server.enqueue(
            okBody(
                """{"pc_name":"STUDIO","pc_id":"m1","protocol":1,""" +
                    """"privacy":{"state":"idle"},"monitors":[]}""",
            ),
        )

        val data = pairedClient().status()

        assertEquals("STUDIO", data.pcName)
        val recorded = server.takeRequest()
        val auth = recorded.getHeader("Authorization")!!
        assertTrue(auth.startsWith("DeskTap "))
        assertEquals("deviceId 必须在设备位", deviceId, auth.removePrefix("DeskTap ").split(":")[0])
        // 用 apiKey 验签必须成功；用 deviceId 当密钥（互换错误）验签必失败
        val parts = auth.removePrefix("DeskTap ").split(":")
        val bodyHash = Signer.sha256Hex(recorded.body.readByteArray())
        val good = Signer.computeSignature(apiKey, deviceId, parts[1], parts[2], bodyHash)
        assertEquals(good, parts[3])
        val bad = Signer.computeSignature(deviceId, apiKey, parts[1], parts[2], bodyHash) // 互换后必不同
        assertTrue("互换验签必须不匹配（防回归哨兵）", bad != parts[3])
        assertEquals("/api/v1/status", recorded.path)
    }

    @Test
    fun pairComplete_isAnonymous_noAuthHeader() = runBlocking {
        server.enqueue(
            okBody("""{"api_key":"$apiKey","pc_name":"STUDIO","pc_id":"m1"}"""),
        )

        val data = client.pairComplete("tok", "我的手机")

        assertEquals(apiKey, data.apiKey)
        val recorded = server.takeRequest()
        assertNull("匿名配对端点不得携带认证头", recorded.getHeader("Authorization"))
        val body = recorded.body.readUtf8()
        assertTrue(body.contains(""""device_id":"$deviceId""""))
        assertTrue(body.contains(""""token":"tok""""))
    }

    @Test
    fun desktopCommand_sendsSignedBody() = runBlocking {
        server.enqueue(okBody("""{"action":"show","success":true,"desktop_visible":true}"""))

        val data = pairedClient().desktop("show")

        assertTrue(data.success)
        val recorded = server.takeRequest()
        assertEquals("/api/v1/desktop", recorded.path)
        assertEquals("""{"action":"show"}""", recorded.body.readUtf8())
        assertEquals("POST", recorded.method)
        assertTrue(recorded.getHeader("Authorization")!!.startsWith("DeskTap "))
    }

    @Test
    fun errorEnvelope_mapsToPcException() = runBlocking {
        server.enqueue(
            MockResponse()
                .setResponseCode(401)
                .setBody("""{"ok":false,"error":{"code":"UNAUTHORIZED","message":"no"}}"""),
        )
        try {
            pairedClient().status()
            fail("应抛出 PcException")
        } catch (e: PcException) {
            assertEquals("UNAUTHORIZED", e.code)
            assertEquals(401, e.httpStatus)
        }
    }

    @Test
    fun wrongFingerprint_isRejected() = runBlocking {
        val bad = PcClient.forPairing("localhost", server.port, "f".repeat(64), deviceId)
        try {
            bad.certFp()
            fail("指纹不匹配必须失败")
        } catch (e: PcNetworkException) {
            assertTrue(e.message!!.contains("证书"))
        }
    }

    @Test
    fun httpError_withoutEnvelope_mapsToHttpError() = runBlocking {
        server.enqueue(MockResponse().setResponseCode(500).setBody("oops"))
        try {
            pairedClient().brightnessGet()
            fail("应抛出 PcException")
        } catch (e: PcException) {
            assertEquals("HTTP_ERROR", e.code)
            assertEquals(500, e.httpStatus)
        }
    }
}
