package com.desktap.app.ui.design

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.RowScope
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.outlined.CheckCircle
import androidx.compose.material.icons.outlined.ErrorOutline
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material.icons.outlined.WarningAmber
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.ripple
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.desktap.app.control.Feedback
import com.desktap.app.ui.theme.DeskTapTheme
import com.desktap.app.ui.theme.MonoStyle
import com.desktap.app.ui.theme.Radius
import com.desktap.app.ui.theme.Space

// ============ 品牌 ============

/**
 * 品牌标记：显示器轮廓 + 触点与涟漪。
 * 与 Android 自适应图标、Windows 应用/托盘图标共用同一几何语言。
 */
@Composable
fun BrandMark(
    size: Dp = 28.dp,
    tint: Color? = null,
    modifier: Modifier = Modifier,
) {
    val c = tint ?: DeskTapTheme.colors.accent
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val s = w / 24f
        val stroke = Stroke(width = 1.9f * s, cap = StrokeCap.Round)
        // 显示器外框
        drawRoundRect(
            color = c,
            topLeft = androidx.compose.ui.geometry.Offset(3f * s, 4f * s),
            size = androidx.compose.ui.geometry.Size(18f * s, 12.4f * s),
            cornerRadius = androidx.compose.ui.geometry.CornerRadius(3.4f * s, 3.4f * s),
            style = stroke,
        )
        // 支架
        drawLine(
            color = c,
            start = androidx.compose.ui.geometry.Offset(12f * s, 16.4f * s),
            end = androidx.compose.ui.geometry.Offset(12f * s, 19.2f * s),
            strokeWidth = 1.9f * s,
            cap = StrokeCap.Round,
        )
        drawLine(
            color = c,
            start = androidx.compose.ui.geometry.Offset(8.4f * s, 20.2f * s),
            end = androidx.compose.ui.geometry.Offset(15.6f * s, 20.2f * s),
            strokeWidth = 1.9f * s,
            cap = StrokeCap.Round,
        )
        // 触点（偏置，涟漪只向右下张开，避免被误读为摄像头镜头）
        drawCircle(c, radius = 1.45f * s, center = androidx.compose.ui.geometry.Offset(10f * s, 10.4f * s))
        drawArc(
            color = c.copy(alpha = 0.55f),
            startAngle = -28f,
            sweepAngle = 86f,
            useCenter = false,
            topLeft = androidx.compose.ui.geometry.Offset(10f * s - 3.6f * s, 10.4f * s - 3.6f * s),
            size = androidx.compose.ui.geometry.Size(7.2f * s, 7.2f * s),
            style = Stroke(width = 1.5f * s, cap = StrokeCap.Round),
        )
        drawArc(
            color = c.copy(alpha = 0.32f),
            startAngle = -28f,
            sweepAngle = 86f,
            useCenter = false,
            topLeft = androidx.compose.ui.geometry.Offset(10f * s - 5.8f * s, 10.4f * s - 5.8f * s),
            size = androidx.compose.ui.geometry.Size(11.6f * s, 11.6f * s),
            style = Stroke(width = 1.3f * s, cap = StrokeCap.Round),
        )
    }
}

@Composable
fun BrandLockup(
    title: String = "DeskTap",
    subtitle: String? = null,
    modifier: Modifier = Modifier,
) {
    Row(modifier = modifier, verticalAlignment = Alignment.CenterVertically) {
        BrandMark(size = 26.dp)
        Spacer(Modifier.width(Space.sm))
        Column {
            Text(
                title,
                style = MaterialTheme.typography.titleLarge,
                color = DeskTapTheme.colors.textPrimary,
            )
            if (subtitle != null) {
                Text(
                    subtitle,
                    style = MaterialTheme.typography.labelSmall,
                    color = DeskTapTheme.colors.textTertiary,
                )
            }
        }
    }
}

// ============ 页面骨架 ============

