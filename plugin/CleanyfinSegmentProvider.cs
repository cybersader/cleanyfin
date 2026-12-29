using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Profiles;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Cleanyfin;

/// <summary>
/// A Media Segment provider that emits the household's own published marks (an audit-verified local snapshot) and
/// community-tagged segments from the cleanyfin API, instead of analyzing media locally (the Intro Skipper pattern,
/// decision R02). Output is global per item — Jellyfin has no per-user segment
/// context (Spike A / R13), so per-profile enforcement is NOT done here. Native segments are best-effort cooperative
/// skips (the client decides, and polls), never the exact-cut path.
/// </summary>
/// <remarks>
/// Privacy (R08): the hub only ever sees the first <see cref="HashPrefixLength"/> hex characters of
/// SHA-256(fingerprint). It answers with every fingerprint sharing that prefix and the exact match is
/// picked here, so neither the fingerprint nor its full hash leaves the server.
/// Trust: the hub is a third party, so every returned segment is checked against the item's own runtime
/// and a span cap before it can become a skip, and only actions Jellyfin can honour are emitted.
/// </remarks>
public class CleanyfinSegmentProvider : IMediaSegmentProvider
{
    /// <summary>Hex characters of SHA-256(fingerprint) sent to the hub (server accepts 4-16).</summary>
    internal const int HashPrefixLength = 5;

    /// <summary>No single hub segment may cover more than this, whatever the runtime.</summary>
    internal const long MaxSpanMs = 10 * 60 * 1000;

    /// <summary>No single hub segment may cover more than this share of a known runtime.</summary>
    internal const int MaxSpanRuntimePercent = 20;

    /// <summary>Largest hub response read; a prefix bucket larger than this is refused, not truncated.</summary>
    internal const int MaxResponseBytes = 4 * 1024 * 1024;

    /// <summary>Maximum allowed R04 calibration shift and source/target runtime delta (+/- 5 minutes).</summary>
    internal const long MaxCalibrationOffsetMs = 5 * 60 * 1000;

    /// <summary>Maximum allowed mismatch between a calibration's recorded source duration and the local file's runtime.</summary>
    internal const long MaxLocalRuntimeMismatchMs = 2_000;

    /// <summary>Minimum distributed anchor count required before trusting a hub calibration link (R04).</summary>
    internal const int MinCalibrationAnchors = 2;

    /// <summary>Maximum distinct target prefixes fetched for one calibration bucket so a hostile hub cannot cause unbounded fan-out.</summary>
    internal const int MaxCalibrationBucketTargetPrefixes = 8;

    /// <summary>Maximum number of subscribed R09 curators per hub query (matches server store.MaxSubscribedCurators).</summary>
    internal const int MaxSubscribedCurators = 10;

    private static readonly Regex FingerprintPattern = new(@"^(osh:[0-9a-f]{16}|jf:[0-9a-f]{32})\z", RegexOptions.CultureInvariant);

    private static readonly Regex CuratorHandlePattern = new(@"^[a-z0-9][a-z0-9_-]{1,31}\z", RegexOptions.CultureInvariant);

    private static readonly Regex CuratorKeyIdPattern = new(@"^ed25519:[0-9a-f]{32}\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// The only hub action emitted. <c>mark</c> is annotation-only and <c>mute</c> has no Jellyfin segment form, so
    /// neither is ever emitted: a native skip must not pretend to mute.
    /// </summary>
    internal const string SkipAction = "skip";

    /// <summary>Browser-only live audio mute action; never emitted as a native Jellyfin skip segment.</summary>
    internal const string MuteAction = "mute";

    /// <summary>Annotation actions a household snapshot turns into native skips. A cut becomes a cooperative skip here.</summary>
    internal static readonly IReadOnlySet<string> LocalSkipActions = new HashSet<string>(StringComparer.Ordinal) { "skip", "cut" };

    /// <summary>Annotation action indexed exclusively for browser live audio muting (case-insensitive to match Hub precedence).</summary>
    internal static readonly IReadOnlySet<string> LocalMuteActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { MuteAction };

    /// <summary>Segment type used when the setting is empty or not one of <see cref="AllowedSegmentTypes"/>.</summary>
    internal const MediaSegmentType DefaultSegmentType = MediaSegmentType.Commercial;

    /// <summary>The segment types a household may pick. Wholphin ignores <c>Unknown</c>, so it is opt-in only.</summary>
    internal static readonly IReadOnlyList<MediaSegmentType> AllowedSegmentTypes =
    [
        MediaSegmentType.Commercial, MediaSegmentType.Intro, MediaSegmentType.Outro,
        MediaSegmentType.Preview, MediaSegmentType.Recap, MediaSegmentType.Unknown,
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<CleanyfinSegmentProvider> _logger;
    private readonly Func<PluginConfiguration?> _configuration;
    private readonly HouseholdSnapshots _household;
    private readonly CleanyfinSegmentIndex _segmentIndex;

    /// <summary>Per-mirror HTTP timeout (overridable in tests to verify timeout failover promptly).</summary>
    internal TimeSpan PerMirrorTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public CleanyfinSegmentProvider(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        ILogger<CleanyfinSegmentProvider> logger,
        CleanyfinSegmentIndex? segmentIndex = null)
        : this(httpClientFactory, libraryManager, logger, () => Plugin.Instance?.Configuration, HouseholdSnapshots.ForPlugin(), segmentIndex)
    {
    }

    /// <param name="household">Where published household snapshots and the marking record are read (tests pass temp folders).</param>
    internal CleanyfinSegmentProvider(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        ILogger<CleanyfinSegmentProvider> logger,
        Func<PluginConfiguration?> configuration,
        HouseholdSnapshots? household = null,
        CleanyfinSegmentIndex? segmentIndex = null)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _logger = logger;
        _configuration = configuration;
        _household = household ?? new HouseholdSnapshots(() => null, () => null, TimeProvider.System);
        _segmentIndex = segmentIndex ?? new CleanyfinSegmentIndex(() => null, _household);
    }

    /// <inheritdoc />
    public string Name => "Cleanyfin";

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(item is Video && Plugin.Instance?.IsShelfPath(item.Path)!=true);

    /// <summary>
    /// The household's own published marks first (audit-verified, C-4), then, when a hub URL is configured, the
    /// community hub. Identical spans are emitted once. A blank hub URL means household marks only: no network call.
    /// </summary>
    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(
        MediaSegmentGenerationRequest request,
        CancellationToken cancellationToken)
    {
        var config = _configuration();
        var item = _libraryManager.GetItemById(request.ItemId);
        if (item is null || Plugin.Instance?.IsShelfPath(item.Path) == true)
        {
            return Array.Empty<MediaSegmentDto>();
        }

        var type = EffectiveSegmentType(config?.SegmentType);
        var categories = ParseCategories(config?.SegmentCategories);
        var local = LocalSegments(request.ItemId, item, type, categories);
        var result = new List<MediaSegmentDto>(local.Skips.Count);
        var classified = new List<ClassifiedSegment>(local.Skips.Count + local.Mutes.Count);
        var localSkipSpans = new HashSet<(long StartTicks, long EndTicks)>();
        foreach (var entry in local.Skips)
        {
            if (localSkipSpans.Add((entry.Dto.StartTicks, entry.Dto.EndTicks)))
            {
                result.Add(entry.Dto);
            }
            classified.Add(entry.Classified);
        }

        var localMuteSpans = new HashSet<(long StartTicks, long EndTicks)>();
        foreach (var mute in local.Mutes)
        {
            localMuteSpans.Add((mute.StartTicks, mute.EndTicks));
            classified.Add(mute);
        }

        var rawApiBase = config is null ? "http://localhost:8080" : config.ApiBaseUrl;
        var apiBases = PluginConfiguration.ParseHubUrls(rawApiBase);
        if (apiBases.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(rawApiBase))
            {
                _logger.LogWarning("cleanyfin: ApiBaseUrl contains no valid http(s) hub URLs; skipping hub segments");
            }

            cancellationToken.ThrowIfCancellationRequested();
            _segmentIndex.Save(request.ItemId, classified);
            return result;
        }

        var useCalibration = config?.UseCalibratedHubSegments == true;
        var curatorsOnly = config?.CuratorsOnly == true;
        if (!TryParseCurators(config?.SubscribedCurators, out var subscribedCurators, out var curatorConfigError))
        {
            _logger.LogWarning("cleanyfin: invalid SubscribedCurators setting ({Error}); skipping hub segments to fail safe", curatorConfigError);
            cancellationToken.ThrowIfCancellationRequested();
            _segmentIndex.Save(request.ItemId, classified);
            return result;
        }

        if (curatorsOnly && subscribedCurators.Count == 0)
        {
            _logger.LogWarning("cleanyfin: CuratorsOnly is enabled without any SubscribedCurators; skipping hub segments to fail safe");
            cancellationToken.ThrowIfCancellationRequested();
            _segmentIndex.Save(request.ItemId, classified);
            return result;
        }

        var hubBatch = await HubSegments(request.ItemId, item, apiBases, type, categories, useCalibration, subscribedCurators, curatorsOnly, cancellationToken).ConfigureAwait(false);
        var hubSkipSpans = new HashSet<(long StartTicks, long EndTicks)>();
        foreach (var s in hubBatch.Skips)
        {
            var span = (s.Dto.StartTicks, s.Dto.EndTicks);
            // Household published marks always take precedence over community hub segments at the exact same span.
            if (localSkipSpans.Contains(span))
            {
                continue;
            }

            if (hubSkipSpans.Add(span))
            {
                result.Add(s.Dto);
            }
            classified.Add(s.Classified);
        }

        foreach (var m in hubBatch.Mutes)
        {
            var span = (m.StartTicks, m.EndTicks);
            if (localMuteSpans.Contains(span))
            {
                continue;
            }

            classified.Add(m);
        }

        // Never overwrite the persisted classification index when the scan/refresh was cancelled: Jellyfin aborts its
        // own DB replacement on cancellation and keeps the prior segments, so our index must stay aligned with them.
        cancellationToken.ThrowIfCancellationRequested();
        _segmentIndex.Save(request.ItemId, classified);
        return result;
    }

