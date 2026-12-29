package com.cleanyfin.tvcompanion

import android.content.Context
import android.content.ContextWrapper
import android.content.SharedPreferences
import android.media.FakeAudioManager
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class TvLiveMuteControllerTest {

    private class InMemorySharedPreferences : SharedPreferences {
        private val data = LinkedHashMap<String, Any?>()

        override fun getAll(): MutableMap<String, *> = LinkedHashMap(data)
        override fun getString(key: String?, defValue: String?): String? = data[key] as? String ?: defValue
        override fun getStringSet(key: String?, defValues: MutableSet<String>?): MutableSet<String>? = defValues
        override fun getInt(key: String?, defValue: Int): Int = data[key] as? Int ?: defValue
        override fun getLong(key: String?, defValue: Long): Long = data[key] as? Long ?: defValue
        override fun getFloat(key: String?, defValue: Float): Float = data[key] as? Float ?: defValue
        override fun getBoolean(key: String?, defValue: Boolean): Boolean = data[key] as? Boolean ?: defValue
        override fun contains(key: String?): Boolean = data.containsKey(key)
        override fun registerOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) = Unit
        override fun unregisterOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) = Unit

        override fun edit(): SharedPreferences.Editor = object : SharedPreferences.Editor {
            private val pending = LinkedHashMap<String, Any?>()
            private val removals = LinkedHashSet<String>()
            private var clearAll = false

            override fun putString(key: String?, value: String?) = apply { if (key != null) pending[key] = value }
            override fun putStringSet(key: String?, values: MutableSet<String>?) = this
            override fun putInt(key: String?, value: Int) = apply { if (key != null) pending[key] = value }
            override fun putLong(key: String?, value: Long) = apply { if (key != null) pending[key] = value }
            override fun putFloat(key: String?, value: Float) = apply { if (key != null) pending[key] = value }
            override fun putBoolean(key: String?, value: Boolean) = apply { if (key != null) pending[key] = value }
            override fun remove(key: String?) = apply { if (key != null) removals.add(key) }
            override fun clear() = apply { clearAll = true }
            override fun commit(): Boolean {
                if (clearAll) data.clear()
                for (k in removals) data.remove(k)
                data.putAll(pending)
                return true
            }
            override fun apply() {
                commit()
            }
        }
    }

    private class FakeContext(
        private val audioManager: FakeAudioManager,
        private val prefs: MutableMap<String, SharedPreferences> = LinkedHashMap(),
    ) : ContextWrapper(null) {
        override fun getApplicationContext(): Context = this
        override fun getSystemService(name: String): Any? =
            if (name == Context.AUDIO_SERVICE) audioManager else null
        override fun getSharedPreferences(name: String?, mode: Int): SharedPreferences =
            prefs.getOrPut(name ?: "default") { InMemorySharedPreferences() }
    }

    private fun field(target: Any, name: String) =
        target.javaClass.getDeclaredField(name).apply { isAccessible = true }

    private fun method(target: Any, name: String, vararg paramTypes: Class<*>) =
        target.javaClass.getDeclaredMethod(name, *paramTypes).apply { isAccessible = true }

    @Test
    fun networkOutagePastGraceWindowClearsAnchorAndStopsReMuting() {
        val audio = FakeAudioManager()
        val ctx = FakeContext(audio)
        val store = SecureTokenStore(ctx).apply {
            liveMuteEnabled = true
        }
        val controller = TvLiveMuteController(ctx, store, JellyfinClient())
        val engine = field(controller, "engine").get(controller) as LiveMuteEngine
        val gen = field(controller, "generation").getLong(controller)

        // Movie playing inside mute span [60_000, 90_000]; tick mutes the TV.
        engine.updatePlayback(
            LiveMuteEngine.PlaybackClockAnchor(
                itemId = "m1",
                anchorPositionMs = 65_000L,
                anchorElapsedMs = 0L,
                paused = false,
                runtimeMs = 120_000L,
            ),
            listOf(LiveMuteEngine.MuteSpan(60_000L, 90_000L)),
        )
        val runTick = method(controller, "runTickSafe", Long::class.javaPrimitiveType!!)
        val onTransientError = method(controller, "handleTransientPollError", Long::class.javaPrimitiveType!!)

        runTick.invoke(controller, gen)
        assertTrue("expected TV to mute on entering span", audio.muted)

        // Network outage past MAX_TRANSIENT_ANCHOR_AGE_MS (keepAnchor == false): must release mute AND clear anchor
        // so the 40ms tick loop does NOT immediately re-mute the TV or mute other apps later.
        onTransientError.invoke(controller, gen)
        assertFalse("expected TV to unmute when server is unreachable past grace window", audio.muted)
        assertNull("expected expired anchor to be cleared", engine.anchor)

        runTick.invoke(controller, gen)
        assertFalse("40ms tick must not re-mute TV after network outage cleared anchor", audio.muted)
    }

    @Test
    fun manualUnmuteMidSpanClearsOwnsMuteSoRestartDoesNotUndoLaterManualMute() {
        val audio = FakeAudioManager()
        val ctx = FakeContext(audio)
        val store = SecureTokenStore(ctx).apply {
            liveMuteEnabled = true
        }
        val controller = TvLiveMuteController(ctx, store, JellyfinClient())
        val engine = field(controller, "engine").get(controller) as LiveMuteEngine
        val gen = field(controller, "generation").getLong(controller)
        val runTick = method(controller, "runTickSafe", Long::class.javaPrimitiveType!!)

        engine.updatePlayback(
            LiveMuteEngine.PlaybackClockAnchor(
                itemId = "m1",
                anchorPositionMs = 65_000L,
                anchorElapsedMs = 0L,
                paused = false,
                runtimeMs = 120_000L,
            ),
            listOf(LiveMuteEngine.MuteSpan(60_000L, 90_000L)),
        )

        // Cleanyfin mutes the TV and records ownership.
        runTick.invoke(controller, gen)
        assertTrue(audio.muted)
        assertTrue(store.cleanyfinOwnsMute)

        // User manually unmutes the TV mid-span; next tick sees the override and must release ownership.
        audio.muted = false
        runTick.invoke(controller, gen)
        assertFalse("ownership flag must clear once user manually unmutes", store.cleanyfinOwnsMute)

        // Later, user manually mutes the TV and the service restarts: recovery must NOT unmute their manual mute.
        audio.muted = true
        TvLiveMuteController(ctx, store, JellyfinClient())
        assertTrue("restart must preserve user's own manual mute", audio.muted)
    }
}