/** 大标题页头：所有一级页面共用，建立统一的信息起点。 */
@Composable
fun PageHeader(
    title: String,
    subtitle: String? = null,
    modifier: Modifier = Modifier,
    actions: @Composable RowScope.() -> Unit = {},
) {
    Row(
        modifier = modifier
            .fillMaxWidth()
            .padding(horizontal = Space.lg, vertical = Space.md),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(Modifier.weight(1f)) {
            Text(
                title,
                style = MaterialTheme.typography.headlineSmall,
                color = DeskTapTheme.colors.textPrimary,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            if (subtitle != null) {
                Spacer(Modifier.height(2.dp))
                Text(
                    subtitle,
                    style = MaterialTheme.typography.bodySmall,
                    color = DeskTapTheme.colors.textSecondary,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                )
            }
        }
        actions()
    }
}

@Composable
fun SectionLabel(
    text: String,
    modifier: Modifier = Modifier,
    trailing: @Composable (() -> Unit)? = null,
) {
    Row(
        modifier = modifier
            .fillMaxWidth()
            .padding(start = Space.lg, end = Space.lg, top = Space.lg, bottom = Space.xs),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(
            text,
            style = MaterialTheme.typography.labelMedium,
            color = DeskTapTheme.colors.textTertiary,
            modifier = Modifier.weight(1f),
        )
        trailing?.invoke()
    }
}

/** 卡片容器：浅色用极轻阴影，深色用细描边，不用重投影。 */
@Composable
fun DeskCard(
    modifier: Modifier = Modifier,
    elevated: Boolean = false,
    shape: RoundedCornerShape = RoundedCornerShape(Radius.card),
    content: @Composable ColumnScope.() -> Unit,
) {
    val c = DeskTapTheme.colors
    val base = if (elevated) c.surfaceElevated else c.surface
    Column(
        modifier = modifier
            .fillMaxWidth()
            .then(
                if (elevated && !c.isDark) {
                    Modifier.androidxShadow()
                } else {
                    Modifier
                },
            )
            .clip(shape)
            .background(base)
            .border(1.dp, if (c.isDark) c.separator else c.separator.copy(alpha = 0.75f), shape),
        content = content,
    )
}

@Composable
private fun Modifier.androidxShadow(): Modifier =
    this.then(
        Modifier.graphicsLayer {
            shadowElevation = 3.dp.toPx()
            shape = RoundedCornerShape(Radius.card)
            clip = false
            ambientShadowColor = Color(0x14000000)
            spotShadowColor = Color(0x14000000)
        },
    )

// ============ 按钮 ============

@Composable
private fun pressScale(source: MutableInteractionSource): Float {
    val pressed by source.collectIsPressedAsState()
    val scale by animateFloatAsState(
        targetValue = if (pressed) 0.975f else 1f,
        animationSpec = tween(durationMillis = 90),
        label = "press-scale",
    )
    return scale
}

@Composable
fun PrimaryButton(
    text: String,
    modifier: Modifier = Modifier,
    icon: ImageVector? = null,
    enabled: Boolean = true,
    testTag: String? = null,
    onClick: () -> Unit,
) {
    val c = DeskTapTheme.colors
    val source = remember { MutableInteractionSource() }
    val scale = pressScale(source)
    Surface(
        color = if (enabled) c.accent else c.disabled.copy(alpha = 0.35f),
        contentColor = c.onAccent,
        shape = RoundedCornerShape(Radius.control),
        modifier = modifier
            .height(50.dp)
            .graphicsLayer { scaleX = scale; scaleY = scale }
            .then(if (testTag != null) Modifier.testTag(testTag) else Modifier)
            .clickable(
                interactionSource = source,
                indication = ripple(bounded = true, color = c.onAccent),
                enabled = enabled,
                role = Role.Button,
                onClick = onClick,
            ),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = Space.md),
            horizontalArrangement = Arrangement.Center,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            if (icon != null) {
                Icon(icon, contentDescription = null, modifier = Modifier.size(18.dp))
                Spacer(Modifier.width(Space.xs))
            }
            Text(text, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold)
        }
    }
}

@Composable
fun SecondaryButton(
    text: String,
    modifier: Modifier = Modifier,
    icon: ImageVector? = null,
    enabled: Boolean = true,
    testTag: String? = null,
    onClick: () -> Unit,
) {
    val c = DeskTapTheme.colors
    val source = remember { MutableInteractionSource() }
    val scale = pressScale(source)
    Surface(
        color = if (enabled) c.surfaceSunken else c.surfaceSunken.copy(alpha = 0.5f),
        contentColor = if (enabled) c.textPrimary else c.textTertiary,
        shape = RoundedCornerShape(Radius.control),
        modifier = modifier
            .height(50.dp)
            .graphicsLayer { scaleX = scale; scaleY = scale }
            .then(if (testTag != null) Modifier.testTag(testTag) else Modifier)
            .clickable(
                interactionSource = source,
                indication = ripple(bounded = true),
                enabled = enabled,
                role = Role.Button,
                onClick = onClick,
            ),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = Space.md),
            horizontalArrangement = Arrangement.Center,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            if (icon != null) {
                Icon(icon, contentDescription = null, modifier = Modifier.size(18.dp))
                Spacer(Modifier.width(Space.xs))
            }
            Text(text, style = MaterialTheme.typography.labelLarge)
        }
    }
}

