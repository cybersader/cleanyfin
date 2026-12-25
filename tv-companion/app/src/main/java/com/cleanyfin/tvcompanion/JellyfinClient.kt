package com.cleanyfin.tvcompanion

import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder
import java.nio.charset.StandardCharsets
import java.security.SecureRandom
import java.time.Instant
import java.time.format.DateTimeFormatter
import java.util.Locale

/**
 * Minimal zero-dependency HTTP client for Jellyfin Quick Connect authentication,
 * Cleanyfin's server-side quick-capture endpoint, and capture-v1 scene spans.
 *
 * Security invariants:
 * - Never follows HTTP redirects automatically (prevents leaking the user token
 *   across hosts or downgrading HTTPS -> HTTP).
 * - Caps all response reads at MAX_RESPONSE_BYTES.
 * - Escapes all Jellyfin Authorization header parameters to prevent header injection.
 */
class JellyfinClient(
    private val connectTimeoutMs: Int = 5_000,
    private val readTimeoutMs: Int = 8_000,
) {
    companion object {
        const val CLIENT_NAME = "Cleanyfin TV Companion"
        const val CLIENT_VERSION = "0.2.0"
        const val MAX_RESPONSE_BYTES = 128 * 1024
        const val TICKS_PER_MS = 10_000L
        const val STALE_PLAYING_MS = 60_000L
        const val STALE_PAUSED_MS = 5 * 60_000L
        const val REACTION_MS = 5_000L
        const val AFTER_MS = 1_500L
        const val MAX_WINDOW_MS = 600_000L
        private val secureRandom = SecureRandom()

        fun formatTimestampMs(ms: Long): String {
            val totalSeconds = maxOf(0L, ms) / 1000L
            val h = totalSeconds / 3600L
            val m = (totalSeconds % 3600L) / 60L
            val s = totalSeconds % 60L
            return if (h > 0) {
                String.format(Locale.US, "%d:%02d:%02d", h, m, s)
            } else {
                String.format(Locale.US, "%02d:%02d", m, s)
            }
        }

        fun buildAuthorizationHeader(
            deviceName: String,
            deviceId: String,
            token: String? = null,
        ): String {
            val sb = StringBuilder("MediaBrowser ")
            sb.append("Client=\"").append(escapeHeaderParam(CLIENT_NAME)).append("\", ")
            sb.append("Device=\"").append(escapeHeaderParam(deviceName.ifBlank { "Android TV" })).append("\", ")
            sb.append("DeviceId=\"").append(escapeHeaderParam(deviceId.ifBlank { "cleanyfin-tv" })).append("\", ")
            sb.append("Version=\"").append(escapeHeaderParam(CLIENT_VERSION)).append("\"")
            if (!token.isNullOrBlank()) {
                sb.append(", Token=\"").append(escapeHeaderParam(token)).append("\"")
            }
            return sb.toString()
        }

        internal fun escapeHeaderParam(value: String): String {
            val sb = StringBuilder(value.length)
            for (ch in value) {
                val code = ch.code
                if (code < 0x20 || code > 0x7E) continue
                if (ch == '\\' || ch == '"') {
                    sb.append('\\')
                }
                sb.append(ch)
            }
            return sb.toString()
        }

        internal fun toRef(text: String): String {
            val cleaned = text.replace(Regex("[^A-Za-z0-9:._-]"), "")
            val prefixed = if (cleaned.isNotEmpty() && cleaned[0].isLetterOrDigit()) cleaned else "x$cleaned"
            return prefixed.take(256)
        }

        internal fun newCaptureRef(nowMs: Long): String {
            val rand = (secureRandom.nextInt() and Int.MAX_VALUE).toString(36).padStart(6, '0').takeLast(6)
            return "cap:${nowMs.toString(36)}$rand"
        }

        internal fun parseQuickCaptureResponse(
            statusCode: Int,
            body: String,
            @Suppress("UNUSED_PARAMETER") requestedMode: String,
        ): QuickCaptureOutcome {
            if (statusCode == 401) {
                return QuickCaptureOutcome.AuthExpired
            }
            if (statusCode == 429) {
                return QuickCaptureOutcome.Refused("RateLimited", "Too many marks, slow down")
            }
            val json = try {
                if (body.isBlank()) JSONObject() else JSONObject(body)
            } catch (_: Exception) {
                return when {
                    statusCode == 403 -> QuickCaptureOutcome.Refused("Forbidden", "Not allowed to mark in this household")
                    statusCode in 200..299 -> QuickCaptureOutcome.TransientError("Invalid server reply")
                    else -> QuickCaptureOutcome.Refused("Http$statusCode", "Server error ($statusCode)")
                }
            }
            if (statusCode in 200..299) {
                val status = json.optString("status", "")
                val handoffActive = json.optBoolean("handoffActive", false)
                val atMs = if (json.has("atMs") && !json.isNull("atMs")) json.optLong("atMs", -1L).takeIf { it >= 0L } else null
                val itemName = json.optString("itemName", "").ifBlank { null }
                if (handoffActive) {
                    return QuickCaptureOutcome.HandoffArmed(
                        alreadyStored = status == "already-stored",
                        atMs = atMs,
                        itemName = itemName,
                    )
                }
                return if (status == "already-stored") {
                    QuickCaptureOutcome.AlreadyMarked(atMs = atMs, itemName = itemName)
                } else {
                    QuickCaptureOutcome.Marked(atMs = atMs, itemName = itemName)
                }
            }
            val refusal = json.optString("refusal", json.optString("error", ""))
            if (statusCode == 403) {
                if (refusal == "NotAPerson") {
                    return QuickCaptureOutcome.AuthExpired
                }
                return QuickCaptureOutcome.Refused(refusal.ifBlank { "Forbidden" }, "Not allowed to mark in this household")
            }
            val code = refusal.ifBlank { "Http$statusCode" }
            val friendly = friendlyRefusalMessage(code)
            return if (statusCode >= 500) {
                QuickCaptureOutcome.TransientError(friendly)
            } else {
                QuickCaptureOutcome.Refused(code, friendly)
            }
        }

        internal fun friendlyRefusalMessage(code: String): String = when (code) {
            "NoActiveSession" -> "No active TV playback"
            "AmbiguousSession" -> "Two TVs playing: enter this TV's name in Settings"
            "StaleSession" -> "Playback clock stale, try again"
            "FilteredItemNotSupported" -> "Filtered edition cannot be marked"
            "NotPermitted", "UnknownMember", "SecondReviewerRequired" -> "Not allowed to mark in this household"
            else -> "Could not mark ($code)"
        }

        /**
         * Picks the viewer's one playing session. `PlayState.PositionTicks` is used as is: Jellyfin advances it by
         * +1 s every second without updating `LastPlaybackCheckIn`, so adding the check-in age would count that time
         * twice and place marks several seconds late. The age only decides staleness and widens the search window.
         */
        internal fun selectActivePlayback(
            sessionsJson: String,
            userId: String,
            targetDeviceName: String?,
            serverNowMs: Long,
        ): ActivePlaybackOutcome {
            val arr = try {
                JSONArray(sessionsJson)
            } catch (_: Exception) {
                return ActivePlaybackOutcome.Error("Invalid sessions response")
            }
            val normUser = userId.replace("-", "").lowercase(Locale.US)
            val filterDevice = targetDeviceName?.trim().orEmpty()
            val matches = ArrayList<JSONObject>()
            for (i in 0 until arr.length()) {
                val s = arr.optJSONObject(i) ?: continue
                if (s.optJSONObject("NowPlayingItem") == null) continue
                val sUser = s.optString("UserId", "").replace("-", "").lowercase(Locale.US)
                if (sUser != normUser) continue
                if (filterDevice.isNotEmpty()) {
                    val sDev = s.optString("DeviceName", "")
                    if (!sDev.equals(filterDevice, ignoreCase = true)) continue
                }
                matches.add(s)
            }
            if (matches.isEmpty()) {
                return ActivePlaybackOutcome.Refused("NoActiveSession", friendlyRefusalMessage("NoActiveSession"))
            }
            if (matches.size > 1) {
                return ActivePlaybackOutcome.Refused("AmbiguousSession", friendlyRefusalMessage("AmbiguousSession"))
            }
            val active = matches[0]
            val item = active.optJSONObject("NowPlayingItem")
                ?: return ActivePlaybackOutcome.Refused("NoActiveSession", friendlyRefusalMessage("NoActiveSession"))
            val itemId = item.optString("Id", "").replace("-", "")
            if (itemId.isBlank()) {
                return ActivePlaybackOutcome.Refused("NoActiveSession", friendlyRefusalMessage("NoActiveSession"))
            }
            val checkInRaw = active.optString("LastPlaybackCheckIn", "")
            val reportedAtMs = try {
                if (checkInRaw.isBlank()) -1L else Instant.parse(checkInRaw).toEpochMilli()
            } catch (_: Exception) {
                -1L
            }
            if (reportedAtMs <= 0L) {
                return ActivePlaybackOutcome.Refused("StaleSession", friendlyRefusalMessage("StaleSession"))
            }
            val playState = active.optJSONObject("PlayState")
            val paused = playState?.optBoolean("IsPaused", false) ?: false
            val ageMs = maxOf(0L, serverNowMs - reportedAtMs)
            val staleLimit = if (paused) STALE_PAUSED_MS else STALE_PLAYING_MS
            if (ageMs > staleLimit) {
                return ActivePlaybackOutcome.Refused("StaleSession", friendlyRefusalMessage("StaleSession"))
            }
            val posTicks = playState?.optLong("PositionTicks", 0L) ?: 0L
            val sessionPosMs = maxOf(0L, posTicks / TICKS_PER_MS)
            val runtimeTicks = item.optLong("RunTimeTicks", 0L)
            val runtimeMs = if (runtimeTicks > 0L) runtimeTicks / TICKS_PER_MS else 0L
            val atMs = if (runtimeMs > 0L) minOf(sessionPosMs, runtimeMs) else sessionPosMs
            return ActivePlaybackOutcome.Found(
                ActivePlaybackSnapshot(
                    itemId = itemId,
                    itemName = item.optString("Name", "").ifBlank { "current video" },
                    atMs = atMs,
                    reportAgeMs = if (paused) 0L else ageMs,
                    sessionPositionMs = sessionPosMs,
                    reportedAtIso = DateTimeFormatter.ISO_INSTANT.format(Instant.ofEpochMilli(reportedAtMs)),
                    paused = paused,
                    serverNowMs = serverNowMs,
                    runtimeMs = runtimeMs,
                ),
            )
        }

        internal fun parseTvClockResponse(statusCode: Int, body: String): TvClockOutcome {
            if (statusCode == 401) return TvClockOutcome.AuthExpired
            if (statusCode == 403) {
                val refusal = try {
                    JSONObject(body).optString("refusal", "")
                } catch (_: Exception) {
                    ""
                }
                return if (refusal == "NotAPerson") {
                    TvClockOutcome.AuthExpired
                } else {
                    TvClockOutcome.Refused(refusal.ifBlank { "Forbidden" }, "Not permitted")
                }
            }
            if (statusCode == 404) {
                val refusal = try {
                    JSONObject(body).optString("refusal", "")
                } catch (_: Exception) {
                    ""
                }
                return if (refusal == "NoActiveSession") {
                    TvClockOutcome.Refused("NoActiveSession", friendlyRefusalMessage("NoActiveSession"))
                } else {
                    TvClockOutcome.EndpointNotFound
                }
            }
            if (statusCode in 400..499) {
                val refusal = try {
                    JSONObject(body).optString("refusal", "")
                } catch (_: Exception) {
                    ""
                }
                val code = refusal.ifBlank { "Http$statusCode" }
                return TvClockOutcome.Refused(code, friendlyRefusalMessage(code))
            }
            if (statusCode !in 200..299) {
                return TvClockOutcome.TransientError("Server error ($statusCode)")
            }
            val json = try {
                JSONObject(body)
            } catch (_: Exception) {
                return TvClockOutcome.TransientError("Invalid tv-clock response")
            }
            val serverNowMs = json.optLong("serverNowMs", -1L)
            val itemId = json.optString("itemId", "").replace("-", "")
            val positionMs = json.optLong("positionMs", -1L)
            if (serverNowMs <= 0L || itemId.isBlank() || positionMs < 0L) {
                return TvClockOutcome.TransientError("Incomplete tv-clock response")
            }
            return TvClockOutcome.Found(
                TvClockSnapshot(
                    serverNowMs = serverNowMs,
                    itemId = itemId,
                    itemName = json.optString("itemName", "").ifBlank { "current video" },
                    positionMs = positionMs,
                    reportedAtMs = json.optLong("reportedAtMs", serverNowMs),
                    paused = json.optBoolean("paused", false),
                    runtimeMs = maxOf(0L, json.optLong("runtimeMs", 0L)),
                    clockSource = json.optString("clockSource", "session"),
                ),
            )
        }

        internal fun parseItemMutesResponse(statusCode: Int, body: String): ItemMutesOutcome {
            if (statusCode == 401) return ItemMutesOutcome.AuthExpired
            if (statusCode == 403) {
                val refusal = try {
                    JSONObject(body).optString("refusal", "")
                } catch (_: Exception) {
                    ""
                }
                return if (refusal == "NotAPerson") {
                    ItemMutesOutcome.AuthExpired
                } else {
                    ItemMutesOutcome.Unavailable("Not permitted")
                }
            }
            if (statusCode == 404) {
                return ItemMutesOutcome.Unavailable("Item not available")
            }
            if (statusCode !in 200..299) {
                return ItemMutesOutcome.TransientError("Server error ($statusCode)")
            }
            val json = try {
                JSONObject(body)
            } catch (_: Exception) {
                return ItemMutesOutcome.TransientError("Invalid mutes response")
            }
            val itemId = json.optString("itemId", "")
            val profile = json.optString("profile", "")
            val isUnfiltered = json.optBoolean("isUnfiltered", false)
            val arr = json.optJSONArray("mutes")
            val spans = ArrayList<LiveMuteEngine.MuteSpan>(arr?.length() ?: 0)
            if (arr != null) {
                for (i in 0 until arr.length()) {
                    val obj = arr.optJSONObject(i) ?: continue
                    val startMs = obj.optLong("startMs", -1L)
                    val endMs = obj.optLong("endMs", -1L)
                    if (startMs >= 0L && endMs > startMs) {
                        spans.add(LiveMuteEngine.MuteSpan(startMs, endMs))
                    }
                }
            }
            return ItemMutesOutcome.Ok(
                ItemMutes(
                    itemId = itemId,
                    profile = profile,
                    isUnfiltered = isUnfiltered,
                    mutes = spans,
                ),
            )
        }

        internal fun buildSpanCaptureJson(
            ref: String,
            serverRef: String,
            actor: String,
            startItemId: String,
            startAtMs: Long,
            startReportAgeMs: Long,
            end: ActivePlaybackSnapshot,
            category: String?,
        ): String {
            val endAtMs = maxOf(startAtMs + 1L, end.atMs)
            val beforeMs = minOf(MAX_WINDOW_MS, maxOf(0L, REACTION_MS + startReportAgeMs))
            val afterMs = minOf(MAX_WINDOW_MS, maxOf(0L, AFTER_MS + end.reportAgeMs))
            val obj = JSONObject()
                .put("captureVersion", 1)
                .put("ref", toRef(ref))
                .put("capturedAt", DateTimeFormatter.ISO_INSTANT.format(Instant.ofEpochMilli(end.serverNowMs)))
                .put("author", toRef(actor))
                .put("surface", "hotkey")
                .put(
                    "target",
                    JSONObject()
                        .put("serverRef", toRef(serverRef))
                        .put("itemId", toRef(startItemId))
                        .put("mediaSourceId", toRef(startItemId)),
                )
                .put("clock", JSONObject().put("kind", "source"))
                .put("kind", "span")
                .put("atMs", maxOf(0L, startAtMs))
                .put("endAtMs", endAtMs)
                .put("window", JSONObject().put("beforeMs", beforeMs).put("afterMs", afterMs))
                .put(
                    "observed",
                    JSONObject()
                        .put("sessionPositionMs", end.sessionPositionMs)
                        .put("reportedAt", end.reportedAtIso)
                        .put("paused", end.paused),
                )
            if (!category.isNullOrBlank()) {
                obj.put("category", category)
            }
            return obj.toString()
        }
    }

    data class QuickConnectInitiated(val secret: String, val code: String)

    data class AuthResult(val accessToken: String, val userId: String, val userName: String)

    data class MarkingIdentity(
        val serverRef: String,
        val actor: String,
        val userId: String,
        val mayMark: Boolean,
    )

    data class ActivePlaybackSnapshot(
        val itemId: String,
        val itemName: String,
        val atMs: Long,
        val reportAgeMs: Long,
        val sessionPositionMs: Long,
        val reportedAtIso: String,
        val paused: Boolean,
        val serverNowMs: Long,
        val runtimeMs: Long = 0L,
    )

    data class ItemMutes(
        val itemId: String,
        val profile: String,
        val isUnfiltered: Boolean,
        val mutes: List<LiveMuteEngine.MuteSpan>,
    )

    data class TvClockSnapshot(
        val serverNowMs: Long,
        val itemId: String,
        val itemName: String,
        val positionMs: Long,
        val reportedAtMs: Long,
        val paused: Boolean,
        val runtimeMs: Long,
        val clockSource: String,
    )

    sealed class TvClockOutcome {
        data class Found(val snapshot: TvClockSnapshot) : TvClockOutcome()
        data object EndpointNotFound : TvClockOutcome()
        data object AuthExpired : TvClockOutcome()
        data class Refused(val code: String, val message: String) : TvClockOutcome()
        data class TransientError(val message: String) : TvClockOutcome()
    }

    sealed class ItemMutesOutcome {
        data class Ok(val result: ItemMutes) : ItemMutesOutcome()
        data object AuthExpired : ItemMutesOutcome()
        data class Unavailable(val message: String) : ItemMutesOutcome()
        data class TransientError(val message: String) : ItemMutesOutcome()
    }

    sealed class MarkingIdentityOutcome {
        data class Ok(val identity: MarkingIdentity) : MarkingIdentityOutcome()
        data object AuthExpired : MarkingIdentityOutcome()
        data class Refused(val code: String, val message: String) : MarkingIdentityOutcome()
        data class TransientError(val message: String) : MarkingIdentityOutcome()
    }

    sealed class ActivePlaybackOutcome {
        data class Found(val snapshot: ActivePlaybackSnapshot) : ActivePlaybackOutcome()
        data object AuthExpired : ActivePlaybackOutcome()
        data class Refused(val code: String, val message: String) : ActivePlaybackOutcome()
        data class Error(val message: String) : ActivePlaybackOutcome()
    }

    sealed class QuickCaptureOutcome {
        data class Marked(val atMs: Long? = null, val itemName: String? = null) : QuickCaptureOutcome()
        data class AlreadyMarked(val atMs: Long? = null, val itemName: String? = null) : QuickCaptureOutcome()
        data class HandoffArmed(
            val alreadyStored: Boolean,
            val atMs: Long? = null,
            val itemName: String? = null,
        ) : QuickCaptureOutcome()
        data object AuthExpired : QuickCaptureOutcome()
        data class Refused(val code: String, val message: String) : QuickCaptureOutcome()
        data class TransientError(val message: String) : QuickCaptureOutcome()
    }

    private data class RawResponse(val code: Int, val body: String, val serverDateMs: Long)

    @Throws(IOException::class)
    fun checkQuickConnectEnabled(serverUrl: String, deviceName: String, deviceId: String): Boolean {
        val resp = request("GET", "$serverUrl/QuickConnect/Enabled", deviceName, deviceId, token = null, jsonBody = null)
        if (resp.code !in 200..299) {
            throw IOException("Quick Connect check failed (HTTP ${resp.code})")
        }
        return resp.body.trim().equals("true", ignoreCase = true)
    }

    @Throws(IOException::class)
    fun initiateQuickConnect(serverUrl: String, deviceName: String, deviceId: String): QuickConnectInitiated {
        val resp = request("POST", "$serverUrl/QuickConnect/Initiate", deviceName, deviceId, token = null, jsonBody = "{}")
        if (resp.code !in 200..299) {
            throw IOException("Could not start Quick Connect (HTTP ${resp.code})")
        }
        val json = try {
            JSONObject(resp.body)
        } catch (_: Exception) {
            throw IOException("Invalid Quick Connect response")
        }
        val secret = json.optString("Secret", "")
        val code = json.optString("Code", "")
        if (secret.isBlank() || code.isBlank()) {
            throw IOException("Quick Connect response missing code or secret")
        }
        return QuickConnectInitiated(secret = secret, code = code)
    }

    @Throws(IOException::class)
    fun pollQuickConnect(serverUrl: String, secret: String, deviceName: String, deviceId: String): Boolean {
        val encoded = URLEncoder.encode(secret, StandardCharsets.UTF_8.name())
        val resp = request("GET", "$serverUrl/QuickConnect/Connect?secret=$encoded", deviceName, deviceId, token = null, jsonBody = null)
        if (resp.code !in 200..299) {
            throw IOException("Quick Connect poll failed (HTTP ${resp.code})")
        }
        val json = try {
            JSONObject(resp.body)
        } catch (_: Exception) {
            throw IOException("Invalid Quick Connect poll response")
        }
        return json.optBoolean("Authenticated", false)
    }

    @Throws(IOException::class)
    fun authenticateWithQuickConnect(
        serverUrl: String,
        secret: String,
        deviceName: String,
        deviceId: String,
    ): AuthResult {
        val payload = JSONObject().put("Secret", secret).toString()
        val resp = request("POST", "$serverUrl/Users/AuthenticateWithQuickConnect", deviceName, deviceId, token = null, jsonBody = payload)
        if (resp.code !in 200..299) {
            throw IOException("Quick Connect sign-in failed (HTTP ${resp.code})")
        }
        val json = try {
            JSONObject(resp.body)
        } catch (_: Exception) {
            throw IOException("Invalid authentication response")
        }
        val token = json.optString("AccessToken", "")
        val user = json.optJSONObject("User")
        val userId = user?.optString("Id", "").orEmpty()
        val userName = user?.optString("Name", "").orEmpty().ifBlank { "Jellyfin User" }
        if (token.isBlank()) {
            throw IOException("Server did not return an access token")
        }
        return AuthResult(accessToken = token, userId = userId, userName = userName)
    }

    fun logoutBestEffort(serverUrl: String, token: String, deviceName: String, deviceId: String) {
        try {
            request("POST", "$serverUrl/Sessions/Logout", deviceName, deviceId, token = token, jsonBody = "{}")
        } catch (_: Exception) {
            // Best-effort revocation; local keystore wipe still proceeds.
        }
    }

    fun quickCapture(
        serverUrl: String,
        token: String,
        mode: String,
        targetDeviceName: String?,
        clientDeviceName: String,
        clientDeviceId: String,
        category: String? = null,
    ): QuickCaptureOutcome {
        val payload = JSONObject().put("mode", mode)
        val trimmedTarget = targetDeviceName?.trim().orEmpty()
        if (trimmedTarget.isNotEmpty()) {
            payload.put("deviceName", trimmedTarget)
        }
        if (!category.isNullOrBlank()) {
            payload.put("category", category)
        }
        val resp = try {
            request(
                method = "POST",
                urlStr = "$serverUrl/Cleanyfin/marking/quick-capture",
                deviceName = clientDeviceName,
                deviceId = clientDeviceId,
                token = token,
                jsonBody = payload.toString(),
            )
        } catch (_: Exception) {
            return QuickCaptureOutcome.TransientError("Could not reach Jellyfin")
        }
        return parseQuickCaptureResponse(resp.code, resp.body, mode)
    }

    fun fetchMarkingIdentity(
        serverUrl: String,
        token: String,
        clientDeviceName: String,
        clientDeviceId: String,
    ): MarkingIdentityOutcome {
        val resp = try {
            request(
                method = "GET",
                urlStr = "$serverUrl/Cleanyfin/marking/me",
                deviceName = clientDeviceName,
                deviceId = clientDeviceId,
                token = token,
                jsonBody = null,
            )
        } catch (_: Exception) {
            return MarkingIdentityOutcome.TransientError("Could not reach Jellyfin")
        }
        if (resp.code == 401) return MarkingIdentityOutcome.AuthExpired
        if (resp.code == 403) {
            val refusal = try {
                JSONObject(resp.body).optString("refusal", "")
            } catch (_: Exception) {
                ""
            }
            return if (refusal == "NotAPerson") {
                MarkingIdentityOutcome.AuthExpired
            } else {
                val code = refusal.ifBlank { "Forbidden" }
                MarkingIdentityOutcome.Refused(code, "Not allowed to mark in this household")
            }
        }
        if (resp.code !in 200..299) {
            return MarkingIdentityOutcome.TransientError("Server error (${resp.code})")
        }
        val json = try {
            JSONObject(resp.body)
        } catch (_: Exception) {
            return MarkingIdentityOutcome.TransientError("Invalid server reply")
        }
        val actor = json.optString("user", "")
        val serverRef = json.optString("serverRef", "")
        val mayMark = json.optBoolean("mayMark", false)
        val userId = actor.removePrefix("jf:user:")
        if (actor.isBlank() || serverRef.isBlank() || userId.isBlank()) {
            return MarkingIdentityOutcome.TransientError("Missing marking identity")
        }
        return MarkingIdentityOutcome.Ok(MarkingIdentity(serverRef, actor, userId, mayMark))
    }

    fun fetchActivePlayback(
        serverUrl: String,
        token: String,
        userId: String,
        targetDeviceName: String?,
        clientDeviceName: String,
        clientDeviceId: String,
    ): ActivePlaybackOutcome {
        val resp = try {
            request(
                method = "GET",
                urlStr = "$serverUrl/Sessions?activeWithinSeconds=960",
                deviceName = clientDeviceName,
                deviceId = clientDeviceId,
                token = token,
                jsonBody = null,
            )
        } catch (_: Exception) {
            return ActivePlaybackOutcome.Error("Could not reach Jellyfin")
        }
        if (resp.code == 401) return ActivePlaybackOutcome.AuthExpired
        if (resp.code == 403) return ActivePlaybackOutcome.Refused("NotPermitted", "Not allowed to read playback sessions")
        if (resp.code !in 200..299) return ActivePlaybackOutcome.Error("Could not read sessions (HTTP ${resp.code})")
        val serverNow = if (resp.serverDateMs > 0L) resp.serverDateMs else System.currentTimeMillis()
        return selectActivePlayback(resp.body, userId, targetDeviceName, serverNow)
    }

    fun fetchTvClock(
        serverUrl: String,
        token: String,
        targetDeviceName: String,
        clientDeviceName: String,
        clientDeviceId: String,
    ): TvClockOutcome {
        val trimmed = targetDeviceName.trim()
        if (trimmed.isEmpty()) {
            return TvClockOutcome.Refused("DeviceNameRequired", "Enter this TV's name in Settings first")
        }
        val encoded = URLEncoder.encode(trimmed, StandardCharsets.UTF_8.name())
        val resp = try {
            request(
                method = "GET",
                urlStr = "$serverUrl/Cleanyfin/marking/tv-clock?deviceName=$encoded",
                deviceName = clientDeviceName,
                deviceId = clientDeviceId,
                token = token,
                jsonBody = null,
            )
        } catch (_: Exception) {
            return TvClockOutcome.TransientError("Could not reach Jellyfin")
        }
        return parseTvClockResponse(resp.code, resp.body)
    }

    fun fetchItemMutes(
        serverUrl: String,
        token: String,
        itemId: String,
        clientDeviceName: String,
        clientDeviceId: String,
    ): ItemMutesOutcome {
        val cleanId = itemId.replace("-", "").trim()
        if (cleanId.isEmpty()) return ItemMutesOutcome.Unavailable("Missing item id")
        val encodedId = URLEncoder.encode(cleanId, StandardCharsets.UTF_8.name())
        val resp = try {
            request(
                method = "GET",
                urlStr = "$serverUrl/Cleanyfin/marking/items/$encodedId/mutes",
                deviceName = clientDeviceName,
                deviceId = clientDeviceId,
                token = token,
                jsonBody = null,
            )
        } catch (_: Exception) {
            return ItemMutesOutcome.TransientError("Could not reach Jellyfin")
        }
        return parseItemMutesResponse(resp.code, resp.body)
    }

    fun submitSpanCapture(
        serverUrl: String,
        token: String,
        serverRef: String,
        actor: String,
        startItemId: String,
        startAtMs: Long,
        startReportAgeMs: Long,
        end: ActivePlaybackSnapshot,
        category: String?,
        clientDeviceName: String,
        clientDeviceId: String,
    ): QuickCaptureOutcome {
        val payload = buildSpanCaptureJson(
            ref = newCaptureRef(end.serverNowMs),
            serverRef = serverRef,
            actor = actor,
            startItemId = startItemId,
            startAtMs = startAtMs,
            startReportAgeMs = startReportAgeMs,
            end = end,
            category = category,
        )
        val resp = try {
            request(
                method = "POST",
                urlStr = "$serverUrl/Cleanyfin/marking/captures",
                deviceName = clientDeviceName,
                deviceId = clientDeviceId,
                token = token,
                jsonBody = payload,
            )
        } catch (_: Exception) {
            return QuickCaptureOutcome.TransientError("Could not reach Jellyfin")
        }
        return parseQuickCaptureResponse(resp.code, resp.body, "mark")
    }

    @Throws(IOException::class)
    private fun request(
        method: String,
        urlStr: String,
        deviceName: String,
        deviceId: String,
        token: String?,
        jsonBody: String?,
    ): RawResponse {
        val conn = (URL(urlStr).openConnection() as HttpURLConnection)
        try {
            conn.requestMethod = method
            conn.connectTimeout = connectTimeoutMs
            conn.readTimeout = readTimeoutMs
            conn.instanceFollowRedirects = false
            conn.useCaches = false
            conn.setRequestProperty("Accept", "application/json")
            conn.setRequestProperty("Authorization", buildAuthorizationHeader(deviceName, deviceId, token))
            if (jsonBody != null) {
                val bytes = jsonBody.toByteArray(StandardCharsets.UTF_8)
                conn.doOutput = true
                conn.setRequestProperty("Content-Type", "application/json; charset=utf-8")
                conn.setFixedLengthStreamingMode(bytes.size)
                conn.outputStream.use { it.write(bytes) }
            }
            val code = conn.responseCode
            val serverDate = conn.date
            val stream = if (code >= 400) conn.errorStream else conn.inputStream
            val body = if (stream != null) readBounded(stream, MAX_RESPONSE_BYTES) else ""
            return RawResponse(code, body, serverDate)
        } finally {
            conn.disconnect()
        }
    }

    @Throws(IOException::class)
    private fun readBounded(stream: InputStream, maxBytes: Int): String {
        val deadlineNanos = System.nanoTime() + (readTimeoutMs.toLong() * 2L * 1_000_000L)
        stream.use { input ->
            val out = ByteArrayOutputStream()
            val buf = ByteArray(4096)
            var total = 0
            while (true) {
                if (System.nanoTime() > deadlineNanos) {
                    throw IOException("Response exceeded overall read deadline")
                }
                val n = input.read(buf)
                if (n < 0) break
                total += n
                if (total > maxBytes) {
                    throw IOException("Response exceeded $maxBytes bytes")
                }
                out.write(buf, 0, n)
            }
            return out.toString(StandardCharsets.UTF_8.name())
        }
    }
}
