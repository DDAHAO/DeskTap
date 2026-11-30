package com.desktap.app.core.store

/**
 * 快捷入口（小组件 / 下拉磁贴）目标解析。
 *
 * 安全默认值（规格 §10）：**未明确配置时只控制默认电脑**，
 * 绝不在用户没有配置的情况下把动作广播到全部电脑。
 * 解析以设备 ID 为准（不是 IP/主机名），已解除配对的 ID 自动失效。
 */
object QuickTargets {

    /** 与 [DeviceRepository.ALL_TARGETS] 同一语义，避免跨文件硬编码字符串漂移 */
    val ALL = DeviceRepository.ALL_TARGETS

    fun resolve(devices: List<PairedPc>, ids: List<String>, defaultId: String?): List<PairedPc> {
        if (devices.isEmpty()) return emptyList()
        return when {
            ids == ALL -> devices
            ids.isEmpty() -> listOfNotNull(
                devices.firstOrNull { it.pcId == defaultId } ?: devices.firstOrNull(),
            )
            // 去重并保持配置顺序；已删除的设备直接忽略（不影响其余目标）
            else -> ids.distinct().mapNotNull { id -> devices.firstOrNull { it.pcId == id } }
        }
    }
}
