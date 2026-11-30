package com.desktap.app

import com.desktap.app.control.BatchCommand
import com.desktap.app.control.BatchScheduler
import com.desktap.app.control.DeviceExecState
import com.desktap.app.control.ExecResult
import com.desktap.app.control.Verdict
import com.desktap.app.core.store.PairedPc
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.Collections

/**
 * 多设备指令调度与批量结果聚合测试（规格 §6/§7）。
 * 全部为纯 JVM 逻辑测试：真实网络/真实电脑的行为在跨端联调证据中单独记录。
 */
class BatchDispatchTest {

    private fun pc(id: String, name: String = "PC-$id") = PairedPc(
        pcId = id,
        pcName = name,
        host = "192.168.1.$id",
        port = 48317,
        fingerprint = "f".repeat(64),
        apiKeyEncrypted = "stub",
    )

    private fun scheduler(parallel: Int = 4, timeoutMs: Long = 2000) =
        BatchScheduler(maxParallel = parallel, commandTimeoutMs = timeoutMs)

    @Test
    fun batch_runsAllTargets_andIsolatesSingleFailure() = runBlocking {
        val s = scheduler()
        val out = s.run(
            command = BatchCommand.MIN_BRIGHTNESS,
            targets = listOf(pc("A"), pc("B"), pc("C")),
            execute = { d ->
                if (d.pcId == "B") ExecResult(Verdict.FAILED, "写入被拒绝")
                else ExecResult(Verdict.SUCCESS, "已调至最低亮度")
            },
        )
        assertEquals(3, out.outcomes.size)
        assertEquals(DeviceExecState.SUCCESS, out.detailFor("A")?.state)
        assertEquals(DeviceExecState.FAILED, out.detailFor("B")?.state)
        assertEquals(DeviceExecState.SUCCESS, out.detailFor("C")?.state)
        // 任一台失败 → 整批不得是 SUCCESS
        assertEquals(Verdict.PARTIAL, out.verdict)
        assertEquals(listOf("B"), out.retryableIds)
    }

    @Test
    fun batch_offlineDevice_isSkippedAndDoesNotBlockOthers() = runBlocking {
        val s = scheduler()
        var cRan = false
        val out = s.run(
            command = BatchCommand.PRIVACY_ENTER,
            targets = listOf(pc("A"), pc("B")),
            precheck = { d ->
                if (d.pcId == "A") com.desktap.app.control.DeviceOutcome(
                    "A", d.displayName, DeviceExecState.SKIPPED_OFFLINE,
                    "电脑离线，未执行（不会延后自动执行）",
                ) else null
            },
            execute = { d ->
                cRan = true
                assertEquals("只有在线设备会被执行", "B", d.pcId)
                ExecResult(Verdict.SUCCESS, "隐私模式已开启")
            },
        )
        assertTrue(cRan)
        assertEquals(DeviceExecState.SKIPPED_OFFLINE, out.detailFor("A")?.state)
        assertEquals(Verdict.PARTIAL, out.verdict)
        assertTrue("离线设备必须出现在可重试集合中", out.retryableIds.contains("A"))
        assertTrue(out.detailFor("A")!!.detail.contains("不会延后自动执行"))
    }

    @Test
    fun batch_failedProbe_skipsWithoutLongWait() = runBlocking {
        val s = scheduler()
        val startNs = System.nanoTime()
        val out = s.run(
            command = BatchCommand.SHOW_DESKTOP,
            targets = listOf(pc("A")),
            precheck = { d ->
                com.desktap.app.control.DeviceOutcome(
                    d.pcId, d.displayName, DeviceExecState.SKIPPED_OFFLINE, "电脑无响应，已跳过",
                )
            },
            execute = { ExecResult(Verdict.SUCCESS, "不该被调用") },
        )
        val elapsedMs = (System.nanoTime() - startNs) / 1_000_000
        assertEquals(DeviceExecState.SKIPPED_OFFLINE, out.outcomes.single().state)
        assertTrue("探活失败应立即跳过（实测 ${elapsedMs}ms）", elapsedMs < 500)
    }

