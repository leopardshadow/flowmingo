package com.flowmingo.android.service

import android.content.Context
import androidx.work.Constraints
import androidx.work.CoroutineWorker
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import com.flowmingo.android.FlowmingoApplication
import java.time.Duration
import java.time.Instant
import java.util.concurrent.TimeUnit

/**
 * WorkManager fallback worker guaranteeing pending recordings are retried once network connectivity returns,
 * even if the UI or IME process was stopped in the background.
 */
public class FlowmingoRetryWorker(
    appContext: Context,
    workerParams: WorkerParameters,
) : CoroutineWorker(appContext, workerParams) {
    override suspend fun doWork(): Result {
        val container = FlowmingoApplication.containerOrNull(applicationContext) ?: return Result.success()
        container.awaitBootstrap()
        container.coordinator.processDueRetries()
        container.notifyRecordingsChanged()

        val remaining = container.vault.fetchRetryableRecordings()
        if (remaining.isNotEmpty()) {
            val now = Instant.now()
            val earliestRetryAt = remaining.mapNotNull { it.nextRetryAt }.minOrNull()
            val delaySec =
                if (earliestRetryAt != null) {
                    Duration
                        .between(now, earliestRetryAt)
                        .seconds
                        .coerceIn(MIN_RETRY_DELAY_SECONDS, MAX_RETRY_DELAY_SECONDS)
                } else {
                    MIN_RETRY_DELAY_SECONDS
                }
            schedule(applicationContext, delaySeconds = delaySec)
        }
        return Result.success()
    }

    public companion object {
        private const val UNIQUE_WORK_NAME: String = "flowmingo_pending_retry"
        private const val MIN_RETRY_DELAY_SECONDS: Long = 2L
        private const val MAX_RETRY_DELAY_SECONDS: Long = 60L

        public fun schedule(
            context: Context,
            delaySeconds: Long = MIN_RETRY_DELAY_SECONDS,
        ) {
            val constraints =
                Constraints
                    .Builder()
                    .setRequiredNetworkType(NetworkType.CONNECTED)
                    .build()

            val request =
                OneTimeWorkRequestBuilder<FlowmingoRetryWorker>()
                    .setConstraints(constraints)
                    .setInitialDelay(delaySeconds.coerceAtLeast(0L), TimeUnit.SECONDS)
                    .build()

            runCatching {
                WorkManager
                    .getInstance(context.applicationContext)
                    .enqueueUniqueWork(UNIQUE_WORK_NAME, ExistingWorkPolicy.REPLACE, request)
            }
        }
    }
}