@Composable
fun QuietButton(
    text: String,
    modifier: Modifier = Modifier,
    color: Color? = null,
    testTag: String? = null,
    onClick: () -> Unit,
) {
    val c = DeskTapTheme.colors
    val source = remember { MutableInteractionSource() }
    Surface(
        color = Color.Transparent,
        contentColor = color ?: c.accent,
        shape = RoundedCornerShape(Radius.control),
        modifier = modifier
            .heightIn(min = 40.dp)
            .then(if (testTag != null) Modifier.testTag(testTag) else Modifier)
            .clickable(
                interactionSource = source,
                indication = ripple(bounded = true),
                role = Role.Button,
                onClick = onClick,
            ),
    ) {
        Box(Modifier.padding(horizontal = Space.sm, vertical = Space.xs), contentAlignment = Alignment.Center) {
            Text(text, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.Medium)
        }
    }
}

@Composable
fun IconAction(
    icon: ImageVector,
    description: String,
    modifier: Modifier = Modifier,
    tint: Color? = null,
    testTag: String? = null,
    onClick: () -> Unit,
) {
    val c = DeskTapTheme.colors
    val source = remember { MutableInteractionSource() }
    Box(
        modifier = modifier
            .size(44.dp)
            .clip(CircleShape)
            .clickable(interactionSource = source, indication = ripple(bounded = false), role = Role.Button, onClick = onClick)
            .semantics {
                contentDescription = description
                role = Role.Button
            }
            .then(if (testTag != null) Modifier.testTag(testTag) else Modifier),
        contentAlignment = Alignment.Center,
    ) {
        Icon(icon, contentDescription = null, tint = tint ?: c.textSecondary, modifier = Modifier.size(22.dp))
    }
}

// ============ 状态 ============

enum class Tone { NEUTRAL, ACCENT, SUCCESS, WARNING, ERROR }

@Composable
fun toneColor(tone: Tone): Color = when (tone) {
    Tone.ACCENT -> DeskTapTheme.colors.accent
    Tone.SUCCESS -> DeskTapTheme.colors.success
    Tone.WARNING -> DeskTapTheme.colors.warning
    Tone.ERROR -> DeskTapTheme.colors.error
    Tone.NEUTRAL -> DeskTapTheme.colors.textSecondary
}

@Composable
fun toneSoft(tone: Tone): Color = when (tone) {
    Tone.ACCENT -> DeskTapTheme.colors.accentSoft
    Tone.SUCCESS -> DeskTapTheme.colors.successSoft
    Tone.WARNING -> DeskTapTheme.colors.warningSoft
    Tone.ERROR -> DeskTapTheme.colors.errorSoft
    Tone.NEUTRAL -> DeskTapTheme.colors.surfaceSunken
}

