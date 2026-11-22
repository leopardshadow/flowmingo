package com.flowmingo.android.ui

import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.AssistChip
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.flowmingo.android.ui.theme.AmberWarning
import com.flowmingo.android.ui.theme.EmeraldSuccess
import com.flowmingo.android.ui.theme.FlamingoCoral
import com.flowmingo.core.model.AudioDeletionMode
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.Locale

private val HistoryTimeFormatter: DateTimeFormatter =
    DateTimeFormatter.ofPattern("yyyy/MM/dd HH:mm:ss", Locale.getDefault())

@Composable
public fun HistoryScreen(
    uiState: FlowmingoUiState,
    onSearchChange: (String) -> Unit,
    onFilterSelect: (HistoryFilter) -> Unit,
    onCopyText: (String) -> Unit,
    onTogglePlayback: (RecordingRecord) -> Unit,
    onRetry: (String) -> Unit,
    onTranscribeCancelled: (String) -> Unit,
    onDelete: (String, AudioDeletionMode) -> Unit,
    modifier: Modifier = Modifier,
) {
    var pendingDeleteRecord by remember { mutableStateOf<RecordingRecord?>(null) }

    Column(
        modifier = modifier.fillMaxSize().padding(horizontal = 16.dp),
    ) {
        OutlinedTextField(
            value = uiState.searchQuery,
            onValueChange = onSearchChange,
            placeholder = { Text("搜尋潤飾後文字或原始逐字稿...") },
            leadingIcon = { Icon(imageVector = Icons.Filled.Search, contentDescription = null) },
            singleLine = true,
            modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
        )

        Row(
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            modifier =
                Modifier
                    .fillMaxWidth()
                    .horizontalScroll(rememberScrollState())
                    .padding(vertical = 8.dp),
        ) {
            HistoryFilter.entries.forEach { filter ->
                FilterChip(
                    selected = uiState.selectedFilter == filter,
                    onClick = { onFilterSelect(filter) },
                    label = { Text(filter.label) },
                )
            }
        }

        if (uiState.recordings.isEmpty()) {
            Column(
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.Center,
                modifier = Modifier.fillMaxSize().padding(24.dp),
            ) {
                Text(
                    text = "尚無符合條件的錄音紀錄",
                    style = MaterialTheme.typography.titleMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Spacer(modifier = Modifier.height(6.dp))
                Text(
                    text = "點擊右下角麥克風，或切換至 Flowmingo 語音鍵盤即可開始聽寫。",
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
        } else {
            LazyColumn(
                verticalArrangement = Arrangement.spacedBy(12.dp),
                contentPadding = PaddingValues(bottom = 96.dp),
                modifier = Modifier.fillMaxSize(),
            ) {
                items(items = uiState.recordings, key = { it.id }) { record ->
                    RecordingHistoryCard(
                        record = record,
                        isPlaying = uiState.playingRecordId == record.id,
                        onCopyText = onCopyText,
                        onTogglePlayback = { onTogglePlayback(record) },
                        onRetry = { onRetry(record.id) },
                        onTranscribeCancelled = { onTranscribeCancelled(record.id) },
                        onRequestDelete = { pendingDeleteRecord = record },
                    )
                }
            }
        }
    }

    pendingDeleteRecord?.let { target ->
        DeleteRecordingDialog(
            record = target,
            onDeleteAudioOnly = {
                onDelete(target.id, AudioDeletionMode.AUDIO_ONLY)
                pendingDeleteRecord = null
            },
            onDeleteRecordAndAudio = {
                onDelete(target.id, AudioDeletionMode.RECORD_AND_AUDIO)
                pendingDeleteRecord = null
            },
            onDismiss = { pendingDeleteRecord = null },
        )
    }
}

@Composable
private fun RecordingHistoryCard(
    record: RecordingRecord,
    isPlaying: Boolean,
    onCopyText: (String) -> Unit,
    onTogglePlayback: () -> Unit,
    onRetry: () -> Unit,
    onTranscribeCancelled: () -> Unit,
    onRequestDelete: () -> Unit,
) {
    var expandRaw by remember(record.id) { mutableStateOf(false) }
    val timestamp =
        remember(record.createdAt) {
            HistoryTimeFormatter.format(record.createdAt.atZone(ZoneId.systemDefault()))
        }
    val hasAudio = record.audioRelativePath != null

    Card(
        elevation = CardDefaults.cardElevation(defaultElevation = 1.dp),
        modifier = Modifier.fillMaxWidth(),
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
                StatusBadge(status = record.status)
                Text(
                    text = timestamp,
                    style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }

            val metaParts =
                buildList {
                    add(String.format(Locale.US, "%.1f 秒", record.durationSeconds))
                    if (hasAudio) {
                        val kb = (record.audioSizeBytes / 1024.0).coerceAtLeast(0.1)
                        val formatTag = record.audioFormat?.rawValue?.uppercase(Locale.US) ?: "AUDIO"
                        add(String.format(Locale.US, "%s · %.1f KB", formatTag, kb))
                    } else {
                        add("音檔已清除")
                    }
                    record.micDeviceName?.takeIf { it.isNotBlank() }?.let { add(it) }
                    record.latencyMs?.let { add("${it}ms") }
                }
            Text(
                text = metaParts.joinToString("  •  "),
                style = MaterialTheme.typography.labelSmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )

            if (!record.polishedText.isNullOrBlank()) {
                Surface(
                    color = MaterialTheme.colorScheme.surfaceVariant,
                    shape = MaterialTheme.shapes.small,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Column(modifier = Modifier.padding(10.dp)) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.SpaceBetween,
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Text(
                                text = "潤飾後文字",
                                style = MaterialTheme.typography.labelMedium,
                                fontWeight = FontWeight.SemiBold,
                            )
                            IconButton(
                                onClick = { onCopyText(record.polishedText.orEmpty()) },
                                modifier = Modifier.size(32.dp),
                            ) {
                                Icon(
                                    imageVector = Icons.Filled.ContentCopy,
                                    contentDescription = "複製潤飾後文字",
                                    modifier = Modifier.size(18.dp),
                                )
                            }
                        }
                        Text(
                            text = record.polishedText.orEmpty(),
                            style = MaterialTheme.typography.bodyLarge,
                        )
                    }
                }
            }

            if (!record.rawTranscript.isNullOrBlank()) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    TextButton(onClick = { expandRaw = !expandRaw }) {
                        Icon(
                            imageVector = if (expandRaw) Icons.Filled.ExpandLess else Icons.Filled.ExpandMore,
                            contentDescription = null,
                        )
                        Text(if (expandRaw) "隱藏原始逐字稿" else "展開原始逐字稿")
                    }
                    if (expandRaw) {
                        TextButton(onClick = { onCopyText(record.rawTranscript.orEmpty()) }) {
                            Icon(
                                imageVector = Icons.Filled.ContentCopy,
                                contentDescription = null,
                                modifier = Modifier.size(16.dp),
                            )
                            Text(" 複製原稿")
                        }
                    }
                }
                if (expandRaw) {
                    Text(
                        text = record.rawTranscript.orEmpty(),
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.padding(horizontal = 8.dp),
                    )
                }
            }

            if (record.status == RecordingStatus.RETRYING_SCHEDULED ||
                record.status == RecordingStatus.FAILED_ACTION_REQUIRED
            ) {
                val summary = record.errorKind?.userFacingSummary ?: record.errorMessage.orEmpty()
                if (summary.isNotBlank()) {
                    Text(
                        text = summary,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.error,
                    )
                }
            }

            HorizontalDivider()

            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                modifier = Modifier.fillMaxWidth(),
            ) {
                if (hasAudio) {
                    AssistChip(
                        onClick = onTogglePlayback,
                        label = { Text(if (isPlaying) "停止播放" else "播放音檔") },
                        leadingIcon = {
                            Icon(
                                imageVector = if (isPlaying) Icons.Filled.Stop else Icons.Filled.PlayArrow,
                                contentDescription = null,
                                modifier = Modifier.size(18.dp),
                            )
                        },
                    )
                }

                when (record.status) {
                    RecordingStatus.CANCELLED_SAVED -> {
                        AssistChip(
                            onClick = onTranscribeCancelled,
                            label = { Text("轉成文字") },
                            leadingIcon = {
                                Icon(
                                    imageVector = Icons.Filled.Refresh,
                                    contentDescription = null,
                                    modifier = Modifier.size(18.dp),
                                )
                            },
                        )
                    }

                    RecordingStatus.RETRYING_SCHEDULED,
                    RecordingStatus.FAILED_ACTION_REQUIRED,
                    RecordingStatus.RECORDED_PENDING,
                    -> {
                        AssistChip(
                            onClick = onRetry,
                            label = { Text("立即重試") },
                            leadingIcon = {
                                Icon(
                                    imageVector = Icons.Filled.Refresh,
                                    contentDescription = null,
                                    modifier = Modifier.size(18.dp),
                                )
                            },
                        )
                    }

                    else -> Unit
                }

                Spacer(modifier = Modifier.weight(1f))

                IconButton(onClick = onRequestDelete) {
                    Icon(
                        imageVector = Icons.Filled.Delete,
                        contentDescription = "刪除選項",
                        tint = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
            }
        }
    }
}

