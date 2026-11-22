package com.flowmingo.android.ime

import com.flowmingo.core.coordinator.FocusDetector
import com.flowmingo.core.coordinator.TextInserter
import com.flowmingo.core.model.FocusContext
import java.util.concurrent.atomic.AtomicReference

/**
 * Abstraction over Android [android.view.inputmethod.InputConnection] so IME focus & commit logic
 * can be verified cleanly in Robolectric and unit tests.
 */
public interface ImeConnectionHandle {
    public val targetPackageName: String?

    public fun isConnected(): Boolean

    public fun commitText(text: String): Boolean
}

/**
 * Bridges Android Voice IME [android.view.inputmethod.InputConnection] into [FocusDetector]
 * and [TextInserter] for [com.flowmingo.core.coordinator.DictationCoordinator].
 */
public class ImeBridge :
    FocusDetector,
    TextInserter {
    private val activeHandle: AtomicReference<ImeConnectionHandle?> = AtomicReference(null)

    public fun attach(handle: ImeConnectionHandle) {
        activeHandle.set(handle)
    }

    public fun detach(handle: ImeConnectionHandle? = null) {
        if (handle == null) {
            activeHandle.set(null)
        } else {
            activeHandle.compareAndSet(handle, null)
        }
    }

    public fun isAttachedAndConnected(): Boolean = activeHandle.get()?.isConnected() == true

    override suspend fun currentFocus(): FocusContext {
        val handle = activeHandle.get()
        if (handle != null && handle.isConnected()) {
            return FocusContext(
                isTextInputFocused = true,
                appBundleId = handle.targetPackageName,
            )
        }
        return FocusContext(
            isTextInputFocused = false,
            appBundleId = null,
        )
    }

    override suspend fun insertText(text: String) {
        val handle = activeHandle.get()
        if (handle == null || !handle.isConnected()) {
            throw IllegalStateException("No active InputConnection available for IME commitText")
        }
        val committed = handle.commitText(text)
        if (!committed) {
            throw IllegalStateException("InputConnection.commitText returned false")
        }
    }
}
