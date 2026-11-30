package com.desktap.app.ui.theme

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.Typography
import androidx.compose.material3.ColorScheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.Immutable
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

/**
 * DeskTap 设计系统（V1.1.0 RC2）。
 *
 * 原则：
 *  - 语义化颜色，不在页面里散落十六进制值；
 *  - 品牌强调色只用于选中/主操作/关键状态，不做装饰性铺色；
 *  - 浅色是柔和白灰，深色是分层石墨灰；成功/警告/失败同时用图标与文字表达，不只靠颜色；
 *  - 不使用动态取色：品牌识别与跨设备一致性优先于壁纸取色。
 */

@Immutable
data class DeskTapColors(
    val isDark: Boolean,
    val background: Color,
    val surface: Color,
    val surfaceElevated: Color,
    val surfaceSunken: Color,
    val textPrimary: Color,
    val textSecondary: Color,
    val textTertiary: Color,
    val accent: Color,
    val accentSoft: Color,
    val onAccent: Color,
    val separator: Color,
    val hairline: Color,
    val success: Color,
    val successSoft: Color,
    val warning: Color,
    val warningSoft: Color,
    val error: Color,
    val errorSoft: Color,
    val disabled: Color,
    val scrim: Color,
)

private val LightColors = DeskTapColors(
    isDark = false,
    background = Color(0xFFF2F3F5),
    surface = Color(0xFFFFFFFF),
    surfaceElevated = Color(0xFFFFFFFF),
    surfaceSunken = Color(0xFFEAECEF),
    textPrimary = Color(0xFF14161A),
    textSecondary = Color(0xFF5C6370),
    textTertiary = Color(0xFF6B7280),
    accent = Color(0xFF2C5FD8),
    accentSoft = Color(0xFFE8EEFC),
    onAccent = Color(0xFFFFFFFF),
    separator = Color(0xFFE3E6EA),
    hairline = Color(0xFFD9DDE3),
    success = Color(0xFF1F9D63),
    successSoft = Color(0xFFE6F5EC),
    warning = Color(0xFFB26A0F),
    warningSoft = Color(0xFFFDF1DF),
    error = Color(0xFFCF3B3B),
    errorSoft = Color(0xFFFBEAEA),
    disabled = Color(0xFFB7BDC7),
    scrim = Color(0x66000000),
)

private val DarkColors = DeskTapColors(
    isDark = true,
    background = Color(0xFF0E1013),
    surface = Color(0xFF17191E),
    surfaceElevated = Color(0xFF1E2127),
    surfaceSunken = Color(0xFF121418),
    textPrimary = Color(0xFFF0F2F5),
    textSecondary = Color(0xFFA6ADBA),
    textTertiary = Color(0xFF8A93A3),
    accent = Color(0xFF8FB0FF),
    accentSoft = Color(0xFF1B2740),
    onAccent = Color(0xFF0A1B3D),
    separator = Color(0xFF262A31),
    hairline = Color(0xFF30353D),
    success = Color(0xFF4BC08A),
    successSoft = Color(0xFF14261D),
    warning = Color(0xFFE0A64A),
    warningSoft = Color(0xFF2A2115),
    error = Color(0xFFF0756B),
    errorSoft = Color(0xFF2C1817),
    disabled = Color(0xFF5B626D),
    scrim = Color(0x99000000),
)

val LocalDeskTapColors = staticCompositionLocalOf { LightColors }

/** 间距刻度（4 的倍数），页面统一从这里取值。 */
object Space {
    val xxs = 4.dp
    val xs = 8.dp
    val sm = 12.dp
    val md = 16.dp
    val lg = 20.dp
    val xl = 24.dp
    val xxl = 32.dp
    val xxxl = 40.dp
}

/** 圆角层级：控件 < 卡片 < 容器，避免所有元素同一个大圆角。 */
object Radius {
    val control = 12.dp
    val card = 18.dp
    val panel = 24.dp
    val pill = 999.dp
}

private val Sans = FontFamily.Default

