package com.flowmingo.android.service

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import com.flowmingo.core.coordinator.DictationCoordinator
import com.flowmingo.core.retry.NetworkConnectivity
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Monitors Android network reachability via [ConnectivityManager.NetworkCallback]
 * and immediately wakes up [DictationCoordinator] on offline -> online transitions.
 */
public class NetworkConnectivityMonitor(
    context: Context,
    private val coordinator: DictationCoordinator,
    private val scope: CoroutineScope,
    private val onRetryCompleted: () -> Unit = {},
) {
    private val connectivityManager: ConnectivityManager? =
        context.applicationContext.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager

    private val registered: AtomicBoolean = AtomicBoolean(false)
    private val mutableIsOnline: MutableStateFlow<Boolean> = MutableStateFlow(queryCurrentOnlineState())
    public val isOnline: StateFlow<Boolean> = mutableIsOnline.asStateFlow()

    private val networkCallback: ConnectivityManager.NetworkCallback =
        object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) {
                updateConnectivity(online = true)
            }

            override fun onCapabilitiesChanged(
                network: Network,
                networkCapabilities: NetworkCapabilities,
            ) {
                val hasInternet = networkCapabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                if (hasInternet) {
                    updateConnectivity(online = true)
                }
            }

            override fun onLost(network: Network) {
                val stillOnline = queryCurrentOnlineState()
                updateConnectivity(online = stillOnline)
            }
        }

    public fun start() {
        val manager = connectivityManager ?: return
        if (!registered.compareAndSet(false, true)) {
            return
        }
        val initialOnline = queryCurrentOnlineState()
        mutableIsOnline.value = initialOnline
        scope.launch {
            coordinator.handleConnectivityChange(
                if (initialOnline) NetworkConnectivity.ONLINE else NetworkConnectivity.OFFLINE,
            )
        }
        val request =
            NetworkRequest
                .Builder()
                .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                .build()
        runCatching {
            manager.registerNetworkCallback(request, networkCallback)
        }.onFailure {
            registered.set(false)
        }
    }

    public fun stop() {
        val manager = connectivityManager ?: return
        if (registered.compareAndSet(true, false)) {
            runCatching { manager.unregisterNetworkCallback(networkCallback) }
        }
    }

    private fun updateConnectivity(online: Boolean) {
        val previous = mutableIsOnline.value
        mutableIsOnline.value = online
        if (previous == online) {
            return
        }
        scope.launch {
            val connectivity = if (online) NetworkConnectivity.ONLINE else NetworkConnectivity.OFFLINE
            val results = coordinator.handleConnectivityChange(connectivity)
            if (results.isNotEmpty()) {
                onRetryCompleted()
            }
        }
    }

    private fun queryCurrentOnlineState(): Boolean {
        val manager = connectivityManager ?: return true
        val activeNetwork = manager.activeNetwork ?: return false
        val capabilities = manager.getNetworkCapabilities(activeNetwork) ?: return false
        return capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
    }
}
