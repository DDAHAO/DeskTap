package com.desktap.app.core.discovery

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import com.desktap.app.core.net.PcAddress
import kotlinx.coroutines.channels.awaitClose
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.callbackFlow
import kotlinx.coroutines.launch

/** 局域网发现的 DeskTap PC */
data class DiscoveredPc(
    val serviceName: String,
    val host: String,
    val port: Int,
    val fingerprint: String? = null,
    val machineId: String? = null,
    val machineName: String? = null,
) {
    /** 展示名：优先电脑端上报的名称（可能是用户自定义设备名），其次服务名 */
    val name: String get() = machineName?.takeIf { it.isNotBlank() } ?: serviceName
}

/**
 * mDNS 设备发现（NsdManager，服务类型 _desktap._tcp）。
 * 发现流程按需启动、自动停止；只读，无状态残留。
 *
 * V1.1.0 多电脑：同一批发现结果按 machineId 累积到 [found]，
 * 一次 4 秒窗口可以发现多台电脑；不做常驻轮询（避免设备增多时的电量与线程开销）。
 */
class PcDiscovery(context: Context) {

    private val nsd = context.getSystemService(Context.NSD_SERVICE) as NsdManager
    private val scope = kotlinx.coroutines.CoroutineScope(
        kotlinx.coroutines.SupervisorJob() + kotlinx.coroutines.Dispatchers.IO,
    )

    private val _found = kotlinx.coroutines.flow.MutableStateFlow<List<DiscoveredPc>>(emptyList())
    val found: kotlinx.coroutines.flow.StateFlow<List<DiscoveredPc>> = _found

    private val discovering = java.util.concurrent.atomic.AtomicBoolean(false)

    /** 是否正在发现（UI 据此显示进度，避免重复启动） */
    private val _busy = kotlinx.coroutines.flow.MutableStateFlow(false)
    val busy: kotlinx.coroutines.flow.StateFlow<Boolean> = _busy

    /**
     * 启动一次有限窗口（默认 4s）的发现，结果累积进 [found]。
     * 重复调用在上一轮结束前被忽略（防线程/监听器堆积）。
     */
    fun refresh(windowMs: Long = 4000) {
        if (!discovering.compareAndSet(false, true)) return
        _busy.value = true
        scope.launch {
            try {
                discoverOnce(windowMs).collect { d ->
                    val others = _found.value.filterNot {
                        it.serviceName == d.serviceName || (it.machineId != null && it.machineId == d.machineId)
                    }
                    _found.value = (others + d).sortedBy { it.name }
                }
            } finally {
                _busy.value = false
                discovering.set(false)
            }
        }
    }

    /** 某台电脑被删除/配对后可清理其发现缓存条目 */
    fun forget(machineId: String?) {
        if (machineId == null) return
        _found.value = _found.value.filterNot { it.machineId == machineId }
    }

    /** 启动一次发现（约 3 秒窗口），返回实时结果流；Flow 收集结束即停止发现。 */
    fun discoverOnce(windowMs: Long = 4000): Flow<DiscoveredPc> = callbackFlow {
        val resolveListener = object : NsdManager.ResolveListener {
            override fun onResolveFailed(info: NsdServiceInfo, errorCode: Int) {}
            override fun onServiceResolved(info: NsdServiceInfo) {
                val host = info.host?.hostAddress ?: return
                if (!PcAddress.isValidHost(host)) return
                val attrs = info.attributes
                fun attr(key: String): String? = attrs[key]?.toString(Charsets.UTF_8)
                trySend(
                    DiscoveredPc(
                        serviceName = info.serviceName,
                        host = host,
                        port = info.port,
                        fingerprint = attr("fp"),
                        machineId = attr("id"),
                        machineName = attr("name"),
                    ),
                )
            }
        }

        fun resolve(info: NsdServiceInfo) {
            try {
                @Suppress("DEPRECATION")
                nsd.resolveService(info, resolveListener)
            } catch (_: Exception) {
            }
        }

        val listener = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(regType: String) {}
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {
                close()
            }

            override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                val name = serviceInfo.serviceName ?: return
                val type = serviceInfo.serviceType ?: ""
                if (!name.contains("DeskTap", ignoreCase = true) &&
                    !type.contains("desktap", ignoreCase = true)
                ) return
                resolve(serviceInfo)
            }

            override fun onServiceLost(serviceInfo: NsdServiceInfo) {}

            override fun onDiscoveryStopped(serviceType: String) {}
            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {}
        }

        try {
            nsd.discoverServices("_desktap._tcp.", NsdManager.PROTOCOL_DNS_SD, listener)
        } catch (e: Exception) {
            close(e)
        }

        awaitClose {
            try {
                nsd.stopServiceDiscovery(listener)
            } catch (_: Exception) {
            }
        }
    }
}