private val DeskTapTypography = Typography(
    displaySmall = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.SemiBold,
        fontSize = 32.sp, lineHeight = 38.sp, letterSpacing = (-0.5).sp,
    ),
    headlineMedium = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.SemiBold,
        fontSize = 26.sp, lineHeight = 32.sp, letterSpacing = (-0.3).sp,
    ),
    headlineSmall = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.SemiBold,
        fontSize = 22.sp, lineHeight = 28.sp, letterSpacing = (-0.2).sp,
    ),
    titleLarge = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.SemiBold,
        fontSize = 19.sp, lineHeight = 25.sp,
    ),
    titleMedium = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.SemiBold,
        fontSize = 16.sp, lineHeight = 22.sp,
    ),
    titleSmall = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.SemiBold,
        fontSize = 14.sp, lineHeight = 20.sp,
    ),
    bodyLarge = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.Normal,
        fontSize = 15.sp, lineHeight = 23.sp,
    ),
    bodyMedium = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.Normal,
        fontSize = 13.sp, lineHeight = 20.sp,
    ),
    bodySmall = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.Normal,
        fontSize = 12.sp, lineHeight = 17.sp,
    ),
    labelLarge = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.Medium,
        fontSize = 14.sp, lineHeight = 18.sp,
    ),
    labelMedium = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.Medium,
        fontSize = 12.sp, lineHeight = 16.sp,
    ),
    labelSmall = TextStyle(
        fontFamily = Sans, fontWeight = FontWeight.Medium,
        fontSize = 11.sp, lineHeight = 15.sp, letterSpacing = 0.2.sp,
    ),
)

val MonoStyle = TextStyle(
    fontFamily = FontFamily.Monospace, fontSize = 12.sp, lineHeight = 18.sp,
)

private val DeskTapShapes = Shapes(
    extraSmall = androidx.compose.foundation.shape.RoundedCornerShape(8.dp),
    small = androidx.compose.foundation.shape.RoundedCornerShape(12.dp),
    medium = androidx.compose.foundation.shape.RoundedCornerShape(16.dp),
    large = androidx.compose.foundation.shape.RoundedCornerShape(20.dp),
    extraLarge = androidx.compose.foundation.shape.RoundedCornerShape(24.dp),
)

private fun materialScheme(c: DeskTapColors): ColorScheme {
    val base = if (c.isDark) darkColorScheme() else lightColorScheme()
    return base.copy(
        primary = c.accent,
        onPrimary = c.onAccent,
        primaryContainer = c.accentSoft,
        onPrimaryContainer = c.accent,
        secondary = c.textSecondary,
        onSecondary = c.onAccent,
        secondaryContainer = c.surfaceSunken,
        onSecondaryContainer = c.textPrimary,
        background = c.background,
        onBackground = c.textPrimary,
        surface = c.surface,
        onSurface = c.textPrimary,
        surfaceVariant = c.surfaceSunken,
        onSurfaceVariant = c.textSecondary,
        surfaceContainer = c.surface,
        surfaceContainerHigh = c.surfaceElevated,
        surfaceContainerLow = c.background,
        outline = c.hairline,
        outlineVariant = c.separator,
        error = c.error,
        onError = Color.White,
        errorContainer = c.errorSoft,
        onErrorContainer = c.error,
        scrim = c.scrim,
    )
}

/** 主题模式：system / light / dark */
@Composable
fun DeskTapTheme(themeMode: String = "system", content: @Composable () -> Unit) {
    val darkTheme = when (themeMode) {
        "light" -> false
        "dark" -> true
        else -> isSystemInDarkTheme()
    }
    val colors = if (darkTheme) DarkColors else LightColors
    androidx.compose.runtime.CompositionLocalProvider(LocalDeskTapColors provides colors) {
        MaterialTheme(
            colorScheme = materialScheme(colors),
            typography = DeskTapTypography,
            shapes = DeskTapShapes,
            content = content,
        )
    }
}

/** 页面代码统一从这里取设计令牌。 */
object DeskTapTheme {
    val colors: DeskTapColors
        @Composable get() = LocalDeskTapColors.current

    val typography: Typography
        @Composable get() = MaterialTheme.typography
}
