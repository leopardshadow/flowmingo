package com.flowmingo.android

import android.app.Application
import android.content.Context

/**
 * Android [Application] initializing the singleton [FlowmingoAppContainer].
 */
public class FlowmingoApplication : Application() {
    public lateinit var container: FlowmingoAppContainer
        private set

    override fun onCreate() {
        super.onCreate()
        container = FlowmingoAppContainer(this)
        container.start()
    }

    public companion object {
        public fun containerOrNull(context: Context): FlowmingoAppContainer? =
            (context.applicationContext as? FlowmingoApplication)?.container
    }
}
