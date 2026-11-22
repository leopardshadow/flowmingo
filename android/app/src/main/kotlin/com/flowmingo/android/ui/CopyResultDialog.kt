package com.flowmingo.android.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.flowmingo.core.model.RecordingRecord

@Composable
public fun CopyResultDialog(
    record: RecordingRecord,
    onCopy: (String) -> Unit,
    onDismiss: () -> Unit,
) {
    var showRaw by remember(record.id) { mutableStateOf(false) }
    val polished = record.polishedText.orEmpty()
    val raw = record.rawTranscript.orEmpty()
    val activeText = if (showRaw) raw else polished

    AlertDialog(
        onDismissRequest = onDismiss,
        title = {
            Text(text = "轉錄結果（已存入歷史紀錄）")
        },
        text = {
            Column(
                verticalArrangement = Arrangement.spacedBy(10.dp),
                modifier = Modifier.verticalScroll(rememberScrollState()),
            ) {
                Row(
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    if (!showRaw) {
                        Button(onClick = { showRaw = false }, modifier = Modifier.weight(1f)) {
                            Text("潤飾後文字")
                        }
                        OutlinedButton(onClick = { showRaw = true }, modifier = Modifier.weight(1f)) {
                            Text("原始逐字稿")
                        }
                    } else {
                        OutlinedButton(onClick = { showRaw = false }, modifier = Modifier.weight(1f)) {
                            Text("潤飾後文字")
                        }
                        Button(onClick = { showRaw = true }, modifier = Modifier.weight(1f)) {
                            Text("原始逐字稿")
                        }
                    }
                }

                Surface(
                    color = MaterialTheme.colorScheme.surfaceVariant,
                    shape = MaterialTheme.shapes.medium,
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Text(
                        text = activeText.ifBlank { "（無語音內容）" },
                        style = MaterialTheme.typography.bodyLarge,
                        modifier = Modifier.padding(12.dp),
                    )
                }
            }
        },
        confirmButton = {
            Button(
                onClick = {
                    if (activeText.isNotBlank()) {
                        onCopy(activeText)
                    }
                    onDismiss()
                },
            ) {
                Text(if (showRaw) "複製原始逐字稿" else "一鍵複製潤飾文字")
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("關閉")
            }
        },
    )
}
