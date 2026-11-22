package com.flowmingo.android.ui

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.clickable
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
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.CloudSync
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Download
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
import androidx.compose.material.icons.filled.Sync
import androidx.compose.material.icons.filled.Upload
import androidx.compose.material.icons.filled.Visibility
import androidx.compose.material.icons.filled.VisibilityOff
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import com.flowmingo.android.ui.theme.EmeraldSuccess
import com.flowmingo.core.model.DictionaryEntry
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.Locale

@Composable
public fun DictionaryScreen(
    entries: List<DictionaryEntry>,
    hasGistToken: Boolean,
    gistId: String,
    gistAutoSyncEnabled: Boolean,
    isDictionarySyncing: Boolean,
    dictionarySyncStatusMessage: String?,
    dictionarySyncSucceeded: Boolean?,
    dictionaryLastSyncedAt: Instant?,
    onSaveEntry: (existingId: String?, term: String, rawHints: String, note: String?, enabled: Boolean) -> Unit,
    onToggleEnabled: (DictionaryEntry) -> Unit,
    onDeleteEntry: (String) -> Unit,
    onExportJson: () -> String,
    onImportJson: (String) -> Result<Int>,
    onCopyText: (String) -> Unit,
    onSaveGistToken: (String) -> Unit,
    onClearGistToken: () -> Unit,
    onUpdateGistId: (String) -> Unit,
    onToggleGistAutoSync: (Boolean) -> Unit,
    onSyncNow: () -> Unit,
    modifier: Modifier = Modifier,
) {
    var editingEntry by remember { mutableStateOf<DictionaryEntry?>(null) }
    var showAddDialog by remember { mutableStateOf(false) }
    var exportedJson by remember { mutableStateOf<String?>(null) }
    var showImportDialog by remember { mutableStateOf(false) }

    Column(
        modifier = modifier.fillMaxSize().padding(horizontal = 16.dp),
    ) {
        Row(
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            modifier = Modifier.fillMaxWidth().padding(vertical = 8.dp),
        ) {
            Button(
                onClick = {
                    editingEntry = null
                    showAddDialog = true
                },
                modifier = Modifier.weight(1f),
            ) {
                Icon(imageVector = Icons.Filled.Add, contentDescription = null)
                Text(" 新增詞條")
            }
            OutlinedButton(
                onClick = { showImportDialog = true },
            ) {
                Icon(imageVector = Icons.Filled.Upload, contentDescription = null)
                Text(" 匯入")
            }
            OutlinedButton(
                onClick = { exportedJson = onExportJson() },
            ) {
                Icon(imageVector = Icons.Filled.Download, contentDescription = null)
                Text(" 匯出")
            }
        }

        LazyColumn(
            verticalArrangement = Arrangement.spacedBy(10.dp),
            contentPadding = PaddingValues(bottom = 96.dp),
            modifier = Modifier.fillMaxSize(),
        ) {
            item(key = "gist_sync_card") {
                GistSyncCard(
                    hasGistToken = hasGistToken,
                    gistId = gistId,
                    gistAutoSyncEnabled = gistAutoSyncEnabled,
                    isSyncing = isDictionarySyncing,
                    statusMessage = dictionarySyncStatusMessage,
                    succeeded = dictionarySyncSucceeded,
                    lastSyncedAt = dictionaryLastSyncedAt,
                    onSaveToken = onSaveGistToken,
                    onClearToken = onClearGistToken,
                    onUpdateGistId = onUpdateGistId,
                    onToggleAutoSync = onToggleGistAutoSync,
                    onSyncNow = onSyncNow,
                )
            }

            if (entries.isEmpty()) {
                item(key = "empty_dictionary_placeholder") {
                    Column(
                        horizontalAlignment = Alignment.CenterHorizontally,
                        verticalArrangement = Arrangement.Center,
                        modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 32.dp),
                    ) {
                        Text(
                            text = "個人字典目前為空",
                            style = MaterialTheme.typography.titleMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        Spacer(modifier = Modifier.height(6.dp))
                        Text(
                            text = "加入專案名稱、專有名詞與常見聽錯別名（支援 , ， 、 分隔），AI 會優先採用精確拼法。",
                            style = MaterialTheme.typography.bodyMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                }
            } else {
                items(items = entries, key = { it.id }) { entry ->
                    Card(modifier = Modifier.fillMaxWidth()) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            modifier = Modifier.fillMaxWidth().padding(14.dp),
                        ) {
                            Column(
                                verticalArrangement = Arrangement.spacedBy(4.dp),
                                modifier = Modifier.weight(1f),
                            ) {
                                Text(
                                    text = entry.term,
                                    style = MaterialTheme.typography.titleMedium,
                                    fontWeight = FontWeight.SemiBold,
                                )
                                if (entry.hints.isNotEmpty()) {
                                    Text(
                                        text = "別名：${entry.hints.joinToString("、")}",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    )
                                }
                                entry.note?.takeIf { it.isNotBlank() }?.let { note ->
                                    Text(
                                        text = "備註：$note",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    )
                                }
                            }
                            Switch(
                                checked = entry.enabled,
                                onCheckedChange = { onToggleEnabled(entry) },
                            )
                            IconButton(
                                onClick = {
                                    editingEntry = entry
                                    showAddDialog = true
                                },
                            ) {
                                Icon(imageVector = Icons.Filled.Edit, contentDescription = "編輯詞條")
                            }
                            IconButton(onClick = { onDeleteEntry(entry.id) }) {
                                Icon(imageVector = Icons.Filled.Delete, contentDescription = "刪除詞條")
                            }
                        }
                    }
                }
            }
        }
    }

    if (showAddDialog) {
        DictionaryEntryDialog(
            initialEntry = editingEntry,
            onConfirm = { term, rawHints, note, enabled ->
                onSaveEntry(editingEntry?.id, term, rawHints, note, enabled)
                showAddDialog = false
                editingEntry = null
            },
            onDismiss = {
                showAddDialog = false
                editingEntry = null
            },
        )
    }

    exportedJson?.let { jsonText ->
        AlertDialog(
            onDismissRequest = { exportedJson = null },
            title = { Text("匯出個人字典 JSON") },
            text = {
                OutlinedTextField(
                    value = jsonText,
                    onValueChange = {},
                    readOnly = true,
                    maxLines = 12,
                    modifier = Modifier.fillMaxWidth(),
                )
            },
            confirmButton = {
                Button(
                    onClick = {
                        onCopyText(jsonText)
                        exportedJson = null
                    },
                ) {
                    Text("複製 JSON")
                }
            },
            dismissButton = {
                TextButton(onClick = { exportedJson = null }) {
                    Text("關閉")
                }
            },
        )
    }

    if (showImportDialog) {
        ImportDictionaryDialog(
            onImport = onImportJson,
            onDismiss = { showImportDialog = false },
        )
    }
}

