package com.cleanyfin.tvcompanion

import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder
import java.nio.charset.StandardCharsets

/**
 * Minimal zero-dependency HTTP client for Jellyfin Quick Connect authentication
 * and Cleanyfin's server-side quick-capture endpoint.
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
        const val CLIENT_VERSION = "0.1.0"
        const val MAX_RESPONSE_BYTES = 64 * 1024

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
                    statusCode == 403 -> QuickCaptureOutcome.AuthExpired
                    statusCode in 200..299 -> QuickCaptureOutcome.TransientError("Invalid server reply")
                    else -> QuickCaptureOutcome.Refused("Http$statusCode", "Server error ($statusCode)")
                }
            }
            if (statusCode in 200..299) {
                val status = json.optString("status", "")
                val handoffActive = json.optBoolean("handoffActive", false)
                if (handoffActive) {
                    return QuickCaptureOutcome.HandoffArmed(alreadyStored = status == "already-stored")
                }
                return if (status == "already-stored") {
                    QuickCaptureOutcome.AlreadyMarked
                } else {
                    QuickCaptureOutcome.Marked
                }
            }
            val refusal = json.optString("refusal", json.optString("error", ""))
            if (statusCode == 403) {
                if (refusal.isBlank() || refusal == "NotAPerson") {
                    return QuickCaptureOutcome.AuthExpired
                }
                return QuickCaptureOutcome.Refused(refusal, "Not allowed to mark in this household")
            }
            val code = refusal.ifBlank { "Http$statusCode" }
            val friendly = when (code) {
                "NoActiveSession" -> "No active TV playback"
                "AmbiguousSession" -> "Two TVs playing: set Device filter"
                "StaleSession" -> "Playback clock stale, try again"
                "FilteredItemNotSupported" -> "Filtered edition cannot be marked"
                "NotPermitted", "UnknownMember", "SecondReviewerRequired" -> "Not allowed to mark in this household"
                else -> "Could not mark ($code)"
            }
            return if (statusCode >= 500) {
                QuickCaptureOutcome.TransientError(friendly)
            } else {
                QuickCaptureOutcome.Refused(code, friendly)
            }
        }
    }

    data class QuickConnectInitiated(val secret: String, val code: String)

    data class AuthResult(val accessToken: String, val userId: String, val userName: String)

    sealed class QuickCaptureOutcome {
        data object Marked : QuickCaptureOutcome()
        data object AlreadyMarked : QuickCaptureOutcome()
        data class HandoffArmed(val alreadyStored: Boolean) : QuickCaptureOutcome()
        data object AuthExpired : QuickCaptureOutcome()
        data class Refused(val code: String, val message: String) : QuickCaptureOutcome()
        data class TransientError(val message: String) : QuickCaptureOutcome()
    }

    private data class RawResponse(val code: Int, val body: String)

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
    ): QuickCaptureOutcome {
        val payload = JSONObject().put("mode", mode)
        val trimmedTarget = targetDeviceName?.trim().orEmpty()
        if (trimmedTarget.isNotEmpty()) {
            payload.put("deviceName", trimmedTarget)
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
            val stream = if (code >= 400) conn.errorStream else conn.inputStream
            val body = if (stream != null) readBounded(stream, MAX_RESPONSE_BYTES) else ""
            return RawResponse(code, body)
        } finally {
            conn.disconnect()
        }
    }

    @Throws(IOException::class)
    private fun readBounded(stream: InputStream, maxBytes: Int): String {
        stream.use { input ->
            val out = ByteArrayOutputStream()
            val buf = ByteArray(4096)
            var total = 0
            while (true) {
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
