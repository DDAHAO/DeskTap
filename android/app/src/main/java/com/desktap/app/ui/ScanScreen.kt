package com.desktap.app.ui

import android.Manifest
import android.content.pm.PackageManager
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.ImageProxy
import androidx.camera.core.Preview
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.camera.view.PreviewView
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Close
import androidx.compose.material.icons.outlined.QrCodeScanner
import androidx.compose.material.icons.outlined.WarningAmber
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalLifecycleOwner
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.content.ContextCompat
import com.desktap.app.DeskTapApp
import com.desktap.app.core.protocol.PairQr
import com.desktap.app.ui.design.PrimaryButton
import com.desktap.app.ui.design.QuietButton
import com.desktap.app.ui.design.StatusPill
import com.desktap.app.ui.design.Tone
import com.desktap.app.ui.theme.DeskTapTheme
import com.desktap.app.ui.theme.MonoStyle
import com.desktap.app.ui.theme.Radius
import com.desktap.app.ui.theme.Space
import java.util.concurrent.Executors
import kotlinx.coroutines.launch

/**
 * 扫码配对：CameraX 实时预览 + ZXing 本地解码（无网络依赖）。
 * 识别到 desktap://pair 后弹出确认卡，核对指纹后完成配对。
 */
@Composable
fun ScanScreen(
    app: DeskTapApp,
    pendingQr: PairQr?,
    onQrConsumed: () -> Unit,
    onBack: () -> Unit,
) {
    val context = LocalContext.current
    var hasPermission by remember {
        mutableStateOf(
            ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) ==
                PackageManager.PERMISSION_GRANTED,
        )
    }
    val permissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission(),
    ) { granted -> hasPermission = granted }

    var detected by remember { mutableStateOf<PairQr?>(null) }
    var error by remember { mutableStateOf<String?>(null) }
    var pairing by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    val c = DeskTapTheme.colors

    LaunchedEffect(pendingQr) {
        if (pendingQr != null) {
            detected = pendingQr
            onQrConsumed()
        }
    }

    Box(Modifier.fillMaxSize().background(Color.Black)) {
        if (hasPermission) {
            CameraPreviewWithScan { text ->
                if (detected == null) {
                    PairQr.parse(text)?.let { detected = it }
                }
            }
        } else {
            Column(
                modifier = Modifier.fillMaxSize().padding(Space.xl),
                verticalArrangement = Arrangement.Center,
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                Icon(
                    Icons.Outlined.QrCodeScanner,
                    contentDescription = null,
                    tint = Color.White.copy(alpha = 0.9f),
                    modifier = Modifier.size(44.dp),
                )
                Spacer(Modifier.height(Space.md))
                Text("需要相机权限来扫描配对二维码", color = Color.White, style = MaterialTheme.typography.titleMedium)
                Spacer(Modifier.height(Space.xxs))
                Text(
                    "也可返回使用「手动输入 IP」",
                    color = Color.White.copy(alpha = 0.65f),
                    style = MaterialTheme.typography.bodySmall,
                )
                Spacer(Modifier.height(Space.md))
                PrimaryButton(
                    "授权相机",
                    modifier = Modifier.width(200.dp),
                    onClick = { permissionLauncher.launch(Manifest.permission.CAMERA) },
                )
            }
        }

        // 顶部与底部的暗色渐变，让取景框与信息卡更清晰
        Box(
            Modifier.fillMaxSize().background(
                Brush.verticalGradient(
                    listOf(
                        Color.Black.copy(alpha = 0.55f),
                        Color.Transparent,
                        Color.Black.copy(alpha = 0.35f),
                    ),
                ),
            ),
        )

        // 顶部栏
        Row(
            Modifier.fillMaxWidth().statusBarsPadding().padding(horizontal = Space.md, vertical = Space.xs),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Box(
                Modifier.size(44.dp).background(Color.Black.copy(alpha = 0.25f), RoundedCornerShape(14.dp)),
                contentAlignment = Alignment.Center,
            ) {
                androidx.compose.material3.IconButton(
                    onClick = onBack,
                    modifier = Modifier.testTag("scan-close"),
                ) {
                    Icon(Icons.Outlined.Close, contentDescription = "关闭扫码", tint = Color.White)
                }
            }
            Spacer(Modifier.width(Space.sm))
            Column {
                Text("扫描电脑二维码", color = Color.White, style = MaterialTheme.typography.titleMedium)
                Text(
                    "电脑托盘 → 配对新设备",
                    color = Color.White.copy(alpha = 0.65f),
                    style = MaterialTheme.typography.labelSmall,
                )
            }
        }

        // 取景框只在相机可用且尚未识别时显示；无权限时让权限说明保持干净
        if (hasPermission && detected == null) {
            Column(
                modifier = Modifier.align(Alignment.Center),
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                ScanFrame()
            }
        }

        // 底部信息卡
        Box(
            Modifier
                .align(Alignment.BottomCenter)
                .fillMaxWidth()
                .navigationBarsPadding(),
        ) {
            Column(
                Modifier
                    .fillMaxWidth()
                    .background(c.surface, RoundedCornerShape(topStart = 28.dp, topEnd = 28.dp))
                    .padding(horizontal = Space.lg, vertical = Space.lg),
            ) {
                AnimatedContent(
                    targetState = detected,
                    transitionSpec = {
                        (fadeIn(tween(220)) + slideInVertically(tween(240)) { it / 3 })
                            .togetherWith(fadeOut(tween(140)) + slideOutVertically(tween(160)) { it / 3 })
                    },
                    label = "scan-result",
                ) { qr ->
                    if (qr == null) {
                        Text(
                            "5 分钟内有效，仅可使用一次",
                            style = MaterialTheme.typography.bodySmall,
                            color = c.textSecondary,
                        )
                    } else {
                        Column {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                StatusPill("发现电脑", Tone.SUCCESS)
                                Spacer(Modifier.weight(1f))
                                Text(
                                    "请在电脑端核对指纹",
                                    style = MaterialTheme.typography.labelSmall,
                                    color = c.textTertiary,
                                )
                            }
                            Spacer(Modifier.height(Space.xs))
                            Text(
                                qr.machineName,
                                style = MaterialTheme.typography.titleLarge,
                                color = c.textPrimary,
                            )
                            Text(
                                "${qr.host}:${qr.port}",
                                style = MaterialTheme.typography.bodySmall,
                                color = c.textSecondary,
                            )
                            Spacer(Modifier.height(Space.xs))
                            Box(
                                Modifier.fillMaxWidth()
                                    .background(c.surfaceSunken, RoundedCornerShape(Radius.control))
                                    .padding(Space.sm),
                            ) {
                                Column {
                                    Text(
                                        "证书指纹（SHA-256）",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = c.textTertiary,
                                    )
                                    Spacer(Modifier.height(2.dp))
                                    Text(
                                        qr.fingerprint.chunked(32).joinToString("\n"),
                                        style = MonoStyle,
                                        color = c.textPrimary,
                                    )
                                }
                            }
                            if (error != null) {
                                Spacer(Modifier.height(Space.xs))
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Icon(
                                        Icons.Outlined.WarningAmber,
                                        contentDescription = null,
                                        tint = c.error,
                                        modifier = Modifier.size(16.dp),
                                    )
                                    Spacer(Modifier.width(6.dp))
                                    Text(error!!, style = MaterialTheme.typography.bodySmall, color = c.error)
                                }
                            }
                            Spacer(Modifier.height(Space.md))
                            PrimaryButton(
                                if (pairing) "配对中…" else "确认配对",
                                modifier = Modifier.fillMaxWidth(),
                                enabled = !pairing,
                                testTag = "scan-confirm",
                                onClick = {
                                    pairing = true
                                    error = null
                                    scope.launch {
                                        val result = app.control.completePairingByQr(
                                            qr,
                                            android.os.Build.MODEL.ifBlank { "我的手机" },
                                        )
                                        pairing = false
                                        result
                                            .onSuccess {
                                                error = null
                                                onBack()
                                            }
                                            .onFailure { error = "配对失败：".plus(it.message ?: "未知错误") }
                                    }
                                },
                            )
                            if (pairing) {
                                Spacer(Modifier.height(Space.xs))
                                Row(
                                    Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.Center,
                                    verticalAlignment = Alignment.CenterVertically,
                                ) {
                                    CircularProgressIndicator(
                                        modifier = Modifier.size(14.dp),
                                        strokeWidth = 2.dp,
                                        color = c.textTertiary,
                                    )
                                    Spacer(Modifier.width(6.dp))
                                    Text(
                                        "等待电脑端允许配对",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = c.textTertiary,
                                    )
                                }
                            }
                            Spacer(Modifier.height(Space.xs))
                            QuietButton("重新扫描", color = c.textSecondary) {
                                detected = null
                                error = null
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun ScanFrame(modifier: Modifier = Modifier) {
    Canvas(modifier = modifier.size(248.dp)) {
        val len = 34.dp.toPx()
        val stroke = 3.dp.toPx()
        val r = 26.dp.toPx()
        val w = size.width
        val h = size.height
        // 四角圆角括号
        val p = androidx.compose.ui.graphics.Path()
        p.moveTo(0f, r); p.lineTo(0f, r * 0.2f); p.quadraticBezierTo(0f, 0f, r * 0.2f, 0f); p.lineTo(len, 0f)
        p.moveTo(w - len, 0f); p.lineTo(w - r * 0.2f, 0f); p.quadraticBezierTo(w, 0f, w, r * 0.2f); p.lineTo(w, r)
        p.moveTo(w, h - r); p.lineTo(w, h - r * 0.2f); p.quadraticBezierTo(w, h, w - r * 0.2f, h); p.lineTo(w - len, h)
        p.moveTo(len, h); p.lineTo(r * 0.2f, h); p.quadraticBezierTo(0f, h, 0f, h - r * 0.2f); p.lineTo(0f, h - r)
        drawPath(
            p,
            Color.White,
            style = androidx.compose.ui.graphics.drawscope.Stroke(
                width = stroke,
                cap = StrokeCap.Round,
                join = androidx.compose.ui.graphics.StrokeJoin.Round,
            ),
        )
    }
}

@Composable
private fun CameraPreviewWithScan(onQr: (String) -> Unit) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val executor = remember { Executors.newSingleThreadExecutor() }

    DisposableEffect(Unit) {
        onDispose { executor.shutdown() }
    }

    AndroidView(
        factory = { ctx ->
            val previewView = PreviewView(ctx)
            val providerFuture = ProcessCameraProvider.getInstance(ctx)
            providerFuture.addListener({
                try {
                    val provider = providerFuture.get()
                    val preview = Preview.Builder().build().also {
                        it.surfaceProvider = previewView.surfaceProvider
                    }
                    val analysis = ImageAnalysis.Builder()
                        .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
                        .build()
                    analysis.setAnalyzer(executor) { proxy ->
                        decodeQr(proxy)?.let(onQr)
                    }
                    provider.unbindAll()
                    provider.bindToLifecycle(
                        lifecycleOwner,
                        CameraSelector.DEFAULT_BACK_CAMERA,
                        preview,
                        analysis,
                    )
                } catch (_: Exception) {
                    // 相机不可用：保持黑屏，用户可改用手动连接
                }
            }, ContextCompat.getMainExecutor(ctx))
            previewView
        },
        modifier = Modifier.fillMaxSize(),
    )
}

/** YUV → ZXing 解码（仅亮度平面，足够 QR 使用） */
private fun decodeQr(proxy: ImageProxy): String? {
    return try {
        val plane = proxy.planes[0]
        val buffer = plane.buffer
        val bytes = ByteArray(buffer.remaining())
        buffer.get(bytes)
        val source = com.google.zxing.PlanarYUVLuminanceSource(
            bytes, plane.rowStride, proxy.height,
            0, 0, proxy.width.coerceAtMost(plane.rowStride), proxy.height, false,
        )
        val bitmap = com.google.zxing.BinaryBitmap(
            com.google.zxing.common.HybridBinarizer(source),
        )
        val result = com.google.zxing.qrcode.QRCodeReader().decode(bitmap)
        result.text
    } catch (_: Exception) {
        null
    } finally {
        proxy.close()
    }
}
