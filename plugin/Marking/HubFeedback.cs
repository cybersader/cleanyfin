using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Signing;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>Local review evidence and the metadata-only wire contract for Hub feedback.</summary>
internal static class HubFeedback
{
    internal sealed record VoteRequest(string SegmentId, int Vote);
    internal sealed record Preview(string ReferenceSubtitleText, int? StreamIndex = null, string? TargetFingerprint = null);
    internal sealed record AutoAlignRequest(string TargetFingerprint, int? StreamIndex = null);
    internal sealed record Calibration(string TargetFingerprint, long OffsetMs, string? Note = null);
    internal sealed record PreviewRecord(
        string? TargetFingerprint,
        long? TargetDurationMs,
        AlignmentResult.Matched Match,
        TimelineMap Map);
    internal sealed record PublishTitleResult(string Scheme, string Id, string Status, int HubStatus);
    internal sealed record Segment(string Id, long StartMs, long EndMs, string Category, string Action,
        int Votes, string[]? EndorsedBy, bool CuratorLocked, long DurationMs, string Status, string Fingerprint);
    private sealed record Bucket(Dictionary<string, Segment?[]>? ByFingerprint);

    private sealed class PublishTitlePayload
    {
        [JsonPropertyName("fingerprint")]
        public string Fingerprint { get; set; } = string.Empty;

        [JsonPropertyName("scheme")]
        public string Scheme { get; set; } = string.Empty;

        [JsonPropertyName("externalId")]
        public string ExternalId { get; set; } = string.Empty;

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("submitterId")]
        public string SubmitterId { get; set; } = string.Empty;
    }

    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonSerializerOptions Input = new(Wire)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 4,
    };

    internal static T? Read<T>(byte[] bytes) where T : class
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in doc.RootElement.EnumerateObject())
                if (!names.Add(field.Name)) return null;
            return doc.RootElement.Deserialize<T>(Input);
        }
        catch (JsonException) { return null; }
    }

    internal static bool IsOsh(string value) => value.Length == 20 && value.StartsWith("osh:", StringComparison.Ordinal)
        && value.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") < 0;
    internal static bool IsSegmentId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);

    // The Hub requires real anchor evidence. Keep only recent timing results, never the uploaded file, and
    // recheck the current user, item, moviehash, and bound target fingerprint at submission.
    private static readonly MemoryCache Previews = new(new MemoryCacheOptions { SizeLimit = 128 });
    internal readonly record struct Review(Guid User, Guid Item, string Fingerprint, long DurationMs)
    {
        internal void Clear() => Previews.Remove(this);
        internal void Remember(PreviewRecord preview) => Previews.Set(this, preview,
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
        internal PreviewRecord? LastPreview => Previews.Get<PreviewRecord>(this);
    }

    internal sealed class Failure(string reason, int status = 502) : Exception(reason)
    {
        internal int Status { get; } = status;
    }

    internal static async Task<Segment[]> LookupAsync(HttpClient client, string apiBase, string fingerprint,
        string query, CancellationToken ct)
    {
        var prefix = CleanyfinSegmentProvider.HashFingerprint(fingerprint)[..CleanyfinSegmentProvider.HashPrefixLength];
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{apiBase}/api/v1/segments/hash/{prefix}{query}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        CheckStatus(response);
        var bytes = await CleanyfinSegmentProvider.ReadBoundedAsync(response.Content, CleanyfinSegmentProvider.MaxResponseBytes, timeout.Token).ConfigureAwait(false);
        var bucket = JsonSerializer.Deserialize<Bucket>(bytes, Wire)?.ByFingerprint ?? throw new Failure("InvalidHubResponse");
        if (!bucket.TryGetValue(fingerprint, out var rows) || rows is null) return [];
        return rows.OfType<Segment>().Where(s => s.Status == "approved" && s.Fingerprint == fingerprint
            && IsSegmentId(s.Id) && s.DurationMs is > 0 and <= HubShare.MaxDurationMs
            && s.StartMs >= 0 && s.EndMs > s.StartMs && s.EndMs <= s.DurationMs
            && CoreCategories.IsCore(s.Category) && s.Action is "mute" or "skip" or "mark")
            .OrderBy(s => s.StartMs).ToArray();
    }

    internal static async Task<int> PostAsync(HttpClient client, string apiBase, HubSigningKey key, string path,
        object metadata, DateTimeOffset now, string nonce, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(metadata, SegmentsController.HubJson);
        using var request = new HttpRequestMessage(HttpMethod.Post, apiBase + path) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        HubRequestSigning.Sign(request, key, path, bytes, now, nonce);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        CheckStatus(response);
        return (int)response.StatusCode;
    }

    internal static async Task<PublishTitleResult> PublishTitleAsync(
        HttpClient client,
        string apiBase,
        HubSigningKey key,
        string fingerprint,
        string scheme,
        string externalId,
        long durationMs,
        DateTimeOffset now,
        string nonce,
        CancellationToken ct)
    {
        var baseUrl = apiBase.TrimEnd('/');
        var payload = new PublishTitlePayload
        {
            Fingerprint = fingerprint,
            Scheme = scheme,
            ExternalId = externalId,
            DurationMs = durationMs,
            SubmitterId = key.KeyId,
        };

        int status;
        try
        {
            status = await PostAsync(client, baseUrl, key, HubRequestSigning.ReleasesTitlePath, payload, now, nonce, ct)
                .ConfigureAwait(false);
        }
        catch (Failure f) when (f.Message == "HubNotFound")
        {
            throw new Failure("HubDoesNotSupportCatalog", 404);
        }

        var linkStatus = status == 200 ? "deduplicated" : "submitted";
        return new PublishTitleResult(scheme, externalId, linkStatus, status);
    }

    internal static async Task<int> SubmitCalibrationV2Async(
        HttpClient client,
        string apiBase,
        HubSigningKey key,
        object metadata,
        DateTimeOffset now,
        string nonce,
        CancellationToken ct)
    {
        try
        {
            return await PostAsync(client, apiBase, key, HubRequestSigning.CalibrationsV2Path, metadata, now, nonce, ct)
                .ConfigureAwait(false);
        }
        catch (Failure f) when (f.Message == "HubNotFound")
        {
            throw new Failure("HubDoesNotSupportV2Calibration", 404);
        }
    }

    // Never relay upstream bodies or turn an upstream 401 into a Jellyfin sign-out.
    private static void CheckStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw (int)response.StatusCode switch
        {
            400 => new Failure("HubRejected", 422),
            401 => new Failure("HubUnauthorized"),
            403 => new Failure("HubForbidden"),
            404 => new Failure("HubNotFound", 404),
            405 => new Failure("HubReadOnly", 409),
            409 => new Failure("HubConflict", 409),
            429 => new Failure("HubRateLimited", 429),
            451 => new Failure("TakedownBlocked", 451),
            507 => new Failure("HubStorageFull", 503),
            _ => new Failure("UpstreamUnavailable"),
        };
    }
}