@Composable
private fun GistSyncCard(
    hasGistToken: Boolean,
    gistId: String,
    gistAutoSyncEnabled: Boolean,
    isSyncing: Boolean,
    statusMessage: String?,
    succeeded: Boolean?,
    lastSyncedAt: Instant?,
    onSaveToken: (String) -> Unit,
    onClearToken: () -> Unit,
    onUpdateGistId: (String) -> Unit,
    onToggleAutoSync: (Boolean) -> Unit,
    onSyncNow: () -> Unit,
) {
    var expanded by remember { mutableStateOf(!hasGistToken) }
    var draftToken by remember { mutableStateOf("") }
    var showToken by remember { mutableStateOf(false) }
    var draftGistId by remember(gistId) { mutableStateOf(gistId) }

    Card(modifier = Modifier.fillMaxWidth()) {
        Column(
            verticalArrangement = Arrangement.spacedBy(10.dp),
            modifier = Modifier.fillMaxWidth().padding(14.dp),
        ) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier =
                    Modifier
                        .fillMaxWidth()
                        .clickable { expanded = !expanded },
            ) {
                Icon(
                    imageVector = Icons.Filled.CloudSync,
                    contentDescription = null,
                    tint = MaterialTheme.colorScheme.primary,
                )
                Spacer(modifier = Modifier.width(8.dp))
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = "GitHub Gist 跨平台同步",
                        style = MaterialTheme.typography.titleSmall,
                        fontWeight = FontWeight.SemiBold,
                    )
                    val summaryText =
                        when {
                            !hasGistToken -> "尚未設定 GitHub Token（僅需 gist 權限）"
                            gistId.isNotBlank() ->
                                if (gistAutoSyncEnabled) {
                                    "已綁定私密 Gist · 每 5 分鐘自動批次同步"
                                } else {
                                    "已綁定私密 Gist · 手動同步模式"
                                }

                            else -> "已設定 Token · 首次同步將自動尋找或建立私密 Gist"
                        }
                    Text(
                        text = summaryText,
                        style = MaterialTheme.typography.bodySmall,
                        color = if (hasGistToken) EmeraldSuccess else MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
                Icon(
                    imageVector = if (expanded) Icons.Filled.ExpandLess else Icons.Filled.ExpandMore,
                    contentDescription = if (expanded) "收合同步設定" else "展開同步設定",
                )
            }

            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                modifier = Modifier.fillMaxWidth(),
            ) {
                val bannerText =
                    statusMessage
                        ?: lastSyncedAt?.let { synced ->
                            val formatted =
                                GIST_SYNC_TIME_FORMATTER.format(synced.atZone(ZoneId.systemDefault()))
                            "上次同步：$formatted"
                        }
                        ?: "尚未執行同步"
                val bannerColor =
                    when (succeeded) {
                        true -> EmeraldSuccess
                        false -> MaterialTheme.colorScheme.error
                        null -> MaterialTheme.colorScheme.onSurfaceVariant
                    }
                Text(
                    text = bannerText,
                    style = MaterialTheme.typography.bodySmall,
                    color = bannerColor,
                    modifier = Modifier.weight(1f),
                )
                Button(
                    enabled = hasGistToken && !isSyncing,
                    onClick = onSyncNow,
                ) {
                    if (isSyncing) {
                        CircularProgressIndicator(
                            strokeWidth = 2.dp,
                            modifier = Modifier.size(16.dp),
                            color = MaterialTheme.colorScheme.onPrimary,
                        )
                        Spacer(modifier = Modifier.width(6.dp))
                        Text("同步中")
                    } else {
                        Icon(
                            imageVector = Icons.Filled.Sync,
                            contentDescription = null,
                            modifier = Modifier.size(16.dp),
                        )
                        Spacer(modifier = Modifier.width(4.dp))
                        Text("立即同步")
                    }
                }
            }

            AnimatedVisibility(visible = expanded) {
                Column(
                    verticalArrangement = Arrangement.spacedBy(10.dp),
                    modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
                ) {
                    OutlinedTextField(
                        value = draftToken,
                        onValueChange = { draftToken = it },
                        label = { Text("GitHub Classic PAT（僅需 gist 權限）") },
                        placeholder = { Text(if (hasGistToken) "已安全儲存，輸入以更新" else "ghp_...") },
                        singleLine = true,
                        visualTransformation =
                            if (showToken) VisualTransformation.None else PasswordVisualTransformation(),
                        trailingIcon = {
                            IconButton(onClick = { showToken = !showToken }) {
                                Icon(
                                    imageVector =
                                        if (showToken) Icons.Filled.VisibilityOff else Icons.Filled.Visibility,
                                    contentDescription = "切換顯示 Token",
                                )
                            }
                        },
                        modifier = Modifier.fillMaxWidth(),
                    )
                    Row(
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Button(
                            enabled = draftToken.isNotBlank(),
                            onClick = {
                                onSaveToken(draftToken)
                                draftToken = ""
                            },
                            modifier = Modifier.weight(1f),
                        ) {
                            Text("儲存 Token")
                        }
                        if (hasGistToken) {
                            TextButton(onClick = onClearToken) {
                                Text("清除 Token")
                            }
                        }
                    }

                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        OutlinedTextField(
                            value = draftGistId,
                            onValueChange = { draftGistId = it },
                            label = { Text("Gist ID（選填，自動綁定）") },
                            placeholder = { Text("留空將自動尋找或建立私密 Gist") },
                            singleLine = true,
                            modifier = Modifier.weight(1f),
                        )
                        OutlinedButton(
                            enabled = draftGistId.trim() != gistId.trim(),
                            onClick = { onUpdateGistId(draftGistId) },
                        ) {
                            Text("套用")
                        }
                    }

                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween,
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text(
                                text = "每 5 分鐘自動批次同步",
                                style = MaterialTheme.typography.bodyMedium,
                                fontWeight = FontWeight.Medium,
                            )
                            Text(
                                text = "連續新增或修改詞條會合併為單次推送，無變更時以 ETag 輕量檢查。",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        Switch(
                            checked = gistAutoSyncEnabled,
                            onCheckedChange = onToggleAutoSync,
                        )
                    }
                }
            }
        }
    }
}

