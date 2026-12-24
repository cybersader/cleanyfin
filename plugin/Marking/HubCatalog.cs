using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>One normalized public title identifier paired with a release in the Hub catalog.</summary>
internal sealed record CatalogExternalId(string Scheme, string Id);

/// <summary>One defensively validated release entry from the Hub's full public catalog.</summary>
internal sealed record CatalogRelease(
    string Fingerprint,
    long DurationMs,
    int SegmentCount,
    IReadOnlyDictionary<string, int> Categories,
    IReadOnlyList<CatalogExternalId> ExternalIds);

/// <summary>A cached full catalog snapshot fetched from a configured Hub or read-only mirror.</summary>
internal sealed record CatalogSnapshot(
    bool Supported,
    long GeneratedAtUnix,
    string? ETag,
    DateTimeOffset FetchedAt,
    IReadOnlyList<CatalogRelease> Releases)
{
    internal static CatalogSnapshot Unsupported(DateTimeOffset fetchedAt) =>
        new(Supported: false, GeneratedAtUnix: 0, ETag: null, FetchedAt: fetchedAt, Releases: []);
}

/// <summary>Another copy of the same movie on the Hub, matched strictly locally against the cached catalog.</summary>
internal sealed record CatalogCandidate(
    string Fingerprint,
    long DurationMs,
    long? DurationDeltaMs,
    int SegmentCount,
    IReadOnlyDictionary<string, int> Categories);

/// <summary>
/// Private local movie catalog client. Fetches the Hub's full <c>GET /api/v1/catalog</c> payload with ETag caching
/// and multi-mirror failover, then performs every movie lookup strictly in memory so no title-specific query ever
/// leaves Jellyfin.
/// </summary>
internal sealed class HubCatalog
{
    internal const int MaxCatalogBytes = 8 * 1024 * 1024;
    internal const string CatalogPath = "/api/v1/catalog";
    internal const string SchemeTmdbMovie = "tmdb_movie";
    internal const string SchemeImdb = "imdb";
    internal static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan DefaultFailureCooldown = TimeSpan.FromMinutes(1);

    private const int MaxCacheKeys = 32;

    private static readonly Regex TmdbMovieIdPattern = new(@"^[1-9][0-9]{0,9}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ImdbIdPattern = new(@"^tt[0-9]{7,10}\z", RegexOptions.CultureInvariant);
    private static readonly Regex CategoryPattern = new(@"^[a-z][a-z0-9_]{0,31}\z", RegexOptions.CultureInvariant);

    internal static HubCatalog Shared { get; } = new();

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _refreshInterval;
    private readonly TimeSpan _failureCooldown;
    private readonly ConcurrentDictionary<string, CacheSlot> _cache = new(StringComparer.Ordinal);

    /// <summary>Per-mirror HTTP timeout (overridable in tests for prompt timeout failover checks).</summary>
    internal TimeSpan PerMirrorTimeout { get; set; } = TimeSpan.FromSeconds(10);

    internal HubCatalog(TimeProvider? timeProvider = null, TimeSpan? refreshInterval = null, TimeSpan? failureCooldown = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _refreshInterval = refreshInterval ?? DefaultRefreshInterval;
        _failureCooldown = failureCooldown ?? DefaultFailureCooldown;
    }

    private sealed class CacheSlot
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal CatalogSnapshot? Snapshot;
        internal DateTimeOffset? LastFailedAt;
        internal HubFeedback.Failure? LastFailure;
    }

