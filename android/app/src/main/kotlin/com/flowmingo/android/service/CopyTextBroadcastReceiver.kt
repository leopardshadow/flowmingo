package com.flowmingo.android.service

import android.content.BroadcastReceiver
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.widget.Toast
import androidx.core.app.NotificationManagerCompat

/**
 * Non-exported broadcast receiver handling one-click copy actions from result notifications
 * without starting a background Service on Android 12+.
 */
public class CopyTextBroadcastReceiver : BroadcastReceiver() {
    override fun onReceive(
        context: Context,
        intent: Intent?,
    ) {
        if (intent?.action != ACTION_COPY_TEXT) {
            return
        }
        val text = intent.getStringExtra(EXTRA_COPY_TEXT).orEmpty()
        val notificationId = intent.getIntExtra(EXTRA_NOTIFICATION_ID, -1)
        if (text.isNotEmpty()) {
            val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
            clipboard?.setPrimaryClip(ClipData.newPlainText("Flowmingo", text))
            Toast.makeText(context.applicationContext, "已複製轉錄文字", Toast.LENGTH_SHORT).show()
        }
        if (notificationId >= 0) {
            NotificationManagerCompat.from(context).cancel(notificationId)
        }
    }

    public companion object {
        public const val ACTION_COPY_TEXT: String = "com.flowmingo.android.action.COPY_TEXT"
        public const val EXTRA_COPY_TEXT: String = "extra_copy_text"
        public const val EXTRA_NOTIFICATION_ID: String = "extra_notification_id"
    }
}
