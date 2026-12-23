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
    public void RefusesPalSpeedupAndUnbalancedCut()
    {
        Refused(Track((_, t) => (long)(t * 23.976 / 25)), Track(), AlignmentRefusal.SpeedOrCutMismatch);
        Refused(Track((i, t) => i < 20 ? t : t + 8000), Track(), AlignmentRefusal.SpeedOrCutMismatch);
    }

    [Fact]
    public void RefusesCompetingPeaksEvenWhenBothFitExactly() =>
        Refused(Track((i, t) => i < 12 ? t : t + 8000), Track(), AlignmentRefusal.AmbiguousOffset);

    [Fact]
    public void RequiresDistinctDistributedAnchorsWithinRange()
    {
        Refused("", Track(), AlignmentRefusal.EmptySubtitles);
        Refused(Track(), "WEBVTT\n\nNOTE metadata\n", AlignmentRefusal.EmptySubtitles);
        Refused(Track(count: 3), Track(count: 3), AlignmentRefusal.TooFewMatches);
        Refused(Track(count: 7), Track(), AlignmentRefusal.TooFewMatches);
        Refused(Track((_, t) => t + 300001), Track(), AlignmentRefusal.TooFewMatches);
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
        var fp = request.RequestUri!.AbsoluteUri == Lookup(Target) ? Target : _source;
        object Row(string fingerprint, string id, string status) => new
        {
            id, status, fingerprint, durationMs = fp == Target ? _targetDuration : Runtime, startMs = 1000, endMs = 2500,
            category = "violence", action = "skip", votes = 8, endorsedBy = new[] { "trusted" }, curatorLocked = true,
            submitterId = "private extra field",
        };
        var bucket = new Dictionary<string, object[]>();
        if (!_empty) bucket[fp] = [Row(fp, SegmentId, "approved"), Row(fp, OtherId, "pending"), Row(Target, OtherId, "hidden")];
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
        foreach (var route in new[] { "segments", "vote", "preview", "calibrate" })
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
        Assert.Equal(5, math.RootElement.EnumerateObject().Count());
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
        AssertSigned(sent, "/api/v1/calibrations", _user);
        using var doc = JsonDocument.Parse(sent.Body);
        var fields = doc.RootElement;
        Assert.Equal(7, fields.EnumerateObject().Count());
        Assert.Equal(_source, fields.GetProperty("sourceFingerprint").GetString());
        Assert.Equal(Target, fields.GetProperty("targetFingerprint").GetString());
        Assert.Equal(Runtime, fields.GetProperty("sourceDurationMs").GetInt64());
        Assert.Equal(_targetDuration, fields.GetProperty("targetDurationMs").GetInt64());
        Assert.Equal(12500, fields.GetProperty("offsetMs").GetInt64());
        Assert.Equal(24, fields.GetProperty("anchorCount").GetInt32());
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
        Assert.Equal(400, (await Call("calibrate", new { targetFingerprint = Target, offsetMs = -300001 })).Status);
        Assert.Equal(400, (await Call("calibrate", new { targetFingerprint = _source, offsetMs = 0 })).Status);
        Assert.Equal(400, (await Call("calibrate", new { targetFingerprint = "osh:bad", offsetMs = 0 })).Status);
        Assert.Equal(400, (await Call("calibrate", new { targetFingerprint = Target })).Status);
        Assert.Equal(200, (await Call("preview", new { referenceSubtitleText = SubtitleAlignmentTests.Track() })).Status);
        Assert.Empty(_handler.Requests);
        var body = new { targetFingerprint = Target, offsetMs = 12500 };
        _targetDuration = Runtime + 300001;
        Assert.Equal(422, (await Call("calibrate", body)).Status);
        _empty = true;
        Assert.Equal(409, (await Call("calibrate", body)).Status);
        Assert.All(_handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }
}
