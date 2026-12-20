using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Signing;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>Outcome of sharing accepted household marks to the configured community hub.</summary>
internal sealed record HubShareResult(
    string KeyId,
    string Fingerprint,
    int Submitted,
    int AlreadyShared,
    int Skipped,
    int Failed,
    string? StoppedReason);

/// <summary>
/// Signs and submits accepted household marks to the configured cleanyfin hub using each user's per-user
/// Ed25519 key (<c>cleanyfin-request-v1</c>). Metadata-only (R01): strips household subcategories and free text,
/// enforces hub span bounds locally, maps <c>cut</c> to <c>skip</c>, deduplicates against segments already on
/// the hub via the k-anonymity hash-prefix lookup (R08) so retries and rate-limit resumes never post duplicates,
/// and halts immediately on terminal hub replies.
/// </summary>
internal static class HubShare
{
    internal const int MaxBatch = 250;
    internal const long MaxDurationMs = 48L * 60 * 60 * 1000;
    internal const long MaxSpanMs = 10L * 60 * 1000;
    internal const int MaxSpanPercent = 20;

    private static readonly JsonSerializerOptions ReadJson = new() { PropertyNameCaseInsensitive = true };

    internal readonly record struct SegmentKey(
        long StartMs,
        long EndMs,
        string Category,
        int Severity,
        string Action,
        string SubmitterId);

    /// <summary>
    /// Computes the non-secret hub metadata for <c>GET /Cleanyfin/marking/me</c>. Deliberately never derives or
    /// creates the per-user Ed25519 signing key on disk when no hub URL is configured (household-only mode).
    /// </summary>
    internal static (bool HubConfigured, string? HubKeyId) ResolveHubMeta(string apiBase, HubSigningKeys? keys, Guid userId)
    {
        if (string.IsNullOrWhiteSpace(apiBase))
        {
            return (false, null);
        }

        string? keyId = null;
        if (keys is not null)
        {
            try
            {
                keyId = keys.For(userId).KeyId;
            }
            catch (Exception)
            {
                keyId = null;
            }
        }

        return (true, keyId);
    }

    /// <summary>
    /// Selects accepted complete marks on the item's current edition binding when the actor holds reviewer rights.
    /// </summary>
    internal static (bool Permitted, Mark[] Marks) SelectShareableMarks(
        Governance governance,
        string actor,
        string bindingRev,
        IEnumerable<Mark> latestMarks)
    {
        if (!governance.MayReview(actor))
        {
            return (false, []);
        }

        var accepted = latestMarks
            .Where(m => m.BindingRev == bindingRev && m.State == MarkingService.Accepted && m.IsComplete)
            .OrderBy(m => m.StartMs)
            .ThenBy(m => m.EndMs)
            .ToArray();
        return (true, accepted);
    }

    internal static bool TryPreparePayload(
        Mark mark,
        string fingerprint,
        long durationMs,
        string keyId,
        out SubmitSegmentPayload? payload)
    {
        payload = null;
        if (!mark.IsComplete || string.IsNullOrWhiteSpace(fingerprint) || string.IsNullOrWhiteSpace(keyId))
        {
            return false;
        }

        if (durationMs <= 0 || durationMs > MaxDurationMs)
        {
            return false;
        }

        if (mark.StartMs < 0 || mark.EndMs <= mark.StartMs || mark.EndMs > durationMs)
        {
            return false;
        }

        var span = mark.EndMs - mark.StartMs;
        if (span > MaxSpanMs || span * 100 > durationMs * MaxSpanPercent)
        {
            return false;
        }

        if (mark.Category is null || !CoreCategories.IsCore(mark.Category))
        {
            return false;
        }

        if (mark.Severity is not (>= 0 and <= 3))
        {
            return false;
        }

        var action = mark.Action switch
        {
            "mute" => "mute",
            "skip" or "cut" => "skip",
            "mark" => "mark",
            _ => null,
        };
        if (action is null)
        {
            return false;
        }

        payload = new SubmitSegmentPayload
        {
            Fingerprint = fingerprint,
            DurationMs = durationMs,
            StartMs = mark.StartMs,
            EndMs = mark.EndMs,
            Category = mark.Category,
            Severity = mark.Severity.Value,
            Action = action,
            SubmitterId = keyId,
        };
        return true;
    }

