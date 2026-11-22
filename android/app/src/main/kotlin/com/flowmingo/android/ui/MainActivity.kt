package com.flowmingo.android.ui

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.inputmethod.InputMethodManager
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.History
import androidx.compose.material.icons.filled.MenuBook
import androidx.compose.material.icons.filled.Mic
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material.icons.filled.Warning
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExtendedFloatingActionButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.viewmodel.compose.viewModel
import com.flowmingo.android.FlowmingoApplication
import com.flowmingo.android.ui.theme.AmberWarning
import com.flowmingo.android.ui.theme.FlamingoCoral
import com.flowmingo.android.ui.theme.FlowmingoTheme
import com.flowmingo.core.model.HUDState
import java.util.Locale

public class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent {
            FlowmingoTheme {
                FlowmingoAppRoot()
            }
        }
    }

    override fun onResume() {
        super.onResume()
        FlowmingoApplication.containerOrNull(this)?.setMainActivityResumed(true)
    }

    override fun onPause() {
        FlowmingoApplication.containerOrNull(this)?.setMainActivityResumed(false)
        super.onPause()
    }
}

private enum class MainTab(
    val label: String,
    val icon: ImageVector,
) {
    HISTORY("歷史紀錄", Icons.Filled.History),
    DICTIONARY("個人字典", Icons.Filled.MenuBook),
    SETTINGS("設定與權限", Icons.Filled.Settings),
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun FlowmingoAppRoot(viewModel: AppViewModel = viewModel()) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val uiState by viewModel.uiState.collectAsState()
    var activeTab by remember { mutableStateOf(MainTab.HISTORY) }
    var hasMicPermission by remember { mutableStateOf(isMicGranted(context)) }
    var hasNotificationPermission by remember { mutableStateOf(isNotificationGranted(context)) }
    var startRecordingAfterGrant by remember { mutableStateOf(false) }

    DisposableEffect(lifecycleOwner) {
        val observer =
            LifecycleEventObserver { _, event ->
                if (event == Lifecycle.Event.ON_RESUME) {
                    hasMicPermission = isMicGranted(context)
                    hasNotificationPermission = isNotificationGranted(context)
                }
            }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose {
            lifecycleOwner.lifecycle.removeObserver(observer)
        }
    }

    val micPermissionLauncher =
        rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
            hasMicPermission = granted
            if (granted && startRecordingAfterGrant) {
                startRecordingAfterGrant = false
                viewModel.toggleRecording()
            } else if (!granted) {
                startRecordingAfterGrant = false
                Toast.makeText(context, "需要麥克風權限才能錄音", Toast.LENGTH_SHORT).show()
            }
        }

    val notificationPermissionLauncher =
        rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
            hasNotificationPermission = granted
        }

    val isRecording = uiState.hudState is HUDState.Recording
    val isTranscribing = uiState.hudState is HUDState.Transcribing

    Scaffold(
        topBar = {
            TopAppBar(
                title = {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text(text = "Flowmingo", fontWeight = FontWeight.Bold)
                        if (!uiState.isOnline) {
                            Spacer(modifier = Modifier.width(8.dp))
                            Surface(
                                color = AmberWarning.copy(alpha = 0.2f),
                                shape = RoundedCornerShape(6.dp),
                            ) {
                                Text(
                                    text = "離線模式",
                                    color = AmberWarning,
                                    style = MaterialTheme.typography.labelSmall,
                                    modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp),
                                )
                            }
                        }
                    }
                },
            )
        },
        bottomBar = {
            NavigationBar {
                MainTab.entries.forEach { tab ->
                    NavigationBarItem(
                        selected = activeTab == tab,
                        onClick = { activeTab = tab },
                        icon = { Icon(imageVector = tab.icon, contentDescription = tab.label) },
                        label = { Text(tab.label) },
                    )
                }
            }
        },
        floatingActionButton = {
            ExtendedFloatingActionButton(
                containerColor = if (isRecording) Color(0xFFDC2626) else FlamingoCoral,
                contentColor = Color.White,
                onClick = {
                    if (isTranscribing) {
                        return@ExtendedFloatingActionButton
                    }
                    if (!hasMicPermission) {
                        startRecordingAfterGrant = true
                        micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                    } else {
                        viewModel.toggleRecording()
                    }
                },
                icon = {
                    Icon(
                        imageVector = if (isRecording) Icons.Filled.Stop else Icons.Filled.Mic,
                        contentDescription = null,
                    )
                },
                text = {
                    Text(
                        text =
                            when {
                                isRecording -> "結束錄音"
                                isTranscribing -> "轉錄中..."
                                else -> "快速錄音"
                            },
                    )
                },
            )
        },
    ) { innerPadding ->
        Column(
            modifier = Modifier.fillMaxSize().padding(innerPadding),
        ) {
            LiveStatusCard(
                uiState = uiState,
                onCancelRecording = viewModel::cancelRecording,
                onCycleMic = viewModel::cycleNextAudioInputDevice,
                onDismissMessage = viewModel::clearStatusBanner,
            )

            when (activeTab) {
                MainTab.HISTORY ->
                    HistoryScreen(
                        uiState = uiState,
                        onSearchChange = viewModel::updateSearchQuery,
                        onFilterSelect = viewModel::updateHistoryFilter,
                        onCopyText = { text ->
                            viewModel.copyToClipboard(text)
                            Toast.makeText(context, "已複製到剪貼簿", Toast.LENGTH_SHORT).show()
                        },
                        onTogglePlayback = viewModel::togglePlayback,
                        onRetry = viewModel::retryRecording,
                        onTranscribeCancelled = viewModel::transcribeCancelled,
                        onDelete = viewModel::deleteRecording,
                    )

                MainTab.DICTIONARY ->
                    DictionaryScreen(
                        entries = uiState.dictionaryEntries,
                        hasGistToken = uiState.hasGistToken,
                        gistId = uiState.gistId,
                        gistAutoSyncEnabled = uiState.gistAutoSyncEnabled,
                        isDictionarySyncing = uiState.isDictionarySyncing,
                        dictionarySyncStatusMessage = uiState.dictionarySyncStatusMessage,
                        dictionarySyncSucceeded = uiState.dictionarySyncSucceeded,
                        dictionaryLastSyncedAt = uiState.dictionaryLastSyncedAt,
                        onSaveEntry = viewModel::saveDictionaryEntry,
                        onToggleEnabled = viewModel::toggleDictionaryEntryEnabled,
                        onDeleteEntry = viewModel::deleteDictionaryEntry,
                        onExportJson = viewModel::exportDictionaryJson,
                        onImportJson = viewModel::importDictionaryJson,
                        onCopyText = { text ->
                            viewModel.copyToClipboard(text)
                            Toast.makeText(context, "已複製字典 JSON", Toast.LENGTH_SHORT).show()
                        },
                        onSaveGistToken = viewModel::saveGistToken,
                        onClearGistToken = viewModel::clearGistToken,
                        onUpdateGistId = viewModel::updateGistId,
                        onToggleGistAutoSync = viewModel::setGistAutoSyncEnabled,
                        onSyncNow = viewModel::syncDictionaryNow,
                    )

                MainTab.SETTINGS ->
                    SettingsScreen(
                        uiState = uiState,
                        hasMicPermission = hasMicPermission,
                        hasNotificationPermission = hasNotificationPermission,
                        onSaveApiKey = viewModel::saveApiKey,
                        onClearApiKey = viewModel::clearApiKey,
                        onTestConnection = viewModel::testGeminiConnection,
                        onSelectModel = viewModel::selectModel,
                        onRefreshInputDevices = viewModel::refreshInputDevices,
                        onSelectInputDevice = viewModel::selectAudioInputDevice,
                        onCleanupCompletedAudio = viewModel::cleanupCompletedAudioOnly,
                        onRequestMicPermission = {
                            startRecordingAfterGrant = false
                            micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                        },
                        onRequestNotificationPermission = {
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                                notificationPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                            }
                        },
                        onOpenImeSettings = {
                            runCatching {
                                context.startActivity(Intent(Settings.ACTION_INPUT_METHOD_SETTINGS))
                            }
                        },
                        onShowImePicker = {
                            val imm = context.getSystemService(Context.INPUT_METHOD_SERVICE) as? InputMethodManager
                            imm?.showInputMethodPicker()
                        },
                    )
            }
        }
    }

    uiState.copyPopupRecord?.let { record ->
        CopyResultDialog(
            record = record,
            onCopy = { text ->
                viewModel.copyToClipboard(text)
                Toast.makeText(context, "已複製到剪貼簿", Toast.LENGTH_SHORT).show()
            },
            onDismiss = viewModel::dismissCopyPopup,
        )
    }
}

