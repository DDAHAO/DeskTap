package com.desktap.app

import com.desktap.app.core.net.PcAddress
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * V1.0.2（N-24）：PC 地址局域网约束测试。
 * DeskTap 是局域网工具——数值 IP 必须属于私有/链路本地/环回网段，
 * 公网地址必须被拒绝（与 Windows 服务端 NETWORK_BOUNDARY 中间件对称）。
 */
class PcAddressTest {

    @Test
    fun lanAddresses_areAllowed() {
        assertTrue(PcAddress.isLanAddress("192.168.1.100"))
        assertTrue(PcAddress.isLanAddress("10.0.2.2"))      // 模拟器宿主别名
        assertTrue(PcAddress.isLanAddress("10.8.0.5"))
        assertTrue(PcAddress.isLanAddress("172.16.0.1"))
        assertTrue(PcAddress.isLanAddress("172.31.255.255"))
        assertTrue(PcAddress.isLanAddress("169.254.10.10")) // 链路本地直连
        assertTrue(PcAddress.isLanAddress("127.0.0.1"))     // 环回（本地调试）
    }

    @Test
    fun publicAddresses_areRejected() {
        assertFalse(PcAddress.isLanAddress("8.8.8.8"))
        assertFalse(PcAddress.isLanAddress("1.2.3.4"))
        assertFalse(PcAddress.isLanAddress("172.32.0.1"))   // 172.32 不在 172.16/12
        assertFalse(PcAddress.isLanAddress("192.169.0.1"))
        assertFalse(PcAddress.isLanAddress("100.64.0.1"))   // CGNAT
    }

    @Test
    fun url_lanIp_builds() {
        val url = PcAddress.url("192.168.1.50", 48317, "/api/v1/status")
        assertEquals("https://192.168.1.50:48317/api/v1/status", url.toString())
    }

    @Test
    fun url_publicIp_throws() {
        try {
            PcAddress.url("8.8.8.8", 48317, "/api/v1/status")
            throw AssertionError("公网地址不应被允许")
        } catch (expected: IllegalArgumentException) {
            assertTrue(expected.message!!.contains("局域网"))
        }
    }

    @Test
    fun url_hostname_allowed_withoutRangeCheck() {
        // 主机名（mDNS 本地名称）不做网段检查，由证书指纹 pin 保护
        val url = PcAddress.url("STUDIO-PC", 48317, "/api/v1/status")
        assertEquals("https://STUDIO-PC:48317/api/v1/status", url.toString())
    }

    @Test
    fun invalidHost_rejected() {
        assertFalse(PcAddress.isValidHost("has space"))
        assertFalse(PcAddress.isValidHost(""))
        assertFalse(PcAddress.isValidHost("999.1.1.1"))
    }
}
