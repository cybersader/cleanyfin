using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Cleanyfin.Marking;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

internal sealed record EdgeFinderPlan(
    bool Configured,
    string Location,
    bool IsOutside,
    string? Host,
    string OutsideRule,
    int MaxStills,
    bool InsecureOutsideKey);

internal sealed record EdgeFinderRunOutcome(
    EdgeSuggestion? Suggestion,
    int SentStills,
    string? Host,
    string? Refusal,
    int StatusCode,
    bool StoppedEarly = false);

/// <summary>
/// Coordinates single-flight edge-finder searches: plan evaluation, at-home vs outside policy enforcement,
/// pre-send and post-send outside auditing, FFmpeg cut detection and in-memory still extraction, and DNS-pinned
/// OpenAI-compatible vision calls with one-time widening up to 5 minutes.
/// </summary>
public sealed class EdgeFinderService
{
    internal static readonly TimeSpan OverallSearchTimeout = TimeSpan.FromSeconds(90);

    private readonly EdgeFinderSettingsStore _settings;
    private readonly EdgeFinderAuditLog _audit;
    private readonly IEdgeFinderDnsResolver _dns;
    private readonly IEdgeFinderMedia _media;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _overallTimeout;
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? _connectOverride;
    private readonly SemaphoreSlim _singleFlight = new(1, 1);

    public EdgeFinderService(EdgeFinderSettingsStore settings, EdgeFinderAuditLog audit)
        : this(settings, audit, SystemEdgeFinderDnsResolver.Shared, FfmpegEdgeFinderMedia.Shared,
            () => DateTimeOffset.UtcNow, EdgeFinderNetwork.DefaultRequestTimeout, OverallSearchTimeout, null)
    {
    }

    internal EdgeFinderService(
        EdgeFinderSettingsStore settings,
        EdgeFinderAuditLog audit,
        IEdgeFinderDnsResolver? dns = null,
        IEdgeFinderMedia? media = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? requestTimeout = null,
        TimeSpan? overallTimeout = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? connectOverride = null)
    {
        _settings = settings;
        _audit = audit;
        _dns = dns ?? SystemEdgeFinderDnsResolver.Shared;
        _media = media ?? FfmpegEdgeFinderMedia.Shared;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _requestTimeout = requestTimeout ?? EdgeFinderNetwork.DefaultRequestTimeout;
        _overallTimeout = overallTimeout ?? OverallSearchTimeout;
        _connectOverride = connectOverride;
    }

    internal async Task<EdgeFinderPlan> GetPlanAsync(CancellationToken cancellationToken)
    {
        var (doc, hasKey) = _settings.Load();
        var pic = doc.Pictures;
        if (!pic.IsConfigured || !Uri.TryCreate(pic.Address, UriKind.Absolute, out var uri))
        {
            return new EdgeFinderPlan(
                Configured: false,
                Location: "none",
                IsOutside: false,
                Host: null,
                OutsideRule: pic.OutsideRule,
                MaxStills: EdgeFinderSpan.MaxStills,
                InsecureOutsideKey: false);
        }

        IPAddress[] addresses;
        try
        {
            addresses = await _dns.ResolveAsync(uri.Host, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Never claim an unresolvable host is at home.
            return new EdgeFinderPlan(
                Configured: true,
                Location: "unknown",
                IsOutside: true,
                Host: uri.Host,
                OutsideRule: pic.OutsideRule,
                MaxStills: EdgeFinderSpan.MaxStills,
                InsecureOutsideKey: hasKey && string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase));
        }

        bool isAtHome = EdgeFinderNetwork.AllAtHome(addresses);
        bool isOutside = !isAtHome;
        bool insecureKey = isOutside && hasKey && string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase);

