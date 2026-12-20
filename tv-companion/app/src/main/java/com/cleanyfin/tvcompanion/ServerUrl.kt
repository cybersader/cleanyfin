package com.cleanyfin.tvcompanion

import java.net.URI

/**
 * Validates and normalizes a household Jellyfin server base URL.
 * Accepts http:// or https:// with an explicit host, strips trailing slashes,
 * and refuses embedded credentials, query/fragment parts, or control characters.
 */
object ServerUrl {
    sealed class Result {
        data class Valid(val normalized: String, val isCleartext: Boolean) : Result()
        data class Invalid(val reason: String) : Result()
    }

    fun normalize(raw: String?): Result {
        val trimmed = raw?.trim().orEmpty()
        if (trimmed.isEmpty()) {
            return Result.Invalid("Enter your Jellyfin server address, such as http://jellyfin.local:8096")
        }
        if (trimmed.any { it.isISOControl() || it.isWhitespace() }) {
            return Result.Invalid("Server address cannot contain spaces or control characters")
        }
        val uri = try {
            URI(trimmed)
        } catch (_: Exception) {
            return Result.Invalid("Invalid URL format")
        }
        val scheme = uri.scheme?.lowercase()
        if (scheme != "http" && scheme != "https") {
            return Result.Invalid("Server address must start with http:// or https://")
        }
        if (uri.userInfo != null) {
            return Result.Invalid("Do not include a username or password in the server URL")
        }
        if (uri.host.isNullOrBlank()) {
            return Result.Invalid("Server address must include a host name or IP address")
        }
        if (uri.query != null || uri.fragment != null) {
            return Result.Invalid("Server address must not include a query string or fragment")
        }
        val cleaned = trimmed.trimEnd('/')
        return Result.Valid(cleaned, isCleartext = scheme == "http")
    }
}