    @Test
    fun precheck_distinguishesUnauthorizedFromOffline() {
        // 未授权/证书异常不得伪装成「离线跳过」，用户看到的原因必须可行动
        val s = BatchScheduler()
        kotlinx.coroutines.runBlocking {
            val out = s.run(
                command = BatchCommand.MIN_BRIGHTNESS,
                targets = listOf(pc("A"), pc("B")),
                precheck = { d ->
                    if (d.pcId == "A") com.desktap.app.control.DeviceOutcome(
                        "A", d.displayName, DeviceExecState.FAILED,
                        "该电脑已撤销本机授权或凭据失效，请在电脑端重新配对（不影响其他电脑）",
                    ) else null
                },
                execute = { ExecResult(Verdict.SUCCESS, "ok") },
            )
            assertEquals(DeviceExecState.FAILED, out.detailFor("A")?.state)
            assertEquals(DeviceExecState.SUCCESS, out.detailFor("B")?.state)
            assertTrue(out.detailFor("A")!!.detail.contains("撤销"))
            assertEquals(Verdict.PARTIAL, out.verdict)
        }
    }

    @Test
    fun batch_perDeviceTimeout_isolated() = runBlocking {
        val s = scheduler(timeoutMs = 600)
        val out = s.run(
            command = BatchCommand.RESTORE_WINDOWS,
            targets = listOf(pc("A"), pc("B")),
            execute = { d ->
                if (d.pcId == "A") {
                    delay(5_000)
                    ExecResult(Verdict.SUCCESS, "太晚了")
                } else {
                    ExecResult(Verdict.SUCCESS, "已恢复窗口")
                }
            },
        )
        assertEquals(DeviceExecState.FAILED, out.detailFor("A")?.state)
        assertTrue(out.detailFor("A")!!.detail.contains("超时"))
        assertEquals(DeviceExecState.SUCCESS, out.detailFor("B")?.state)
        assertEquals(Verdict.PARTIAL, out.verdict)
    }

    @Test
    fun batch_sameDeviceCommands_areSerialised() = runBlocking {
        val s = scheduler(parallel = 4)
        val active = Collections.synchronizedList(mutableListOf<String>())
        val peak = java.util.concurrent.atomic.AtomicInteger(0)
        // 同一台电脑并发下发两条指令：绝不允许同时执行
        val jobs = (1..4).map {
            async {
                s.run(
                    command = if (it % 2 == 0) BatchCommand.MIN_BRIGHTNESS else BatchCommand.SHOW_DESKTOP,
                    targets = listOf(pc("A")),
                    execute = {
                        active.add("x")
                        peak.set(maxOf(peak.get(), active.size))
                        delay(60)
                        active.removeAt(0)
                        ExecResult(Verdict.SUCCESS, "ok")
                    },
                )
            }
        }
        jobs.forEach { it.await() }
        assertEquals("同一电脑的操作必须串行（同时执行数=${peak.get()}）", 1, peak.get())
    }

    @Test
    fun batch_differentDevices_runInParallel() = runBlocking {
        val s = scheduler(parallel = 4)
        val active = Collections.synchronizedList(mutableListOf<String>())
        val peak = java.util.concurrent.atomic.AtomicInteger(0)
        s.run(
            command = BatchCommand.SHOW_DESKTOP,
            targets = (1..4).map { pc("D$it") },
            execute = { d ->
                active.add(d.pcId)
                peak.set(maxOf(peak.get(), active.size))
                delay(80)
                active.remove(d.pcId)
                ExecResult(Verdict.SUCCESS, "ok")
            },
        )
        assertTrue("不同电脑应并行执行（实测最大并发 ${peak.get()}）", peak.get() > 1)
    }

    @Test
    fun batch_parallelismIsCapped() = runBlocking {
        val s = scheduler(parallel = 2)
        val active = Collections.synchronizedList(mutableListOf<String>())
        var peak = 0
        s.run(
            command = BatchCommand.RESTORE_BRIGHTNESS,
            targets = (1..8).map { pc("P$it") },
            execute = { d ->
                synchronized(active) {
                    active.add(d.pcId)
                    peak = maxOf(peak, active.size)
                }
                delay(40)
                active.remove(d.pcId)
                ExecResult(Verdict.SUCCESS, "ok")
            },
        )
        assertTrue("并发上限必须生效（实测峰值 $peak）", peak <= 2)
    }