@Composable
private fun LiveStatusCard(
    uiState: FlowmingoUiState,
    onCancelRecording: () -> Unit,
    onCycleMic: () -> Unit,
    onDismissMessage: () -> Unit,
) {
    val hud = uiState.hudState
    if (hud is HUDState.Recording) {
        Card(
            colors =
                CardDefaults.cardColors(
                    containerColor =
                        if (hud.silentWarning) {
                            AmberWarning.copy(alpha = 0.14f)
                        } else {
                            FlamingoCoral.copy(alpha = 0.12f)
                        },
                ),
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 6.dp),
        ) {
            Column(
                verticalArrangement = Arrangement.spacedBy(8.dp),
                modifier = Modifier.padding(14.dp),
            ) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        val pulseTransition = rememberInfiniteTransition(label = "recording_dot_pulse")
                        val dotAlpha by pulseTransition.animateFloat(
                            initialValue = 1.0f,
                            targetValue = 0.25f,
                            animationSpec =
                                infiniteRepeatable(
                                    animation = tween(durationMillis = 600),
                                    repeatMode = RepeatMode.Reverse,
                                ),
                            label = "recording_dot_alpha",
                        )
                        Box(
                            modifier =
                                Modifier
                                    .size(10.dp)
                                    .alpha(dotAlpha)
                                    .clip(CircleShape)
                                    .background(if (hud.silentWarning) AmberWarning else Color(0xFFDC2626)),
                        )
                        Spacer(modifier = Modifier.width(8.dp))
                        Text(
                            text = if (hud.silentWarning) "無聲警告" else "正在錄音",
                            fontWeight = FontWeight.Bold,
                        )
                        Spacer(modifier = Modifier.width(10.dp))
                        val mins = uiState.elapsedRecordingSeconds / 60
                        val secs = uiState.elapsedRecordingSeconds % 60
                        Text(
                            text = String.format(Locale.US, "%02d:%02d", mins, secs),
                            style = MaterialTheme.typography.labelLarge,
                        )
                    }
                    TextButton(onClick = onCancelRecording) {
                        Text("取消錄音")
                    }
                }

                Text(
                    text = "麥克風：${hud.micDeviceName ?: uiState.activeMicName}",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )

                ComposeWaveformBarRow(
                    bars = uiState.waveformBars,
                    color = if (hud.silentWarning) AmberWarning else FlamingoCoral,
                )

                if (hud.silentWarning) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween,
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            modifier = Modifier.weight(1f),
                        ) {
                            Icon(
                                imageVector = Icons.Filled.Warning,
                                contentDescription = null,
                                tint = AmberWarning,
                                modifier = Modifier.size(18.dp),
                            )
                            Spacer(modifier = Modifier.width(6.dp))
                            Text(
                                text = "連續 3 秒未收到聲音，請切換輸入源",
                                style = MaterialTheme.typography.bodySmall,
                            )
                        }
                        Button(
                            onClick = onCycleMic,
                            colors = ButtonDefaults.buttonColors(containerColor = AmberWarning),
                        ) {
                            Text("切換麥克風")
                        }
                    }
                }
            }
        }
        return
    }

    val bannerText =
        when (hud) {
            is HUDState.Transcribing -> "AI 正在轉錄與整理書面文字..."
            else -> uiState.statusBannerMessage
        }

    if (!bannerText.isNullOrBlank()) {
        Surface(
            color = MaterialTheme.colorScheme.surfaceVariant,
            shape = MaterialTheme.shapes.small,
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
        ) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 8.dp),
            ) {
                Text(
                    text = bannerText,
                    style = MaterialTheme.typography.bodySmall,
                    modifier = Modifier.weight(1f),
                )
                if (hud !is HUDState.Transcribing) {
                    IconButton(onClick = onDismissMessage, modifier = Modifier.size(24.dp)) {
                        Icon(
                            imageVector = Icons.Filled.Close,
                            contentDescription = "關閉訊息",
                            modifier = Modifier.size(16.dp),
                        )
                    }
                }
            }
        }
    }
}

@Composable
private fun ComposeWaveformBarRow(
    bars: List<Float>,
    color: Color,
) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(3.dp),
        modifier = Modifier.fillMaxWidth().height(36.dp),
    ) {
        bars.forEach { level ->
            val clamped = level.coerceIn(0.12f, 1.0f)
            Box(
                modifier =
                    Modifier
                        .weight(1f)
                        .height((36.0f * clamped).dp)
                        .clip(RoundedCornerShape(3.dp))
                        .background(color),
            )
        }
    }
}

private fun isMicGranted(context: Context): Boolean =
    ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO) ==
        PackageManager.PERMISSION_GRANTED

private fun isNotificationGranted(context: Context): Boolean =
    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
        ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) ==
            PackageManager.PERMISSION_GRANTED
    } else {
        true
    }