/** 状态胶囊：圆点/图标 + 文字，保证不只靠颜色传达状态。 */
@Composable
fun StatusPill(
    text: String,
    tone: Tone,
    modifier: Modifier = Modifier,
    showDot: Boolean = true,
) {
    val c = DeskTapTheme.colors
    Row(
        modifier = modifier
            .clip(RoundedCornerShape(Radius.pill))
            .background(toneSoft(tone))
            .padding(horizontal = 10.dp, vertical = 5.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        if (showDot) {
            Box(Modifier.size(6.dp).clip(CircleShape).background(toneColor(tone)))
            Spacer(Modifier.width(6.dp))
        }
        Text(
            text,
            style = MaterialTheme.typography.labelSmall,
            color = if (tone == Tone.NEUTRAL) c.textSecondary else toneColor(tone),
            fontWeight = FontWeight.Medium,
        )
    }
}

// ============ 快捷操作磁贴 ============

@Composable
fun ActionTile(
    icon: ImageVector,
    label: String,
    modifier: Modifier = Modifier,
    hint: String? = null,
    tone: Tone = Tone.NEUTRAL,
    enabled: Boolean = true,
    testTag: String? = null,
    onClick: () -> Unit,
) {
    val c = DeskTapTheme.colors
    val source = remember { MutableInteractionSource() }
    val scale = pressScale(source)
    val container = when {
        !enabled -> c.surfaceSunken.copy(alpha = 0.55f)
        tone == Tone.ACCENT -> c.accentSoft
        tone == Tone.WARNING -> c.warningSoft
        else -> c.surface
    }
    val iconTint = when {
        !enabled -> c.disabled
        tone == Tone.ACCENT -> c.accent
        tone == Tone.WARNING -> c.warning
        else -> c.textPrimary
    }
    Surface(
        color = container,
        shape = RoundedCornerShape(Radius.card),
        modifier = modifier
            .height(88.dp)
            .graphicsLayer { scaleX = scale; scaleY = scale }
            .then(if (testTag != null) Modifier.testTag(testTag) else Modifier)
            .border(
                1.dp,
                if (tone == Tone.ACCENT) Color.Transparent else c.separator.copy(alpha = 0.7f),
                RoundedCornerShape(Radius.card),
            )
            .clickable(
                interactionSource = source,
                indication = ripple(bounded = true),
                enabled = enabled,
                role = Role.Button,
                onClick = onClick,
            ),
    ) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(horizontal = Space.md, vertical = 13.dp),
        ) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Box(
                    modifier = Modifier
                        .size(32.dp)
                        .clip(RoundedCornerShape(10.dp))
                        .background(
                            when {
                                !enabled -> c.surfaceSunken
                                tone == Tone.ACCENT -> c.accent.copy(alpha = 0.14f)
                                tone == Tone.WARNING -> c.warning.copy(alpha = 0.14f)
                                else -> c.surfaceSunken
                            },
                        ),
                    contentAlignment = Alignment.Center,
                ) {
                    Icon(icon, contentDescription = null, tint = iconTint, modifier = Modifier.size(18.dp))
                }
                if (hint != null) {
                    Spacer(Modifier.width(Space.xs))
                    Text(
                        hint,
                        style = MaterialTheme.typography.labelSmall,
                        color = c.textTertiary,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                }
            }
            Spacer(Modifier.weight(1f))
            Text(
                label,
                style = MaterialTheme.typography.titleSmall,
                color = if (enabled) c.textPrimary else c.textTertiary,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
    }
}

// ============ 分段控制器 ============

@Composable
fun SegmentedControl(
    options: List<String>,
    selectedIndex: Int,
    modifier: Modifier = Modifier,
    testTagPrefix: String = "segment",
    onSelect: (Int) -> Unit,
) {
    val c = DeskTapTheme.colors
    Row(
        modifier = modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(Radius.control))
            .background(c.surfaceSunken)
            .padding(3.dp),
        horizontalArrangement = Arrangement.spacedBy(3.dp),
    ) {
        options.forEachIndexed { index, option ->
            val selected = index == selectedIndex
            val source = remember { MutableInteractionSource() }
            Box(
                modifier = Modifier
                    .weight(1f)
                    .height(38.dp)
                    .clip(RoundedCornerShape(10.dp))
                    .background(if (selected) c.surface else Color.Transparent)
                    .then(if (selected && !c.isDark) Modifier.graphicsLayer {
                        shadowElevation = 1.5.dp.toPx()
                        shape = RoundedCornerShape(10.dp)
                        clip = false
                        ambientShadowColor = Color(0x12000000)
                        spotShadowColor = Color(0x12000000)
                    } else Modifier)
                    .testTag("$testTagPrefix-$index")
                    .clickable(
                        interactionSource = source,
                        indication = ripple(bounded = true),
                        role = Role.Tab,
                        onClick = { onSelect(index) },
                    ),
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    option,
                    style = MaterialTheme.typography.labelLarge,
                    color = if (selected) c.textPrimary else c.textSecondary,
                    fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
                    maxLines = 1,
                )
            }
        }
    }
}

// ============ 列表 / 设置项 ============