private val GIST_SYNC_TIME_FORMATTER: DateTimeFormatter =
    DateTimeFormatter.ofPattern("yyyy/MM/dd HH:mm:ss", Locale.getDefault())

@Composable
private fun DictionaryEntryDialog(
    initialEntry: DictionaryEntry?,
    onConfirm: (term: String, rawHints: String, note: String?, enabled: Boolean) -> Unit,
    onDismiss: () -> Unit,
) {
    var term by remember(initialEntry?.id) { mutableStateOf(initialEntry?.term.orEmpty()) }
    var rawHints by remember(initialEntry?.id) { mutableStateOf(initialEntry?.hints?.joinToString("、").orEmpty()) }
    var note by remember(initialEntry?.id) { mutableStateOf(initialEntry?.note.orEmpty()) }
    var enabled by remember(initialEntry?.id) { mutableStateOf(initialEntry?.enabled ?: true) }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(if (initialEntry == null) "新增個人字典詞條" else "編輯個人字典詞條") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                OutlinedTextField(
                    value = term,
                    onValueChange = { term = it },
                    label = { Text("正確詞彙（必填）") },
                    placeholder = { Text("例如：Flowmingo") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )
                OutlinedTextField(
                    value = rawHints,
                    onValueChange = { rawHints = it },
                    label = { Text("別名 / 常見聽錯詞（以 , ， 、 分隔）") },
                    placeholder = { Text("例如：佛羅明哥、flow mingo") },
                    modifier = Modifier.fillMaxWidth(),
                )
                OutlinedTextField(
                    value = note,
                    onValueChange = { note = it },
                    label = { Text("備註（選填）") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text("啟用此詞條")
                    Switch(checked = enabled, onCheckedChange = { enabled = it })
                }
            }
        },
        confirmButton = {
            Button(
                enabled = term.isNotBlank(),
                onClick = { onConfirm(term, rawHints, note.ifBlank { null }, enabled) },
            ) {
                Text("儲存")
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("取消")
            }
        },
    )
}

@Composable
private fun ImportDictionaryDialog(
    onImport: (String) -> Result<Int>,
    onDismiss: () -> Unit,
) {
    var rawJson by remember { mutableStateOf("") }
    var errorMessage by remember { mutableStateOf<String?>(null) }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("匯入個人字典 JSON") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                OutlinedTextField(
                    value = rawJson,
                    onValueChange = {
                        rawJson = it
                        errorMessage = null
                    },
                    label = { Text("貼上 DictionaryEntry JSON 陣列") },
                    minLines = 5,
                    maxLines = 10,
                    modifier = Modifier.fillMaxWidth(),
                )
                errorMessage?.let { err ->
                    Text(
                        text = err,
                        color = MaterialTheme.colorScheme.error,
                        style = MaterialTheme.typography.bodySmall,
                    )
                }
            }
        },
        confirmButton = {
            Button(
                enabled = rawJson.isNotBlank(),
                onClick = {
                    val result = onImport(rawJson)
                    if (result.isSuccess) {
                        onDismiss()
                    } else {
                        errorMessage = "JSON 格式無效：${result.exceptionOrNull()?.message ?: "請檢查內容"}"
                    }
                },
            ) {
                Text("匯入")
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("取消")
            }
        },
    )
}
