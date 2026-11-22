package com.flowmingo.android.service

import android.Manifest
import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import com.flowmingo.android.R
import com.flowmingo.android.ui.MainActivity
import com.flowmingo.core.model.RecordingRecord

/**
 * Android 14/15 compliant microphone foreground service keeping long recordings alive
 * and delivering copyable notifications when delayed retries complete or no input field is active.
 */
public class FlowmingoRecordingService : Service() {
    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        ensureNotificationChannels(this)
    }

    override fun onStartCommand(
        intent: Intent?,
        flags: Int,
        startId: Int,
    ): Int {
        ensureNotificationChannels(this)
        if (intent?.action == ACTION_START_FOREGROUND) {
            val micName = intent.getStringExtra(EXTRA_MIC_NAME).orEmpty().ifBlank { "麥克風" }
            val notification = buildRecordingNotification(micName)
            val serviceType =
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
                } else {
                    0
                }
            runCatching {
                ServiceCompat.startForeground(this, RECORDING_NOTIFICATION_ID, notification, serviceType)
            }
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }

    private fun buildRecordingNotification(micName: String): Notification {
        val openAppIntent =
            Intent(this, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            }
        val contentPendingIntent =
            PendingIntent.getActivity(
                this,
                0,
                openAppIntent,
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
            )

        return NotificationCompat
            .Builder(this, CHANNEL_RECORDING_ID)
            .setSmallIcon(R.drawable.ic_mic_notification)
            .setContentTitle("Flowmingo 正在錄音")
            .setContentText("輸入裝置：$micName（零遺失即時寫入中）")
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setContentIntent(contentPendingIntent)
            .build()
    }

    public companion object {
        public const val CHANNEL_RECORDING_ID: String = "flowmingo_recording"
        public const val CHANNEL_RESULTS_ID: String = "flowmingo_results"

        private const val RECORDING_NOTIFICATION_ID: Int = 1001
        private const val RESULT_NOTIFICATION_BASE_ID: Int = 2000

        private const val ACTION_START_FOREGROUND: String = "com.flowmingo.android.action.START_FOREGROUND"
        private const val EXTRA_MIC_NAME: String = "extra_mic_name"

        public fun ensureNotificationChannels(context: Context) {
            val manager = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
            val recordingChannel =
                NotificationChannel(
                    CHANNEL_RECORDING_ID,
                    context.getString(R.string.channel_recording_name),
                    NotificationManager.IMPORTANCE_LOW,
                ).apply {
                    description = context.getString(R.string.channel_recording_description)
                    setShowBadge(false)
                }

            val resultsChannel =
                NotificationChannel(
                    CHANNEL_RESULTS_ID,
                    context.getString(R.string.channel_results_name),
                    NotificationManager.IMPORTANCE_HIGH,
                ).apply {
                    description = context.getString(R.string.channel_results_description)
                }

            manager.createNotificationChannel(recordingChannel)
            manager.createNotificationChannel(resultsChannel)
        }

        public fun startRecordingForeground(
            context: Context,
            micName: String,
        ) {
            val hasMicPermission =
                ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO) ==
                    PackageManager.PERMISSION_GRANTED
            if (!hasMicPermission) {
                return
            }
            val intent =
                Intent(context, FlowmingoRecordingService::class.java).apply {
                    action = ACTION_START_FOREGROUND
                    putExtra(EXTRA_MIC_NAME, micName)
                }
            runCatching {
                ContextCompat.startForegroundService(context, intent)
            }
        }

        public fun stopRecordingForeground(context: Context) {
            runCatching {
                context.stopService(Intent(context, FlowmingoRecordingService::class.java))
            }
        }

        @SuppressLint("MissingPermission")
        public fun showCopyResultNotification(
            context: Context,
            record: RecordingRecord,
            isDelayedRetry: Boolean,
        ) {
            ensureNotificationChannels(context)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                val granted =
                    ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) ==
                        PackageManager.PERMISSION_GRANTED
                if (!granted) {
                    return
                }
            }

            val textToCopy = record.polishedText?.takeIf { it.isNotBlank() } ?: record.rawTranscript.orEmpty()
            if (textToCopy.isBlank()) {
                return
            }

            val notificationId = RESULT_NOTIFICATION_BASE_ID + (record.id.hashCode() and 0x7FFF)
            val copyIntent =
                Intent(context, CopyTextBroadcastReceiver::class.java).apply {
                    action = CopyTextBroadcastReceiver.ACTION_COPY_TEXT
                    putExtra(CopyTextBroadcastReceiver.EXTRA_COPY_TEXT, textToCopy)
                    putExtra(CopyTextBroadcastReceiver.EXTRA_NOTIFICATION_ID, notificationId)
                }
            val copyPendingIntent =
                PendingIntent.getBroadcast(
                    context,
                    notificationId,
                    copyIntent,
                    PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
                )

            val openIntent =
                Intent(context, MainActivity::class.java).apply {
                    flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
                }
            val openPendingIntent =
                PendingIntent.getActivity(
                    context,
                    notificationId + 1,
                    openIntent,
                    PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
                )

            val title = if (isDelayedRetry) "補轉錄完成，點此複製" else "轉錄完成（未偵測到輸入框）"
            val notification =
                NotificationCompat
                    .Builder(context, CHANNEL_RESULTS_ID)
                    .setSmallIcon(R.drawable.ic_mic_notification)
                    .setContentTitle(title)
                    .setContentText(textToCopy)
                    .setStyle(NotificationCompat.BigTextStyle().bigText(textToCopy))
                    .setAutoCancel(true)
                    .setPriority(NotificationCompat.PRIORITY_HIGH)
                    .setContentIntent(openPendingIntent)
                    .addAction(0, "一鍵複製", copyPendingIntent)
                    .build()

            runCatching {
                NotificationManagerCompat.from(context).notify(notificationId, notification)
            }
        }
    }
}