@Composable
fun SettingRow(
    icon: ImageVector,
    title: String,
    modifier: Modifier = Modifier,
    subtitle: String? = null,
    value: String? = null,
    showChevron: Boolean = false,
    testTag: String? = null,
    onClick: (() -> Unit)? = null,
) {
    val c = DeskTapTheme.colors
    val source = remember { MutableInteractionSource() }
    Row(
        modifier = modifier
            .fillMaxWidth()
            .then(if (testTag != null) Modifier.testTag(testTag) else Modifier)
            .then(
                if (onClick != null) {
                    Modifier.clickable(interactionSource = source, indication = ripple(), role = Role.Button, onClick = onClick)
                } else {
                    Modifier
                },
            )
            .padding(horizontal = Space.md, vertical = 13.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(
            modifier = Modifier
                .size(32.dp)
                .clip(RoundedCornerShape(9.dp))
                .background(c.surfaceSunken),
            contentAlignment = Alignment.Center,
        ) {
            Icon(icon, contentDescription = null, tint = c.textSecondary, modifier = Modifier.size(17.dp))
        }
        Spacer(Modifier.width(Space.sm))
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.bodyLarge, color = c.textPrimary)
            if (subtitle != null) {
                Text(subtitle, style = MaterialTheme.typography.bodySmall, color = c.textSecondary)
            }
        }
        if (value != null) {
            Text(
                value,
                style = MaterialTheme.typography.bodySmall,
                color = c.textTertiary,
                maxLines = 1,
            )
        }
        if (showChevron) {
            Spacer(Modifier.width(Space.xxs))
            Icon(
                Icons.AutoMirrored.Filled.KeyboardArrowRight,
                contentDescription = null,
                tint = c.textTertiary,
                modifier = Modifier.size(18.dp),
            )
        }
    }
}

@Composable
fun InfoRow(label: String, value: String, modifier: Modifier = Modifier, monospace: Boolean = false) {
    Row(
        modifier = modifier.fillMaxWidth().padding(vertical = 4.dp),
        verticalAlignment = Alignment.Top,
    ) {
        Text(
            label,
            style = MaterialTheme.typography.bodySmall,
            color = DeskTapTheme.colors.textTertiary,
            modifier = Modifier.width(88.dp),
        )
        Text(
            value,
            style = if (monospace) MonoStyle else MaterialTheme.typography.bodySmall,
            color = DeskTapTheme.colors.textPrimary,
            modifier = Modifier.weight(1f),
        )
    }
}

@Composable
fun Separator(modifier: Modifier = Modifier) {
    Box(
        modifier
            .fillMaxWidth()
            .height(1.dp)
            .background(DeskTapTheme.colors.separator),
    )
}

// ============ 提示 / 空状态 ============

/** 内联横幅：待恢复、部分失败、离线等需要持续可见的信息。 */
@Composable
fun InlineBanner(
    tone: Tone,
    title: String,
    modifier: Modifier = Modifier,
    message: String? = null,
    actionLabel: String? = null,
    actionEnabled: Boolean = true,
    testTag: String? = null,
    onAction: (() -> Unit)? = null,
    content: @Composable (ColumnScope.() -> Unit)? = null,
) {
    val c = DeskTapTheme.colors
    val icon = when (tone) {
        Tone.WARNING -> Icons.Outlined.WarningAmber
        Tone.ERROR -> Icons.Outlined.ErrorOutline
        Tone.SUCCESS -> Icons.Outlined.CheckCircle
        else -> Icons.Outlined.Info
    }
    Column(
        modifier = modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(Radius.card))
            .background(toneSoft(tone))
            .border(1.dp, toneColor(tone).copy(alpha = 0.18f), RoundedCornerShape(Radius.card))
            .padding(Space.md)
            .then(if (testTag != null) Modifier.testTag(testTag) else Modifier),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Icon(icon, contentDescription = null, tint = toneColor(tone), modifier = Modifier.size(18.dp))
            Spacer(Modifier.width(Space.xs))
            Text(
                title,
                style = MaterialTheme.typography.titleSmall,
                color = if (tone == Tone.NEUTRAL) c.textPrimary else toneColor(tone),
                modifier = Modifier.weight(1f),
            )
            if (actionLabel != null && onAction != null) {
                QuietButton(actionLabel, color = toneColor(tone)) { if (actionEnabled) onAction() }
            }
        }
        if (message != null) {
            Spacer(Modifier.height(4.dp))
            Text(
                message,
                style = MaterialTheme.typography.bodySmall,
                color = c.textSecondary,
                modifier = Modifier.padding(start = 26.dp),
            )
        }
        if (content != null) {
            Spacer(Modifier.height(8.dp))
            Column(Modifier.padding(start = 26.dp), content = content)
        }
    }
}

