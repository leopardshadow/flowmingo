package com.flowmingo.android.data

import android.content.Context
import android.content.SharedPreferences
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import com.flowmingo.core.sync.DictionarySyncSettingsStore
import com.flowmingo.core.sync.GistTokenProvider
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.security.KeyStore
import java.time.Instant
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Encrypts and stores the user's GitHub Personal Access Token (gist scope) using Android Keystore
 * AES-256-GCM with a unique random IV on each write, alongside non-sensitive Gist sync metadata.
 */
public class KeystoreGistTokenStore(
    context: Context,
) : GistTokenProvider,
    DictionarySyncSettingsStore {
    private val securePrefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(SECURE_PREFS_NAME, Context.MODE_PRIVATE)
    private val syncPrefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(SYNC_PREFS_NAME, Context.MODE_PRIVATE)

    override suspend fun currentGistToken(): String? =
        withContext(Dispatchers.IO) {
            readTokenSync()
        }

    public fun saveToken(token: String) {
        val trimmed = token.trim()
        if (trimmed.isEmpty()) {
            clearToken()
            return
        }
        val secretKey = getOrCreateSecretKey()
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, secretKey)
        val iv = cipher.iv
        val ciphertext = cipher.doFinal(trimmed.toByteArray(Charsets.UTF_8))

        securePrefs
            .edit()
            .putString(KEY_TOKEN_IV, Base64.encodeToString(iv, Base64.NO_WRAP))
            .putString(KEY_TOKEN_CIPHERTEXT, Base64.encodeToString(ciphertext, Base64.NO_WRAP))
            .apply()
    }

    public fun clearToken() {
        securePrefs
            .edit()
            .remove(KEY_TOKEN_IV)
            .remove(KEY_TOKEN_CIPHERTEXT)
            .apply()
    }

    public fun hasToken(): Boolean =
        !securePrefs.getString(KEY_TOKEN_CIPHERTEXT, null).isNullOrEmpty() &&
            !securePrefs.getString(KEY_TOKEN_IV, null).isNullOrEmpty()

    public fun readTokenSync(): String? {
        val ivEncoded = securePrefs.getString(KEY_TOKEN_IV, null) ?: return null
        val cipherEncoded = securePrefs.getString(KEY_TOKEN_CIPHERTEXT, null) ?: return null
        return runCatching {
            val secretKey = loadExistingSecretKey() ?: return null
            val iv = Base64.decode(ivEncoded, Base64.NO_WRAP)
            val ciphertext = Base64.decode(cipherEncoded, Base64.NO_WRAP)
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, secretKey, GCMParameterSpec(GCM_TAG_BITS, iv))
            String(cipher.doFinal(ciphertext), Charsets.UTF_8)
        }.getOrNull()
    }

    override var gistId: String?
        get() = syncPrefs.getString(KEY_GIST_ID, null)?.trim()?.takeIf { it.isNotEmpty() }
        set(value) {
            val cleaned = value?.trim()?.takeIf { it.isNotEmpty() }
            val previous = gistId
            val editor = syncPrefs.edit()
            if (cleaned == null) {
                editor.remove(KEY_GIST_ID)
            } else {
                editor.putString(KEY_GIST_ID, cleaned)
            }
            if (cleaned != previous) {
                editor.remove(KEY_GIST_LAST_ETAG)
            }
            editor.apply()
        }

    override var gistAutoSyncEnabled: Boolean
        get() = syncPrefs.getBoolean(KEY_GIST_AUTO_SYNC_ENABLED, true)
        set(value) {
            syncPrefs.edit().putBoolean(KEY_GIST_AUTO_SYNC_ENABLED, value).apply()
        }

    override var gistLastETag: String?
        get() = syncPrefs.getString(KEY_GIST_LAST_ETAG, null)?.trim()?.takeIf { it.isNotEmpty() }
        set(value) {
            val cleaned = value?.trim()?.takeIf { it.isNotEmpty() }
            val editor = syncPrefs.edit()
            if (cleaned == null) {
                editor.remove(KEY_GIST_LAST_ETAG)
            } else {
                editor.putString(KEY_GIST_LAST_ETAG, cleaned)
            }
            editor.apply()
        }

    override var gistLastSyncedAt: Instant?
        get() =
            if (syncPrefs.contains(KEY_GIST_LAST_SYNCED_AT)) {
                val millis = syncPrefs.getLong(KEY_GIST_LAST_SYNCED_AT, Long.MIN_VALUE)
                if (millis == Long.MIN_VALUE) null else Instant.ofEpochMilli(millis)
            } else {
                null
            }
        set(value) {
            val editor = syncPrefs.edit()
            if (value == null) {
                editor.remove(KEY_GIST_LAST_SYNCED_AT)
            } else {
                editor.putLong(KEY_GIST_LAST_SYNCED_AT, value.toEpochMilli())
            }
            editor.apply()
        }

    private fun loadExistingSecretKey(): SecretKey? {
        val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        return keyStore.getKey(KEY_ALIAS, null) as? SecretKey
    }

    private fun getOrCreateSecretKey(): SecretKey {
        loadExistingSecretKey()?.let { return it }
        val keyGenerator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        val spec =
            KeyGenParameterSpec
                .Builder(
                    KEY_ALIAS,
                    KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
                ).setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .setRandomizedEncryptionRequired(true)
                .build()
        keyGenerator.init(spec)
        return keyGenerator.generateKey()
    }

    private companion object {
        private const val ANDROID_KEYSTORE: String = "AndroidKeyStore"
        private const val KEY_ALIAS: String = "flowmingo_github_gist_token_v1"
        private const val TRANSFORMATION: String = "AES/GCM/NoPadding"
        private const val GCM_TAG_BITS: Int = 128
        private const val SECURE_PREFS_NAME: String = "flowmingo_secure_keys"
        private const val KEY_TOKEN_IV: String = "github_gist_token_iv"
        private const val KEY_TOKEN_CIPHERTEXT: String = "github_gist_token_ciphertext"

        private const val SYNC_PREFS_NAME: String = "flowmingo_gist_sync"
        private const val KEY_GIST_ID: String = "gist_id"
        private const val KEY_GIST_AUTO_SYNC_ENABLED: String = "gist_auto_sync_enabled"
        private const val KEY_GIST_LAST_ETAG: String = "gist_last_etag"
        private const val KEY_GIST_LAST_SYNCED_AT: String = "gist_last_synced_at"
    }
}
