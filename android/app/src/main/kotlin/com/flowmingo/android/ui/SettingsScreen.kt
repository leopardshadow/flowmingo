package com.flowmingo.android.ui

import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Visibility
import androidx.compose.material.icons.filled.VisibilityOff
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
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
import com.flowmingo.android.audio.AndroidAudioCaptureEngine
import com.flowmingo.android.data.AppPreferences
import com.flowmingo.android.ui.theme.EmeraldSuccess
import java.util.Locale

@Composable
public fun SettingsScreen(
    uiState: FlowmingoUiState,
    hasMicPermission: Boolean,
    hasNotificationPermission: Boolean,
    onSaveApiKey: (String) -> Unit,
    onClearApiKey: () -> Unit,
    onTestConnection: (String) -> Unit,
    onSelectModel: (String) -> Unit,
    onRefreshInputDevices: () -> Unit,
    onSelectInputDevice: (Int?) -> Unit,
    onCleanupCompletedAudio: () -> Unit,
    onRequestMicPermission: () -> Unit,
    onRequestNotificationPermission: () -> Unit,
    onOpenImeSettings: () -> Unit,
    onShowImePicker: () -> Unit,
    modifier: Modifier = Modifier,
) {
    var draftApiKey by remember { mutableStateOf("") }
    var showApiKey by remember { mutableStateOf(false) }
    var customModelDraft by remember(uiState.selectedModel) {
        mutableStateOf(
            if (uiState.selectedModel in AppPreferences.PRESET_MODELS) "" else uiState.selectedModel,
        )
    }
    var showCleanupConfirm by remember { mutableStateOf(false) }

    Column(
        verticalArrangement = Arrangement.spacedBy(14.dp),
        modifier =
            modifier
                .fillMaxSize()
                .verticalScroll(rememberScrollState())
                .padding(horizontal = 16.dp, vertical = 12.dp),
    ) {
        // 1. Gemini API Key Card
        Card(modifier = Modifier.fillMaxWidth()) {
            Column(
                verticalArrangement = Arrangement.spacedBy(10.dp),
                modifier = Modifier.padding(16.dp),
            ) {
                Text(
                    text = "Gemini API Key（Android Keystore AES-256-GCM 加密）",
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.SemiBold,
                )
                Text(
                    text = if (uiState.hasApiKey) "狀態：已安全儲存加密金鑰" else "狀態：尚未設定 API Key",
                    style = MaterialTheme.typography.bodySmall,
                    color = if (uiState.hasApiKey) EmeraldSuccess else MaterialTheme.colorScheme.error,
                )
                OutlinedTextField(
                    value = draftApiKey,
                    onValueChange = { draftApiKey = it },
                    label = { Text("輸入或更新 Gemini API Key") },
                    singleLine = true,
                    visualTransformation =
                        if (showApiKey) VisualTransformation.None else PasswordVisualTransformation(),
                    trailingIcon = {
                        IconButton(onClick = { showApiKey = !showApiKey }) {
                            Icon(
                                imageVector = if (showApiKey) Icons.Filled.VisibilityOff else Icons.Filled.Visibility,
                                contentDescription = "切換顯示金鑰",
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
                        enabled = draftApiKey.isNotBlank(),
                        onClick = {
                            onSaveApiKey(draftApiKey)
                            draftApiKey = ""
                        },
                        modifier = Modifier.weight(1f),
                    ) {
                        Text("儲存金鑰")
                    }
                    OutlinedButton(
                        enabled = !uiState.isTestingConnection && (uiState.hasApiKey || draftApiKey.isNotBlank()),
                        onClick = { onTestConnection(draftApiKey) },
                        modifier = Modifier.weight(1f),
                    ) {
                        Text(if (uiState.isTestingConnection) "測試中..." else "測試連線")
                    }
                    if (uiState.hasApiKey) {
                        TextButton(onClick = onClearApiKey) {
                            Text("清除")
                        }
                    }
                }
                uiState.connectionTestMessage?.let { msg ->
                    Text(
                        text = msg,
                        style = MaterialTheme.typography.bodySmall,
                        color =
                            when (uiState.connectionTestSucceeded) {
                                true -> EmeraldSuccess
                                false -> MaterialTheme.colorScheme.error
                                null -> MaterialTheme.colorScheme.onSurfaceVariant
                            },
                    )
                }
            }
        }

        // 2. Gemini Model Picker Card
        Card(modifier = Modifier.fillMaxWidth()) {
            Column(
                verticalArrangement = Arrangement.spacedBy(10.dp),
                modifier = Modifier.padding(16.dp),
            ) {
                Text(
                    text = "AI 轉錄模型（目前：${uiState.selectedModel}）",
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.SemiBold,
                )
                Row(
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                ) {
                    AppPreferences.PRESET_MODELS.forEach { model ->
                        FilterChip(
                            selected = uiState.selectedModel == model,
                            onClick = { onSelectModel(model) },
                            label = { Text(model) },
                        )
                    }
                }
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    OutlinedTextField(
                        value = customModelDraft,
                        onValueChange = { customModelDraft = it },
                        label = { Text("自訂模型 ID") },
                        placeholder = { Text("例如：gemini-3.5-flash-lite") },
                        singleLine = true,
                        modifier = Modifier.weight(1f),
                    )
                    OutlinedButton(
                        enabled = customModelDraft.isNotBlank(),
                        onClick = { onSelectModel(customModelDraft) },
                    ) {
                        Text("套用")
                    }
                }
            }
        }

        // 3. Audio Input Source Card
        Card(modifier = Modifier.fillMaxWidth()) {
            Column(
                verticalArrangement = Arrangement.spacedBy(8.dp),
                modifier = Modifier.padding(16.dp),
            ) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text(
                        text = "音訊輸入來源（麥克風）",
                        style = MaterialTheme.typography.titleSmall,
                        fontWeight = FontWeight.SemiBold,
                    )
                    IconButton(onClick = onRefreshInputDevices) {
                        Icon(imageVector = Icons.Filled.Refresh, contentDescription = "重新掃描麥克風")
                    }
                }
                Row(
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                ) {
                    FilterChip(
                        selected = uiState.selectedInputDeviceId == null,
                        onClick = { onSelectInputDevice(null) },
                        label = { Text(AndroidAudioCaptureEngine.DEFAULT_MIC_NAME) },
                    )
                    uiState.inputDevices.forEach { device ->
                        FilterChip(
                            selected = uiState.selectedInputDeviceId == device.id,
                            onClick = { onSelectInputDevice(device.id) },
                            label = { Text(device.name) },
                        )
                    }
                }
            }
        }

        // 4. Permissions & Android Voice IME Card
        Card(modifier = Modifier.fillMaxWidth()) {
            Column(
                verticalArrangement = Arrangement.spacedBy(10.dp),
                modifier = Modifier.padding(16.dp),
            ) {
                Text(
                    text = "權限與系統語音鍵盤（Android Voice IME）",
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.SemiBold,
                )
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text(
                        text = if (hasMicPermission) "麥克風權限：已授權" else "麥克風權限：未授權",
                        color = if (hasMicPermission) EmeraldSuccess else MaterialTheme.colorScheme.error,
                    )
                    if (!hasMicPermission) {
                        Button(onClick = onRequestMicPermission) {
                            Text("立即授權")
                        }
                    }
                }
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text(
                        text = if (hasNotificationPermission) "通知權限：已授權" else "通知權限：未授權（用於補送通知）",
                        color =
                            if (hasNotificationPermission) {
                                EmeraldSuccess
                            } else {
                                MaterialTheme.colorScheme.onSurfaceVariant
                            },
                    )
                    if (!hasNotificationPermission) {
                        OutlinedButton(onClick = onRequestNotificationPermission) {
                            Text("授權通知")
                        }
                    }
                }
                Row(
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Button(
                        onClick = onOpenImeSettings,
                        modifier = Modifier.weight(1f),
                    ) {
                        Icon(imageVector = Icons.Filled.Keyboard, contentDescription = null)
                        Text(" 啟用語音鍵盤")
                    }
                    OutlinedButton(
                        onClick = onShowImePicker,
                        modifier = Modifier.weight(1f),
                    ) {
                        Text("切換輸入法")
                    }
                }
            }
        }

        // 5. Storage & Completed-Only Cleanup Card
        Card(modifier = Modifier.fillMaxWidth()) {
            Column(
                verticalArrangement = Arrangement.spacedBy(8.dp),
                modifier = Modifier.padding(16.dp),
            ) {
                Text(
                    text = "零遺失錄音儲存空間",
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.SemiBold,
                )
                val totalMb = uiState.storageSummary.totalAudioBytes / (1024.0 * 1024.0)
                Text(
                    text =
                        String.format(
                            Locale.US,
                            "總紀錄：%d 筆  •  已完成含音檔：%d 筆  •  音檔總空間：%.2f MB",
                            uiState.storageSummary.totalRecordings,
                            uiState.storageSummary.completedWithAudioCount,
                            totalMb,
                        ),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                OutlinedButton(
                    enabled = uiState.storageSummary.completedWithAudioCount > 0,
                    onClick = { showCleanupConfirm = true },
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text("清理已完成紀錄的音檔（保留所有文字與未完成音檔）")
                }
            }
        }

        Spacer(modifier = Modifier.height(84.dp))
    }

    if (showCleanupConfirm) {
        AlertDialog(
            onDismissRequest = { showCleanupConfirm = false },
            title = { Text("確認清理已完成音檔？") },
            text = {
                Text("此操作只會刪除狀態為「已完成」的音檔，文字紀錄以及所有待重試、已取消的音檔都會完整保留。")
            },
            confirmButton = {
                Button(
                    onClick = {
                        onCleanupCompletedAudio()
                        showCleanupConfirm = false
                    },
                ) {
                    Text("確認清理")
                }
            },
            dismissButton = {
                TextButton(onClick = { showCleanupConfirm = false }) {
                    Text("取消")
                }
            },
        )
    }
}