@Composable
fun EmptyState(
    icon: ImageVector,
    title: String,
    message: String,
    modifier: Modifier = Modifier,
    primaryLabel: String? = null,
    secondaryLabel: String? = null,
    onPrimary: (() -> Unit)? = null,
    onSecondary: (() -> Unit)? = null,
    primaryTag: String? = null,
    secondaryTag: String? = null,
) {
    Column(
        modifier = modifier.fillMaxWidth().padding(horizontal = Space.xl, vertical = Space.xxl),
        horizontalAlignment = Alignment.CenterHorizontally,
    ) {
        Box(
            modifier = Modifier
                .size(56.dp)
                .clip(RoundedCornerShape(18.dp))
                .background(DeskTapTheme.colors.surfaceSunken),
            contentAlignment = Alignment.Center,
        ) {
            Icon(icon, contentDescription = null, tint = DeskTapTheme.colors.textSecondary, modifier = Modifier.size(26.dp))
        }
        Spacer(Modifier.height(Space.md))
        Text(title, style = MaterialTheme.typography.titleLarge, color = DeskTapTheme.colors.textPrimary)
        Spacer(Modifier.height(Space.xs))
        Text(
            message,
            style = MaterialTheme.typography.bodyMedium,
            color = DeskTapTheme.colors.textSecondary,
            textAlign = androidx.compose.ui.text.style.TextAlign.Center,
        )
        if (primaryLabel != null && onPrimary != null) {
            Spacer(Modifier.height(Space.lg))
            PrimaryButton(
                primaryLabel,
                modifier = Modifier.fillMaxWidth(),
                testTag = primaryTag,
                onClick = onPrimary,
            )
        }
        if (secondaryLabel != null && onSecondary != null) {
            Spacer(Modifier.height(Space.xs))
            SecondaryButton(
                secondaryLabel,
                modifier = Modifier.fillMaxWidth(),
                testTag = secondaryTag,
                onClick = onSecondary,
            )
        }
    }
}

@Composable
fun LoadingLine(text: String = "正在读取电脑状态…", modifier: Modifier = Modifier) {
    Row(
        modifier = modifier.fillMaxWidth().padding(Space.lg),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.Center,
    ) {
        CircularProgressIndicator(
            modifier = Modifier.size(16.dp),
            strokeWidth = 2.dp,
            color = DeskTapTheme.colors.textTertiary,
        )
        Spacer(Modifier.width(Space.xs))
        Text(text, style = MaterialTheme.typography.bodySmall, color = DeskTapTheme.colors.textTertiary)
    }
}

/** 底部反馈条：随操作出现，可手动关闭；结果详情另有持久面板。 */
@Composable
fun FeedbackToast(
    feedback: Feedback,
    modifier: Modifier = Modifier,
    onDismiss: () -> Unit,
) {
    val (tone, icon) = when (feedback.kind) {
        Feedback.Kind.OK -> Tone.SUCCESS to Icons.Outlined.CheckCircle
        Feedback.Kind.WARN -> Tone.WARNING to Icons.Outlined.WarningAmber
        Feedback.Kind.ERROR -> Tone.ERROR to Icons.Outlined.ErrorOutline
        Feedback.Kind.INFO -> Tone.ACCENT to Icons.Outlined.Info
    }
    val c = DeskTapTheme.colors
    AnimatedVisibility(
        visible = true,
        enter = fadeIn() + expandVertically(),
        exit = fadeOut() + shrinkVertically(),
        modifier = modifier,
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = Space.md)
                .clip(RoundedCornerShape(14.dp))
                .background(c.surfaceElevated)
                .border(1.dp, c.separator, RoundedCornerShape(14.dp))
                .padding(start = Space.sm, end = Space.xxs, top = 10.dp, bottom = 10.dp)
                .animateContentSize(),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(icon, contentDescription = null, tint = toneColor(tone), modifier = Modifier.size(18.dp))
            Spacer(Modifier.width(Space.xs))
            Text(
                feedback.message,
                style = MaterialTheme.typography.bodySmall,
                color = c.textPrimary,
                modifier = Modifier.weight(1f).testTag("feedback-toast-text"),
                maxLines = 4,
                overflow = TextOverflow.Ellipsis,
            )
            QuietButton("关闭", color = c.textTertiary) { onDismiss() }
        }
    }
}

/** 数字/百分比等数值使用等宽数字，避免滑动时抖动。 */
@Composable
fun NumericText(text: String, modifier: Modifier = Modifier, color: Color? = null, size: Int = 13) {
    Text(
        text,
        modifier = modifier,
        style = MaterialTheme.typography.bodyMedium.copy(
            fontSize = size.sp,
            fontFeatureSettings = "tnum",
        ),
        color = color ?: DeskTapTheme.colors.textPrimary,
    )
}