    @Test
    fun batch_duplicateClick_isRejectedNotStacked() = runBlocking {
        val s = scheduler()
        val started = kotlinx.coroutines.CompletableDeferred<Unit>()
        val release = kotlinx.coroutines.CompletableDeferred<Unit>()
        val first = launch {
            s.run(
                command = BatchCommand.MIN_BRIGHTNESS,
                targets = listOf(pc("A"), pc("B")),
                execute = {
                    started.complete(Unit)
                    release.await()
                    ExecResult(Verdict.SUCCESS, "ok")
                },
            )
        }
        started.await()
        // 连点：同一指令 + 同一目标集合，第二次不得排队堆积
        val second = s.run(
            command = BatchCommand.MIN_BRIGHTNESS,
            targets = listOf(pc("B"), pc("A")),
            execute = { error("重复批次不应真正执行") },
        )
        assertTrue(
            "重复点击必须被拒绝而不是排队",
            second.outcomes.all { it.state == DeviceExecState.NOT_ATTEMPTED },
        )
        assertEquals(2, second.outcomes.size)
        release.complete(Unit)
        first.join()
        assertFalse(s.isInFlight(BatchCommand.MIN_BRIGHTNESS, listOf("A", "B")))
    }

    @Test
    fun batch_targetsSnapshot_isFixedAtStart() = runBlocking {
        val s = scheduler()
        val executed = Collections.synchronizedList(mutableListOf<String>())
        val out = s.run(
            command = BatchCommand.SHOW_DESKTOP,
            targets = listOf(pc("A"), pc("B")),
            execute = { d ->
                executed.add(d.pcId)
                ExecResult(Verdict.SUCCESS, "ok")
            },
        )
        assertEquals(listOf("A", "B"), out.targets)
        assertEquals(setOf("A", "B"), executed.toSet())
    }

    @Test
    fun batch_deduplicatesRepeatedDeviceIds() = runBlocking {
        val s = scheduler()
        val out = s.run(
            command = BatchCommand.SHOW_DESKTOP,
            targets = listOf(pc("A"), pc("A"), pc("B")),
            execute = { ExecResult(Verdict.SUCCESS, "ok") },
        )
        assertEquals("同一设备重复出现只执行一次", listOf("A", "B"), out.targets)
        assertEquals(2, out.outcomes.size)
    }

    @Test
    fun aggregation_allNoOp_isNoOp() = runBlocking {
        val s = scheduler()
        val out = s.run(
            command = BatchCommand.RESTORE_BRIGHTNESS,
            targets = listOf(pc("A"), pc("B")),
            execute = { ExecResult(Verdict.NO_OP, "无需操作") },
        )
        assertEquals(Verdict.NO_OP, out.verdict)
    }

    @Test
    fun aggregation_allFailed_isFailed() = runBlocking {
        val s = scheduler()
        val out = s.run(
            command = BatchCommand.MIN_BRIGHTNESS,
            targets = listOf(pc("A"), pc("B")),
            execute = { ExecResult(Verdict.FAILED, "显示器不支持硬件调光") },
        )
        assertEquals(Verdict.FAILED, out.verdict)
    }

    @Test
    fun aggregation_successPlusOffline_neverSaysAllSucceeded() {
        // 规格 §7 举例：A 成功、B 部分成功、C 离线
        val out = com.desktap.app.control.BatchOutcome(
            id = 1,
            command = BatchCommand.MIN_BRIGHTNESS,
            targets = listOf("A", "B", "C"),
            outcomes = listOf(
                com.desktap.app.control.DeviceOutcome("A", "电脑A", DeviceExecState.SUCCESS, "已调至最低亮度"),
                com.desktap.app.control.DeviceOutcome(
                    "B", "电脑B", DeviceExecState.PARTIAL_SUCCESS,
                    "部分显示器不支持硬件调光",
                ),
                com.desktap.app.control.DeviceOutcome(
                    "C", "电脑C", DeviceExecState.SKIPPED_OFFLINE, "电脑离线，未执行",
                ),
            ),
        )
        assertEquals(Verdict.PARTIAL, out.verdict)
        val summary = out.summary()
        assertTrue(summary, summary.contains("共 3 台") && summary.contains("成功 1") &&
            summary.contains("部分完成 1") && summary.contains("离线跳过 1"))
    }
}
