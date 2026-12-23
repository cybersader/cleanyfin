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
    string? StoppedReason,
    int ExcludedExternal = 0,
    string? RejectionSummary = null);

/// <summary>
/// Signs and submits accepted household marks to the configured cleanyfin hub using each user's per-user
/// Ed25519 key (<c>cleanyfin-request-v1</c>). Metadata-only (R01): strips household subcategories and free text,
/// refuses third-party external imports so only rights-clear original household marks are dedicated under CC0-1.0,
/// enforces hub span bounds locally, maps <c>cut</c> to <c>skip</c>, submits in signed batches of up to 100 marks
/// via <c>POST /api/v1/segments/batch</c> (with graceful fallback to sequential <c>POST /api/v1/segments</c> on
/// older hubs returning 404 or 405), relies on hub natural-key idempotent deduplication instead of pre-fetching
/// pending buckets, and halts immediately on terminal hub replies.
/// </summary>
internal static class HubShare
{
    internal const int MaxBatch = 2_000;
    internal const int BatchChunkSize = 100;
    internal const long MaxDurationMs = 48L * 60 * 60 * 1000;
    internal const long MaxSpanMs = 10L * 60 * 1000;
    internal const int MaxSpanPercent = 20;
    private const int MaxReplyBytes = 256 * 1024;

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
    /// True when a mark originated from a third-party external filter file and must never be shared to the Hub as CC0.
    /// Legacy marks created before explicit import origins retain <c>household-private</c> license; their revision 1
    /// method is inspected so any <c>import:*</c> mark fails closed even after later refinement edits.
    /// </summary>
    internal static bool IsExternalImport(Mark mark, IMarkingStore? store = null)
    {
        if (string.Equals(mark.Provenance.License, MarkLicenses.ExternalImport, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(mark.Provenance.License, MarkLicenses.HouseholdPrivate, StringComparison.Ordinal))
        {
            var originMethod = store?.FindMark(mark.Ref, 1)?.Provenance.Method ?? mark.Provenance.Method;
            if (originMethod.StartsWith("import:", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Selects accepted complete marks on the item's current edition binding when the actor holds reviewer rights,
    /// excluding external-import marks while reporting how many were held back.
    /// </summary>
    internal static (bool Permitted, Mark[] Marks, int ExcludedExternal) SelectShareableMarks(
        Governance governance,
        string actor,
        string bindingRev,
        IEnumerable<Mark> latestMarks,
        IMarkingStore? store = null)
    {
        if (!governance.MayReview(actor))
        {
            return (false, [], 0);
        }

        var accepted = latestMarks
            .Where(m => m.BindingRev == bindingRev && m.State == MarkingService.Accepted && m.IsComplete)
            .OrderBy(m => m.StartMs)
            .ThenBy(m => m.EndMs)
            .ToArray();

        var shareable = new List<Mark>(accepted.Length);
        int excludedExternal = 0;
        foreach (var mark in accepted)
        {
            if (IsExternalImport(mark, store))
            {
                excludedExternal++;
                continue;
            }

            shareable.Add(mark);
        }

        return (true, shareable.ToArray(), excludedExternal);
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

    internal static async Task<HubShareResult> ShareAsync(
        HttpClient client,
        string apiBase,
        HubSigningKey key,
        string fingerprint,
        long durationMs,
        IReadOnlyList<Mark> marks,
        Func<DateTimeOffset> clock,
        Func<string> nonce,
        CancellationToken cancellationToken,
        IMarkingStore? store = null,
        ISet<SegmentKey>? confirmedKeys = null)
    {
        var baseUrl = apiBase.TrimEnd('/');
        var batchUrl = baseUrl + HubRequestSigning.SegmentsBatchPath;
        var singleUrl = baseUrl + HubRequestSigning.SegmentsPath;

        int submitted = 0;
        int alreadyShared = 0;
        int skipped = 0;
        int failed = 0;
        int excludedExternal = 0;
        bool batchLimitHit = false;
        string? stoppedReason = null;

        var seen = new HashSet<SegmentKey>();
        var payloads = new List<SubmitSegmentPayload>(Math.Min(marks.Count, MaxBatch));
        for (int i = 0; i < marks.Count; i++)
        {
            var mark = marks[i];
            if (IsExternalImport(mark, store))
            {
                excludedExternal++;
                continue;
            }

            if (!TryPreparePayload(mark, fingerprint, durationMs, key.KeyId, out var payload) || payload is null)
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
            if (!seen.Add(segKey) || (confirmedKeys is not null && confirmedKeys.Contains(segKey)))
            {
                alreadyShared++;
                continue;
            }

            if (payloads.Count >= MaxBatch)
            {
                skipped++;
                batchLimitHit = true;
                continue;
            }

            payloads.Add(payload);
        }

        bool useBatch = true;
        var rejectionCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int offset = 0; offset < payloads.Count && stoppedReason is null; offset += BatchChunkSize)
        {
            int count = Math.Min(BatchChunkSize, payloads.Count - offset);
            var chunk = payloads.GetRange(offset, count);

            if (useBatch)
            {
                var batchBody = JsonSerializer.SerializeToUtf8Bytes(
                    new SubmitSegmentsBatchPayload { Segments = chunk },
                    SegmentsController.HubJson);
                int status;
                bool hasRetryAfter;
                byte[] replyBytes;
                bool readOk;
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(TimeSpan.FromSeconds(15));
                    using var req = new HttpRequestMessage(HttpMethod.Post, batchUrl) { Content = new ByteArrayContent(batchBody) };
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    HubRequestSigning.Sign(req, key, HubRequestSigning.SegmentsBatchPath, batchBody, clock(), nonce());
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                    status = (int)resp.StatusCode;
                    hasRetryAfter = resp.Headers.RetryAfter is not null || resp.Headers.Contains("Retry-After");
                    (readOk, replyBytes) = await ReadSafeReplyAsync(resp.Content, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    failed += chunk.Count;
                    stoppedReason = "UpstreamUnavailable";
                    break;
                }

                if (status is >= 200 and < 300)
                {
                    var parsedBatch = readOk
                        ? ParseBatchResponse(replyBytes, chunk.Count)
                        : BatchParseResult.Invalid;
                    if (!parsedBatch.Valid)
                    {
                        failed += chunk.Count;
                        stoppedReason = "UpstreamInvalid";
                        break;
                    }

                    submitted += parsedBatch.Submitted;
                    alreadyShared += parsedBatch.AlreadyShared;
                    failed += parsedBatch.Failed;
                    MergeRejectionReasons(rejectionCounts, parsedBatch.RejectionCounts);
                    if (confirmedKeys is not null)
                    {
                        if (parsedBatch.ConfirmedIndices is not null)
                        {
                            foreach (var idx in parsedBatch.ConfirmedIndices)
                            {
                                if (idx >= 0 && idx < chunk.Count)
                                    confirmedKeys.Add(KeyOf(chunk[idx]));
                            }
                        }
                        else if (parsedBatch.Failed == 0)
                        {
                            foreach (var p in chunk)
                                confirmedKeys.Add(KeyOf(p));
                        }
                    }

                    if (parsedBatch.TerminalStop is not null)
                    {
                        stoppedReason = parsedBatch.TerminalStop;
                        break;
                    }

                    continue;
                }

                if (status is 404 or 405)
                {
                    // Older hub without /api/v1/segments/batch (or a read-only mirror that will also answer 405 on single POST).
                    useBatch = false;
                }
                else if (status == 400 && chunk.Count > 1)
                {
                    // Fall back to sequential for this chunk so one rejected mark does not discard valid siblings.
                    var seq = await SendSequentialChunkAsync(client, singleUrl, key, chunk, clock, nonce, cancellationToken, confirmedKeys, rejectionCounts).ConfigureAwait(false);
                    submitted += seq.Submitted;
                    alreadyShared += seq.AlreadyShared;
                    failed += seq.Failed;
                    stoppedReason = seq.StoppedReason;
                    continue;
                }
                else
                {
                    failed += chunk.Count;
                    stoppedReason = MapTerminalStatus(status, readOk ? replyBytes : [], hasRetryAfter);
                    if (stoppedReason is not null)
                    {
                        break;
                    }

                    continue;
                }
            }

            if (!useBatch)
            {
                var seq = await SendSequentialChunkAsync(client, singleUrl, key, chunk, clock, nonce, cancellationToken, confirmedKeys, rejectionCounts).ConfigureAwait(false);
                submitted += seq.Submitted;
                alreadyShared += seq.AlreadyShared;
                failed += seq.Failed;
                stoppedReason = seq.StoppedReason;
            }
        }

        if (stoppedReason is null && batchLimitHit)
        {
            stoppedReason = "BatchLimitReached";
        }

        var rejectionSummary = FormatRejectionSummary(rejectionCounts);
        return new HubShareResult(key.KeyId, fingerprint, submitted, alreadyShared, skipped, failed, stoppedReason, excludedExternal, rejectionSummary);
    }

    private static SegmentKey KeyOf(SubmitSegmentPayload payload) => new(
        payload.StartMs,
        payload.EndMs,
        payload.Category,
        payload.Severity,
        payload.Action,
        payload.SubmitterId);

    private static async Task<(int Submitted, int AlreadyShared, int Failed, string? StoppedReason)> SendSequentialChunkAsync(
        HttpClient client,
        string singleUrl,
        HubSigningKey key,
        IReadOnlyList<SubmitSegmentPayload> chunk,
        Func<DateTimeOffset> clock,
        Func<string> nonce,
        CancellationToken cancellationToken,
        ISet<SegmentKey>? confirmedKeys,
        Dictionary<string, int> rejectionCounts)
    {
        int submitted = 0;
        int alreadyShared = 0;
        int failed = 0;
        string? stoppedReason = null;

        for (int i = 0; i < chunk.Count; i++)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(chunk[i], SegmentsController.HubJson);
            int status;
            bool deduplicatedHeader = false;
            bool hasRetryAfter = false;
            bool readOk = true;
            byte[] replyBytes = [];
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                using var req = new HttpRequestMessage(HttpMethod.Post, singleUrl) { Content = new ByteArrayContent(body) };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                HubRequestSigning.Sign(req, key, HubRequestSigning.SegmentsPath, body, clock(), nonce());
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                status = (int)resp.StatusCode;
                hasRetryAfter = resp.Headers.RetryAfter is not null || resp.Headers.Contains("Retry-After");
                if (resp.Headers.TryGetValues("X-Cleanyfin-Deduplicated", out var vals))
                {
                    deduplicatedHeader = vals.Any(v => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                }

                if ((status == 200 && !deduplicatedHeader) || status >= 400)
                {
                    (readOk, replyBytes) = await ReadSafeReplyAsync(resp.Content, cts.Token).ConfigureAwait(false);
                }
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
                confirmedKeys?.Add(KeyOf(chunk[i]));
                if (deduplicatedHeader || (status == 200 && readOk && HasTruthyFlag(replyBytes, "deduplicated")))
                {
                    alreadyShared++;
                }
                else
                {
                    submitted++;
                }

                continue;
            }

            failed++;
            var reason = ClassifyErrorLabel(status, readOk ? replyBytes : [], hasRetryAfter);
            if (reason is not null)
            {
                rejectionCounts[reason] = rejectionCounts.GetValueOrDefault(reason) + 1;
            }

            stoppedReason = MapTerminalStatus(status, readOk ? replyBytes : [], hasRetryAfter);
            if (stoppedReason is not null)
            {
                break;
            }
        }

        return (submitted, alreadyShared, failed, stoppedReason);
    }

    private static string? MapTerminalStatus(int status, byte[] replyBytes, bool hasRetryAfter)
    {
        if (status == 429)
        {
            return IsPendingQuotaReply(replyBytes, hasRetryAfter) ? "PendingQuotaExceeded" : "HubRateLimited";
        }

        return status switch
        {
            401 => "HubUnauthorized",
            403 => "HubForbidden",
            405 => "HubReadOnly",
            451 => "TakedownBlocked",
            507 => "HubStorageFull",
            >= 500 => "UpstreamUnavailable",
            _ => null,
        };
    }

    private static bool IsPendingQuotaReply(byte[] replyBytes, bool hasRetryAfter)
    {
        if (replyBytes.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(replyBytes);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var code = TryGetStringProperty(doc.RootElement, "code");
                    if (string.Equals(code, "pending_quota_exceeded", StringComparison.OrdinalIgnoreCase))
                        return true;
                    var err = TryGetStringProperty(doc.RootElement, "error");
                    if (err is not null && err.Contains("pending", StringComparison.OrdinalIgnoreCase) &&
                        (err.Contains("limit", StringComparison.OrdinalIgnoreCase) || err.Contains("quota", StringComparison.OrdinalIgnoreCase)))
                        return true;
                    if (TryGetArrayProperty(doc.RootElement, "results", out var results))
                    {
                        foreach (var item in results.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object)
                                continue;
                            var itemCode = TryGetStringProperty(item, "code");
                            var itemErr = TryGetStringProperty(item, "error");
                            if (string.Equals(itemCode, "pending_quota_exceeded", StringComparison.OrdinalIgnoreCase) ||
                                (itemErr is not null && itemErr.Contains("pending", StringComparison.OrdinalIgnoreCase)))
                                return true;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed JSON on error response.
            }
        }

        return false;
    }

    private static string? ClassifyErrorLabel(int status, byte[] replyBytes, bool hasRetryAfter)
    {
        if (status == 451)
            return "blocked by hub takedown";
        if (status == 429)
            return IsPendingQuotaReply(replyBytes, hasRetryAfter) ? "pending review quota reached" : "hub rate limit";
        if (status == 403)
            return "not permitted by hub";
        if (status == 507)
            return "hub storage full";
        if (status == 400)
            return "rejected by hub validation";
        return null;
    }

    private static async Task<(bool Ok, byte[] Bytes)> ReadSafeReplyAsync(HttpContent? content, CancellationToken cancellationToken)
    {
        if (content is null)
        {
            return (true, []);
        }

        try
        {
            return (true, await CleanyfinSegmentProvider.ReadBoundedAsync(content, MaxReplyBytes, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (false, []);
        }
    }

    private static bool HasTruthyFlag(byte[] jsonBytes, string propertyName)
    {
        if (jsonBytes.Length == 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                TryGetBooleanProperty(doc.RootElement, propertyName, out var b) && b;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal sealed record BatchParseResult(
        bool Valid,
        int Submitted,
        int AlreadyShared,
        int Failed,
        List<int>? ConfirmedIndices,
        Dictionary<string, int>? RejectionCounts,
        string? TerminalStop)
    {
        internal static readonly BatchParseResult Invalid = new(false, 0, 0, 0, null, null, null);
    }

    internal static BatchParseResult ParseBatchResponse(byte[] jsonBytes, int chunkSize)
    {
        if (jsonBytes.Length == 0)
        {
            return BatchParseResult.Invalid;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return BatchParseResult.Invalid;
            }

            List<int>? confirmedIndices = null;
            Dictionary<string, int>? rejectionCounts = null;
            string? terminalStop = null;
            int arrayCreated = 0;
            int arrayDedup = 0;
            int arrayFailed = 0;
            bool hasArray = TryGetArrayProperty(root, "results", out var array) || TryGetArrayProperty(root, "segments", out array);
            if (hasArray)
            {
                confirmedIndices = [];
                rejectionCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                int idx = 0;
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        return BatchParseResult.Invalid;
                    }

                    int itemIdx = TryGetIntProperty(item, "index", out var parsedIdx) ? parsedIdx : idx;
                    bool hasNumStatus = TryGetIntProperty(item, "status", out var numStatus);
                    var statusStr = TryGetStringProperty(item, "status");
                    var codeStr = TryGetStringProperty(item, "code");
                    var errorStr = TryGetStringProperty(item, "error");
                    bool isError = !string.IsNullOrEmpty(errorStr) ||
                        (hasNumStatus && numStatus >= 400) ||
                        string.Equals(statusStr, "error", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(statusStr, "rejected", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(statusStr, "failed", StringComparison.OrdinalIgnoreCase);
                    if (isError)
                    {
                        arrayFailed++;
                        string label;
                        if (numStatus == 451 || string.Equals(codeStr, "takedown_blocked", StringComparison.OrdinalIgnoreCase))
                        {
                            label = "blocked by hub takedown";
                        }
                        else if (numStatus == 429 && (string.Equals(codeStr, "pending_quota_exceeded", StringComparison.OrdinalIgnoreCase) ||
                            (errorStr is not null && errorStr.Contains("pending", StringComparison.OrdinalIgnoreCase))))
                        {
                            label = "pending review quota reached";
                            terminalStop ??= "PendingQuotaExceeded";
                        }
                        else if (numStatus == 507 || string.Equals(codeStr, "storage_full", StringComparison.OrdinalIgnoreCase))
                        {
                            label = "hub storage full";
                            terminalStop ??= "HubStorageFull";
                        }
                        else if (numStatus == 403 || string.Equals(codeStr, "submission_forbidden", StringComparison.OrdinalIgnoreCase))
                        {
                            label = "not permitted by hub";
                        }
                        else
                        {
                            label = !string.IsNullOrEmpty(errorStr) ? errorStr : "rejected by hub";
                        }

                        rejectionCounts[label] = rejectionCounts.GetValueOrDefault(label) + 1;
                    }
                    else if ((hasNumStatus && numStatus == 200) ||
                        (TryGetBooleanProperty(item, "deduplicated", out var isDedup) && isDedup) ||
                        (TryGetBooleanProperty(item, "duplicate", out var isDup) && isDup) ||
                        (TryGetBooleanProperty(item, "alreadyShared", out var isAlready) && isAlready) ||
                        string.Equals(statusStr, "duplicate", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(statusStr, "deduplicated", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(statusStr, "existing", StringComparison.OrdinalIgnoreCase))
                    {
                        arrayDedup++;
                        confirmedIndices.Add(itemIdx);
                    }
                    else if ((hasNumStatus && numStatus == 201) ||
                        string.Equals(statusStr, "created", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(statusStr, "submitted", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(statusStr, "ok", StringComparison.OrdinalIgnoreCase))
                    {
                        arrayCreated++;
                        confirmedIndices.Add(itemIdx);
                    }
                    else
                    {
                        return BatchParseResult.Invalid;
                    }

                    idx++;
                }
            }

            bool hasTopCreated = TryGetIntProperty(root, "created", out var topCreated)
                || TryGetIntProperty(root, "submitted", out topCreated);
            bool hasTopDedup = TryGetIntProperty(root, "deduplicated", out var topDedup)
                || TryGetIntProperty(root, "duplicates", out topDedup)
                || TryGetIntProperty(root, "alreadyShared", out topDedup)
                || TryGetIntProperty(root, "existing", out topDedup);
            bool hasTopFailed = TryGetIntProperty(root, "failed", out var topFailed)
                || TryGetIntProperty(root, "rejected", out topFailed);

            if (hasTopCreated || hasTopDedup || hasTopFailed)
            {
                if (topCreated < 0 || topDedup < 0 || topFailed < 0)
                    return BatchParseResult.Invalid;
                if (topCreated + topDedup + topFailed != chunkSize)
                    return BatchParseResult.Invalid;
                return new BatchParseResult(true, topCreated, topDedup, topFailed, confirmedIndices, rejectionCounts, terminalStop);
            }

            if (hasArray && arrayCreated + arrayDedup + arrayFailed == chunkSize)
            {
                return new BatchParseResult(true, arrayCreated, arrayDedup, arrayFailed, confirmedIndices, rejectionCounts, terminalStop);
            }
        }
        catch (JsonException)
        {
            return BatchParseResult.Invalid;
        }

        return BatchParseResult.Invalid;
    }

    private static void MergeRejectionReasons(Dictionary<string, int> target, Dictionary<string, int>? source)
    {
        if (source is null) return;
        foreach (var (k, v) in source)
        {
            target[k] = target.GetValueOrDefault(k) + v;
        }
    }

    private static string? FormatRejectionSummary(Dictionary<string, int> counts)
    {
        if (counts.Count == 0) return null;
        return string.Join(", ", counts.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{kv.Value} {kv.Key}"));
    }

    private static bool TryGetIntProperty(JsonElement obj, string name, out int value)
    {
        value = 0;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) &&
                p.Value.ValueKind == JsonValueKind.Number &&
                p.Value.TryGetInt32(out value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetBooleanProperty(JsonElement obj, string name, out bool value)
    {
        value = false;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) &&
                p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = p.Value.GetBoolean();
                return true;
            }
        }

        return false;
    }

    private static string? TryGetStringProperty(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) &&
                p.Value.ValueKind == JsonValueKind.String)
            {
                return p.Value.GetString();
            }
        }

        return null;
    }

    private static bool TryGetArrayProperty(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) &&
                p.Value.ValueKind == JsonValueKind.Array)
            {
                value = p.Value;
                return true;
            }
        }

        return false;
    }

    private sealed class SubmitSegmentsBatchPayload
    {
        [JsonPropertyName("segments")]
        public required List<SubmitSegmentPayload> Segments { get; init; }
    }
}
