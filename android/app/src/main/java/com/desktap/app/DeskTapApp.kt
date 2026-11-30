package com.desktap.app

import android.app.Application
import com.desktap.app.control.ControlCenter
import com.desktap.app.core.discovery.PcDiscovery
import com.desktap.app.core.store.DeviceRepository
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

class DeskTapApp : Application() {

    lateinit var repo: DeviceRepository
        private set
    lateinit var control: ControlCenter
        private set
    lateinit var discovery: PcDiscovery
        private set

    override fun onCreate() {
        super.onCreate()
        repo = DeviceRepository(this)
        control = ControlCenter(repo)
        discovery = PcDiscovery(this)
        app = this

        kotlinx.coroutines.CoroutineScope(Dispatchers.IO).launch {
            repo.load()
            control.bindRepository()
            // 冷启动即探测在线状态（一次快速请求，避免 UI 空态）
            control.refresh()
        }
    }

    companion object {
        private var app: DeskTapApp? = null
        fun instance(): DeskTapApp = app
            ?: throw IllegalStateException("DeskTapApp 未初始化")
    }
}