    private readonly record struct SegmentBatch(
        IReadOnlyList<(MediaSegmentDto Dto, ClassifiedSegment Classified)> Skips,
        IReadOnlyList<ClassifiedSegment> Mutes)
    {
        public static readonly SegmentBatch Empty = new(Array.Empty<(MediaSegmentDto, ClassifiedSegment)>(), Array.Empty<ClassifiedSegment>());
    }

    private SegmentBatch LocalSegments(Guid itemId, BaseItem item, MediaSegmentType type, IReadOnlySet<string>? categories)
    {
        var read = _household.Read(itemId);
        if (read.Snapshot is not { } snapshot)
        {
            if (read.Refusal is HouseholdSnapshots.Unaudited or HouseholdSnapshots.Invalid or HouseholdSnapshots.OtherItem or HouseholdSnapshots.AuditUnreadable)
            {
                _logger.LogWarning("cleanyfin: household snapshot for {ItemId} not used ({Refusal}): its bytes do not match the verified marking record", itemId, read.Refusal);
            }
            else if (read.Refusal is not HouseholdSnapshots.Absent)
            {
                _logger.LogInformation("cleanyfin: household snapshot for {ItemId} not used ({Refusal})", itemId, read.Refusal);
            }

            return SegmentBatch.Empty;
        }

        // Marks belong to the exact file they were made on. A cheap size check catches a replaced file; the full
        // edition check stays with the exact-cut path.
        if (!string.IsNullOrEmpty(item.Path) && File.Exists(item.Path) && new FileInfo(item.Path).Length != snapshot.Binding.SizeBytes)
        {
            _logger.LogInformation("cleanyfin: household snapshot for {ItemId} not used (FileChanged)", itemId);
            return SegmentBatch.Empty;
        }

        var apiSegments = snapshot.Annotations
            .Select(a => new ApiSegment { StartMs = a.StartMs, EndMs = a.EndMs, Category = a.Category, Severity = a.Severity, Action = a.Action })
            .ToArray();

        var effectiveTicks = HouseholdRunTimeTicks(item.RunTimeTicks, snapshot.Binding.DurationMs);
        var skips = AcceptClassified(
            itemId,
            apiSegments,
            effectiveTicks,
            categories,
            type,
            source: "household",
            actions: LocalSkipActions,
            classifiedAction: SkipAction);

        var mutes = AcceptClassified(
            itemId,
            apiSegments,
            effectiveTicks,
            categories,
            type,
            source: "household",
            actions: LocalMuteActions,
            classifiedAction: MuteAction).Select(x => x.Classified).ToArray();

        return new SegmentBatch(skips, mutes);
    }

    private readonly record struct MirrorAttempt(bool Done, SegmentBatch Segments, string? FailureReason, Exception? Error)
    {
        public static MirrorAttempt Terminal(SegmentBatch segments) => new(true, segments, null, null);
        public static MirrorAttempt RetryNext(string reason, Exception? error = null) => new(false, SegmentBatch.Empty, reason, error);
    }

    private async Task<SegmentBatch> HubSegments(
        Guid itemId,
        BaseItem item,
        IReadOnlyList<string> apiBases,
        MediaSegmentType type,
        IReadOnlySet<string>? categories,
        bool useCalibration,
        IReadOnlyList<string> subscribedCurators,
        bool curatorsOnly,
        CancellationToken cancellationToken)
    {
        // Release fingerprint = moviehash of the file, "jf:" + ItemId fallback
        // (decision R04). Same scheme the PWA resolves via /Cleanyfin/Fingerprint,
        // so a mark submitted from the PWA lines up with what we query here.
        var fp = Moviehash.Fingerprint(item.Path, itemId);
        var fpPrefix = HashFingerprint(fp)[..HashPrefixLength];
        var curatorQuery = BuildCuratorQueryString(subscribedCurators, curatorsOnly);
        var client = _httpClientFactory.CreateClient(NamedClient.Default);

        for (int i = 0; i < apiBases.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return SegmentBatch.Empty;
            }

            var apiBase = apiBases[i];
            var attempt = await TryFetchFromMirrorAsync(
                client,
                apiBase,
                itemId,
                item,
                fp,
                fpPrefix,
                curatorQuery,
                type,
                categories,
                useCalibration,
                subscribedCurators,
                curatorsOnly,
                cancellationToken).ConfigureAwait(false);

            if (attempt.Done)
            {
                return attempt.Segments;
            }

            if (i + 1 < apiBases.Count)
            {
                _logger.LogWarning(attempt.Error, "cleanyfin: hub {Hub} failed for {ItemId} ({Reason}); failing over to next mirror {NextHub}",
                    apiBase, itemId, attempt.FailureReason, apiBases[i + 1]);
            }
            else
            {
                // Never throw into the scan: degrade to "no hub segments" on any failure.
                _logger.LogWarning(attempt.Error, "cleanyfin: failed to fetch segments for {ItemId} from {Hub} ({Reason})",
                    itemId, apiBase, attempt.FailureReason);
            }
        }

