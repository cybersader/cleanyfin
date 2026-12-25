package com.cleanyfin.tvcompanion

import android.content.Context
import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyPermanentlyInvalidatedException
import android.security.keystore.KeyProperties
import android.util.Base64
import java.nio.charset.StandardCharsets
import java.security.KeyStore
import java.util.UUID
import javax.crypto.AEADBadTagException
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Hardware-backed AndroidKeyStore AES-256-GCM storage for the revocable Jellyfin
 * user access token obtained via Quick Connect, bound to the exact server URL it
 * was issued for so a token can never be sent to a different server.
 */
class SecureTokenStore(context: Context) {
    companion object {
        private const val KEYSTORE_PROVIDER = "AndroidKeyStore"
        private const val KEY_ALIAS = "cleanyfin_tv_token_key_v1"
        private const val TRANSFORMATION = "AES/GCM/NoPadding"
        private const val GCM_TAG_BITS = 128

        private const val SECURE_PREFS = "cleanyfin_tv_secure"
        private const val KEY_TOKEN_CT = "token_ct"
        private const val KEY_TOKEN_IV = "token_iv"
        private const val KEY_TOKEN_SERVER_URL = "token_server_url"

        private const val CONFIG_PREFS = "cleanyfin_tv_prefs"
        private const val KEY_SERVER_URL = "server_url"
        private const val KEY_USER_NAME = "user_name"
        private const val KEY_DEVICE_ID = "device_id"
        private const val KEY_TARGET_DEVICE_NAME = "target_device_name"
        private const val KEY_FOLLOW_ANY_VIEWER = "follow_any_viewer"
        private const val KEY_TRIGGER_KEY_CODE = "trigger_key_code"
        private const val KEY_TRIGGER_SCAN_CODE = "trigger_scan_code"
        private const val KEY_TRIGGER_MODE = "trigger_mode"
        private const val KEY_LIVE_MUTE_ENABLED = "live_mute_enabled"
        private const val KEY_LIVE_MUTE_PAD_MS = "live_mute_pad_ms"
        private const val KEY_OWNS_MUTE = "cleanyfin_owns_mute"
        private const val KEY_TOKEN_GENERATION = "token_generation"
        const val MODE_MODAL = "modal"
        const val MODE_INSTANT = "instant"
        const val DEFAULT_LIVE_MUTE_PAD_MS = 250L
    }

    private val securePrefs = context.applicationContext.getSharedPreferences(SECURE_PREFS, Context.MODE_PRIVATE)
    private val configPrefs = context.applicationContext.getSharedPreferences(CONFIG_PREFS, Context.MODE_PRIVATE)

