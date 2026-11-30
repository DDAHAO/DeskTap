package com.desktap.app

import com.desktap.app.core.store.LegacyMigration
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * V1.0.2 单电脑 → V1.1.0 多电脑的数据迁移测试（规格 §12）。
 * 关注三件事：凭据必须原样保留、过程必须幂等、异常输入必须不破坏既有数据。
 */
class LegacyMigrationTest {

    /** 与 V1.0.2 实际落盘结构一致的老数据（64 位 hex 指纹 + KeyStore 密文） */
    private val v1Single = """
        [{"pc_id":"machine-guid-1","pcName":"DESKTOP-STUDIO","host":"192.168.1.20","port":48317,
          "fingerprint":"${"ab".repeat(32)}","apiKeyEncrypted":"v1:cipher+blob=="}]
    """.trimIndent()

    @Test
    fun legacyRecord_keepsIdentityCredentialsAndFingerprint() {
        val r = LegacyMigration.migrate(v1Single, null)
        assertNotNull(r.devicesJson)
        val json = r.devicesJson!!
        assertTrue("pcId 必须保留", json.contains("machine-guid-1"))
        assertTrue("加密 apiKey 必须逐字保留（不得强制重新配对）", json.contains("v1:cipher+blob=="))
        assertTrue("证书指纹必须保留", json.contains("ab".repeat(32)))
        assertTrue("主机名必须保留", json.contains("DESKTOP-STUDIO"))
        assertEquals("machine-guid-1", r.defaultId)
        assertTrue(r.changed)
    }

    @Test
    fun migration_isIdempotent() {
        val first = LegacyMigration.migrate(v1Single, null)
        assertTrue(first.changed)
        val second = LegacyMigration.migrate(first.devicesJson, first.defaultId)
        assertFalse("第二次执行不得再产生变化", second.changed)
        assertEquals(first.devicesJson, second.devicesJson)
        assertEquals(first.defaultId, second.defaultId)

        val third = LegacyMigration.migrate(second.devicesJson, second.defaultId)
        assertEquals(second.devicesJson, third.devicesJson)
    }

    @Test
    fun corruptedDevicesJson_isPreservedNotWiped() {
        val broken = "[{\"pc_id\":"
        val r = LegacyMigration.migrate(broken, "machine-guid-1")
        assertFalse("解析失败必须标记为未变更", r.changed)
        assertEquals("原始数据必须原样保留（绝不清空用户配对）", broken, r.devicesJson)
        assertEquals("defaultId 仍按传入值保留", "machine-guid-1", r.defaultId)
        assertTrue(r.reason.contains("无法解析"))
    }

    @Test
    fun emptyOrMissingData_isNoOp() {
        assertFalse(LegacyMigration.migrate(null, null).changed)
        assertFalse(LegacyMigration.migrate("", null).changed)
        assertNull(LegacyMigration.migrate(null, null).defaultId)

        val emptyArray = "[]"
        val r = LegacyMigration.migrate(emptyArray, "stale-id")
        assertTrue("默认电脑指向不存在的设备时应被清理", r.changed)
        assertNull(r.defaultId)
    }

    @Test
    fun staleDefaultId_fallsBackToFirstDevice() {
        val twoDevices = """
            [{"pc_id":"A","pcName":"a","host":"10.0.0.1","port":1,"fingerprint":"${"c".repeat(64)}","apiKeyEncrypted":"k1"},
             {"pc_id":"B","pcName":"b","host":"10.0.0.2","port":1,"fingerprint":"${"d".repeat(64)}","apiKeyEncrypted":"k2"}]
        """.trimIndent()
        val r = LegacyMigration.migrate(twoDevices, "GONE")
        assertEquals("A", r.defaultId)
    }

    @Test
    fun futureFields_areNotDestroyed() {
        // 已含 V1.1.0 字段的数据再迁移一次：结构不变、无变化
        val fp = "e".repeat(64)
        val v2 = "[{\"pc_id\":\"A\",\"pcName\":\"a\",\"host\":\"10.0.0.1\",\"port\":1," +
            "\"fingerprint\":\"$fp\",\"apiKeyEncrypted\":\"k1\",\"userLabel\":\"主力机\"," +
            "\"hostname\":\"DESKTOP-A\",\"protocol\":1,\"agentVersion\":\"1.1.0\",\"sortIndex\":0," +
            "\"lastConnectedAt\":1700000000000,\"monitorCount\":2,\"capabilities\":[\"wmi\"]," +
            "\"lastKnown\":{\"privacy\":\"idle\",\"windowsPending\":0,\"brightnessPending\":false," +
            "\"monitorNames\":[\"内置\",\"外接\"],\"brightness\":[60,40],\"capturedAt\":1}}]"
        val r = LegacyMigration.migrate(v2, "A")
        assertTrue("用户自定义备注名必须保留", r.devicesJson!!.contains("主力机"))
        assertTrue("已记录的显示器数量必须保留", r.devicesJson!!.contains("\"monitorCount\":2"))
        assertTrue("最近连接时间必须保留", r.devicesJson!!.contains("1700000000000"))
        assertTrue("lastKnown 非默认值必须保留（capturedAt）", r.devicesJson!!.contains("\"capturedAt\":1"))
        val again = LegacyMigration.migrate(r.devicesJson, r.defaultId)
        assertFalse("迁移输出必须是不动点（重复执行不再变化）", again.changed)
        assertEquals(r.devicesJson, again.devicesJson)
    }
}
