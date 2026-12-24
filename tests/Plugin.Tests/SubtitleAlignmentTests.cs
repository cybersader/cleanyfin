using System.Net;
using System.Text;
using System.Text.Json;
using Cleanyfin.Marking;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Signing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc;

namespace PluginTests;

[Trait("Category", "Plugin")]
public sealed class SubtitleAlignmentTests
{
    internal static string Track(Func<int, long, long>? adjust = null, int count = 24, bool vtt = false,
        Func<int, string>? dialogue = null)
    {
        var text = new StringBuilder(vtt ? "WEBVTT\n\n" : "");
        string Stamp(long ms) => TimeSpan.FromMilliseconds(ms).ToString(vtt ? @"hh\:mm\:ss\.fff" : @"hh\:mm\:ss\,fff");
        for (int i = 0; i < count; i++)
        {
            long start = 30_000 + i * 150_000L;
            start = adjust?.Invoke(i, start) ?? start;
            text.AppendLine($"{i + 1}\n{Stamp(start)} --> {Stamp(start + 1500)}{(vtt ? " align:start" : "")}");
            text.AppendLine(dialogue?.Invoke(i) ?? $"Private dialogue marker{i}.").AppendLine();
        }
        return text.ToString();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12500)]
    [InlineData(-4200)]
    [InlineData(300000)]
    public void MeasuresLocalMinusReferenceAcrossSrtAndVtt(long offset)
    {
        var local = Track((_, t) => t + offset, vtt: true, dialogue: i => $"ALEX: <i>PRIVATE</i>, dialogue marker{i}!");
        var result = Assert.IsType<AlignmentResult.Matched>(SubtitleAlignment.Estimate(local, Track()));
        Assert.Equal(offset, result.OffsetMs);
        Assert.Equal(24, result.MatchedCues);
        Assert.Equal(1, result.Confidence);
        Assert.Equal(0, result.SpreadMs);
        Assert.Equal(0, result.DriftMsPerHour);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(result), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UsesTokenOverlapAndMedianDespiteJitterAndOneOutlier()
    {
        var local = Track((i, t) => t + 12500 + (i == 11 ? 2000 : i % 3 * 40 - 40),
            dialogue: i => $"[Sam] Private dialogue marker{i} today");
        var result = Assert.IsType<AlignmentResult.Matched>(SubtitleAlignment.Estimate(local, Track()));
        Assert.Equal(12500, result.OffsetMs);
        Assert.Equal(80, result.SpreadMs);
        Assert.Equal(23, result.MatchedCues);
        Assert.InRange(result.Confidence, 0.7, 0.99);
    }

    [Fact]
    public void MeasuresPal25FpsSpeedupEvenBeyondFiveMinutesOfDrift()
    {
        // 2.5-hour film (9_000_000 ms) sped up from 23.976fps to 25fps (~368.6s drift at the end, exceeding v1 300s!).
        var reference = Track((_, t) => t, count: 56); // 30s..8_280s (~2.3 hours)
        var local = Track((_, t) => TimelineMap.FloorMap(t, 959_041, 1_500), count: 56);
        long refDur = 9_000_000;
        long localDur = TimelineMap.CeilMap(refDur, 959_041, 1_500);

        var result = Assert.IsType<AlignmentResult.Matched>(SubtitleAlignment.Estimate(local, reference, localDur, refDur));
        Assert.Equal(959_041, result.ScalePpm);
        Assert.Equal(1_500L, result.OffsetMs);
        Assert.Equal(56, result.MatchedCues);
        Assert.NotNull(result.Map);
        Assert.Single(result.Map!.Intervals);
        Assert.Equal(TimelineMap.MethodSubtitleText, result.Map.Method);
        Assert.True(result.Map.Validate(localDur, refDur));
        Assert.False(result.Map.IsPureV1ConstantOffset(localDur, refDur, out _));
    }

    [Fact]
    public void MeasuresPiecewiseExtendedCutAndLeavesCutGapUncovered()
    {
        // Extended cut inserts 90 seconds between cue 11 (1_680_000 ms) and cue 12 (1_830_000 ms).
        var reference = Track();
        var local = Track((i, t) => i < 12 ? t : t + 90_000);
        long refDur = 3_600_000;
        long localDur = refDur + 90_000;

        var result = Assert.IsType<AlignmentResult.Matched>(SubtitleAlignment.Estimate(local, reference, localDur, refDur));
        Assert.Equal(24, result.MatchedCues);
        Assert.NotNull(result.Map);
        Assert.Equal(2, result.Map!.Intervals.Count);
        Assert.Equal(0L, result.Map.Intervals[0].OffsetMs);
        Assert.Equal(90_000L, result.Map.Intervals[1].OffsetMs);
        Assert.True(result.Map.Validate(localDur, refDur));

        // Cut gap between cue 11 (1_680_000) and cue 12 (1_830_000) must remain explicitly uncovered!
        Assert.Equal(30_000L + 11 * 150_000L, result.Map.Intervals[0].RefEndMs);
        Assert.Equal(30_000L + 12 * 150_000L, result.Map.Intervals[1].RefStartMs);
        Assert.False(result.Map.TryMapSegment(1_700_000, 1_710_000, localDur, out _, out _));
        Assert.True(result.Map.TryMapSegment(2_000_000, 2_010_000, localDur, out long ms, out long me));
        Assert.Equal((2_090_000L, 2_100_000L), (ms, me));
    }

    [Fact]
    public void RefusesReorderedScenesInterleavedPeaksUnbalancedShortCutsAndExtremeSpeed()
    {
        // Reordered halves (local time jumps backwards between cue 11 and cue 12) -> refused!
        Refused(Track((i, t) => i < 12 ? t + 1_750_000 : t - 1_750_000), Track(), AlignmentRefusal.SpeedOrCutMismatch);

        // Interleaved competing offsets (even cues at 0, odd cues at +8000) -> refused!
        Refused(Track((i, t) => i % 2 == 0 ? t : t + 8_000), Track(), AlignmentRefusal.AmbiguousOffset);

        // Tiny second run (< 4 anchors) -> refused!
        Refused(Track((i, t) => i < 21 ? t : t + 8_000), Track(), AlignmentRefusal.SpeedOrCutMismatch);

        // Out-of-bounds speed (1.25x > 1.1x max) -> refused!
        Refused(Track((_, t) => (long)(t * 1.25)), Track(), AlignmentRefusal.SpeedOrCutMismatch);
    }

    [Fact]
    public void RequiresDistinctDistributedAnchorsWithinRange()
    {
        Refused("", Track(), AlignmentRefusal.EmptySubtitles);
        Refused(Track(), "WEBVTT\n\nNOTE metadata\n", AlignmentRefusal.EmptySubtitles);
        Refused(Track(count: 3), Track(count: 3), AlignmentRefusal.TooFewMatches);
        Refused(Track(count: 7), Track(), AlignmentRefusal.TooFewMatches);
        Refused(Track((_, t) => t + TimelineMap.MaxOffsetMs + 1), Track(), AlignmentRefusal.TooFewMatches);
        var repeated = Track(dialogue: _ => "Repeat this line");
        Refused(repeated, repeated, AlignmentRefusal.TooFewMatches);
    }

    [Fact]
    public void MatchingExcerptsDoNotEstablishTimingAcrossAFullMovie()
    {
        var excerpt = Track(count: 7);
        Refused(Track(), excerpt, AlignmentRefusal.TooFewMatches);
        var result = SubtitleAlignment.Estimate(excerpt, excerpt, localDurationMs: 7_200_000);
        Assert.Equal(AlignmentRefusal.TooFewMatches, Assert.IsType<AlignmentResult.Refused>(result).Reason);
    }

    private static void Refused(string local, string reference, AlignmentRefusal expected) =>
        Assert.Equal(expected, Assert.IsType<AlignmentResult.Refused>(SubtitleAlignment.Estimate(local, reference)).Reason);
}