    /// <summary>
    /// Extracts validated public external IDs from a local Jellyfin item without making any network calls.
    /// Maps <c>Tmdb</c> to <c>tmdb_movie</c> ONLY for <see cref="Movie"/> items so TV episode/series TMDB IDs can
    /// never collide with movie TMDB IDs. Maps <c>Imdb</c> (<c>tt...</c>) for any <see cref="Video"/>.
    /// </summary>
    internal static IReadOnlyList<CatalogExternalId> ExtractExternalIds(BaseItem? item)
    {
        if (item is not Video || item.ProviderIds is null || item.ProviderIds.Count == 0)
        {
            return [];
        }

        string? tmdb = null;
        string? imdb = null;
        bool isMovie = item is Movie;

        foreach (var (key, rawValue) in item.ProviderIds)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            if (isMovie && tmdb is null && string.Equals(key, "Tmdb", StringComparison.OrdinalIgnoreCase))
            {
                var candidate = rawValue.Trim();
                if (TmdbMovieIdPattern.IsMatch(candidate))
                {
                    tmdb = candidate;
                }
            }
            else if (imdb is null && string.Equals(key, "Imdb", StringComparison.OrdinalIgnoreCase))
            {
                var candidate = rawValue.Trim().ToLowerInvariant();
                if (ImdbIdPattern.IsMatch(candidate))
                {
                    imdb = candidate;
                }
            }
        }

        var ids = new List<CatalogExternalId>(2);
        if (tmdb is not null)
        {
            ids.Add(new CatalogExternalId(SchemeTmdbMovie, tmdb));
        }

        if (imdb is not null)
        {
            ids.Add(new CatalogExternalId(SchemeImdb, imdb));
        }