    fun saveToken(boundServerUrl: String, token: String) {
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, getOrCreateSecretKey())
        val ct = cipher.doFinal(token.toByteArray(StandardCharsets.UTF_8))
        val iv = cipher.iv
        securePrefs.edit()
            .putString(KEY_TOKEN_CT, Base64.encodeToString(ct, Base64.NO_WRAP))
            .putString(KEY_TOKEN_IV, Base64.encodeToString(iv, Base64.NO_WRAP))
            .putString(KEY_TOKEN_SERVER_URL, boundServerUrl)
            .apply()
        val nextGen = configPrefs.getLong(KEY_TOKEN_GENERATION, 0L) + 1L
        configPrefs.edit().putLong(KEY_TOKEN_GENERATION, nextGen).apply()
    }

    /**
     * Fast main-thread check without touching AndroidKeyStore. Verifies a stored
     * ciphertext exists and is bound to expectedServerUrl.
     */
    fun hasStoredTokenFor(expectedServerUrl: String): Boolean {
        if (expectedServerUrl.isBlank()) return false
        val ct = securePrefs.getString(KEY_TOKEN_CT, null) ?: return false
        val iv = securePrefs.getString(KEY_TOKEN_IV, null) ?: return false
        val boundUrl = securePrefs.getString(KEY_TOKEN_SERVER_URL, null) ?: return false
        return ct.isNotBlank() && iv.isNotBlank() && boundUrl.equals(expectedServerUrl, ignoreCase = true)
    }

    /**
     * Decrypts the stored token ONLY if it was bound to expectedServerUrl.
     * Clears stored ciphertext only on permanent key/tag failure, not transient Keystore errors.
     */
    fun loadToken(expectedServerUrl: String): String? {
        if (expectedServerUrl.isBlank()) return null
        val boundUrl = securePrefs.getString(KEY_TOKEN_SERVER_URL, null) ?: return null
        if (!boundUrl.equals(expectedServerUrl, ignoreCase = true)) {
            return null
        }
        val ctB64 = securePrefs.getString(KEY_TOKEN_CT, null) ?: return null
        val ivB64 = securePrefs.getString(KEY_TOKEN_IV, null) ?: return null
        return try {
            val key = loadExistingSecretKey()
            if (key == null) {
                clearToken()
                return null
            }
            val ct = Base64.decode(ctB64, Base64.NO_WRAP)
            val iv = Base64.decode(ivB64, Base64.NO_WRAP)
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(GCM_TAG_BITS, iv))
            String(cipher.doFinal(ct), StandardCharsets.UTF_8)
        } catch (_: AEADBadTagException) {
            clearToken()
            null
        } catch (_: KeyPermanentlyInvalidatedException) {
            clearToken()
            null
        } catch (_: IllegalArgumentException) {
            clearToken()
            null
        } catch (_: Exception) {
            // Transient Keystore error: do not wipe a valid sign-in.
            null
        }
    }

    fun clearToken() {
        securePrefs.edit()
            .remove(KEY_TOKEN_CT)
            .remove(KEY_TOKEN_IV)
            .remove(KEY_TOKEN_SERVER_URL)
            .apply()
        val nextGen = configPrefs.getLong(KEY_TOKEN_GENERATION, 0L) + 1L
        configPrefs.edit()
            .remove(KEY_USER_NAME)
            .putLong(KEY_TOKEN_GENERATION, nextGen)
            .apply()
    }

    /** Clears stored token ONLY if it still matches [expectedServerUrl] and [expectedToken] so stale 401s cannot wipe a newer sign-in. */
    @Synchronized
    fun clearTokenIfMatches(expectedServerUrl: String, expectedToken: String): Boolean {
        val current = loadToken(expectedServerUrl) ?: return false
        if (current != expectedToken) return false
        clearToken()
        return true
    }

    val tokenGeneration: Long
        get() = configPrefs.getLong(KEY_TOKEN_GENERATION, 0L)

    /**
     * Synchronous crash-recovery flag persisted via commit() before muting STREAM_MUSIC so a restart after a crash,
     * force-stop, or app update mid-span always restores TV sound.
     */
    var cleanyfinOwnsMute: Boolean
        get() = configPrefs.getBoolean(KEY_OWNS_MUTE, false)
        set(value) {
            configPrefs.edit().putBoolean(KEY_OWNS_MUTE, value).commit()
        }

    var serverUrl: String
        get() = configPrefs.getString(KEY_SERVER_URL, "").orEmpty()
        set(value) = configPrefs.edit().putString(KEY_SERVER_URL, value).apply()

    var userName: String
        get() = configPrefs.getString(KEY_USER_NAME, "").orEmpty()
        set(value) = configPrefs.edit().putString(KEY_USER_NAME, value).apply()

    var targetDeviceName: String
        get() = configPrefs.getString(KEY_TARGET_DEVICE_NAME, "").orEmpty()
        set(value) = configPrefs.edit().putString(KEY_TARGET_DEVICE_NAME, value.trim()).apply()

    /** True once a name was saved, even an empty one, so an automatic match never replaces a choice. */
    fun hasChosenTvName(): Boolean = configPrefs.contains(KEY_TARGET_DEVICE_NAME)

    /** Follow whoever is watching on this TV (needs an administrator sign-in), or only the signed-in account. */
    var followAnyViewer: Boolean
        get() = configPrefs.getBoolean(KEY_FOLLOW_ANY_VIEWER, true)
        set(value) = configPrefs.edit().putBoolean(KEY_FOLLOW_ANY_VIEWER, value).apply()

    var triggerKeyCode: Int
        get() = configPrefs.getInt(KEY_TRIGGER_KEY_CODE, KeyBindingPolicy.UNBOUND)
        set(value) = configPrefs.edit().putInt(KEY_TRIGGER_KEY_CODE, value).apply()

    var triggerScanCode: Int
        get() = configPrefs.getInt(KEY_TRIGGER_SCAN_CODE, KeyBindingPolicy.UNBOUND)
        set(value) = configPrefs.edit().putInt(KEY_TRIGGER_SCAN_CODE, value).apply()

    /** "modal" = single press opens Quick Menu (default); "instant" = silent mark on tap, Quick Menu on hold. */
    var triggerMode: String
        get() = configPrefs.getString(KEY_TRIGGER_MODE, MODE_MODAL) ?: MODE_MODAL
        set(value) {
            val normalized = if (value == MODE_INSTANT) MODE_INSTANT else MODE_MODAL
            configPrefs.edit().putString(KEY_TRIGGER_MODE, normalized).apply()
        }

    /** Opt-in experimental live profanity muting via Android AudioManager STREAM_MUSIC. Default false. */
    var liveMuteEnabled: Boolean
        get() = configPrefs.getBoolean(KEY_LIVE_MUTE_ENABLED, false)
        set(value) = configPrefs.edit().putBoolean(KEY_LIVE_MUTE_ENABLED, value).apply()

    /** Symmetric timing cushion (ms) added before/after each mute span on TV (0..1500, default 250). */
    var liveMutePadMs: Long
        get() = configPrefs.getLong(KEY_LIVE_MUTE_PAD_MS, DEFAULT_LIVE_MUTE_PAD_MS)
            .coerceIn(LiveMuteEngine.MIN_PAD_MS, LiveMuteEngine.MAX_PAD_MS)
        set(value) {
            val clamped = value.coerceIn(LiveMuteEngine.MIN_PAD_MS, LiveMuteEngine.MAX_PAD_MS)
            configPrefs.edit().putLong(KEY_LIVE_MUTE_PAD_MS, clamped).apply()
        }

    fun hasTriggerButton(): Boolean =
        triggerKeyCode != KeyBindingPolicy.UNBOUND || triggerScanCode != KeyBindingPolicy.UNBOUND

    fun setTriggerButton(keyCode: Int, scanCode: Int) {
        configPrefs.edit()
            .putInt(KEY_TRIGGER_KEY_CODE, keyCode)
            .putInt(KEY_TRIGGER_SCAN_CODE, if (keyCode > 0) 0 else scanCode)
            .apply()
    }

    fun clearTriggerButton() {
        configPrefs.edit()
            .putInt(KEY_TRIGGER_KEY_CODE, KeyBindingPolicy.UNBOUND)
            .putInt(KEY_TRIGGER_SCAN_CODE, KeyBindingPolicy.UNBOUND)
            .apply()
    }

    fun getOrCreateDeviceId(): String {
        val existing = configPrefs.getString(KEY_DEVICE_ID, null)
        if (!existing.isNullOrBlank()) return existing
        val created = "cleanyfin-tv-" + UUID.randomUUID().toString().replace("-", "").take(16)
        configPrefs.edit().putString(KEY_DEVICE_ID, created).apply()
        return created
    }

    fun clientDeviceName(): String {
        val model = Build.MODEL?.trim().orEmpty()
        return if (model.isNotEmpty()) "Cleanyfin ($model)" else "Cleanyfin TV"
    }

    private fun loadExistingSecretKey(): SecretKey? {
        val ks = KeyStore.getInstance(KEYSTORE_PROVIDER).apply { load(null) }
        return (ks.getEntry(KEY_ALIAS, null) as? KeyStore.SecretKeyEntry)?.secretKey
    }

    private fun getOrCreateSecretKey(): SecretKey {
        loadExistingSecretKey()?.let { return it }
        val spec = KeyGenParameterSpec.Builder(
            KEY_ALIAS,
            KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
        )
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .setRandomizedEncryptionRequired(true)
            .build()
        val keyGen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE_PROVIDER)
        keyGen.init(spec)
        return keyGen.generateKey()
    }
}
