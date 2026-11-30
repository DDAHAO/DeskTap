package com.desktap.app.core.net

import java.net.URL

/**
 * PC 地址工具：显式校验 host 与端口后构造 URL。
 * 所有端点路径均为编译期字面量白名单。
 *
 * V1.0.2（N-24）：DeskTap 是局域网工具——数值 IP 必须属于私有/链路本地/环回网段
 * （与 Windows 服务端 NETWORK_BOUNDARY 中间件对称），拒绝公网地址，防止误配对到互联网主机。
 * 主机名（mDNS 主机名/本地名称）不受此限制，但连接仍由证书指纹 pin 保护。
 */
object PcAddress {

    private val HOST_PATTERN = Regex(
        "^(localhost|[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?" +
            "(\\.[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*" +
            "|((25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])\\.){3}" +
            "(25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])$)",
    )

    private val IPV4_PATTERN = Regex(
        "^((25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])\\.){3}" +
            "(25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])$",
    )

    /** 形如 IP（4 段纯数字）但不是合法 IPv4 的输入（如 999.1.1.1）——视为非法而非主机名 */
    private val IPV4_LIKE_PATTERN = Regex("^(\\d{1,3}\\.){3}\\d{1,3}$")

    fun isValidHost(host: String): Boolean {
        val trimmed = host.trim()
        if (IPV4_LIKE_PATTERN.matches(trimmed)) return IPV4_PATTERN.matches(trimmed)
        return HOST_PATTERN.matches(trimmed)
    }

    fun isValidPort(port: Int): Boolean = port in 1..65535

    /**
     * 数值 IP 是否属于允许的局域网范围（N-24）：
     * 私有网段 10/8、172.16/12、192.168/16；链路本地 169.254/16；环回 127/8。
     */
    fun isLanAddress(ip: String): Boolean {
        if (!IPV4_PATTERN.matches(ip.trim())) return false // 非 IPv4 数值 → 主机名，另行处理
        val parts = ip.trim().split(".").map { it.toInt() }
        return when {
            parts[0] == 127 -> true                                   // 环回（模拟器调试用）
            parts[0] == 10 -> true                                    // 10/8（含模拟器 10.0.2.2）
            parts[0] == 172 && parts[1] in 16..31 -> true             // 172.16/12
            parts[0] == 192 && parts[1] == 168 -> true                // 192.168/16
            parts[0] == 169 && parts[1] == 254 -> true                // 链路本地
            else -> false                                             // 公网地址拒绝
        }
    }

    fun url(host: String, port: Int, path: String): URL {
        val trimmed = host.trim()
        require(isValidHost(trimmed)) { "主机地址非法" }
        require(isValidPort(port)) { "端口非法" }
        // N-24：数值 IP 必须在局域网范围内（主机名放行，由证书 pin 保护）
        if (IPV4_PATTERN.matches(trimmed)) {
            require(isLanAddress(trimmed)) {
                "DeskTap 仅支持局域网连接：公网地址已被拒绝（电脑上报的地址疑似代理/虚拟网卡，" +
                    "请在电脑端改用局域网 IP 或手动输入）"
            }
        }
        return URL("https", trimmed, port, path)
    }
}
