using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging.Abstractions;

namespace PluginTests;

/// <summary>C-2, C-3, C-9: what the provider asks the hub for, and which hub segments it lets through.</summary>
[Trait("Category", "Plugin")]
public class SegmentProviderTests
{
    private const long TwoHoursMs = 2 * 60 * 60 * 1000;
    private static readonly Guid ItemId = Guid.Parse("0b5e1a6c-2f4d-4e8a-9c3b-7d1e0f2a4b6c");
    private static readonly string Fp = "jf:" + ItemId.ToString("N");

    private static object Seg(long start, long end, string? action = "skip", string? category = "nudity", long durationMs = TwoHoursMs) =>
        new { startMs = start, endMs = end, durationMs, action, category };

    private static string Bucket(params object[] mine) => JsonSerializer.Serialize(new
    {
        prefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5],
        byFingerprint = new Dictionary<string, object[]>
        {
            [Fp] = mine,
            // Someone else's title that shares the prefix: never ours to emit.
            ["osh:00000000deadbeef"] = [Seg(1_000, 2_000)],
        },
    });

    private static async Task<(IReadOnlyList<MediaSegmentDto> Segments, RecordingHandler Handler)> Run(
        string hubBody, long? runtimeMs = TwoHoursMs, PluginConfiguration? config = null, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new RecordingHandler(_ => RecordingHandler.Reply(status, hubBody));
        var (library, state) = FakeLibrary.Create();
        state.Items[ItemId] = new TestVideo { Id = ItemId, RunTimeTicks = runtimeMs * TimeSpan.TicksPerMillisecond };
        config ??= new PluginConfiguration { ApiBaseUrl = "http://hub.test" };
        var provider = new CleanyfinSegmentProvider(
            new FakeHttpClientFactory(handler), library, NullLogger<CleanyfinSegmentProvider>.Instance, () => config);
        var segments = await provider.GetMediaSegments(new MediaSegmentGenerationRequest { ItemId = ItemId, ExistingSegments = [] }, CancellationToken.None);
        return (segments, handler);
    }

    [Fact]
    public void HashMatchesTheHubsLowercaseSha256()
    {
        // Known vector: SHA-256("abc"). The Go hub stores hex.EncodeToString(sha256.Sum256(fp)).
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", CleanyfinSegmentProvider.HashFingerprint("abc"));
    }

    [Fact]
    public async Task LookupSendsOnlyAFiveCharacterHashPrefix()
    {
        var (segments, handler) = await Run(Bucket(Seg(60_000, 90_000)));

        var hash = CleanyfinSegmentProvider.HashFingerprint(Fp);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"http://hub.test/api/v1/segments/hash/{hash[..5]}", request.Uri.AbsoluteUri);
        foreach (var leak in new[] { Fp, Uri.EscapeDataString(Fp), ItemId.ToString("N"), ItemId.ToString(), hash, hash[..6] })
        {
            Assert.DoesNotContain(leak, request.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);
        }

        // Only the exact fingerprint's segment comes back, not the neighbour that shares the prefix.
        var only = Assert.Single(segments);
        Assert.Equal(ItemId, only.ItemId);
        Assert.Equal(60_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(90_000 * TimeSpan.TicksPerMillisecond, only.EndTicks);
        // The default type: Wholphin skips Commercial segments and ignores Unknown ones.
        Assert.Equal(MediaSegmentType.Commercial, only.Type);
    }

    [Fact]
    public async Task OutOfRangeAndOverflowingSpansAreDropped()
    {
        var (segments, _) = await Run(Bucket(
            Seg(-1, 5_000),                                  // negative start
            Seg(10_000, 10_000),                             // empty
            Seg(20_000, 10_000),                             // reversed
            Seg(TwoHoursMs - 5_000, TwoHoursMs + 1),         // ends after the runtime
            Seg(0, 99_999_999),                              // the whole-film takeover from C-2
            Seg(1_000_000, 1_000_000 + 10 * 60 * 1000 + 1),  // longer than 10 minutes
            Seg(long.MaxValue / 2, long.MaxValue),           // would overflow StartMs * TicksPerMillisecond
            Seg(long.MinValue, 0),
            Seg(30_000, 40_000)));                           // the one legitimate span

        var only = Assert.Single(segments);
        Assert.Equal(30_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(40_000 * TimeSpan.TicksPerMillisecond, only.EndTicks);
    }

    [Fact]
    public async Task ASpanOverTwentyPercentOfAShortRuntimeIsDropped()
    {
        const long episodeMs = 20 * 60 * 1000; // 20% = 4 minutes
        var (segments, _) = await Run(Bucket(Seg(0, 4 * 60 * 1000 + 1, durationMs: episodeMs), Seg(60_000, 60_000 + 4 * 60 * 1000, durationMs: episodeMs)), episodeMs);

        var only = Assert.Single(segments);
        Assert.Equal(60_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
    }

    [Fact]
    public async Task WithoutARuntimeTheAbsoluteCapAndOverflowGuardStillHold()
    {
        var (segments, _) = await Run(
            Bucket(Seg(long.MaxValue - 1_000, long.MaxValue), Seg(0, 10 * 60 * 1000 + 1), Seg(5_000, 6_000)),
            runtimeMs: null);

        var only = Assert.Single(segments);
        Assert.Equal(5_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
    }

    [Fact]
    public async Task MixedActionsEmitOnlySkip()
    {
        var (segments, _) = await Run(Bucket(
            Seg(1_000, 2_000, "skip"),
            Seg(3_000, 4_000, "mark"),
            Seg(5_000, 6_000, "mute"),
            Seg(7_000, 8_000, null),
            Seg(9_000, 10_000, "skip-all"),
            Seg(11_000, 12_000, "SKIP")));

        Assert.Equal(
            new[] { 1_000L, 11_000L }.Select(ms => ms * TimeSpan.TicksPerMillisecond),
            segments.Select(s => s.StartTicks));
    }

    [Fact]
    public async Task ConfiguredCategoriesFilterSkips()
    {
        var config = new PluginConfiguration { ApiBaseUrl = "http://hub.test", SegmentCategories = " gore , Nudity " };
        var (segments, _) = await Run(
            Bucket(Seg(1_000, 2_000, category: "nudity"), Seg(3_000, 4_000, category: "profanity"), Seg(5_000, 6_000, category: null), Seg(7_000, 8_000, category: "gore")),
            config: config);

        Assert.Equal(
            new[] { 1_000L, 7_000L }.Select(ms => ms * TimeSpan.TicksPerMillisecond),
            segments.Select(s => s.StartTicks));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>")]
    [InlineData(HttpStatusCode.OK, "{\"byFingerprint\":null}")]
    public async Task AFailingHubMeansNoSegmentsAndNoThrow(HttpStatusCode status, string body)
    {
        var (segments, _) = await Run(body, status: status);
        Assert.Empty(segments);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankHubUrlMeansNoLookupAtAll(string blank)
    {
        var (segments, handler) = await Run(Bucket(Seg(60_000, 90_000)), config: new PluginConfiguration { ApiBaseUrl = blank });
        Assert.Empty(handler.Requests);
        Assert.Empty(segments);
    }

    [Fact]
    public async Task HubSegmentsUseTheConfiguredType()
    {
        var (segments, _) = await Run(Bucket(Seg(60_000, 90_000)), config: new PluginConfiguration { ApiBaseUrl = "http://hub.test", SegmentType = "Recap" });
        Assert.Equal(MediaSegmentType.Recap, Assert.Single(segments).Type);
    }

    [Fact]
    public async Task AnOversizedHubReplyIsRefused()
    {
        var huge = Bucket(Enumerable.Range(0, 120_000).Select(i => Seg(1_000, 2_000)).ToArray());
        Assert.True(huge.Length > CleanyfinSegmentProvider.MaxResponseBytes);
        var (segments, _) = await Run(huge);
        Assert.Empty(segments);
    }

    // ---------------- Opt-in R04 calibration fallback ----------------

    private const string TargetFp = "osh:1122334455667788";
    private const string NeighbourTargetFp = "osh:99aabbccddeeff00";

    private static string CalBucket(params object[] mine) => JsonSerializer.Serialize(new
    {
        prefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5],
        byFingerprint = new Dictionary<string, object[]>
        {
            [Fp] = mine,
            ["osh:00000000deadbeef"] = [new { targetFingerprint = NeighbourTargetFp, offsetMs = 9999, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 3 }],
        },
    });

    private static string TargetSegBucket(string fp, params object[] targetSegs) => JsonSerializer.Serialize(new
    {
        prefix = CleanyfinSegmentProvider.HashFingerprint(fp)[..5],
        byFingerprint = new Dictionary<string, object[]> { [fp] = targetSegs },
    });

    private static async Task<(IReadOnlyList<MediaSegmentDto> Segments, RecordingHandler Handler)> RunRouted(
        Func<HttpRequestMessage, HttpResponseMessage> route,
        long? runtimeMs = TwoHoursMs,
        PluginConfiguration? config = null,
        Guid? itemId = null)
    {
        var id = itemId ?? ItemId;
        var handler = new RecordingHandler(route);
        var (library, state) = FakeLibrary.Create();
        state.Items[id] = new TestVideo { Id = id, RunTimeTicks = runtimeMs * TimeSpan.TicksPerMillisecond };
        config ??= new PluginConfiguration { ApiBaseUrl = "http://hub.test", UseCalibratedHubSegments = true };
        var provider = new CleanyfinSegmentProvider(
            new FakeHttpClientFactory(handler), library, NullLogger<CleanyfinSegmentProvider>.Instance, () => config);
        var segments = await provider.GetMediaSegments(new MediaSegmentGenerationRequest { ItemId = id, ExistingSegments = [] }, CancellationToken.None);
        return (segments, handler);
    }

    [Fact]
    public async Task CalibrationFallbackIsOffByDefaultAndSkippedWhenDirectSegmentsExist()
    {
        // Off by default -> never calls /calibrations/hash/ even when direct bucket is empty.
        var (_, offHandler) = await RunRouted(
            _ => RecordingHandler.Reply(HttpStatusCode.OK, Bucket()),
            config: new PluginConfiguration { ApiBaseUrl = "http://hub.test", UseCalibratedHubSegments = false });
        Assert.Single(offHandler.Requests);
        Assert.DoesNotContain(offHandler.Requests, r => r.Uri.AbsolutePath.Contains("/calibrations/", StringComparison.Ordinal));

        // On, but direct segments exist -> never calls /calibrations/hash/.
        var (directSegs, directHandler) = await RunRouted(
            _ => RecordingHandler.Reply(HttpStatusCode.OK, Bucket(Seg(60_000, 90_000))));
        Assert.Single(directHandler.Requests);
        Assert.Single(directSegs);
    }

    [Fact]
    public async Task CalibrationFallbackPreservesBucketKAnonymityShiftsSpansAndAppliesCategoryAndRuntimeCaps()
    {
        var fpPrefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5];
        var targetPrefix = CleanyfinSegmentProvider.HashFingerprint(TargetFp)[..5];
        var neighbourPrefix = CleanyfinSegmentProvider.HashFingerprint(NeighbourTargetFp)[..5];

        var (segments, handler) = await RunRouted(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/api/v1/segments/hash/{fpPrefix}")
                return RecordingHandler.Reply(HttpStatusCode.OK, Bucket());
            if (path == $"/api/v1/calibrations/hash/{fpPrefix}")
            {
                // Two agreeing approved links from different submitters -> consensus, not conflict.
                var cal = new { targetFingerprint = TargetFp, offsetMs = 2_000L, sourceDurationMs = TwoHoursMs - 500, targetDurationMs = TwoHoursMs - 2_500, anchorCount = 3 };
                return RecordingHandler.Reply(HttpStatusCode.OK, CalBucket(cal, cal));
            }
            if (path == $"/api/v1/segments/hash/{targetPrefix}")
            {
                const long targetDur = TwoHoursMs - 2_500;
                return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(TargetFp,
                    Seg(60_000, 90_000, category: "nudity", durationMs: targetDur),           // shifts to [62000, 92000] -> kept
                    Seg(100_000, 110_000, category: "violence", durationMs: targetDur),       // filtered out by SegmentCategories
                    Seg(TwoHoursMs - 1_500, TwoHoursMs - 500, durationMs: targetDur),         // shifts past runtime -> dropped!
                    Seg(150_000, 160_000, category: "nudity", durationMs: TwoHoursMs + 60_000), // runtime disagrees with calibration -> dropped!
                    Seg(120_000, 125_000, action: "mute", durationMs: targetDur)));           // mute -> dropped by Accept
            }
            if (path == $"/api/v1/segments/hash/{neighbourPrefix}")
                return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(NeighbourTargetFp, Seg(10_000, 20_000)));
            return RecordingHandler.Reply(HttpStatusCode.NotFound, "{}");
        }, config: new PluginConfiguration { ApiBaseUrl = "http://hub.test", UseCalibratedHubSegments = true, SegmentCategories = "nudity" });

        // Both TargetFp AND NeighbourTargetFp prefixes were fetched in sorted order so the hub cannot correlate
        // (after probing /api/v1/calibrations/v2/hash/ -> 404 fallback to v1).
        var expectedFollowUps = new[] { targetPrefix, neighbourPrefix }.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal($"/api/v1/calibrations/v2/hash/{fpPrefix}", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal($"/api/v1/calibrations/hash/{fpPrefix}", handler.Requests[2].Uri.AbsolutePath);
        Assert.Equal($"/api/v1/segments/hash/{expectedFollowUps[0]}", handler.Requests[3].Uri.AbsolutePath);
        Assert.Equal($"/api/v1/segments/hash/{expectedFollowUps[1]}", handler.Requests[4].Uri.AbsolutePath);
        foreach (var r in handler.Requests)
        {
            Assert.DoesNotContain(Fp, r.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(TargetFp, r.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);
        }

        var only = Assert.Single(segments);
        Assert.Equal(62_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(92_000 * TimeSpan.TicksPerMillisecond, only.EndTicks);
    }

    [Fact]
    public async Task CalibrationRequestSequenceIsIdenticalRegardlessOfWhichSourceInTheBucketIsLocal()
    {
        var fpPrefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5];
        // Find a second Guid whose jf:<id> shares the exact 5-char hash prefix with Fp.
        Guid siblingId = Guid.Empty;
        string siblingFp = string.Empty;
        for (int i = 1; i < 5_000_000; i++)
        {
            var candidate = new Guid(i, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);
            var cfp = "jf:" + candidate.ToString("N");
            if (CleanyfinSegmentProvider.HashFingerprint(cfp)[..5] == fpPrefix)
            {
                siblingId = candidate;
                siblingFp = cfp;
                break;
            }
        }
        Assert.NotEqual(Guid.Empty, siblingId);

        var sharedCalBody = JsonSerializer.Serialize(new
        {
            prefix = fpPrefix,
            byFingerprint = new Dictionary<string, object[]>
            {
                [Fp] = [new { targetFingerprint = TargetFp, offsetMs = 1_000L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 3 }],
                [siblingFp] = [new { targetFingerprint = NeighbourTargetFp, offsetMs = -1_000L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 3 }],
            },
        });

        HttpResponseMessage Route(HttpRequestMessage req)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/api/v1/segments/hash/{fpPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, Bucket());
            if (path == $"/api/v1/calibrations/hash/{fpPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, sharedCalBody);
            if (path == $"/api/v1/segments/hash/{CleanyfinSegmentProvider.HashFingerprint(TargetFp)[..5]}")
                return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(TargetFp, Seg(30_000, 40_000)));
            return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(NeighbourTargetFp, Seg(50_000, 60_000)));
        }

        var (segsA, handlerA) = await RunRouted(Route, itemId: ItemId);
        var (segsB, handlerB) = await RunRouted(Route, itemId: siblingId);

        Assert.Equal(handlerA.Requests.Select(r => r.Uri.AbsolutePath), handlerB.Requests.Select(r => r.Uri.AbsolutePath));
        Assert.Equal(31_000 * TimeSpan.TicksPerMillisecond, Assert.Single(segsA).StartTicks);
        Assert.Equal(49_000 * TimeSpan.TicksPerMillisecond, Assert.Single(segsB).StartTicks);
    }

    [Fact]
    public async Task CalibrationReusesFirstBucketWhenTargetSharesPrefix()
    {
        var fpPrefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5];
        string samePrefixTarget = string.Empty;
        for (long i = 0; i < 5_000_000; i++)
        {
            var cand = $"osh:{i:x16}";
            if (CleanyfinSegmentProvider.HashFingerprint(cand)[..5] == fpPrefix)
            {
                samePrefixTarget = cand;
                break;
            }
        }
        Assert.False(string.IsNullOrEmpty(samePrefixTarget));

        var firstBucket = JsonSerializer.Serialize(new
        {
            prefix = fpPrefix,
            byFingerprint = new Dictionary<string, object[]> { [samePrefixTarget] = [Seg(40_000, 50_000)] },
        });
        var calBucket = JsonSerializer.Serialize(new
        {
            prefix = fpPrefix,
            byFingerprint = new Dictionary<string, object[]>
            {
                [Fp] = [new { targetFingerprint = samePrefixTarget, offsetMs = -2_000L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 2 }],
            },
        });

        var (segs, handler) = await RunRouted(req =>
            req.RequestUri!.AbsolutePath == $"/api/v1/calibrations/v2/hash/{fpPrefix}"
                ? RecordingHandler.Reply(HttpStatusCode.NotFound, "{}")
                : req.RequestUri!.AbsolutePath == $"/api/v1/calibrations/hash/{fpPrefix}"
                    ? RecordingHandler.Reply(HttpStatusCode.OK, calBucket)
                    : RecordingHandler.Reply(HttpStatusCode.OK, firstBucket));

        // Exactly 3 requests: segments/hash + calibrations/v2/hash (404) + calibrations/hash (target prefix reused from first bucket).
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(38_000 * TimeSpan.TicksPerMillisecond, Assert.Single(segs).StartTicks);
    }

    [Fact]
    public async Task CalibrationFallbackFailsSafeOnConflictsRuntimeMismatchBadAnchorsErrorsAndFanout()
    {
        var fpPrefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5];

        HttpResponseMessage EmptyTargets(HttpRequestMessage req, string calJson)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/api/v1/segments/hash/{fpPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, Bucket());
            if (path == $"/api/v1/calibrations/hash/{fpPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, calJson);
            return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(TargetFp, Seg(30_000, 40_000)));
        }

        // 1. Conflicting approved calibrations (different offset OR different target with same offset) -> fail safe.
        var (conflictSegs, _) = await RunRouted(req => EmptyTargets(req, CalBucket(
            new { targetFingerprint = TargetFp, offsetMs = 1_000L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 3 },
            new { targetFingerprint = TargetFp, offsetMs = 3_000L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 3 })));
        Assert.Empty(conflictSegs);

        var (twoTargetConflict, _) = await RunRouted(req => EmptyTargets(req, CalBucket(
            new { targetFingerprint = TargetFp, offsetMs = 1_000L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 3 },
            new { targetFingerprint = NeighbourTargetFp, offsetMs = 1_000L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 3 })));
        Assert.Empty(twoTargetConflict);

        // 2. Invalid links (runtime mismatch, anchorCount < 2, offset > 5m, duration delta > 5m, trailing newline, self-loop) ignored cleanly;
        //    an invalid link alongside one valid link must NOT cause a false conflict.
        var (chosen, isConflict) = CleanyfinSegmentProvider.SelectCalibration(Fp, TwoHoursMs, [
            new CleanyfinSegmentProvider.ApiCalibration { TargetFingerprint = TargetFp, OffsetMs = 1_000, SourceDurationMs = TwoHoursMs + 5_000, TargetDurationMs = TwoHoursMs, AnchorCount = 3 },
            new CleanyfinSegmentProvider.ApiCalibration { TargetFingerprint = TargetFp, OffsetMs = 1_000, SourceDurationMs = TwoHoursMs, TargetDurationMs = TwoHoursMs, AnchorCount = 1 },
            new CleanyfinSegmentProvider.ApiCalibration { TargetFingerprint = TargetFp, OffsetMs = 300_001, SourceDurationMs = TwoHoursMs, TargetDurationMs = TwoHoursMs, AnchorCount = 3 },
            new CleanyfinSegmentProvider.ApiCalibration { TargetFingerprint = TargetFp, OffsetMs = 1_000, SourceDurationMs = TwoHoursMs, TargetDurationMs = TwoHoursMs + 300_001, AnchorCount = 3 },
            new CleanyfinSegmentProvider.ApiCalibration { TargetFingerprint = TargetFp + "\n", OffsetMs = 1_000, SourceDurationMs = TwoHoursMs, TargetDurationMs = TwoHoursMs, AnchorCount = 3 },
            new CleanyfinSegmentProvider.ApiCalibration { TargetFingerprint = Fp, OffsetMs = 1_000, SourceDurationMs = TwoHoursMs, TargetDurationMs = TwoHoursMs, AnchorCount = 3 },
            new CleanyfinSegmentProvider.ApiCalibration { TargetFingerprint = TargetFp, OffsetMs = 2_000, SourceDurationMs = TwoHoursMs, TargetDurationMs = TwoHoursMs, AnchorCount = 2 },
        ]);
        Assert.False(isConflict);
        Assert.NotNull(chosen);
        Assert.Equal(2_000, chosen!.OffsetMs);

        // 3. ShiftSegments handles extreme overflow offsets without throwing.
        Assert.Empty(CleanyfinSegmentProvider.ShiftSegments([new CleanyfinSegmentProvider.ApiSegment { StartMs = 10_000, EndMs = 20_000 }], long.MinValue));
        Assert.Empty(CleanyfinSegmentProvider.ShiftSegments([new CleanyfinSegmentProvider.ApiSegment { StartMs = 10_000, EndMs = 20_000 }], long.MaxValue));
        Assert.Empty(CleanyfinSegmentProvider.ShiftSegments([new CleanyfinSegmentProvider.ApiSegment { StartMs = long.MaxValue / TimeSpan.TicksPerMillisecond - 10, EndMs = long.MaxValue / TimeSpan.TicksPerMillisecond }], CleanyfinSegmentProvider.MaxCalibrationOffsetMs));

        // 4. Unknown local runtime -> skips calibration entirely (1 request).
        var (noRuntimeSegs, noRuntimeHandler) = await RunRouted(
            _ => RecordingHandler.Reply(HttpStatusCode.OK, Bucket()), runtimeMs: null);
        Assert.Empty(noRuntimeSegs);
        Assert.Single(noRuntimeHandler.Requests);

        // 5. Older hub returning 404 (probes v2 then v1 -> 3 requests) or 500 on /calibrations/v2/hash/ (stops/fails over -> 2 requests) degrades cleanly.
        var (notFoundSegs, notFoundHandler) = await RunRouted(req =>
            req.RequestUri!.AbsolutePath.Contains("/calibrations/", StringComparison.Ordinal)
                ? RecordingHandler.Reply(HttpStatusCode.NotFound, "{}")
                : RecordingHandler.Reply(HttpStatusCode.OK, Bucket()));
        Assert.Empty(notFoundSegs);
        Assert.Equal(3, notFoundHandler.Requests.Count);

        var (errSegs, errHandler) = await RunRouted(req =>
            req.RequestUri!.AbsolutePath.Contains("/calibrations/", StringComparison.Ordinal)
                ? RecordingHandler.Reply(HttpStatusCode.InternalServerError, "{}")
                : RecordingHandler.Reply(HttpStatusCode.OK, Bucket()));
        Assert.Empty(errSegs);
        Assert.Equal(2, errHandler.Requests.Count);
    }

    private static object CurSeg(long start, long end, string? action = "skip", string? category = "nudity", string[]? endorsedBy = null, string[]? endorsedByIds = null, bool curatorLocked = false, long durationMs = TwoHoursMs) =>
        new { startMs = start, endMs = end, durationMs, action, category, endorsedBy, endorsedByIds, curatorLocked };

    [Fact]
    public async Task SubscribedCuratorsQueryPreservesKAnonymitySortsRefsAndAppliesSkipLockPrecedence()
    {
        var hash = CleanyfinSegmentProvider.HashFingerprint(Fp);
        var body = Bucket(
            // Community skip [100s, 130s] overridden by locked curator skip [105s, 120s] (same category).
            CurSeg(100_000, 130_000, category: "nudity"),
            CurSeg(105_000, 120_000, category: "nudity", endorsedBy: ["family-clean"], curatorLocked: true),
            // Community skip [200s, 220s] is NOT suppressed by a locked curator 'mark' or 'mute' (Jellyfin cannot emit mute/mark, so suppressing would leave content unfiltered).
            CurSeg(200_000, 220_000, action: "skip", category: "profanity"),
            CurSeg(205_000, 215_000, action: "mark", category: "profanity", endorsedBy: ["family-clean"], curatorLocked: true),
            CurSeg(208_000, 218_000, action: "mute", category: "profanity", endorsedBy: ["family-clean"], curatorLocked: true),
            // Community skip [300s, 330s] overridden by unlocked endorsed skip [305s, 320s] (same category).
            CurSeg(300_000, 330_000, category: "violence"),
            CurSeg(305_000, 320_000, category: "violence", endorsedBy: ["alpha-cur"], curatorLocked: false),
            // Different category overlapping the locked nudity span [105s, 120s] is NOT suppressed.
            CurSeg(110_000, 115_000, category: "gore"),
            // Unrelated community segment [500s, 510s] stays when CuratorsOnly is false.
            CurSeg(500_000, 510_000, category: "nudity"));

        var (segments, handler) = await Run(body, config: new PluginConfiguration
        {
            ApiBaseUrl = "http://hub.test",
            SubscribedCurators = "family-clean, alpha-cur, family-clean",
            CuratorsOnly = false,
        });

        // Deduplicated and sorted canonically (alpha-cur,family-clean) so typing order is not leaked.
        var req = Assert.Single(handler.Requests);
        Assert.Equal($"http://hub.test/api/v1/segments/hash/{hash[..5]}?curators={Uri.EscapeDataString("alpha-cur,family-clean")}", req.Uri.AbsoluteUri);
        Assert.DoesNotContain(Fp, req.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);

        var spans = segments.Select(s => (s.StartTicks / TimeSpan.TicksPerMillisecond, s.EndTicks / TimeSpan.TicksPerMillisecond)).ToArray();
        Assert.Equal(new (long, long)[] { (105_000, 120_000), (200_000, 220_000), (305_000, 320_000), (110_000, 115_000), (500_000, 510_000) }, spans);
    }

    [Fact]
    public async Task CuratorsOnlyEnforcedClientSideAndFailsSafeOnOlderHubsBadConfigAndHttp400()
    {
        var keyRef = "ed25519:0123456789abcdef0123456789abcdef";

        // 1. Older/misbehaving hub returns unendorsed community + unsubscribed handle even with mixed handle + keyId subscription -> client drops both!
        var body = Bucket(
            CurSeg(60_000, 70_000, category: "nudity"),
            CurSeg(80_000, 90_000, category: "nudity", endorsedBy: ["unsubscribed-handle"], endorsedByIds: ["ed25519:ffffffffffffffffffffffffffffffff"], curatorLocked: true),
            CurSeg(100_000, 110_000, category: "nudity", endorsedBy: ["family-clean"], curatorLocked: false),
            CurSeg(120_000, 130_000, category: "nudity", endorsedBy: ["key-holder"], endorsedByIds: [keyRef], curatorLocked: true));

        var (segments, handler) = await Run(body, config: new PluginConfiguration
        {
            ApiBaseUrl = "http://hub.test",
            SubscribedCurators = $"family-clean, {keyRef}",
            CuratorsOnly = true,
        });
        var req = Assert.Single(handler.Requests);
        Assert.Contains($"?curators={Uri.EscapeDataString(keyRef + ",family-clean")}&curatorsOnly=true", req.Uri.AbsoluteUri, StringComparison.Ordinal);
        var spans = segments.Select(s => (s.StartTicks / TimeSpan.TicksPerMillisecond, s.EndTicks / TimeSpan.TicksPerMillisecond)).ToArray();
        Assert.Equal(new (long, long)[] { (100_000, 110_000), (120_000, 130_000) }, spans);

        // 2. CuratorsOnly=true without SubscribedCurators -> 0 requests, 0 segments (fail-safe).
        var (emptyCurSegs, emptyCurHandler) = await Run(body, config: new PluginConfiguration
        {
            ApiBaseUrl = "http://hub.test",
            SubscribedCurators = "   ",
            CuratorsOnly = true,
        });
        Assert.Empty(emptyCurSegs);
        Assert.Empty(emptyCurHandler.Requests);

        // 3. Invalid curator refs (uppercase, newline, spaces, >10 valid handles) -> 0 requests, 0 segments (fail-safe).
        foreach (var bad in new[] { "BadUpper", "ok-cur\n", "c1,c2,c3,c4,c5,c6,c7,c8,c9,c10,c11", "ed25519:short" })
        {
            var (badSegs, badHandler) = await Run(body, config: new PluginConfiguration
            {
                ApiBaseUrl = "http://hub.test",
                SubscribedCurators = bad,
            });
            Assert.Empty(badSegs);
            Assert.Empty(badHandler.Requests);
        }

        // 4. Hub 400 (unknown/demoted curator) -> 0 segments, no crash, no unfiltered fallback.
        var (errSegs, errHandler) = await Run("""{"error":"unknown or inactive curator"}""", config: new PluginConfiguration
        {
            ApiBaseUrl = "http://hub.test",
            SubscribedCurators = "demoted-curator",
        }, status: HttpStatusCode.BadRequest);
        Assert.Empty(errSegs);
        Assert.Single(errHandler.Requests);
    }

    [Fact]
    public async Task MalformedOrUnsubscribedLockCannotSuppressValidSubscribedOrCommunitySegment()
    {
        var keyRef = "ed25519:0123456789abcdef0123456789abcdef";
        var body = Bucket(
            // Valid endorsed (unlocked, tier 1) skip [100s, 110s] from subscribed curator family-clean.
            CurSeg(100_000, 110_000, category: "nudity", endorsedBy: ["family-clean"], curatorLocked: false),
            // Oversized (>10 min) locked segment -> invalid, must NOT suppress tier 1 skip.
            CurSeg(90_000, 800_000, category: "nudity", endorsedBy: ["family-clean"], curatorLocked: true),
            // Unknown action locked segment -> invalid, must NOT suppress tier 1 skip.
            CurSeg(95_000, 115_000, action: "bogus", category: "nudity", endorsedBy: ["family-clean"], curatorLocked: true),
            // Locked skip by an unsubscribed handle + unsubscribed keyId (even when mixed handle+keyId is configured!) -> downgraded to tier 0 and overridden by tier 1!
            CurSeg(98_000, 112_000, action: "skip", category: "nudity", endorsedBy: ["stranger"], endorsedByIds: ["ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"], curatorLocked: true));

        var (segments, _) = await Run(body, config: new PluginConfiguration
        {
            ApiBaseUrl = "http://hub.test",
            SubscribedCurators = $"family-clean, {keyRef}",
        });

        var only = Assert.Single(segments);
        Assert.Equal(100_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(110_000 * TimeSpan.TicksPerMillisecond, only.EndTicks);
    }

    [Fact]
    public async Task CuratorSubscriptionComposesWithCalibratedFallbackAndKeyIdSubscription()
    {
        var fpPrefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5];
        var targetPrefix = CleanyfinSegmentProvider.HashFingerprint(TargetFp)[..5];
        var keyRef = "ed25519:0123456789abcdef0123456789abcdef";

        var (segments, handler) = await RunRouted(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/api/v1/segments/hash/{fpPrefix}")
                return RecordingHandler.Reply(HttpStatusCode.OK, Bucket());
            if (path == $"/api/v1/calibrations/hash/{fpPrefix}")
            {
                var cal = new { targetFingerprint = TargetFp, offsetMs = 1_500L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 3 };
                return RecordingHandler.Reply(HttpStatusCode.OK, CalBucket(cal));
            }
            if (path == $"/api/v1/segments/hash/{targetPrefix}")
            {
                return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(TargetFp,
                    CurSeg(60_000, 90_000, category: "nudity"),
                    CurSeg(62_000, 70_000, category: "nudity", endorsedBy: ["stranger"], curatorLocked: true),
                    CurSeg(65_000, 80_000, category: "nudity", endorsedBy: ["key-holder"], endorsedByIds: [keyRef], curatorLocked: true)));
            }
            return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(NeighbourTargetFp));
        }, config: new PluginConfiguration
        {
            ApiBaseUrl = "http://hub.test",
            UseCalibratedHubSegments = true,
            SubscribedCurators = keyRef,
            CuratorsOnly = true,
        });

        // Every /api/v1/segments/hash/* request carried the exact curator query string.
        var segReqs = handler.Requests.Where(r => r.Uri.AbsolutePath.StartsWith("/api/v1/segments/hash/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, segReqs.Length);
        foreach (var r in segReqs)
        {
            Assert.Contains($"?curators={Uri.EscapeDataString(keyRef)}&curatorsOnly=true", r.Uri.AbsoluteUri, StringComparison.Ordinal);
        }

        // Only the shifted curator-locked segment matching keyRef via endorsedByIds survives (stranger is dropped!).
        var only = Assert.Single(segments);
        Assert.Equal(66_500 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(81_500 * TimeSpan.TicksPerMillisecond, only.EndTicks);
    }

    // ---------------- Exact-lookup runtime check & v2 calibration playback ----------------

    [Fact]
    public async Task ExactLookupRefusesDurationMismatchAndPreventsInvalidDurationCuratorSuppression()
    {
        var body = Bucket(
            // Missing/zero durationMs -> refused.
            Seg(10_000, 20_000, category: "nudity", durationMs: 0),
            // Mismatched durationMs (> 2_000 ms off local TwoHoursMs) -> refused.
            Seg(30_000, 40_000, category: "nudity", durationMs: TwoHoursMs + 2_001),
            Seg(50_000, 60_000, category: "nudity", durationMs: TwoHoursMs - 2_001),
            // Within +/- 2_000 ms tolerance -> accepted.
            Seg(100_000, 120_000, category: "nudity", durationMs: TwoHoursMs - 2_000),
            // Invalid-duration locked curator segment overlapping [100s, 120s] must NOT suppress the valid community segment!
            CurSeg(95_000, 125_000, category: "nudity", endorsedBy: ["family-clean"], curatorLocked: true, durationMs: TwoHoursMs + 10_000));

        var (segments, _) = await Run(body, config: new PluginConfiguration
        {
            ApiBaseUrl = "http://hub.test",
            SubscribedCurators = "family-clean",
            CuratorsOnly = false,
        });

        var only = Assert.Single(segments);
        Assert.Equal(100_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(120_000 * TimeSpan.TicksPerMillisecond, only.EndTicks);
    }

    [Fact]
    public async Task V2CalibrationLookupPreservesR08MapsPalAndPiecewiseAndWithholdsCutGaps()
    {
        var fpPrefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5];
        var targetPrefix = CleanyfinSegmentProvider.HashFingerprint(TargetFp)[..5];
        var neighbourPrefix = CleanyfinSegmentProvider.HashFingerprint(NeighbourTargetFp)[..5];
        const long refDuration = TwoHoursMs;
        const long localDuration = TwoHoursMs + 60_000;

        var v2Bucket = JsonSerializer.Serialize(new
        {
            prefix = fpPrefix,
            byFingerprint = new Dictionary<string, object[]>
            {
                [Fp] =
                [
                    new
                    {
                        targetFingerprint = TargetFp,
                        sourceDurationMs = localDuration,
                        targetDurationMs = refDuration,
                        method = "subtitle_text",
                        intervals = new object[]
                        {
                            new { refStartMs = 10_000L, refEndMs = 1_800_000L, scalePpm = 1_000_000, offsetMs = 0L, anchorCount = 10, maxResidualMs = 20L },
                            new { refStartMs = 1_900_000L, refEndMs = 7_100_000L, scalePpm = 1_000_000, offsetMs = 60_000L, anchorCount = 12, maxResidualMs = 25L },
                        },
                    },
                ],
                ["osh:00000000deadbeef"] =
                [
                    new
                    {
                        targetFingerprint = NeighbourTargetFp,
                        sourceDurationMs = refDuration,
                        targetDurationMs = refDuration,
                        method = "profanity_timestamps",
                        intervals = new object[]
                        {
                            new { refStartMs = 0L, refEndMs = refDuration, scalePpm = 1_000_000, offsetMs = 0L, anchorCount = 8, maxResidualMs = 10L },
                        },
                    },
                ],
            },
        });

        var (segments, handler) = await RunRouted(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/api/v1/segments/hash/{fpPrefix}")
                return RecordingHandler.Reply(HttpStatusCode.OK, Bucket());
            if (path == $"/api/v1/calibrations/v2/hash/{fpPrefix}")
                return RecordingHandler.Reply(HttpStatusCode.OK, v2Bucket);
            if (path == $"/api/v1/segments/hash/{targetPrefix}")
            {
                return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(TargetFp,
                    Seg(60_000, 90_000, category: "nudity", durationMs: refDuration),           // interval 0 -> [60_000, 90_000]
                    Seg(100_000, 110_000, category: "nudity", durationMs: refDuration + 600_000), // wrong segment duration -> dropped!
                    Seg(1_820_000, 1_840_000, category: "nudity", durationMs: refDuration),     // inside cut gap -> WITHHELD
                    Seg(1_795_000, 1_805_000, category: "nudity", durationMs: refDuration),     // crosses cut gap -> WITHHELD
                    Seg(2_000_000, 2_010_000, category: "nudity", durationMs: refDuration)));   // interval 1 -> [2_060_000, 2_070_000]
            }
            if (path == $"/api/v1/segments/hash/{neighbourPrefix}")
                return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(NeighbourTargetFp, Seg(10_000, 20_000)));
            return RecordingHandler.Reply(HttpStatusCode.NotFound, "{}");
        }, runtimeMs: localDuration);

        // R08 privacy: ALWAYS fetches both v2 and v1 calibration buckets and every target prefix across both in sorted order
        // so the HTTP request sequence cannot reveal whether this file has a v2 calibration, a v1 calibration, or neither.
        var expectedFollowUps = new[] { targetPrefix, neighbourPrefix }.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal($"/api/v1/calibrations/v2/hash/{fpPrefix}", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal($"/api/v1/calibrations/hash/{fpPrefix}", handler.Requests[2].Uri.AbsolutePath);
        Assert.Equal($"/api/v1/segments/hash/{expectedFollowUps[0]}", handler.Requests[3].Uri.AbsolutePath);
        Assert.Equal($"/api/v1/segments/hash/{expectedFollowUps[1]}", handler.Requests[4].Uri.AbsolutePath);

        var spans = segments.Select(s => (s.StartTicks / TimeSpan.TicksPerMillisecond, s.EndTicks / TimeSpan.TicksPerMillisecond)).ToArray();
        Assert.Equal(new (long, long)[] { (60_000, 90_000), (2_060_000, 2_070_000) }, spans);
    }

    [Fact]
    public async Task V2CalibrationConflictsFailSafeWithoutFallingBackToV1AndEmptyV2FallsBackToV1()
    {
        var fpPrefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5];
        var targetPrefix = CleanyfinSegmentProvider.HashFingerprint(TargetFp)[..5];

        // 1. Two disagreeing v2 calibrations for fp -> fail safe with 0 segments and do NOT fall back to v1!
        var conflictV2 = JsonSerializer.Serialize(new
        {
            prefix = fpPrefix,
            byFingerprint = new Dictionary<string, object[]>
            {
                [Fp] =
                [
                    new
                    {
                        targetFingerprint = TargetFp,
                        sourceDurationMs = TwoHoursMs,
                        targetDurationMs = TwoHoursMs,
                        method = "subtitle_text",
                        intervals = new object[] { new { refStartMs = 0L, refEndMs = TwoHoursMs, scalePpm = 1_000_000, offsetMs = 0L, anchorCount = 8, maxResidualMs = 10L } },
                    },
                    new
                    {
                        targetFingerprint = TargetFp,
                        sourceDurationMs = TwoHoursMs,
                        targetDurationMs = TwoHoursMs,
                        method = "subtitle_text",
                        intervals = new object[] { new { refStartMs = 0L, refEndMs = TwoHoursMs - 2_000, scalePpm = 1_000_000, offsetMs = 2_000L, anchorCount = 8, maxResidualMs = 10L } },
                    },
                ],
            },
        });

        var (conflictSegs, conflictHandler) = await RunRouted(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/api/v1/segments/hash/{fpPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, Bucket());
            if (path == $"/api/v1/calibrations/v2/hash/{fpPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, conflictV2);
            if (path == $"/api/v1/segments/hash/{targetPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(TargetFp, Seg(30_000, 40_000)));
            return RecordingHandler.Reply(HttpStatusCode.OK, CalBucket(new { targetFingerprint = TargetFp, offsetMs = 1_000L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 4 }));
        });
        Assert.Empty(conflictSegs);
        // R08 privacy: v1 bucket was still fetched before local filtering, yet v2 conflict still failed safe with 0 segments!
        Assert.Contains(conflictHandler.Requests, r => r.Uri.AbsolutePath == $"/api/v1/calibrations/hash/{fpPrefix}");

        // 2. Empty v2 bucket (200 OK, no entry for fp) -> falls back gracefully to v1!
        var emptyV2 = JsonSerializer.Serialize(new { prefix = fpPrefix, byFingerprint = new Dictionary<string, object[]>() });
        var (fallbackSegs, fallbackHandler) = await RunRouted(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/api/v1/segments/hash/{fpPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, Bucket());
            if (path == $"/api/v1/calibrations/v2/hash/{fpPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, emptyV2);
            if (path == $"/api/v1/calibrations/hash/{fpPrefix}")
                return RecordingHandler.Reply(HttpStatusCode.OK, CalBucket(new { targetFingerprint = TargetFp, offsetMs = 1_000L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 4 }));
            if (path == $"/api/v1/segments/hash/{targetPrefix}") return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(TargetFp, Seg(30_000, 40_000)));
            return RecordingHandler.Reply(HttpStatusCode.OK, TargetSegBucket(NeighbourTargetFp));
        });
        Assert.Contains(fallbackHandler.Requests, r => r.Uri.AbsolutePath == $"/api/v1/calibrations/hash/{fpPrefix}");
        Assert.Equal(31_000 * TimeSpan.TicksPerMillisecond, Assert.Single(fallbackSegs).StartTicks);
    }
}
