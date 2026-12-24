using System;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Cleanyfin.Signing;

/// <summary>One Ed25519 identity on the hub: its seed, raw public key and key id.</summary>
/// <remarks>The seed never leaves the process: it is not logged, serialized or returned by any route.</remarks>
internal sealed class HubSigningKey
{
    internal HubSigningKey(byte[] seed)
    {
        if (seed.Length != Ed25519.SeedSize)
        {
            throw new ArgumentException("An Ed25519 seed is 32 bytes.", nameof(seed));
        }

        Seed = seed;
        PublicKey = Ed25519.PublicKeyFromSeed(seed);
        KeyId = HubRequestSigning.KeyId(PublicKey);
    }

    internal byte[] Seed { get; }

    internal byte[] PublicKey { get; }

    /// <summary><c>ed25519:</c> and 32 lowercase hex characters; the submitter id the hub records.</summary>
    internal string KeyId { get; }

    /// <summary>The raw public key in standard padded base64, as sent in <c>X-Cleanyfin-Key</c>.</summary>
    internal string PublicKeyBase64 => Convert.ToBase64String(PublicKey);
}

/// <summary>
/// The client side of <c>cleanyfin-request-v1</c>, the hub's request-signing scheme (server/internal/signing).
/// </summary>
/// <remarks>
/// The signed message is six lines joined by <c>\n</c> with no trailing newline: the scheme name, the HTTP method,
/// the hub-routed path (no reverse-proxy prefix, no query), the timestamp header value, the nonce header value and
/// the lowercase hex SHA-256 of the exact body bytes. Key and signature travel as standard padded base64.
/// </remarks>
internal static class HubRequestSigning
{
    internal const string Scheme = "cleanyfin-request-v1";
    internal const string HeaderKey = "X-Cleanyfin-Key";
    internal const string HeaderTimestamp = "X-Cleanyfin-Timestamp";
    internal const string HeaderNonce = "X-Cleanyfin-Nonce";
    internal const string HeaderSignature = "X-Cleanyfin-Signature";
    internal const string KeyIdPrefix = "ed25519:";

    /// <summary>The hub route segments are submitted to.</summary>
    internal const string SegmentsPath = "/api/v1/segments";

    /// <summary>The hub route segment batches are submitted to.</summary>
    internal const string SegmentsBatchPath = "/api/v1/segments/batch";

    /// <summary>The hub route release title links are submitted to.</summary>
    internal const string ReleasesTitlePath = "/api/v1/releases/title";

    /// <summary>The hub route v1 constant-offset calibrations are submitted to.</summary>
    internal const string CalibrationsPath = "/api/v1/calibrations";

    /// <summary>The hub route v2 timeline calibrations are submitted to.</summary>
    internal const string CalibrationsV2Path = "/api/v1/calibrations/v2";

    /// <summary><c>ed25519:</c> and the first 32 hex characters (128 bits) of SHA-256 of the raw public key.</summary>
    internal static string KeyId(ReadOnlySpan<byte> publicKey) =>
        KeyIdPrefix + Convert.ToHexString(SHA256.HashData(publicKey), 0, 16).ToLowerInvariant();

    /// <summary>The exact UTF-8 bytes that are signed for one request.</summary>
    internal static byte[] CanonicalMessage(string method, string path, string timestamp, string nonce, ReadOnlySpan<byte> body)
    {
        var bodyHash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        return Encoding.UTF8.GetBytes(string.Join('\n', Scheme, method, path, timestamp, nonce, bodyHash));
    }

    /// <summary>A fresh 22-character nonce: 16 random bytes in unpadded base64url (128 bits).</summary>
    internal static string NewNonce()
    {
        Span<byte> b = stackalloc byte[16];
        RandomNumberGenerator.Fill(b);
        return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Signs a request and sets the four <c>X-Cleanyfin-*</c> headers on it. <paramref name="body"/> must be the exact
    /// bytes sent as the request content, and <paramref name="path"/> the route the hub sees.
    /// </summary>
    internal static void Sign(HttpRequestMessage request, HubSigningKey key, string path, ReadOnlySpan<byte> body, DateTimeOffset at, string nonce)
    {
        var timestamp = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = Ed25519.Sign(key.Seed, CanonicalMessage(request.Method.Method, path, timestamp, nonce, body));
        request.Headers.Remove(HeaderKey);
        request.Headers.Remove(HeaderTimestamp);
        request.Headers.Remove(HeaderNonce);
        request.Headers.Remove(HeaderSignature);
        request.Headers.TryAddWithoutValidation(HeaderKey, key.PublicKeyBase64);
        request.Headers.TryAddWithoutValidation(HeaderTimestamp, timestamp);
        request.Headers.TryAddWithoutValidation(HeaderNonce, nonce);
        request.Headers.TryAddWithoutValidation(HeaderSignature, Convert.ToBase64String(signature));
    }
}
