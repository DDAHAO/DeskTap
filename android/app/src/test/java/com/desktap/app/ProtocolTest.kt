package com.desktap.app

import com.desktap.app.core.protocol.PairQr
import com.desktap.app.core.protocol.Signer
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 签名一致性测试：固定向量与 Windows 端（C# AuthService）及独立实现（Python）三方对齐。
 * 向量：apiKey=64 个 'a'（hex），body 为空。
 */
class SignerTest {

    @Test
    fun signature_matches_cross_platform_vector() {
        val apiKey = "a".repeat(64)
        val deviceId = "11111111-2222-3333-4444-555555555555"
        val ts = "1732789200000"
        val nonce = "0123456789abcdef0123456789abcdef"
        val bodyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"

        val sig = Signer.computeSignature(apiKey, deviceId, ts, nonce, bodyHash)

        assertEquals("9ea8780812e9ee85e433454704a22965f2f4cca774ead18d387723ceb05ba91a", sig)
    }

    @Test
    fun hexToBytes_roundtrip() {
        val bytes = byteArrayOf(0x00, 0x0f.toByte(), 0xa5.toByte(), 0xff.toByte())
        val hex = bytes.joinToString("") { "%02x".format(it) }
        assertEquals("000fa5ff", hex)
        assertTrue(bytes.contentEquals(Signer.hexToBytes("000fa5ff")))
    }

    @Test
    fun sha256_of_empty_matches_standard() {
        assertEquals(
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            Signer.sha256Hex(ByteArray(0)),
        )
    }
}

class PairQrTest {

    private val validQr = "desktap://pair?v=1&id=machine-1&name=STUDIO-PC" +
        "&host=192.168.1.50&port=48317&fp=" + "a".repeat(64) +
        "&token=tok&exp=1732789200"

    @Test
    fun parse_valid() {
        val qr = PairQr.parse(validQr)
        assertTrue(qr != null)
        assertEquals("machine-1", qr!!.machineId)
        assertEquals("STUDIO-PC", qr.machineName)
        assertEquals("192.168.1.50", qr.host)
        assertEquals(48317, qr.port)
        assertEquals(64, qr.fingerprint.length)
        assertEquals("tok", qr.token)
        assertEquals(1732789200L, qr.exp)
    }

    @Test
    fun parse_invalid() {
        assertNull(PairQr.parse("https://example.com"))
        assertNull(PairQr.parse("desktap://pair?v=2&id=x&name=y&host=1.2.3.4&port=1&fp=" + "a".repeat(64) + "&token=t&exp=1"))
        // 指纹长度不对
        assertNull(PairQr.parse("desktap://pair?v=1&id=x&name=y&host=1.2.3.4&port=1&fp=abc&token=t&exp=1"))
        // 缺字段
        assertNull(PairQr.parse("desktap://pair?v=1&id=x&name=y&host=1.2.3.4&port=1"))
    }

    @Test
    fun parse_urlEncodedName() {
        val qr = PairQr.parse(
            "desktap://pair?v=1&id=m&name=" + java.net.URLEncoder.encode("工作电脑", "UTF-8") +
                "&host=10.0.0.2&port=48317&fp=" + "b".repeat(64) + "&token=t&exp=1",
        )
        assertTrue(qr != null)
        assertEquals("工作电脑", qr!!.machineName)
    }

    @Test
    fun isValidHost() {
        assertTrue(com.desktap.app.core.net.PcAddress.isValidHost("192.168.1.50"))
        assertTrue(com.desktap.app.core.net.PcAddress.isValidHost("localhost"))
        assertTrue(com.desktap.app.core.net.PcAddress.isValidHost("my-pc.local"))
        assertFalse(com.desktap.app.core.net.PcAddress.isValidHost(""))
        assertFalse(com.desktap.app.core.net.PcAddress.isValidHost("bad host"))
        assertFalse(com.desktap.app.core.net.PcAddress.isValidHost("-bad.start"))
    }
}
