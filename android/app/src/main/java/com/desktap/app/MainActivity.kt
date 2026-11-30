package com.desktap.app

import android.content.Intent
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import com.desktap.app.core.protocol.PairQr
import com.desktap.app.ui.DeskTapNav
import com.desktap.app.ui.theme.DeskTapTheme

class MainActivity : ComponentActivity() {

    private var pendingQr by mutableStateOf<PairQr?>(null)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        handleIntent(intent)

        setContent {
            val app = application as DeskTapApp
            val themeMode by app.repo.themeMode.collectAsState()
            DeskTapTheme(themeMode) {
                DeskTapNav(
                    app = app,
                    pendingQr = pendingQr,
                    onQrConsumed = { pendingQr = null },
                )
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleIntent(intent)
    }

    override fun onResume() {
        super.onResume()
        // 回到前台即刷新在线状态（P1-04：无需重启 APP 即可恢复在线显示）
        (application as? DeskTapApp)?.control?.refresh()
    }

    /** 支持 desktap://pair?v=1&... 深链（扫码器扫出后用浏览器/相机打开的场景） */
    private fun handleIntent(intent: Intent?) {
        val text = intent?.dataString ?: intent?.getStringExtra("desktap_qr") ?: return
        val qr = PairQr.parse(text) ?: return
        pendingQr = qr
    }
}