        return SegmentBatch.Empty;
    }

    private static SegmentBatch AcceptHubBatch(
        Guid itemId,
        IEnumerable<ApiSegment>? segments,
        long? runTimeTicks,
        IReadOnlySet<string>? categories,
        MediaSegmentType type,
        IReadOnlyList<string> subscribedCurators,
        bool curatorsOnly,
        bool requireDurationMatch = false)
    {
        var resolvedSkips = ResolveCuratorPrecedence(segments, runTimeTicks, subscribedCurators, curatorsOnly, requireDurationMatch);
        var skips = AcceptClassified(itemId, resolvedSkips, runTimeTicks, categories, type, source: "hub", actions: null, requireDurationMatch: requireDurationMatch, classifiedAction: SkipAction);

        var resolvedMutes = ResolveCuratorPrecedenceForAction(segments, runTimeTicks, subscribedCurators, curatorsOnly, MuteAction, requireDurationMatch);
        var mutes = AcceptClassified(itemId, resolvedMutes, runTimeTicks, categories, type, source: "hub", actions: LocalMuteActions, requireDurationMatch: requireDurationMatch, classifiedAction: MuteAction)
            .Select(x => x.Classified)
            .ToArray();

        return new SegmentBatch(skips, mutes);
    }

    /// <summary>
    /// Executes a complete, self-consistent lookup (direct segments plus optional R04 calibration fallback)
    /// against one hub/mirror so R08 k-anonymity bucket reuse never correlates queries across distinct hubs.
    /// Client 4xx refusals terminate immediately without failing over; network, timeout, 5xx, and corrupt
    /// responses signal failover to the next configured mirror.
    /// </summary>
    private async Task<MirrorAttempt> TryFetchFromMirrorAsync(
        HttpClient client,
        string apiBase,
        Guid itemId,
        BaseItem item,
        string fp,
        string fpPrefix,
        string curatorQuery,
        MediaSegmentType type,
        IReadOnlySet<string>? categories,
        bool useCalibration,
        IReadOnlyList<string> subscribedCurators,
        bool curatorsOnly,
        CancellationToken cancellationToken)
    {
        var url = $"{apiBase}/api/v1/segments/hash/{fpPrefix}{curatorQuery}";

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(PerMirrorTimeout);

            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (status >= 400 && status < 500)
            {
                if (resp.StatusCode == HttpStatusCode.BadRequest && subscribedCurators.Count > 0)
                {
                    _logger.LogWarning("cleanyfin: hub rejected SubscribedCurators for {ItemId} (HTTP 400); check curator handles/keys in plugin settings", itemId);
                }
                else
                {
                    _logger.LogWarning("cleanyfin: hub {Hub} refused segment lookup for {ItemId} with HTTP {Status}; not failing over", apiBase, itemId, status);
                }

                return MirrorAttempt.Terminal(SegmentBatch.Empty);
            }

            if (!resp.IsSuccessStatusCode)
            {
                return MirrorAttempt.RetryNext($"HTTP {status}");
            }

            var body = await ReadBoundedAsync(resp.Content, MaxResponseBytes, cts.Token).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<HashPrefixResponse>(body, JsonOptions);

            // Only the exact release counts; everything else in the bucket is other people's titles.
            List<ApiSegment>? mine = null;
            parsed?.ByFingerprint?.TryGetValue(fp, out mine);
            if (mine is { Count: > 0 })
            {
                return MirrorAttempt.Terminal(AcceptHubBatch(itemId, mine, item.RunTimeTicks, categories, type, subscribedCurators, curatorsOnly, requireDurationMatch: true));
            }

            if (!useCalibration)
            {
                return MirrorAttempt.Terminal(SegmentBatch.Empty);
            }

            // Fail-safe R04 calibration fallback: requires a known local runtime and an unambiguous
            // moderator-approved calibration link fetched via k-anonymity hash prefix.
            long? localRuntimeMs = item.RunTimeTicks is > 0 ? item.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond : null;
            if (localRuntimeMs is null)
            {
                return MirrorAttempt.Terminal(SegmentBatch.Empty);
            }

            var targetBuckets = new Dictionary<string, Dictionary<string, List<ApiSegment>>>(StringComparer.Ordinal);
            if (parsed?.ByFingerprint is not null)
            {
                targetBuckets[fpPrefix] = parsed.ByFingerprint;
            }

            // Privacy (R08): always fetch BOTH v2 and v1 calibration buckets and collect ALL valid target prefixes
            // across both buckets in one canonical sorted order BEFORE looking up fp, so the HTTP request sequence
            // never reveals whether this particular file has a v2 calibration, a v1 calibration, or neither.
            CalibrationV2HashPrefixResponse? calV2Parsed = null;
            var calV2Url = $"{apiBase}/api/v1/calibrations/v2/hash/{fpPrefix}";
            using (var calV2Resp = await client.GetAsync(calV2Url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
            {
                var calV2Status = (int)calV2Resp.StatusCode;
                if (calV2Resp.StatusCode == HttpStatusCode.NotFound)
                {
                    // Older Hub without v2 calibrations.
                }
                else if (calV2Status >= 400 && calV2Status < 500)
                {
                    _logger.LogWarning("cleanyfin: hub {Hub} refused v2 calibration lookup for {ItemId} with HTTP {Status}; not failing over", apiBase, itemId, calV2Status);
                    return MirrorAttempt.Terminal(SegmentBatch.Empty);
                }
                else if (!calV2Resp.IsSuccessStatusCode)
                {
                    return MirrorAttempt.RetryNext($"calibrations v2 HTTP {calV2Status}");
                }
                else
                {
                    var calV2Body = await ReadBoundedAsync(calV2Resp.Content, MaxResponseBytes, cts.Token).ConfigureAwait(false);
                    calV2Parsed = JsonSerializer.Deserialize<CalibrationV2HashPrefixResponse>(calV2Body, JsonOptions);
                }
            }

            CalibrationHashPrefixResponse? calParsed = null;
            var calUrl = $"{apiBase}/api/v1/calibrations/hash/{fpPrefix}";
            using (var calResp = await client.GetAsync(calUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
            {
                var calStatus = (int)calResp.StatusCode;
                if (calResp.StatusCode == HttpStatusCode.NotFound)
                {
                    // Older Hub without v1 calibrations.
                }
                else if (calStatus >= 400 && calStatus < 500)
                {
                    _logger.LogWarning("cleanyfin: hub {Hub} refused calibration lookup for {ItemId} with HTTP {Status}; not failing over", apiBase, itemId, calStatus);
                    return MirrorAttempt.Terminal(SegmentBatch.Empty);
                }
                else if (!calResp.IsSuccessStatusCode)
                {
                    return MirrorAttempt.RetryNext($"calibrations HTTP {calStatus}");
                }
                else
                {
                    var calBody = await ReadBoundedAsync(calResp.Content, MaxResponseBytes, cts.Token).ConfigureAwait(false);
                    calParsed = JsonSerializer.Deserialize<CalibrationHashPrefixResponse>(calBody, JsonOptions);
                }
            }

            var combinedPrefixes = new SortedSet<string>(StringComparer.Ordinal);
            var v2Prefixes = CollectBucketTargetPrefixesV2(calV2Parsed?.ByFingerprint, fpPrefix, out bool v2FanoutExceeded);
            foreach (var p in v2Prefixes)
            {
                combinedPrefixes.Add(p);
            }

            var v1Prefixes = CollectBucketTargetPrefixes(calParsed?.ByFingerprint, fpPrefix, out bool v1FanoutExceeded);
            foreach (var p in v1Prefixes)
            {
                combinedPrefixes.Add(p);
            }

            if (v2FanoutExceeded || v1FanoutExceeded || combinedPrefixes.Count > MaxCalibrationBucketTargetPrefixes)
            {
                _logger.LogWarning("cleanyfin: calibration bucket {Prefix} exceeded {Cap} target prefixes; failing safe", fpPrefix, MaxCalibrationBucketTargetPrefixes);
                return MirrorAttempt.Terminal(SegmentBatch.Empty);
            }

            var fetchFailure = await FetchTargetBucketsAsync(
                client, apiBase, itemId, curatorQuery, subscribedCurators, combinedPrefixes.ToArray(), targetBuckets, cts.Token).ConfigureAwait(false);
            if (fetchFailure is { } fail)
            {
                return fail;
            }

            List<ApiCalibrationV2>? v2Candidates = null;
            calV2Parsed?.ByFingerprint?.TryGetValue(fp, out v2Candidates);

            var (chosenV2, conflictV2) = SelectCalibrationV2(fp, localRuntimeMs.Value, v2Candidates);
            if (conflictV2)
            {
                _logger.LogWarning("cleanyfin: conflicting v2 hub calibrations for {ItemId}; failing safe with no calibrated segments", itemId);
                return MirrorAttempt.Terminal(SegmentBatch.Empty);
            }

            if (chosenV2 is not null)
            {
                var v2TargetFp = chosenV2.TargetFingerprint;
                var v2TargetPrefix = HashFingerprint(v2TargetFp)[..HashPrefixLength];
                List<ApiSegment>? v2TargetSegs = null;
                if (targetBuckets.TryGetValue(v2TargetPrefix, out var v2Bucket))
                {
                    v2Bucket.TryGetValue(v2TargetFp, out v2TargetSegs);
                }

                var validV2TargetSegs = FilterTargetSegmentsByDuration(v2TargetSegs, chosenV2.TargetDurationMs);
                var mapped = MapSegments(validV2TargetSegs, chosenV2.Map, localRuntimeMs.Value);
                return MirrorAttempt.Terminal(AcceptHubBatch(itemId, mapped, item.RunTimeTicks, categories, type, subscribedCurators, curatorsOnly));
            }

            List<ApiCalibration>? candidates = null;
            calParsed?.ByFingerprint?.TryGetValue(fp, out candidates);

            var (chosen, conflict) = SelectCalibration(fp, localRuntimeMs.Value, candidates);
            if (conflict)
            {
                _logger.LogWarning("cleanyfin: conflicting hub calibrations for {ItemId}; failing safe with no calibrated segments", itemId);
                return MirrorAttempt.Terminal(SegmentBatch.Empty);
            }

            if (chosen is null)
            {
                return MirrorAttempt.Terminal(SegmentBatch.Empty);
            }

            var targetFp = chosen.TargetFingerprint!;
            var targetPrefix = HashFingerprint(targetFp)[..HashPrefixLength];
            List<ApiSegment>? targetSegs = null;
            if (targetBuckets.TryGetValue(targetPrefix, out var bucket))
            {
                bucket.TryGetValue(targetFp, out targetSegs);
            }

            var validTargetSegs = FilterTargetSegmentsByDuration(targetSegs, chosen.TargetDurationMs);
            var shifted = ShiftSegments(validTargetSegs, chosen.OffsetMs);
            return MirrorAttempt.Terminal(AcceptHubBatch(itemId, shifted, item.RunTimeTicks, categories, type, subscribedCurators, curatorsOnly));
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "cleanyfin: segment lookup cancelled for {ItemId}", itemId);
            return MirrorAttempt.Terminal(SegmentBatch.Empty);
        }
        catch (OperationCanceledException ex)
        {
            return MirrorAttempt.RetryNext("timeout", ex);
        }
        catch (Exception ex)
        {
            return MirrorAttempt.RetryNext(ex.GetType().Name, ex);
        }
    }

    private async Task<MirrorAttempt?> FetchTargetBucketsAsync(
        HttpClient client,
        string apiBase,
        Guid itemId,
        string curatorQuery,
        IReadOnlyList<string> subscribedCurators,
        IReadOnlyList<string> targetPrefixes,
        Dictionary<string, Dictionary<string, List<ApiSegment>>> targetBuckets,
        CancellationToken ct)
    {
        foreach (var prefix in targetPrefixes)
        {
            if (targetBuckets.ContainsKey(prefix))
            {
                continue;
            }

            var targetUrl = $"{apiBase}/api/v1/segments/hash/{prefix}{curatorQuery}";
            using var targetResp = await client.GetAsync(targetUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var targetStatus = (int)targetResp.StatusCode;
            if (targetStatus >= 400 && targetStatus < 500)
            {
                if (targetResp.StatusCode == HttpStatusCode.BadRequest && subscribedCurators.Count > 0)
                {
                    _logger.LogWarning("cleanyfin: hub rejected SubscribedCurators on calibrated target bucket for {ItemId} (HTTP 400)", itemId);
                }
                else
                {
                    _logger.LogWarning("cleanyfin: hub {Hub} refused calibrated target bucket for {ItemId} with HTTP {Status}; not failing over", apiBase, itemId, targetStatus);
                }

                return MirrorAttempt.Terminal(SegmentBatch.Empty);
            }

            if (!targetResp.IsSuccessStatusCode)
            {
                return MirrorAttempt.RetryNext($"target bucket HTTP {targetStatus}");
            }

            var targetBody = await ReadBoundedAsync(targetResp.Content, MaxResponseBytes, ct).ConfigureAwait(false);
            var targetParsed = JsonSerializer.Deserialize<HashPrefixResponse>(targetBody, JsonOptions);
            if (targetParsed?.ByFingerprint is not null)
            {
                targetBuckets[prefix] = targetParsed.ByFingerprint;
            }
        }

        return null;
    }

    /// <summary>
    /// Collects distinct valid target prefixes across every source in a v2 calibration bucket (excluding
    /// <paramref name="alreadyFetchedPrefix"/>) in sorted order, failing safe if the bucket demands more than
    /// <see cref="MaxCalibrationBucketTargetPrefixes"/> fetches.
    /// </summary>
    internal static IReadOnlyList<string> CollectBucketTargetPrefixesV2(
        Dictionary<string, List<ApiCalibrationV2>>? byFingerprint,
        string alreadyFetchedPrefix,
        out bool fanoutExceeded)
    {
        fanoutExceeded = false;
        if (byFingerprint is null || byFingerprint.Count == 0)
        {
            return Array.Empty<string>();
        }

        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (_, list) in byFingerprint)
        {
            if (list is null)
            {
                continue;
            }

            foreach (var c in list)
            {
                if (c?.TargetFingerprint is null || !FingerprintPattern.IsMatch(c.TargetFingerprint))
                {
                    continue;
                }

                var prefix = HashFingerprint(c.TargetFingerprint)[..HashPrefixLength];
                if (string.Equals(prefix, alreadyFetchedPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                set.Add(prefix);
                if (set.Count > MaxCalibrationBucketTargetPrefixes)
                {
                    fanoutExceeded = true;
                    return Array.Empty<string>();
                }
            }
        }

        return set.ToArray();
    }

    internal sealed record SelectedCalibrationV2(string TargetFingerprint, long SourceDurationMs, long TargetDurationMs, TimelineMap Map);

    /// <summary>
    /// Client-side zero-trust v2 calibration selector. Validates every candidate strictly against
    /// <see cref="TimelineMap.Validate(long, long)"/> and <see cref="MaxLocalRuntimeMismatchMs"/>, collapses
    /// agreeing calibrations by target fingerprint and interval mappings, and reports a conflict on any disagreement.
    /// </summary>
    internal static (SelectedCalibrationV2? Chosen, bool Conflict) SelectCalibrationV2(
        string sourceFingerprint,
        long localRuntimeMs,
        IEnumerable<ApiCalibrationV2>? candidates)
    {
        if (candidates is null || localRuntimeMs <= 0)
        {
            return (null, false);
        }

        SelectedCalibrationV2? chosen = null;
        foreach (var c in candidates)
        {
            if (c is null
                || string.IsNullOrEmpty(c.TargetFingerprint)
                || !FingerprintPattern.IsMatch(c.TargetFingerprint)
                || string.Equals(c.TargetFingerprint, sourceFingerprint, StringComparison.Ordinal)
                || c.SourceDurationMs <= 0
                || Math.Abs(c.SourceDurationMs - localRuntimeMs) > MaxLocalRuntimeMismatchMs
                || c.Intervals is null
                || c.Intervals.Count < 1
                || c.Intervals.Count > TimelineMap.MaxIntervals)
            {
                continue;
            }

            var intervals = new TimelineInterval[c.Intervals.Count];
            bool malformed = false;
            for (int i = 0; i < c.Intervals.Count; i++)
            {
                var raw = c.Intervals[i];
                if (raw is null)
                {
                    malformed = true;
                    break;
                }

                intervals[i] = new TimelineInterval(
                    raw.RefStartMs,
                    raw.RefEndMs,
                    raw.ScalePpm,
                    raw.OffsetMs,
                    raw.AnchorCount,
                    raw.MaxResidualMs);
            }

            if (malformed)
            {
                continue;
            }

            var map = new TimelineMap(intervals, c.Method ?? string.Empty);
            if (!map.Validate(c.SourceDurationMs, c.TargetDurationMs) || !map.Validate(localRuntimeMs, c.TargetDurationMs))
            {
                continue;
            }

            if (chosen is null)
            {
                chosen = new SelectedCalibrationV2(c.TargetFingerprint, c.SourceDurationMs, c.TargetDurationMs, map);
            }
            else if (!string.Equals(chosen.TargetFingerprint, c.TargetFingerprint, StringComparison.Ordinal)
                || !TimelineMap.IntervalsAgree(chosen.Map.Intervals, map.Intervals))
            {
                return (null, true);
            }
        }

        return (chosen, false);
    }

    /// <summary>
    /// Projects target segments onto the local timeline via <see cref="TimelineMap.TryMapSegment"/>, withholding any
    /// segment that falls outside verified intervals or crosses an uncovered cut gap.
    /// </summary>
    internal static IReadOnlyList<ApiSegment> MapSegments(IEnumerable<ApiSegment>? segments, TimelineMap map, long sourceDurationMs)
    {
        if (segments is null || sourceDurationMs <= 0)
        {
            return Array.Empty<ApiSegment>();
        }

        const long maxTickableMs = long.MaxValue / TimeSpan.TicksPerMillisecond;
        var outList = new List<ApiSegment>();
        foreach (var s in segments)
        {
            if (s is null)
            {
                continue;
            }

            if (!map.TryMapSegment(s.StartMs, s.EndMs, sourceDurationMs, out long mappedStart, out long mappedEnd))
            {
                continue;
            }

            if (mappedEnd > maxTickableMs)
            {
                continue;
            }

            outList.Add(new ApiSegment
            {
                StartMs = mappedStart,
                EndMs = mappedEnd,
                Category = s.Category,
                Severity = s.Severity,
                Action = s.Action,
                EndorsedBy = s.EndorsedBy,
                EndorsedByIds = s.EndorsedByIds,
                CuratorLocked = s.CuratorLocked,
            });
        }

        return outList;
    }

    /// <summary>
    /// Collects distinct valid target prefixes across every source in a calibration bucket (excluding
    /// <paramref name="alreadyFetchedPrefix"/>) in sorted order, failing safe if the bucket demands more than
    /// <see cref="MaxCalibrationBucketTargetPrefixes"/> fetches.
    /// </summary>
    internal static IReadOnlyList<string> CollectBucketTargetPrefixes(
        Dictionary<string, List<ApiCalibration>>? byFingerprint,
        string alreadyFetchedPrefix,
        out bool fanoutExceeded)
    {
        fanoutExceeded = false;
        if (byFingerprint is null || byFingerprint.Count == 0)
        {
            return Array.Empty<string>();
        }

        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (_, list) in byFingerprint)
        {
            if (list is null)
            {
                continue;
            }

            foreach (var c in list)
            {
                if (c?.TargetFingerprint is null || !FingerprintPattern.IsMatch(c.TargetFingerprint))
                {
                    continue;
                }

                var prefix = HashFingerprint(c.TargetFingerprint)[..HashPrefixLength];
                if (string.Equals(prefix, alreadyFetchedPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                set.Add(prefix);
                if (set.Count > MaxCalibrationBucketTargetPrefixes)
                {
                    fanoutExceeded = true;
                    return Array.Empty<string>();
                }
            }
        }

        return set.ToArray();
    }

    /// <summary>
    /// Client-side zero-trust R04 calibration selector. Filters out malformed, under-anchored, out-of-bounds,
    /// self-referencing, or runtime-mismatched links, collapses agreeing links by (targetFingerprint, offsetMs),
    /// and reports a conflict when more than one distinct pair remains.
    /// </summary>
    internal static (ApiCalibration? Chosen, bool Conflict) SelectCalibration(
        string sourceFingerprint,
        long localRuntimeMs,
        IEnumerable<ApiCalibration>? candidates)
    {
        if (candidates is null || localRuntimeMs <= 0)
        {
            return (null, false);
        }

        ApiCalibration? chosen = null;
        foreach (var c in candidates)
        {
            if (c is null
                || string.IsNullOrEmpty(c.TargetFingerprint)
                || !FingerprintPattern.IsMatch(c.TargetFingerprint)
                || string.Equals(c.TargetFingerprint, sourceFingerprint, StringComparison.Ordinal)
                || c.AnchorCount < MinCalibrationAnchors
                || c.OffsetMs < -MaxCalibrationOffsetMs || c.OffsetMs > MaxCalibrationOffsetMs
                || c.SourceDurationMs <= 0 || c.TargetDurationMs <= 0
                || Math.Abs(c.SourceDurationMs - localRuntimeMs) > MaxLocalRuntimeMismatchMs
                || Math.Abs(c.SourceDurationMs - c.TargetDurationMs) > MaxCalibrationOffsetMs)
            {
                continue;
            }

            if (chosen is null)
            {
                chosen = c;
            }
            else if (!string.Equals(chosen.TargetFingerprint, c.TargetFingerprint, StringComparison.Ordinal) || chosen.OffsetMs != c.OffsetMs)
            {
                return (null, true);
            }
        }

        return (chosen, false);
    }

    /// <summary>Drops calibrated target segments whose recorded runtime is missing or disagrees with the calibration's target duration.</summary>
    internal static IReadOnlyList<ApiSegment> FilterTargetSegmentsByDuration(IEnumerable<ApiSegment>? segments, long targetDurationMs)
    {
        if (segments is null || targetDurationMs <= 0)
        {
            return Array.Empty<ApiSegment>();
        }

        var result = new List<ApiSegment>();
        foreach (var s in segments)
        {
            if (s is not null && s.DurationMs > 0 && Math.Abs(s.DurationMs - targetDurationMs) <= MaxLocalRuntimeMismatchMs)
            {
                result.Add(s);
            }
        }

        return result;
    }

    /// <summary>Shifts hub segments by <paramref name="offsetMs"/> without overflowing; downstream <see cref="Accept"/> enforces runtime and span caps.</summary>
    internal static IReadOnlyList<ApiSegment> ShiftSegments(IEnumerable<ApiSegment>? segments, long offsetMs)
    {
        if (segments is null)
        {
            return Array.Empty<ApiSegment>();
        }

        const long maxTickableMs = long.MaxValue / TimeSpan.TicksPerMillisecond;
        var outList = new List<ApiSegment>();
        foreach (var s in segments)
        {
            if (s is null || s.StartMs < 0 || s.EndMs <= s.StartMs || s.EndMs > maxTickableMs)
            {
                continue;
            }

            long start = s.StartMs + offsetMs;
            long end = s.EndMs + offsetMs;
            if (start < 0 || end <= start || end > maxTickableMs)
            {
                continue;
            }

            outList.Add(new ApiSegment
            {
                StartMs = start,
                EndMs = end,
                Category = s.Category,
                Severity = s.Severity,
                Action = s.Action,
                EndorsedBy = s.EndorsedBy,
                EndorsedByIds = s.EndorsedByIds,
                CuratorLocked = s.CuratorLocked,
            });
        }

        return outList;
    }

    /// <summary>
    /// Strictly parses and deduplicates comma-separated R09 curator handles or <c>ed25519:</c> key ids.
    /// Returns false on any malformed entry or more than <see cref="MaxSubscribedCurators"/> entries so callers
    /// fail safe instead of silently falling back to unfiltered community segments.
    /// </summary>
    internal static bool TryParseCurators(string? configured, out IReadOnlyList<string> curators, out string? error)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            curators = Array.Empty<string>();
            error = null;
            return true;
        }

        if (configured.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            curators = Array.Empty<string>();
            error = "SubscribedCurators must be a single line";
            return false;
        }

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!CuratorHandlePattern.IsMatch(raw) && !CuratorKeyIdPattern.IsMatch(raw))
            {
                curators = Array.Empty<string>();
                error = $"invalid curator reference '{raw}'";
                return false;
            }

            if (seen.Add(raw))
            {
                list.Add(raw);
            }
        }

        if (list.Count > MaxSubscribedCurators)
        {
            curators = Array.Empty<string>();
            error = $"at most {MaxSubscribedCurators} subscribed curators are allowed";
            return false;
        }

        // Canonical ordinal sort avoids leaking the user's typing order as an extra fingerprint.
        list.Sort(StringComparer.Ordinal);
        curators = list;
        error = null;
        return true;
    }

    /// <summary>Builds the deterministic R09 query suffix (<c>?curators=...[&amp;curatorsOnly=true]</c>) for hash-prefix requests.</summary>
    internal static string BuildCuratorQueryString(IReadOnlyList<string> curators, bool curatorsOnly)
    {
        if (curators.Count == 0)
        {
            return string.Empty;
        }

        var query = "?curators=" + Uri.EscapeDataString(string.Join(",", curators));
        if (curatorsOnly)
        {
            query += "&curatorsOnly=true";
        }

        return query;
    }

    /// <summary>
    /// Client-side zero-trust R09 precedence filter: <c>subscribed-curator-locked &gt; subscribed-curator-endorsed &gt; community</c>.
    /// Matches strictly on exact subscribed handle (<c>endorsedBy</c>) or exact subscribed key id (<c>endorsedByIds</c>).
    /// Only structurally valid, in-bounds <c>skip</c> segments can claim curator precedence and suppress overlapping
    /// lower-tier hub skips of the same category (so a <c>mute</c> or <c>mark</c> annotation, which Jellyfin cannot emit,
    /// never silently removes a community skip). When <paramref name="curatorsOnly"/> is true, unendorsed community
    /// segments are dropped even if an older hub ignored the query parameter.
    /// </summary>
    internal static IReadOnlyList<ApiSegment> ResolveCuratorPrecedence(
        IEnumerable<ApiSegment>? segments,
        long? runTimeTicks,
        IReadOnlyList<string> subscribedCurators,
        bool curatorsOnly,
        bool requireDurationMatch = false) =>
        ResolveCuratorPrecedenceForAction(segments, runTimeTicks, subscribedCurators, curatorsOnly, SkipAction, requireDurationMatch);

    internal static IReadOnlyList<ApiSegment> ResolveCuratorPrecedenceForAction(
        IEnumerable<ApiSegment>? segments,
        long? runTimeTicks,
        IReadOnlyList<string> subscribedCurators,
        bool curatorsOnly,
        string actionName,
        bool requireDurationMatch = false)
    {
        if (segments is null)
        {
            return Array.Empty<ApiSegment>();
        }

        if (subscribedCurators.Count == 0)
        {
            return curatorsOnly ? Array.Empty<ApiSegment>() : segments.ToArray();
        }

        var subscribedHandles = new HashSet<string>(StringComparer.Ordinal);
        var subscribedKeyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in subscribedCurators)
        {
            if (CuratorKeyIdPattern.IsMatch(c))
            {
                subscribedKeyIds.Add(c);
            }
            else
            {
                subscribedHandles.Add(c);
            }
        }

        long? runtimeMs = runTimeTicks is > 0 ? runTimeTicks.Value / TimeSpan.TicksPerMillisecond : null;
        const long maxTickableMs = long.MaxValue / TimeSpan.TicksPerMillisecond;

        var items = new List<(ApiSegment Segment, int Tier, bool ValidAction)>();
        foreach (var s in segments)
        {
            if (s is null)
            {
                continue;
            }

            bool validAction = IsStructurallyValidActionForPrecedence(s, actionName, runtimeMs, maxTickableMs, requireDurationMatch);
            bool endorsed = validAction && IsEndorsedBySubscribedCurator(s.EndorsedBy, s.EndorsedByIds, subscribedHandles, subscribedKeyIds);
            int tier = !endorsed ? 0 : (s.CuratorLocked ? 2 : 1);

            if (curatorsOnly && tier == 0)
            {
                continue;
            }

            items.Add((s, tier, validAction));
        }

        var result = new List<ApiSegment>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var current = items[i];
            if (current.ValidAction && current.Tier < 2 && !string.IsNullOrEmpty(current.Segment.Category))
            {
                bool overridden = false;
                for (int j = 0; j < items.Count; j++)
                {
                    if (i == j)
                    {
                        continue;
                    }

                    var other = items[j];
                    if (!other.ValidAction || other.Tier <= current.Tier)
                    {
                        continue;
                    }

                    if (string.Equals(other.Segment.Category, current.Segment.Category, StringComparison.OrdinalIgnoreCase)
                        && other.Segment.StartMs < current.Segment.EndMs
                        && current.Segment.StartMs < other.Segment.EndMs)
                    {
                        overridden = true;
                        break;
                    }
                }

                if (overridden)
                {
                    continue;
                }
            }

            result.Add(current.Segment);
        }

        return result;
    }

    private static bool IsStructurallyValidActionForPrecedence(ApiSegment s, string actionName, long? runtimeMs, long maxTickableMs, bool requireDurationMatch = false)
    {
        if (!string.Equals(s.Action, actionName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (s.StartMs < 0 || s.EndMs <= s.StartMs || s.EndMs > maxTickableMs)
        {
            return false;
        }

        var spanMs = s.EndMs - s.StartMs;
        if (spanMs > MaxSpanMs)
        {
            return false;
        }

            if (requireDurationMatch)
            {
                if (s.DurationMs <= 0)
                {
                    return false;
                }

                if (runtimeMs is { } rtCheck && Math.Abs(s.DurationMs - rtCheck) > MaxLocalRuntimeMismatchMs)
                {
                    return false;
                }
            }

            if (runtimeMs is { } rt && (s.EndMs > rt || spanMs * 100 > rt * MaxSpanRuntimePercent))
            {
                return false;
            }

        return true;
    }

    private static bool IsEndorsedBySubscribedCurator(
        List<string>? endorsedBy,
        List<string>? endorsedByIds,
        HashSet<string> subscribedHandles,
        HashSet<string> subscribedKeyIds)
    {
        if (endorsedBy is not null && subscribedHandles.Count > 0)
        {
            foreach (var h in endorsedBy)
            {
                if (!string.IsNullOrEmpty(h) && subscribedHandles.Contains(h))
                {
                    return true;
                }
            }
        }

        if (endorsedByIds is not null && subscribedKeyIds.Count > 0)
        {
            foreach (var id in endorsedByIds)
            {
                if (!string.IsNullOrEmpty(id) && subscribedKeyIds.Contains(id))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The configured segment type when it is one of <see cref="AllowedSegmentTypes"/> (any case), else
    /// <see cref="DefaultSegmentType"/>. Numbers are not accepted, so a typo can never pick an unlisted type.
    /// </summary>
    internal static MediaSegmentType EffectiveSegmentType(string? configured)
    {
        var name = configured?.Trim();
        foreach (var t in AllowedSegmentTypes)
        {
            if (string.Equals(t.ToString(), name, StringComparison.OrdinalIgnoreCase))
            {
                return t;
            }
        }

        return DefaultSegmentType;
    }

    /// <summary>
    /// Effective runtime ticks for household marks: <c>EditionLayout.DurationMs</c> rounds up from microseconds and
    /// <c>HouseholdEditions.Consistent</c> permits up to 1 ms difference against Jellyfin's <c>RunTimeTicks</c>, so a
    /// valid mark ending at <paramref name="bindingDurationMs"/> can exceed <c>runTimeTicks / 10_000</c> by up to 2 ms.
    /// </summary>
    internal static long? HouseholdRunTimeTicks(long? runTimeTicks, long bindingDurationMs)
    {
        if (bindingDurationMs <= 0)
        {
            return runTimeTicks;
        }

        if (runTimeTicks is not > 0)
        {
            return bindingDurationMs * TimeSpan.TicksPerMillisecond;
        }

        var rtMs = runTimeTicks.Value / TimeSpan.TicksPerMillisecond;
        return bindingDurationMs > rtMs && bindingDurationMs - rtMs <= 2
            ? bindingDurationMs * TimeSpan.TicksPerMillisecond
            : runTimeTicks;
    }

    /// <summary>How many of a published snapshot's annotations the provider turns into native skips.</summary>
    internal static int NativeSkipCount(IEnumerable<AcceptedAnnotation> annotations, long? runTimeTicks, IReadOnlySet<string>? categories) =>
        Accept(
            Guid.Empty,
            annotations.Select(a => new ApiSegment { StartMs = a.StartMs, EndMs = a.EndMs, Category = a.Category, Action = a.Action }),
            runTimeTicks,
            categories,
            DefaultSegmentType,
            LocalSkipActions).Count;

    /// <summary>How many of a published snapshot's annotations the players may silence, by the same limits as when they ask.</summary>
    internal static int LiveMuteCount(IEnumerable<AcceptedAnnotation> annotations, long? runTimeTicks, IReadOnlySet<string>? categories) =>
        Accept(
            Guid.Empty,
            annotations.Select(a => new ApiSegment { StartMs = a.StartMs, EndMs = a.EndMs, Category = a.Category, Action = a.Action }),
            runTimeTicks,
            categories,
            DefaultSegmentType,
            LocalMuteActions).Count;

    /// <summary>
    /// Required by <see cref="IMediaSegmentProvider"/> from Jellyfin 12.x: discard anything this
    /// provider extracted for the item. Cleans up the per-item segment classification index used for per-viewer filtering.
    /// </summary>
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken)
    {
        _segmentIndex.Remove(itemId);
        return Task.CompletedTask;
    }

    /// <summary>Lowercase hex SHA-256 of the fingerprint, identical to the hub's <c>HashFingerprint</c>.</summary>
    internal static string HashFingerprint(string fingerprint) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint))).ToLowerInvariant();

    /// <summary>Comma-separated category allow-list; empty means every category.</summary>
    internal static HashSet<string>? ParseCategories(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(c);
        }

        return set.Count == 0 ? null : set;
    }

    /// <summary>
    /// Turns hub segments into Jellyfin segments, keeping only skips that fit the item: a non-negative start,
    /// an end after the start and within the runtime, and a span no longer than <see cref="MaxSpanMs"/> nor
    /// <see cref="MaxSpanRuntimePercent"/>% of a known runtime. All comparisons are in milliseconds, so no
    /// tick conversion happens until a value is known to fit in a tick count.
    /// </summary>
    internal static IReadOnlyList<MediaSegmentDto> Accept(
        Guid itemId,
        IEnumerable<ApiSegment>? segments,
        long? runTimeTicks,
        IReadOnlySet<string>? categories,
        MediaSegmentType type = DefaultSegmentType,
        IReadOnlySet<string>? actions = null,
        bool requireDurationMatch = false)
    {
        var accepted = AcceptClassified(itemId, segments, runTimeTicks, categories, type, source: "hub", actions, requireDurationMatch);
        var result = new List<MediaSegmentDto>(accepted.Count);
        foreach (var entry in accepted)
        {
            result.Add(entry.Dto);
        }
        return result;
    }

    internal static IReadOnlyList<(MediaSegmentDto Dto, ClassifiedSegment Classified)> AcceptClassified(
        Guid itemId,
        IEnumerable<ApiSegment>? segments,
        long? runTimeTicks,
        IReadOnlySet<string>? categories,
        MediaSegmentType type = DefaultSegmentType,
        string source = "hub",
        IReadOnlySet<string>? actions = null,
        bool requireDurationMatch = false,
        string classifiedAction = SkipAction)
    {
        var result = new List<(MediaSegmentDto, ClassifiedSegment)>();
        if (segments is null)
        {
            return result;
        }

        long? runtimeMs = runTimeTicks is > 0 ? runTimeTicks.Value / TimeSpan.TicksPerMillisecond : null;
        const long maxTickableMs = long.MaxValue / TimeSpan.TicksPerMillisecond;

        foreach (var s in segments)
        {
            if (s is null
                || (actions is null
                    ? !string.Equals(s.Action, SkipAction, StringComparison.OrdinalIgnoreCase)
                    : s.Action is null || !actions.Contains(s.Action))
                || (categories is not null && (s.Category is null || !categories.Contains(s.Category))))
            {
                continue;
            }

            if (s.StartMs < 0 || s.EndMs <= s.StartMs || s.EndMs > maxTickableMs)
            {
                continue;
            }

            // Safe: 0 <= StartMs < EndMs, so the difference cannot overflow.
            var spanMs = s.EndMs - s.StartMs;
            if (spanMs > MaxSpanMs)
            {
                continue;
            }

            if (requireDurationMatch)
            {
                if (s.DurationMs <= 0)
                {
                    continue;
                }

                if (runtimeMs is { } rtCheck && Math.Abs(s.DurationMs - rtCheck) > MaxLocalRuntimeMismatchMs)
                {
                    continue;
                }
            }

            if (runtimeMs is { } rt && (s.EndMs > rt || spanMs * 100 > rt * MaxSpanRuntimePercent))
            {
                continue;
            }

            var startTicks = s.StartMs * TimeSpan.TicksPerMillisecond;
            var endTicks = s.EndMs * TimeSpan.TicksPerMillisecond;
            var dto = new MediaSegmentDto
            {
                ItemId = itemId,
                // No content-filter segment type exists; borrow the configured one (default Commercial, which
                // Wholphin can skip; it ignores Unknown) and keep the real category in cleanyfin's own record (R14).
                Type = type,
                StartTicks = startTicks,
                EndTicks = endTicks,
            };
            var classified = new ClassifiedSegment(
                startTicks,
                endTicks,
                type,
                s.Category?.Trim().ToLowerInvariant() ?? string.Empty,
                s.Severity is >= 0 and <= 3 ? s.Severity : null,
                source,
                classifiedAction);
            result.Add((dto, classified));
        }

        return result;
    }

    /// <summary>Reads at most <paramref name="limit"/> bytes, throwing rather than truncating.</summary>
    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > 0 and var declared && declared > limit)
        {
            throw new InvalidDataException("response too large");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                throw new InvalidDataException("response too large");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private sealed class HashPrefixResponse
    {
        [JsonPropertyName("byFingerprint")]
        public Dictionary<string, List<ApiSegment>>? ByFingerprint { get; set; }
    }

    private sealed class CalibrationHashPrefixResponse
    {
        [JsonPropertyName("byFingerprint")]
        public Dictionary<string, List<ApiCalibration>>? ByFingerprint { get; set; }
    }

    private sealed class CalibrationV2HashPrefixResponse
    {
        [JsonPropertyName("byFingerprint")]
        public Dictionary<string, List<ApiCalibrationV2>>? ByFingerprint { get; set; }
    }

    internal sealed class ApiCalibration
    {
        [JsonPropertyName("targetFingerprint")]
        public string? TargetFingerprint { get; set; }

        [JsonPropertyName("offsetMs")]
        public long OffsetMs { get; set; }

        [JsonPropertyName("sourceDurationMs")]
        public long SourceDurationMs { get; set; }

        [JsonPropertyName("targetDurationMs")]
        public long TargetDurationMs { get; set; }

        [JsonPropertyName("anchorCount")]
        public int AnchorCount { get; set; }
    }

    internal sealed class ApiCalibrationV2
    {
        [JsonPropertyName("targetFingerprint")]
        public string? TargetFingerprint { get; set; }

        [JsonPropertyName("sourceDurationMs")]
        public long SourceDurationMs { get; set; }

        [JsonPropertyName("targetDurationMs")]
        public long TargetDurationMs { get; set; }

        [JsonPropertyName("method")]
        public string? Method { get; set; }

        [JsonPropertyName("intervals")]
        public List<ApiTimelineInterval>? Intervals { get; set; }
    }

    internal sealed class ApiTimelineInterval
    {
        [JsonPropertyName("refStartMs")]
        public long RefStartMs { get; set; }

        [JsonPropertyName("refEndMs")]
        public long RefEndMs { get; set; }

        [JsonPropertyName("scalePpm")]
        public int ScalePpm { get; set; }

        [JsonPropertyName("offsetMs")]
        public long OffsetMs { get; set; }

        [JsonPropertyName("anchorCount")]
        public int AnchorCount { get; set; }

        [JsonPropertyName("maxResidualMs")]
        public long MaxResidualMs { get; set; }
    }

    internal sealed class ApiSegment
    {
        [JsonPropertyName("startMs")]
        public long StartMs { get; set; }

        [JsonPropertyName("endMs")]
        public long EndMs { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; init; }

        [JsonPropertyName("category")]
        public string? Category { get; set; }

        [JsonPropertyName("severity")]
        public int? Severity { get; set; }

        [JsonPropertyName("action")]
        public string? Action { get; set; }

        [JsonPropertyName("endorsedBy")]
        public List<string>? EndorsedBy { get; set; }

        [JsonPropertyName("endorsedByIds")]
        public List<string>? EndorsedByIds { get; set; }

        [JsonPropertyName("curatorLocked")]
        public bool CuratorLocked { get; set; }
    }
}
