package com.cleanyfin.tvcompanion

import java.net.URI

/**
 * Validates and normalizes a household Jellyfin server base URL.
 * Supports bare host/port input (such as "jellyfin.local:8096") using the
 * user's selected HTTP/HTTPS toggle, or an explicit http:// / https:// URL.
 * Refuses non-HTTP schemes, embedded credentials, query/fragment parts, or control characters.
 */
object ServerUrl {
    sealed class Result {
        data class Valid(val normalized: String, val isCleartext: Boolean) : Result()
        data class Invalid(val reason: String) : Result()
    }

    fun normalize(raw: String?, defaultScheme: String = "http"): Result {
        val trimmed = raw?.trim().orEmpty()
        if (trimmed.isEmpty()) {
            return Result.Invalid("Enter your Jellyfin server address, such as jellyfin.local:8096")
        }
        if (trimmed.any { it.isISOControl() || it.isWhitespace() }) {
            return Result.Invalid("Server address cannot contain spaces or control characters")
        }

        val schemePrefix = if (defaultScheme.equals("https", ignoreCase = true)) "https" else "http"
        val candidate = if (trimmed.contains("://")) {
            trimmed
        } else {
            "$schemePrefix://$trimmed"
        }

        val uri = try {
            URI(candidate)
        } catch (_: Exception) {
            return Result.Invalid("Invalid server address format")
        }
        val scheme = uri.scheme?.lowercase()
        if (scheme != "http" && scheme != "https") {
            return Result.Invalid("Server address must use HTTP or HTTPS")
        }
        if (uri.userInfo != null) {
            return Result.Invalid("Do not include a username or password in the server address")
        }
        if (uri.host.isNullOrBlank()) {
            return Result.Invalid("Server address must include a valid host name or IP address")
        }
        if (uri.query != null || uri.fragment != null) {
            return Result.Invalid("Server address must not include a query string or fragment")
        }
        val cleaned = candidate.trimEnd('/')
        return Result.Valid(cleaned, isCleartext = scheme == "http")
    }

    /** Splits a stored normalized URL into (isHttps, hostAndPath) for the TV input box. */
    fun splitScheme(url: String?): Pair<Boolean, String> {
        val trimmed = url?.trim().orEmpty()
        return when {
            trimmed.startsWith("https://", ignoreCase = true) -> true to trimmed.substring(8)
            trimmed.startsWith("http://", ignoreCase = true) -> false to trimmed.substring(7)
            else -> false to trimmed
        }
    }
}