        return new EdgeFinderPlan(
            Configured: true,
            Location: isAtHome ? "home" : "outside",
            IsOutside: isOutside,
            Host: uri.Host,
            OutsideRule: pic.OutsideRule,
            MaxStills: EdgeFinderSpan.MaxStills,
            InsecureOutsideKey: insecureKey);
    }

    internal async Task<EdgeFinderRunOutcome> FindEdgesAsync(
        string actor,
        string itemId,
        string mediaPath,
        long? durationMs,
        string? ffmpegPath,
        FindEdgesRequest request,
        CancellationToken cancellationToken)
    {
        if (durationMs is > 0 && request.AtMs > durationMs.Value)
            return Fail("InvalidValue", 422);

        if (!FfmpegEdgeFinderMedia.IsValidFfmpegPath(ffmpegPath))
            return Fail("MediaEncoderUnavailable", 503);

        if (!await _singleFlight.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return Fail("SearchAlreadyRunning", 409);

        try
        {
            using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            overallCts.CancelAfter(_overallTimeout);
            var ct = overallCts.Token;

            var (pic, apiKey) = _settings.LoadForSearch();
            bool wantModel = pic.IsConfigured && EdgeFinderSpan.SupportsPictureModel(request.Category);

            if (!wantModel)
                return await RunCutsOnlyAsync(ffmpegPath!, mediaPath, request.AtMs, durationMs, ct, cancellationToken).ConfigureAwait(false);

            if (!MarkingRequests.TryNormalizeHttpBaseAddress(pic.Address, out var normalizedAddress) ||
                !Uri.TryCreate(normalizedAddress, UriKind.Absolute, out var baseUri))
                return Fail("EdgeFinderSettingsInvalid", 409);

            IPAddress[] checkedAddresses;
            try
            {
                checkedAddresses = await _dns.ResolveAsync(baseUri.Host, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Fail("ModelUnavailable", 502);
            }

            if (checkedAddresses.Length == 0)
                return Fail("ModelUnavailable", 502);

            bool isAtHome = EdgeFinderNetwork.AllAtHome(checkedAddresses);
            bool isOutside = !isAtHome;

            if (isOutside)
            {
                if (pic.OutsideRule == "never")
                    return Fail("OutsideModelNotAllowed", 403);
                if (pic.OutsideRule == "ask" && !string.Equals(request.ConfirmOutsideHost, baseUri.Host, StringComparison.OrdinalIgnoreCase))
                    return Fail("OutsideConfirmationRequired", 409);
            }

            if (isOutside && !string.IsNullOrEmpty(apiKey) && string.Equals(baseUri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                return Fail("InsecureOutsideKey", 422);

            var initialWindow = EdgeFinderSpan.ComputeInitialWindow(request.AtMs, durationMs);
            IReadOnlyList<long> initialCuts;
            try
            {
                initialCuts = await _media.DetectCutsAsync(ffmpegPath!, mediaPath, initialWindow.StartMs, initialWindow.EndMs, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return Fail("SearchTimedOut", 504);
            }
            catch (Exception)
            {
                return Fail("MediaDecodeFailed", 502);
            }

            var shots = EdgeFinderSpan.BuildShots(initialWindow, initialCuts);
            bool canWiden = initialWindow.StartMs > 0 || (durationMs is null || durationMs.Value <= 0 || initialWindow.EndMs < durationMs.Value);
            int initialPossibleStills = shots.Sum(s => EdgeFinderSpan.SampleTimesMs(s).Length);
            int stillsPlanned = canWiden
                ? EdgeFinderSpan.MaxStills
                : Math.Min(EdgeFinderSpan.MaxStills, initialPossibleStills);

            string? searchId = null;
            if (isOutside)
            {
                searchId = Guid.NewGuid().ToString("N");
                try
                {
                    _audit.AppendPlanned(searchId, _clock(), actor, "pictures", itemId, baseUri.Host, stillsPlanned);
                }
                catch (Exception)
                {
                    return Fail("AuditUnavailable", 503);
                }
            }

            // Kept outside the search so a failure still reports what was found and what was sent.
            var progress = new Progress(shots);
            var activeWindow = initialWindow;
            void EnsureUnchanged()
            {
                if (_settings.LoadForSearch() != (pic, apiKey))
                    throw new EdgeFinderModelFailure("EdgeFinderSettingsChanged", 409);
            }
            EdgeFinderRunOutcome PartialOrFail(string refusal, int statusCode)
            {
                var partial = EdgeFinderSpan.SolveFromVerdicts(progress.Shots, request.AtMs, activeWindow, durationMs);
                return partial.Found
                    ? new EdgeFinderRunOutcome(partial, progress.SentStills, baseUri.Host, null, 200, StoppedEarly: true)
                    : new EdgeFinderRunOutcome(null, progress.SentStills, baseUri.Host, refusal, statusCode);
            }

            try
            {
                using var http = EdgeFinderNetwork.CreatePinnedClient(checkedAddresses, _requestTimeout, _connectOverride);

                await EvaluateOutwardAsync(
                    progress,
                    request.AtMs,
                    request.Category!,
                    ffmpegPath!,
                    mediaPath,
                    http,
                    baseUri,
                    isAtHome,
                    pic.Model,
                    apiKey,
                    EnsureUnchanged,
                    ct).ConfigureAwait(false);

                var initialResult = EdgeFinderSpan.SolveFromVerdicts(progress.Shots, request.AtMs, activeWindow, durationMs);
                var (widenBefore, widenAfter) = EdgeFinderSpan.ShouldWiden(progress.Shots, initialResult, initialWindow, durationMs);

                if ((widenBefore || widenAfter) && progress.SentStills < EdgeFinderSpan.MaxStills)
                {
                    var widened = EdgeFinderSpan.ComputeWidenedWindow(initialWindow, request.AtMs, durationMs, widenBefore, widenAfter);
                    if (widened != initialWindow)
                    {
                        IReadOnlyList<long> preCuts = [];
                        IReadOnlyList<long> sufCuts = [];
                        if (widened.StartMs < initialWindow.StartMs)
                        {
                            long preScanEnd = Math.Min(initialWindow.EndMs, initialWindow.StartMs + 1_000);
                            preCuts = await _media.DetectCutsAsync(ffmpegPath!, mediaPath, widened.StartMs, preScanEnd, ct)
                                .ConfigureAwait(false);
                        }
                        if (widened.EndMs > initialWindow.EndMs)
                        {
                            long sufScanStart = Math.Max(initialWindow.StartMs, initialWindow.EndMs - 1_000);
                            sufCuts = await _media.DetectCutsAsync(ffmpegPath!, mediaPath, sufScanStart, widened.EndMs, ct)
                                .ConfigureAwait(false);
                        }

                        progress.Shots = EdgeFinderSpan.MergeWidenedShots(progress.Shots, initialWindow, widened, preCuts, sufCuts);
                        activeWindow = widened;

                        await EvaluateOutwardAsync(
                    progress,
                            request.AtMs,
                            request.Category!,
                            ffmpegPath!,
                            mediaPath,
                            http,
                            baseUri,
                            isAtHome,
                            pic.Model,
                            apiKey,
                            EnsureUnchanged,
                            ct).ConfigureAwait(false);
                    }
                }

                var finalResult = EdgeFinderSpan.SolveFromVerdicts(progress.Shots, request.AtMs, activeWindow, durationMs);
                return new EdgeFinderRunOutcome(finalResult, progress.SentStills, baseUri.Host, null, 200);
            }
            catch (EdgeFinderModelFailure ex)
            {
                return ex.Refusal == "ModelTimeout"
                    ? PartialOrFail(ex.Refusal, ex.StatusCode)
                    : new EdgeFinderRunOutcome(null, progress.SentStills, baseUri.Host, ex.Refusal, ex.StatusCode);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return PartialOrFail("SearchTimedOut", 504);
            }
            catch (Exception)
            {
                return new EdgeFinderRunOutcome(null, progress.SentStills, baseUri.Host, "MediaDecodeFailed", 502);
            }
            finally
            {
                if (isOutside && searchId is not null)
                {
                    _audit.TryAppendCompleted(searchId, _clock(), actor, "pictures", itemId, baseUri.Host, progress.SentStills);
                }
            }
        }
        finally
        {
            _singleFlight.Release();
        }
    }

    private async Task<EdgeFinderRunOutcome> RunCutsOnlyAsync(
        string ffmpegPath,
        string mediaPath,
        long atMs,
        long? durationMs,
        CancellationToken ct,
        CancellationToken requestCancellationToken)
    {
        var window = EdgeFinderSpan.ComputeInitialWindow(atMs, durationMs);
        IReadOnlyList<long> cuts;
        try
        {
            cuts = await _media.DetectCutsAsync(ffmpegPath, mediaPath, window.StartMs, window.EndMs, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (requestCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Fail("SearchTimedOut", 504);
        }
        catch (Exception)
        {
            return Fail("MediaDecodeFailed", 502);
        }

        var shots = EdgeFinderSpan.BuildShots(window, cuts);
        var suggestion = EdgeFinderSpan.SolveCutsOnly(shots, atMs, durationMs);
        return new EdgeFinderRunOutcome(suggestion, 0, null, null, 200);
    }

    private sealed class Progress(ImmutableArray<EdgeShot> shots)
    {
        public ImmutableArray<EdgeShot> Shots { get; set; } = shots;
        public int SentStills { get; set; }
    }

    private async Task EvaluateOutwardAsync(
        Progress progress,
        long atMs,
        string category,
        string ffmpegPath,
        string mediaPath,
        HttpClient http,
        Uri baseUri,
        bool isAtHome,
        string model,
        string? apiKey,
        Action ensureUnchanged,
        CancellationToken ct)
    {
        while (progress.SentStills < EdgeFinderSpan.MaxStills)
        {
            var nextIdx = EdgeFinderSpan.NextShotToEvaluate(progress.Shots, atMs);
            if (nextIdx is null)
                break;

            var shot = progress.Shots[nextIdx.Value];
            var sampleTimes = EdgeFinderSpan.SampleTimesMs(shot);
            var sampleVerdicts = new List<ShotVerdict>(sampleTimes.Length);

            foreach (var sampleMs in sampleTimes)
            {
                if (progress.SentStills >= EdgeFinderSpan.MaxStills)
                    break;

                var jpeg = await _media.ExtractStillJpegAsync(ffmpegPath, mediaPath, sampleMs, ct).ConfigureAwait(false);
                if (jpeg is null)
                {
                    sampleVerdicts.Add(ShotVerdict.Unknown);
                    continue;
                }

                ensureUnchanged();
                progress.SentStills++;
                var verdict = await EdgeFinderNetwork.ClassifyStillAsync(
                    http, baseUri, isAtHome, model, apiKey, category, jpeg, ct).ConfigureAwait(false);
                sampleVerdicts.Add(verdict);

                if (verdict == ShotVerdict.Match)
                    break;
            }

            // The still limit ran out partway through a long shot without a match: it was not really checked.
            if (sampleVerdicts.Count < sampleTimes.Length && !sampleVerdicts.Contains(ShotVerdict.Match))
                break;

            if (sampleVerdicts.Count > 0)
            {
                progress.Shots = progress.Shots.SetItem(nextIdx.Value, shot with { Verdict = EdgeFinderSpan.CombineStillVerdicts(sampleVerdicts) });
            }
            else
            {
                break;
            }
        }
    }

    private static EdgeFinderRunOutcome Fail(string refusal, int statusCode) =>
        new(null, 0, null, refusal, statusCode);
}