@Composable
private fun StatusBadge(status: RecordingStatus) {
    val (label, color) =
        when (status) {
            RecordingStatus.RECORDING -> "錄音中" to FlamingoCoral
            RecordingStatus.CANCELLED_SAVED -> "已取消（保留音檔）" to AmberWarning
            RecordingStatus.RECORDED_PENDING -> "等待轉錄" to Color(0xFF3B82F6)
            RecordingStatus.TRANSCRIBING -> "轉錄中" to Color(0xFF3B82F6)
            RecordingStatus.RETRYING_SCHEDULED -> "排程自動重試" to AmberWarning
            RecordingStatus.FAILED_ACTION_REQUIRED -> "需檢視設定" to Color(0xFFDC2626)
            RecordingStatus.COMPLETED -> "已完成" to EmeraldSuccess
        }

    Surface(
        color = color.copy(alpha = 0.16f),
        shape = MaterialTheme.shapes.small,
    ) {
        Text(
            text = label,
            color = color,
            style = MaterialTheme.typography.labelMedium,
            fontWeight = FontWeight.SemiBold,
            modifier = Modifier.padding(horizontal = 8.dp, vertical = 4.dp),
        )
    }
}

@Composable
private fun DeleteRecordingDialog(
    record: RecordingRecord,
    onDeleteAudioOnly: () -> Unit,
    onDeleteRecordAndAudio: () -> Unit,
    onDismiss: () -> Unit,
) {
    val hasAudio = record.audioRelativePath != null
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("刪除選項") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("Flowmingo 不會自動刪除您的錄音。請選擇要執行的手動刪除方式：")
                if (hasAudio) {
                    OutlinedButton(
                        onClick = onDeleteAudioOnly,
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Text("僅刪除音檔（保留文字）")
                    }
                }
                Button(
                    onClick = onDeleteRecordAndAudio,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text("刪除整筆紀錄與音檔")
                }
            }
        },
        confirmButton = {},
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("取消")
            }
        },
    )
}