        return ids;
    }

    /// <summary>
    /// Matches other Hub copies of the same title strictly locally against <paramref name="snapshot"/>.
    /// Excludes <paramref name="currentFingerprint"/>, validates each entry defensively, and orders candidates by
    /// closest runtime difference first, then highest segment count, then fingerprint ascending.
    /// </summary>
    internal static IReadOnlyList<CatalogCandidate> MatchCandidates(
        CatalogSnapshot? snapshot,
        IReadOnlyList<CatalogExternalId>? localIds,
        string? currentFingerprint,
        long? localDurationMs)
    {
        if (snapshot is not { Supported: true } || snapshot.Releases.Count == 0 || localIds is null || localIds.Count == 0)
        {
            return [];
        }

        var wanted = new HashSet<(string Scheme, string Id)>();
        foreach (var id in localIds)
        {
            if (id is not null && TryNormalizeExternalId(id.Scheme, id.Id, out var normalized))
            {
                wanted.Add((normalized!.Scheme, normalized.Id));
            }
        }

        if (wanted.Count == 0)
        {
            return [];
        }

        var byFingerprint = new Dictionary<string, CatalogRelease>(StringComparer.Ordinal);
        foreach (var release in snapshot.Releases)
        {
            if (release is null
                || string.IsNullOrEmpty(release.Fingerprint)
                || !HubFeedback.IsOsh(release.Fingerprint)
                || string.Equals(release.Fingerprint, currentFingerprint, StringComparison.Ordinal)
                || release.DurationMs is <= 0 or > HubShare.MaxDurationMs
                || release.SegmentCount <= 0
                || release.ExternalIds is null
                || release.ExternalIds.Count == 0)
            {
                continue;
            }

            bool matched = false;
            foreach (var ext in release.ExternalIds)
            {
                if (ext is not null
                    && TryNormalizeExternalId(ext.Scheme, ext.Id, out var norm)
                    && wanted.Contains((norm!.Scheme, norm.Id)))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                continue;
            }

            if (!byFingerprint.TryGetValue(release.Fingerprint, out var existing) || release.SegmentCount > existing.SegmentCount)
            {
                byFingerprint[release.Fingerprint] = release;
            }
        }

        if (byFingerprint.Count == 0)
        {
            return [];
        }

        long? knownDuration = localDurationMs is > 0 ? localDurationMs.Value : null;
        var candidates = new List<CatalogCandidate>(byFingerprint.Count);
        foreach (var release in byFingerprint.Values)
        {
            var cleanCategories = SanitizeCategories(release.Categories);
            long? deltaMs = knownDuration is { } local ? release.DurationMs - local : null;
            candidates.Add(new CatalogCandidate(release.Fingerprint, release.DurationMs, deltaMs, release.SegmentCount, cleanCategories));
        }

        if (knownDuration.HasValue)
        {
            return candidates
                .OrderBy(c => Math.Abs(c.DurationDeltaMs!.Value))
                .ThenByDescending(c => c.SegmentCount)
                .ThenBy(c => c.Fingerprint, StringComparer.Ordinal)
                .ToArray();
        }

        return candidates
            .OrderByDescending(c => c.SegmentCount)
            .ThenBy(c => c.Fingerprint, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Returns the cached catalog snapshot for the ordered <paramref name="apiBases"/> list, refreshing from the
    /// Hub (with <c>If-None-Match</c> ETag revalidation and multi-mirror failover) only when expired or forced.
    /// Concurrent callers for the same mirror list coalesce cleanly behind one per-key lock.
    /// </summary>
    internal async Task<CatalogSnapshot> GetAsync(
        HttpClient client,
        IReadOnlyList<string> apiBases,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        var normalized = NormalizeBases(apiBases);
        var now = _timeProvider.GetUtcNow();
        if (normalized.Length == 0)
        {
            return CatalogSnapshot.Unsupported(now);
        }

        var cacheKey = string.Join('\n', normalized);
        if (_cache.Count >= MaxCacheKeys && !_cache.ContainsKey(cacheKey))
        {
            _cache.Clear();
        }

        var slot = _cache.GetOrAdd(cacheKey, _ => new CacheSlot());
        if (!forceRefresh)
        {
            var fast = Volatile.Read(ref slot.Snapshot);
            if (fast is not null && IsFresh(fast, now))
            {
                return fast;
            }
        }

        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _timeProvider.GetUtcNow();
            var current = slot.Snapshot;
            if (!forceRefresh && current is not null && IsFresh(current, now))
            {
                return current;
            }

            if (!forceRefresh && IsInFailureCooldown(slot.LastFailedAt, now))
            {
                if (current is { Supported: true })
                {
                    return current;
                }

                throw slot.LastFailure ?? new HubFeedback.Failure("UpstreamUnavailable", 502);
            }

            string? etag = current is { Supported: true, ETag.Length: > 0 } ? current.ETag : null;
            bool primaryNotSupported = false;
            HubFeedback.Failure? clientFailure = null;

            for (int i = 0; i < normalized.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var apiBase = normalized[i];
                var attempt = await TryFetchMirrorAsync(client, apiBase, etag, current, now, cancellationToken).ConfigureAwait(false);
                if (attempt.Outcome == MirrorOutcome.Success)
                {
                    slot.LastFailedAt = null;
                    slot.LastFailure = null;
                    slot.Snapshot = attempt.Snapshot!;
                    return attempt.Snapshot!;
                }

                if (attempt.Outcome == MirrorOutcome.NotSupported)
                {
                    // Only trust "catalog not supported" from the primary Hub; an older fallback mirror returning 404
                    // during a brief primary outage must never wipe a valid cached catalog.
                    if (i == 0)
                    {
                        primaryNotSupported = true;
                        break;
                    }

                    continue;
                }

                if (attempt.Outcome == MirrorOutcome.ClientFailure)
                {
                    clientFailure ??= attempt.Failure;
                    break;
                }
            }

            if (primaryNotSupported)
            {
                slot.LastFailedAt = null;
                slot.LastFailure = null;
                var unsupported = CatalogSnapshot.Unsupported(now);
                slot.Snapshot = unsupported;
                return unsupported;
            }

            var failure = clientFailure ?? new HubFeedback.Failure("UpstreamUnavailable", 502);
            slot.LastFailedAt = now;
            slot.LastFailure = failure;

            if (current is { Supported: true } && !forceRefresh)
            {
                return current;
            }

            throw failure;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private bool IsFresh(CatalogSnapshot snapshot, DateTimeOffset now)
    {
        var age = now - snapshot.FetchedAt;
        return age >= TimeSpan.Zero && age < _refreshInterval;
    }

    private bool IsInFailureCooldown(DateTimeOffset? lastFailedAt, DateTimeOffset now)
    {
        if (lastFailedAt is not { } failed || _failureCooldown <= TimeSpan.Zero)
        {
            return false;
        }

        var age = now - failed;
        return age >= TimeSpan.Zero && age < _failureCooldown;
    }

    private enum MirrorOutcome
    {
        Success,
        NotSupported,
        ClientFailure,
        RetryNext,
    }

    private readonly record struct MirrorResult(MirrorOutcome Outcome, CatalogSnapshot? Snapshot = null, HubFeedback.Failure? Failure = null);

    private async Task<MirrorResult> TryFetchMirrorAsync(
        HttpClient client,
        string apiBase,
        string? etag,
        CatalogSnapshot? current,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, apiBase + CatalogPath);
            if (!string.IsNullOrEmpty(etag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(PerMirrorTimeout);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (current is { Supported: true })
                {
                    var newEtag = ExtractETag(response) ?? current.ETag;
                    return new MirrorResult(MirrorOutcome.Success, current with { ETag = newEtag, FetchedAt = now });
                }

                return new MirrorResult(MirrorOutcome.RetryNext);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new MirrorResult(MirrorOutcome.NotSupported);
            }

            if (status is >= 400 and < 500)
            {
                return new MirrorResult(MirrorOutcome.ClientFailure, Failure: MapClientStatus(status));
            }

            if (!response.IsSuccessStatusCode)
            {
                return new MirrorResult(MirrorOutcome.RetryNext);
            }

            var bytes = await CleanyfinSegmentProvider.ReadBoundedAsync(response.Content, MaxCatalogBytes, timeout.Token).ConfigureAwait(false);
            if (!TryParseCatalog(bytes, out var generatedAtUnix, out var releases))
            {
                return new MirrorResult(MirrorOutcome.RetryNext);
            }

            var snapshot = new CatalogSnapshot(
                Supported: true,
                GeneratedAtUnix: generatedAtUnix,
                ETag: ExtractETag(response),
                FetchedAt: now,
                Releases: releases);
            return new MirrorResult(MirrorOutcome.Success, snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or InvalidDataException or JsonException or UriFormatException)
        {
            return new MirrorResult(MirrorOutcome.RetryNext);
        }
    }

    internal static bool TryParseCatalog(byte[] bytes, out long generatedAtUnix, out IReadOnlyList<CatalogRelease> releases)
    {
        generatedAtUnix = 0;
        releases = [];
        if (bytes.Length == 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("generatedAtUnix", out var genProp) && genProp.ValueKind == JsonValueKind.Number)
            {
                genProp.TryGetInt64(out generatedAtUnix);
            }

            if (!root.TryGetProperty("releases", out var relProp))
            {
                return false;
            }

            if (relProp.ValueKind == JsonValueKind.Null)
            {
                if (root.TryGetProperty("count", out var countProp)
                    && countProp.ValueKind == JsonValueKind.Number
                    && countProp.TryGetInt32(out var count)
                    && count == 0)
                {
                    return true;
                }

                return false;
            }

            if (relProp.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var list = new List<CatalogRelease>();
            foreach (var element in relProp.EnumerateArray())
            {
                if (TryParseRelease(element, out var parsed))
                {
                    list.Add(parsed!);
                }
            }

            releases = list;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseRelease(JsonElement element, out CatalogRelease? release)
    {
        release = null;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!element.TryGetProperty("fingerprint", out var fpProp) || fpProp.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var fingerprint = fpProp.GetString();
        if (string.IsNullOrEmpty(fingerprint) || !HubFeedback.IsOsh(fingerprint))
        {
            return false;
        }

        if (!element.TryGetProperty("durationMs", out var durProp)
            || durProp.ValueKind != JsonValueKind.Number
            || !durProp.TryGetInt64(out var durationMs)
            || durationMs is <= 0 or > HubShare.MaxDurationMs)
        {
            return false;
        }

        if (!element.TryGetProperty("segmentCount", out var segProp)
            || segProp.ValueKind != JsonValueKind.Number
            || !segProp.TryGetInt32(out var segmentCount)
            || segmentCount <= 0)
        {
            return false;
        }

        var categories = new Dictionary<string, int>(StringComparer.Ordinal);
        if (element.TryGetProperty("categories", out var catProp) && catProp.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in catProp.EnumerateObject())
            {
                if (CategoryPattern.IsMatch(prop.Name)
                    && prop.Value.ValueKind == JsonValueKind.Number
                    && prop.Value.TryGetInt32(out var count)
                    && count > 0)
                {
                    categories[prop.Name] = count;
                }
            }
        }

        var externalIds = new List<CatalogExternalId>();
        if (element.TryGetProperty("externalIds", out var extProp) && extProp.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<(string Scheme, string Id)>();
            foreach (var item in extProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!item.TryGetProperty("scheme", out var schemeProp) || schemeProp.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if (TryNormalizeExternalId(schemeProp.GetString(), idProp.GetString(), out var normalized)
                    && seen.Add((normalized!.Scheme, normalized.Id)))
                {
                    externalIds.Add(normalized);
                }
            }
        }

        release = new CatalogRelease(fingerprint, durationMs, segmentCount, categories, externalIds);
        return true;
    }

    internal static bool TryNormalizeExternalId(string? scheme, string? id, out CatalogExternalId? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(scheme) || string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var cleanId = id.Trim();
        if (string.Equals(scheme, SchemeTmdbMovie, StringComparison.Ordinal))
        {
            if (!TmdbMovieIdPattern.IsMatch(cleanId))
            {
                return false;
            }

            normalized = new CatalogExternalId(SchemeTmdbMovie, cleanId);
            return true;
        }

        if (string.Equals(scheme, SchemeImdb, StringComparison.Ordinal))
        {
            cleanId = cleanId.ToLowerInvariant();
            if (!ImdbIdPattern.IsMatch(cleanId))
            {
                return false;
            }

            normalized = new CatalogExternalId(SchemeImdb, cleanId);
            return true;
        }

        return false;
    }

    private static Dictionary<string, int> SanitizeCategories(IReadOnlyDictionary<string, int>? raw)
    {
        var clean = new Dictionary<string, int>(StringComparer.Ordinal);
        if (raw is null)
        {
            return clean;
        }

        foreach (var (key, count) in raw)
        {
            if (!string.IsNullOrEmpty(key) && CategoryPattern.IsMatch(key) && count > 0)
            {
                clean[key] = count;
            }
        }

        return clean;
    }

    private static string[] NormalizeBases(IReadOnlyList<string>? apiBases)
    {
        if (apiBases is null || apiBases.Count == 0)
        {
            return [];
        }

        var result = new List<string>(apiBases.Count);
        for (int i = 0; i < apiBases.Count; i++)
        {
            var trimmed = apiBases[i]?.Trim().TrimEnd('/');
            if (!string.IsNullOrEmpty(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result.ToArray();
    }

    private static string? ExtractETag(HttpResponseMessage response)
    {
        var parsed = response.Headers.ETag?.ToString();
        if (!string.IsNullOrWhiteSpace(parsed))
        {
            return parsed;
        }

        if (response.Headers.TryGetValues("ETag", out var values))
        {
            foreach (var v in values)
            {
                if (!string.IsNullOrWhiteSpace(v))
                {
                    return v.Trim();
                }
            }
        }

        return null;
    }

    private static HubFeedback.Failure MapClientStatus(int status) => status switch
    {
        400 => new HubFeedback.Failure("HubRejected", 422),
        401 => new HubFeedback.Failure("HubUnauthorized"),
        403 => new HubFeedback.Failure("HubForbidden"),
        405 => new HubFeedback.Failure("HubReadOnly", 409),
        409 => new HubFeedback.Failure("HubConflict", 409),
        429 => new HubFeedback.Failure("HubRateLimited", 429),
        _ => new HubFeedback.Failure("UpstreamUnavailable"),
    };
}