[Trait("Category", "Plugin")]
public sealed class HubFeedbackControllerTests : IDisposable
{
    private const string SegmentId = "aa00112233445566778899aabbccddee";
    private const string OtherId = "bb00112233445566778899aabbccddee";
    private const string Target = "osh:abcdef0123456789";
    private const string TargetB = "osh:fedcba9876543210";
    private const string Hub = "https://hub.example.com/proxy";
    private const long Runtime = 3600000;
    private readonly User _user = Results.NewUser("reviewer");
    private readonly HubSigningKeys _keys = HubSigningKeys.FromSecret(Convert.FromHexString(SigningTests.Golden.Seed));
    private readonly string _track = Path.GetTempFileName();
    private readonly Video _video;
    private readonly RecordingHandler _handler;
    private readonly string _source;
    private HttpStatusCode _postStatus = HttpStatusCode.OK;
    private long _targetDuration = Runtime - 12500;
    private bool _empty;
    private object[]? _customTargetRows;

    private sealed class Movie(string track) : Video
    {
        public override List<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution) =>
        [new MediaSourceInfo { Id = Id.ToString("N"), MediaStreams = [new MediaStream
        {
            Index = 2, Type = MediaStreamType.Subtitle, Codec = "subrip", Language = "eng", Path = track, IsExternal = true,
        }] }];
    }

    public HubFeedbackControllerTests()
    {
        File.WriteAllText(_track, SubtitleAlignmentTests.Track((_, t) => t + 12500));
        _video = new Movie(_track) { Id = Guid.NewGuid(), Name = "Private movie title", Path = Path.GetTempFileName(),
            RunTimeTicks = Runtime * TimeSpan.TicksPerMillisecond };
        File.WriteAllBytes(_video.Path, [1, 2, 3]);
        _source = Moviehash.Fingerprint(_video.Path, _video.Id);
        _handler = new RecordingHandler(Reply);
    }

    public void Dispose()
    {
        File.Delete(_track);
        File.Delete(_video.Path);
        _handler.Dispose();
    }

    private static string Lookup(string fp) => $"{Hub}/api/v1/segments/hash/{CleanyfinSegmentProvider.HashFingerprint(fp)[..5]}";

    private HttpResponseMessage Reply(HttpRequestMessage request)
    {
        if (request.Method == HttpMethod.Post) return RecordingHandler.Reply(_postStatus, "private upstream body");
        string fp;
        if (request.RequestUri!.AbsoluteUri == Lookup(Target)) fp = Target;
        else if (request.RequestUri!.AbsoluteUri == Lookup(TargetB)) fp = TargetB;
        else fp = _source;
        object Row(string fingerprint, string id, string status) => new
        {
            id, status, fingerprint, durationMs = fp == Target || fp == TargetB ? _targetDuration : Runtime, startMs = 1000, endMs = 2500,
            category = "violence", action = "skip", votes = 8, endorsedBy = new[] { "trusted" }, curatorLocked = true,
            submitterId = "private extra field",
        };
        var bucket = new Dictionary<string, object[]>();
        if (!_empty)
        {
            bucket[fp] = fp == Target && _customTargetRows is not null
                ? _customTargetRows
                : [Row(fp, SegmentId, "approved"), Row(fp, OtherId, "pending"), Row(Target, OtherId, "hidden")];
        }
        const string neighbor = "osh:1111111111111111";
        bucket[neighbor] = [Row(neighbor, OtherId, "approved")];
        return RecordingHandler.Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { byFingerprint = bucket }));
    }

    private async Task<(int Status, string Body)> Call(string action, object? body = null, string? deny = null, User? person = null)
    {
        person ??= _user;
        var controller = new MarkingController(deny == "NotAPerson" ? FakeAuth.ApiKey() : FakeAuth.Person(person),
            httpClientFactory: new FakeHttpClientFactory(_handler), signingKeys: _keys)
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
            ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = deny == "HubNotConfigured" ? "" : Hub },
            FeedbackAccessOverride = (item, user) =>
            {
                Assert.Equal(person.Id, user);
                Assert.Equal(_video.Id.ToString("N"), item);
                var governance = new Governance("gov:1", [new Member(HouseholdMarking.UserRef(user),
                    [deny == "NotPermitted" ? Roles.Marker : Roles.Reviewer])], [], new ApprovalSettings(true, 365));
                return (deny == "UnknownItem" ? null : _video, governance);
            },
            ClockOverride = () => DateTimeOffset.FromUnixTimeSeconds(1765000000),
            NonceOverride = () => SigningTests.Golden.Nonce,
        };
        var bytes = body is string raw ? Encoding.UTF8.GetBytes(raw) : JsonSerializer.SerializeToUtf8Bytes(body);
        controller.Request.Body = new MemoryStream(bytes);
        var id = _video.Id.ToString("N");
        var result = await (action switch
        {
            "segments" => controller.HubSegments(id),
            "vote" => controller.HubVote(id),
            "preview" => controller.HubCalibratePreview(id),
            "auto" => controller.HubAlignAuto(id),
            "calibrate" => controller.HubCalibrate(id),
            _ => throw new ArgumentException(action),
        });
        var response = await Results.Run(result, controller.HttpContext);
        return (response.Status, response.Body);
    }

    [Theory]
    [InlineData("NotAPerson", 403)]
    [InlineData("HubNotConfigured", 409)]
    [InlineData("NotPermitted", 403)]
    [InlineData("UnknownItem", 404)]
    public async Task AllRoutesGateBeforeMediaOrHubAccess(string reason, int status)
    {
        foreach (var route in new[] { "segments", "vote", "preview", "auto", "calibrate" })
        {
            var result = await Call(route, deny: reason);
            Assert.Equal(status, result.Status);
            Assert.Contains(reason, result.Body);
        }
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task LookupUsesOnlyPrefixAndReturnsApprovedExactMetadata()
    {
        var result = await Call("segments");
        Assert.Equal(200, result.Status);
        var sent = Assert.Single(_handler.Requests);
        Assert.Equal(Lookup(_source), sent.Uri.AbsoluteUri);
        Assert.Empty(sent.Bytes);
        Assert.DoesNotContain(HubRequestSigning.HeaderKey, sent.Headers.Keys);
        using var doc = JsonDocument.Parse(result.Body);
        var row = Assert.Single(doc.RootElement.GetProperty("segments").EnumerateArray());
        Assert.Equal(SegmentId, row.GetProperty("id").GetString());
        Assert.Equal(8, row.GetProperty("votes").GetInt32());
        Assert.True(row.GetProperty("curatorLocked").GetBoolean());
        Assert.Equal("trusted", row.GetProperty("endorsedBy")[0].GetString());
        Assert.DoesNotContain("private", result.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("osh:", result.Body);
    }

    private void AssertSigned(SentRequest sent, string path, User person)
    {
        var key = _keys.For(person.Id);
        Assert.Equal(Hub + path, sent.Uri.AbsoluteUri);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal(key.PublicKeyBase64, sent.Header(HubRequestSigning.HeaderKey));
        Assert.Equal(SigningTests.Golden.Timestamp, sent.Header(HubRequestSigning.HeaderTimestamp));
        Assert.Equal(SigningTests.Golden.Nonce, sent.Header(HubRequestSigning.HeaderNonce));
        var message = HubRequestSigning.CanonicalMessage("POST", path, SigningTests.Golden.Timestamp, SigningTests.Golden.Nonce, sent.Bytes);
        Assert.Equal(Convert.ToBase64String(Ed25519.Sign(key.Seed, message)), sent.Header(HubRequestSigning.HeaderSignature));
        Assert.Contains(key.KeyId, sent.Body);
        Assert.DoesNotContain("private", sent.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task VoteUsesTheReviewersKeyAndHubValueField(int vote)
    {
        var person = vote == 1 ? _user : Results.NewUser("other");
        var result = await Call("vote", new { segmentId = SegmentId, vote }, person: person);
        Assert.Equal((200, "{\"hubStatus\":200}"), result);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal(Lookup(_source), _handler.Requests[0].Uri.AbsoluteUri);
        var sent = _handler.Requests[1];
        AssertSigned(sent, $"/api/v1/segments/{SegmentId}/vote", person);
        using var doc = JsonDocument.Parse(sent.Body);
        Assert.Equal(vote, doc.RootElement.GetProperty("value").GetInt32());
        Assert.Equal(2, doc.RootElement.EnumerateObject().Count());
    }

    [Fact]
    public async Task RejectsBadAndUnrelatedVotesAndDoesNotRelayHubErrors()
    {
        Assert.Equal(400, (await Call("vote", new { segmentId = "../status", vote = 1 })).Status);
        Assert.Equal(400, (await Call("vote", new { segmentId = SegmentId, vote = 0 })).Status);
        Assert.Equal(400, (await Call("vote", new { segmentId = SegmentId, vote = 1, actor = "admin" })).Status);
        Assert.Empty(_handler.Requests);
        Assert.Equal(404, (await Call("vote", new { segmentId = OtherId, vote = 1 })).Status);
        Assert.Equal(HttpMethod.Get, Assert.Single(_handler.Requests).Method);
        _postStatus = HttpStatusCode.Unauthorized;
        var result = await Call("vote", new { segmentId = SegmentId, vote = 1 });
        Assert.Equal((502, "{\"refusal\":\"HubUnauthorized\"}"), result);
    }

    [Fact]
    public async Task LocalPreviewAndSignedCalibrationShareOnlyTimingEvidence()
    {
        var preview = await Call("preview", new { referenceSubtitleText = SubtitleAlignmentTests.Track(vtt: true) });
        Assert.Equal(200, preview.Status);
        Assert.Empty(_handler.Requests);
        Assert.DoesNotContain("private", preview.Body, StringComparison.OrdinalIgnoreCase);
        using var math = JsonDocument.Parse(preview.Body);
        Assert.Equal(12500, math.RootElement.GetProperty("offsetMs").GetInt64());
        Assert.Equal(24, math.RootElement.GetProperty("matchedCues").GetInt32());
        Assert.Equal(TimelineMap.ScaleUnityPpm, math.RootElement.GetProperty("scalePpm").GetInt32());
        Assert.Equal(TimelineMap.MethodSubtitleText, math.RootElement.GetProperty("method").GetString());
        // Anchor-bounded verified intervals never extrapolate past the first/last dialogue cue, so they submit via v2.
        Assert.Equal("v2", math.RootElement.GetProperty("protocol").GetString());
        Assert.Equal(1, math.RootElement.GetProperty("intervals").GetArrayLength());
        Assert.Equal(9, math.RootElement.EnumerateObject().Count());
        var payload = new { targetFingerprint = Target, offsetMs = 12500, note = "private note" };
        Assert.Equal(409, (await Call("calibrate", payload, person: Results.NewUser("other"))).Status);
        Assert.Equal(409, (await Call("calibrate", new { targetFingerprint = Target, offsetMs = 100 })).Status);
        Assert.Empty(_handler.Requests);
        _postStatus = HttpStatusCode.Created;
        var result = await Call("calibrate", payload);
        Assert.Equal((200, "{\"hubStatus\":201}"), result);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal(Lookup(Target), _handler.Requests[0].Uri.AbsoluteUri);
        var sent = _handler.Requests[1];
        AssertSigned(sent, HubRequestSigning.CalibrationsV2Path, _user);
        using var doc = JsonDocument.Parse(sent.Body);
        var fields = doc.RootElement;
        Assert.Equal(7, fields.EnumerateObject().Count());
        Assert.Equal(_source, fields.GetProperty("sourceFingerprint").GetString());
        Assert.Equal(Target, fields.GetProperty("targetFingerprint").GetString());
        Assert.Equal(Runtime, fields.GetProperty("sourceDurationMs").GetInt64());
        Assert.Equal(_targetDuration, fields.GetProperty("targetDurationMs").GetInt64());
        Assert.Equal(TimelineMap.MethodSubtitleText, fields.GetProperty("method").GetString());
        Assert.Equal(12500, fields.GetProperty("intervals")[0].GetProperty("offsetMs").GetInt64());
        Assert.Equal(24, fields.GetProperty("intervals")[0].GetProperty("anchorCount").GetInt32());
    }

    [Fact]
    public async Task RejectsOversizedOrUnusableSubtitlesAndNeverSignsAfterRefusal()
    {
        var track = SubtitleAlignmentTests.Track();
        Assert.Equal(413, (await Call("preview", new { referenceSubtitleText = new string('a', SubtitleParser.MaxBytes + 1) })).Status);
        Assert.Equal(404, (await Call("preview", new { streamIndex = 44, referenceSubtitleText = track })).Status);
        Assert.Equal(200, (await Call("preview", new { streamIndex = 2, referenceSubtitleText = track })).Status);
        var result = await Call("preview", new { referenceSubtitleText = "private invalid file" });
        Assert.Equal((422, "{\"refusal\":\"EmptySubtitles\"}"), result);
        Assert.Equal(409, (await Call("calibrate", new { targetFingerprint = Target, offsetMs = 12500 })).Status);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task CalibrationCannotReuseAnEstimateAfterFileReplacementOrSendAnItemIdFallback()
    {
        Assert.Equal(200, (await Call("preview", new { referenceSubtitleText = SubtitleAlignmentTests.Track() })).Status);
        var body = new { targetFingerprint = Target, offsetMs = 12500 };
        File.WriteAllBytes(_video.Path, [4, 5, 6, 7]);
        Assert.Contains("PreviewRequired", (await Call("calibrate", body)).Body);
        File.Delete(_video.Path);
        Assert.Contains("MoviehashUnavailable", (await Call("calibrate", body)).Body);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task RejectsInvalidBoundsAndMissingOrIncompatibleTargetMetadata()
    {
        Assert.Equal(400, (await Call("calibrate", new { targetFingerprint = Target, offsetMs = -(TimelineMap.MaxOffsetMs + 1) })).Status);
        Assert.Equal(400, (await Call("calibrate", new { targetFingerprint = _source, offsetMs = 0 })).Status);
        Assert.Equal(400, (await Call("calibrate", new { targetFingerprint = "osh:bad", offsetMs = 0 })).Status);
        Assert.Equal(400, (await Call("calibrate", new { targetFingerprint = Target })).Status);
        Assert.Equal(200, (await Call("preview", new { referenceSubtitleText = SubtitleAlignmentTests.Track() })).Status);
        Assert.Empty(_handler.Requests);
        var body = new { targetFingerprint = Target, offsetMs = 12500 };
        _targetDuration = Runtime + TimelineMap.MaxDurationDeltaMs + 1;
        Assert.Equal(422, (await Call("calibrate", body)).Status);
        _empty = true;
        Assert.Equal(409, (await Call("calibrate", body)).Status);
        Assert.All(_handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task AutoAlignUsesLocalProfanityCuesEnforcesBoundTargetAndRoutesV1VsV2()
    {
        // Local subtitle track has 10 profanity cues shifted by +5_000 ms relative to target Hub profanity segments.
        long[] refProfanityStarts = [60_000, 310_000, 620_000, 990_000, 1_380_000, 1_820_000, 2_210_000, 2_650_000, 3_020_000, 3_390_000];
        var localSrt = new StringBuilder();
        for (int i = 0; i < refProfanityStarts.Length; i++)
        {
            long s = refProfanityStarts[i] + 5_000;
            string Stamp(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\,fff");
            localSrt.AppendLine($"{i + 1}\n{Stamp(s)} --> {Stamp(s + 1200)}\nWhat the bullshit is happening here?\n");
        }
        File.WriteAllText(_track, localSrt.ToString());

        _targetDuration = Runtime - 5_000;
        string[] actions = ["mute", "skip", "mark"];
        var rows = new List<object>();
        for (int i = 0; i < refProfanityStarts.Length; i++)
        {
            rows.Add(new
            {
                id = $"{i:x32}",
                status = "approved",
                fingerprint = Target,
                durationMs = _targetDuration,
                startMs = refProfanityStarts[i],
                endMs = refProfanityStarts[i] + 1_200,
                category = "profanity",
                action = actions[i % actions.Length],
                votes = 5,
                endorsedBy = Array.Empty<string>(),
                curatorLocked = false,
            });
        }
        // Add a non-profanity violence segment that should also be counted in mappedSegmentCount.
        rows.Add(new
        {
            id = "cc00112233445566778899aabbccddee",
            status = "approved",
            fingerprint = Target,
            durationMs = _targetDuration,
            startMs = 500_000L,
            endMs = 515_000L,
            category = "violence",
            action = "skip",
            votes = 4,
            endorsedBy = Array.Empty<string>(),
            curatorLocked = false,
        });
        _customTargetRows = rows.ToArray();

        // 1. Run hub-align-auto: zero second SRT uploaded!
        var autoRes = await Call("auto", new { targetFingerprint = Target, streamIndex = 2 });
        Assert.Equal(200, autoRes.Status);
        using (var doc = JsonDocument.Parse(autoRes.Body))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("matched").GetBoolean());
            Assert.Equal(Target, root.GetProperty("targetFingerprint").GetString());
            Assert.Equal(TimelineMap.MethodProfanityTimestamps, root.GetProperty("method").GetString());
            Assert.Equal(TimelineMap.ScaleUnityPpm, root.GetProperty("scalePpm").GetInt32());
            Assert.Equal(5_000L, root.GetProperty("offsetMs").GetInt64());
            Assert.Equal(10, root.GetProperty("matchedCues").GetInt32());
            Assert.Equal(11, root.GetProperty("mappedSegmentCount").GetInt32());
            Assert.Equal(0, root.GetProperty("withheldSegmentCount").GetInt32());
            // Verified interval stays strictly bounded to matched spans (never extrapolates past unverified cuts) -> v2.
            Assert.Equal("v2", root.GetProperty("protocol").GetString());
        }

        // 2. Bound target enforcement: trying to submit this preview for TargetB is refused 409 PreviewRequired!
        var wrongTarget = await Call("calibrate", new { targetFingerprint = TargetB, offsetMs = 5_000L });
        Assert.Equal(409, wrongTarget.Status);
        Assert.Contains("PreviewRequired", wrongTarget.Body);

        // 2b. Changed target runtime after preview is refused 409 PreviewRequired!
        var savedRows = _customTargetRows;
        var savedTargetDur = _targetDuration;
        _customTargetRows = null;
        _targetDuration = savedTargetDur + 15_000;
        var changedDur = await Call("calibrate", new { targetFingerprint = Target, offsetMs = 5_000L });
        Assert.Equal(409, changedDur.Status);
        Assert.Contains("PreviewRequired", changedDur.Body);
        _targetDuration = savedTargetDur;
        _customTargetRows = savedRows;

        // 3. Submitting for Target succeeds and submits the verified anchor-bounded interval to v2 /api/v1/calibrations/v2!
        _postStatus = HttpStatusCode.Created;
        var v2Submit = await Call("calibrate", new { targetFingerprint = Target, offsetMs = 5_000L });
        Assert.Equal((200, "{\"hubStatus\":201}"), v2Submit);
        var v2Post = _handler.Requests.Last();
        AssertSigned(v2Post, HubRequestSigning.CalibrationsV2Path, _user);
    }

    [Fact]
    public async Task PiecewiseAndPalCalibrationsRouteToV2AndMapHub404Cleanly()
    {
        // Extended cut: 60s inserted after cue 11 -> 2 piecewise intervals -> must submit to /api/v1/calibrations/v2!
        File.WriteAllText(_track, SubtitleAlignmentTests.Track((i, t) => i < 12 ? t : t + 60_000));
        _targetDuration = Runtime - 60_000;

        var preview = await Call("preview", new
        {
            referenceSubtitleText = SubtitleAlignmentTests.Track(),
            targetFingerprint = Target,
        });
        Assert.Equal(200, preview.Status);
        using (var doc = JsonDocument.Parse(preview.Body))
        {
            Assert.Equal("v2", doc.RootElement.GetProperty("protocol").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("intervals").GetArrayLength());
            Assert.Equal(TimelineMap.MethodSubtitleText, doc.RootElement.GetProperty("method").GetString());
        }

        // Bound target check on manual preview too: TargetB must be refused!
        Assert.Equal(409, (await Call("calibrate", new { targetFingerprint = TargetB, offsetMs = 0L })).Status);

        // Submit for bound Target -> signed POST /api/v1/calibrations/v2 with server-computed intervals!
        _postStatus = HttpStatusCode.Created;
        var v2Submit = await Call("calibrate", new { targetFingerprint = Target, offsetMs = 0L });
        Assert.Equal((200, "{\"hubStatus\":201}"), v2Submit);
        var v2Post = _handler.Requests.Last();
        AssertSigned(v2Post, HubRequestSigning.CalibrationsV2Path, _user);
        using (var sentDoc = JsonDocument.Parse(v2Post.Body))
        {
            var root = sentDoc.RootElement;
            Assert.Equal(_source, root.GetProperty("sourceFingerprint").GetString());
            Assert.Equal(Target, root.GetProperty("targetFingerprint").GetString());
            Assert.Equal(Runtime, root.GetProperty("sourceDurationMs").GetInt64());
            Assert.Equal(_targetDuration, root.GetProperty("targetDurationMs").GetInt64());
            Assert.Equal(TimelineMap.MethodSubtitleText, root.GetProperty("method").GetString());
            Assert.Equal(2, root.GetProperty("intervals").GetArrayLength());
            Assert.Equal(0L, root.GetProperty("intervals")[0].GetProperty("offsetMs").GetInt64());
            Assert.Equal(60_000L, root.GetProperty("intervals")[1].GetProperty("offsetMs").GetInt64());
        }

        // Older Hub returning 404 on /api/v1/calibrations/v2 -> clean 404 HubDoesNotSupportV2Calibration!
        _postStatus = HttpStatusCode.NotFound;
        var unsupported = await Call("calibrate", new { targetFingerprint = Target, offsetMs = 0L });
        Assert.Equal((404, "{\"refusal\":\"HubDoesNotSupportV2Calibration\"}"), unsupported);
    }

    [Fact]
    public async Task AutoAlignHandlesPalSpeedupAndRefusesMissingProfanityOrUnknownTargetDuration()
    {
        // 1. Target has only non-profanity segments -> 422 NoTargetProfanitySegments.
        _customTargetRows = null;
        _targetDuration = Runtime;
        var noProf = await Call("auto", new { targetFingerprint = Target, streamIndex = 2 });
        Assert.Equal((422, "{\"refusal\":\"NoTargetProfanitySegments\"}"), noProf);

        // 2. Target has no approved segments at all -> 422 TargetDurationUnknown.
        _empty = true;
        var unknownDur = await Call("auto", new { targetFingerprint = Target, streamIndex = 2 });
        Assert.Equal((422, "{\"refusal\":\"TargetDurationUnknown\"}"), unknownDur);
        _empty = false;

        // 3. PAL 25fps speedup via zero-SRT auto-align -> protocol v2 + submits to /api/v1/calibrations/v2 with method profanity_timestamps.
        const long refDur = 3_753_750; // Runtime (3_600_000) / 0.959041
        _targetDuration = refDur;
        long[] refProfStarts = [80_000, 410_000, 820_000, 1_240_000, 1_690_000, 2_120_000, 2_580_000, 3_010_000, 3_420_000, 3_680_000];
        var palSrt = new StringBuilder();
        for (int i = 0; i < refProfStarts.Length; i++)
        {
            long s = TimelineMap.FloorMap(refProfStarts[i], 959_041, 0);
            long e = TimelineMap.CeilMap(refProfStarts[i] + 1_200, 959_041, 0);
            string Stamp(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\,fff");
            palSrt.AppendLine($"{i + 1}\n{Stamp(s)} --> {Stamp(e)}\nThat is complete bullshit!\n");
        }
        File.WriteAllText(_track, palSrt.ToString());

        _customTargetRows = refProfStarts.Select((start, i) => (object)new
        {
            id = $"aa{i:x30}",
            status = "approved",
            fingerprint = Target,
            durationMs = refDur,
            startMs = start,
            endMs = start + 1_200,
            category = "profanity",
            action = "mute",
            votes = 3,
            endorsedBy = Array.Empty<string>(),
            curatorLocked = false,
        }).ToArray();

        var palAuto = await Call("auto", new { targetFingerprint = Target, streamIndex = 2 });
        Assert.Equal(200, palAuto.Status);
        using (var doc = JsonDocument.Parse(palAuto.Body))
        {
            Assert.Equal("v2", doc.RootElement.GetProperty("protocol").GetString());
            Assert.Equal(959_041, doc.RootElement.GetProperty("scalePpm").GetInt32());
            Assert.Equal(TimelineMap.MethodProfanityTimestamps, doc.RootElement.GetProperty("method").GetString());
            Assert.Equal(10, doc.RootElement.GetProperty("mappedSegmentCount").GetInt32());
        }

        _postStatus = HttpStatusCode.Created;
        var submit = await Call("calibrate", new { targetFingerprint = Target, offsetMs = 0L });
        Assert.Equal((200, "{\"hubStatus\":201}"), submit);
        var sent = _handler.Requests.Last();
        AssertSigned(sent, HubRequestSigning.CalibrationsV2Path, _user);
        using var sentDoc = JsonDocument.Parse(sent.Body);
        Assert.Equal(TimelineMap.MethodProfanityTimestamps, sentDoc.RootElement.GetProperty("method").GetString());
        Assert.Equal(959_041, sentDoc.RootElement.GetProperty("intervals")[0].GetProperty("scalePpm").GetInt32());
    }
}
