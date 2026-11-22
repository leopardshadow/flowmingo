package com.flowmingo.android.ui.theme

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color

public val FlamingoCoral: Color = Color(0xFFE94E6B)
public val FlamingoCoralDark: Color = Color(0xFFFF7A93)
public val AmberWarning: Color = Color(0xFFF59E0B)
public val EmeraldSuccess: Color = Color(0xFF10B981)

private val LightColors =
    lightColorScheme(
        primary = FlamingoCoral,
        onPrimary = Color.White,
        primaryContainer = Color(0xFFFFD9DF),
        onPrimaryContainer = Color(0xFF3F0013),
        secondary = Color(0xFF475569),
        onSecondary = Color.White,
        background = Color(0xFFFAFAFC),
        surface = Color.White,
        surfaceVariant = Color(0xFFF1F5F9),
    )

private val DarkColors =
    darkColorScheme(
        primary = FlamingoCoralDark,
        onPrimary = Color(0xFF56001D),
        primaryContainer = Color(0xFF7D1131),
        onPrimaryContainer = Color(0xFFFFD9DF),
        secondary = Color(0xFF94A3B8),
        onSecondary = Color(0xFF0F172A),
        background = Color(0xFF0F172A),
        surface = Color(0xFF1E293B),
        surfaceVariant = Color(0xFF334155),
    )

@Composable
public fun FlowmingoTheme(
    darkTheme: Boolean = isSystemInDarkTheme(),
    content: @Composable () -> Unit,
) {
    val colors = if (darkTheme) DarkColors else LightColors
    MaterialTheme(
        colorScheme = colors,
        content = content,
    )
}