    /// <summary>
    /// Fetches existing approved + pending segments for <paramref name="fingerprint"/> via the k-anonymity
    /// hash-prefix endpoint (R08) so retries never post duplicates. Returns <c>null</c> on upstream failure so the
    /// caller fails closed rather than duplicating segments.
    /// </summary>
    internal static async Task<HashSet<SegmentKey>?> FetchExistingAsync(
        HttpClient client,
        string apiBase,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        var prefix = CleanyfinSegmentProvider.HashFingerprint(fingerprint)[..CleanyfinSegmentProvider.HashPrefixLength];
        var url = $"{apiBase.TrimEnd('/')}/api/v1/segments/hash/{prefix}?includePending=true";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await CleanyfinSegmentProvider.ReadBoundedAsync(resp.Content, CleanyfinSegmentProvider.MaxResponseBytes, cts.Token).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<ExistingHashResponse>(bytes, ReadJson);
            var set = new HashSet<SegmentKey>();
            if (parsed?.ByFingerprint is not null && parsed.ByFingerprint.TryGetValue(fingerprint, out var segs) && segs is not null)
            {
                foreach (var s in segs)
                {
                    set.Add(new SegmentKey(
                        s.StartMs,
                        s.EndMs,
                        s.Category ?? string.Empty,
                        s.Severity,
                        s.Action ?? string.Empty,
                        s.SubmitterId ?? string.Empty));
                }
            }

            return set;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static async Task<HubShareResult> ShareAsync(
        HttpClient client,
        string apiBase,
        HubSigningKey key,
        string fingerprint,
        long durationMs,
        IReadOnlyList<Mark> marks,
        Func<DateTimeOffset> clock,
        Func<string> nonce,
        CancellationToken cancellationToken)
    {
        var existing = await FetchExistingAsync(client, apiBase, fingerprint, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return new HubShareResult(key.KeyId, fingerprint, 0, 0, 0, 0, "UpstreamUnavailable");
        }

        var url = apiBase.TrimEnd('/') + HubRequestSigning.SegmentsPath;
        int submitted = 0;
        int alreadyShared = 0;
        int skipped = 0;
        int failed = 0;
        string? stoppedReason = null;

        int postedAttempts = 0;
        for (int i = 0; i < marks.Count; i++)
        {
            if (!TryPreparePayload(marks[i], fingerprint, durationMs, key.KeyId, out var payload) || payload is null)
            {
                skipped++;
                continue;
            }

            var segKey = new SegmentKey(
                payload.StartMs,
                payload.EndMs,
                payload.Category,
                payload.Severity,
                payload.Action,
                payload.SubmitterId);
            if (existing.Contains(segKey))
            {
                alreadyShared++;
                continue;
            }

            if (postedAttempts >= MaxBatch)
            {
                skipped += marks.Count - i;
                stoppedReason = "BatchLimitReached";
                break;
            }

            postedAttempts++;
            var body = JsonSerializer.SerializeToUtf8Bytes(payload, SegmentsController.HubJson);
            int status;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                HubRequestSigning.Sign(req, key, HubRequestSigning.SegmentsPath, body, clock(), nonce());
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                status = (int)resp.StatusCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                failed++;
                stoppedReason = "UpstreamUnavailable";
                break;
            }

            if (status is >= 200 and < 300)
            {
                submitted++;
                existing.Add(segKey);
                continue;
            }

            failed++;
            stoppedReason = status switch
            {
                401 => "HubUnauthorized",
                403 => "HubForbidden",
                405 => "HubReadOnly",
                429 => "HubRateLimited",
                507 => "HubStorageFull",
                >= 500 => "UpstreamUnavailable",
                _ => null,
            };
            if (stoppedReason is not null)
            {
                break;
            }
        }

        return new HubShareResult(key.KeyId, fingerprint, submitted, alreadyShared, skipped, failed, stoppedReason);
    }

    private sealed class ExistingHashResponse
    {
        [JsonPropertyName("byFingerprint")]
        public Dictionary<string, List<ExistingSegment>>? ByFingerprint { get; set; }
    }

    private sealed class ExistingSegment
    {
        [JsonPropertyName("startMs")]
        public long StartMs { get; set; }

        [JsonPropertyName("endMs")]
        public long EndMs { get; set; }

        [JsonPropertyName("category")]
        public string? Category { get; set; }

        [JsonPropertyName("severity")]
        public int Severity { get; set; }

        [JsonPropertyName("action")]
        public string? Action { get; set; }

        [JsonPropertyName("submitterId")]
        public string? SubmitterId { get; set; }
    }
}
