using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Signing;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace PluginTests;

/// <summary>Runs only when <c>CLEANYFIN_LIVE_HUB_URL</c> names a running hub (server/cmd/api); skipped otherwise.</summary>
internal sealed class LiveHubFactAttribute : FactAttribute
{
    public LiveHubFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(LiveHubTests.UrlVariable)))
        {
            Skip = $"Set {LiveHubTests.UrlVariable} to a running cleanyfin hub to run the cross-language check.";
        }
    }
}

/// <summary>Runs only when both <c>CLEANYFIN_LIVE_HUB_URL</c> and <c>CLEANYFIN_LIVE_HUB_MOD_SEED</c> are set.</summary>
internal sealed class LiveHubModFactAttribute : FactAttribute
{
    public LiveHubModFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(LiveHubTests.UrlVariable))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(LiveHubTests.ModSeedVariable)))
        {
            Skip = $"Set {LiveHubTests.UrlVariable} and {LiveHubTests.ModSeedVariable} to run the full cross-language moderation, catalog, and v2 calibration check.";
        }
    }
}

/// <summary>
/// Real compiled C# plugin against a real running Go hub (`server/cmd/api`): verifies request signing, replay/tamper
/// refusal, batch segment sharing, opt-in title linking, ETag catalog sync (200 and 304), zero-second-SRT auto-align,
/// signed v2 PAL calibration submission, calibrated playback with cut-gap withholding, and takedown propagation.
/// </summary>
[Trait("Category", "LiveHub")]
public class LiveHubTests(ITestOutputHelper output)
{
    internal const string UrlVariable = "CLEANYFIN_LIVE_HUB_URL";
    internal const string ModSeedVariable = "CLEANYFIN_LIVE_HUB_MOD_SEED";

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class LiveMovie(string? subtitlePath) : Movie
    {
        public override List<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution) =>
            subtitlePath is null
                ? []
                :
                [
                    new MediaSourceInfo
                    {
                        Id = Id.ToString("N"),
                        MediaStreams =
                        [
                            new MediaStream
                            {
                                Index = 2,
                                Type = MediaStreamType.Subtitle,
                                Codec = "subrip",
                                Language = "eng",
                                Path = subtitlePath,
                                IsExternal = true,
                                IsDefault = true,
                            },
                        ],
                    },
                ];
    }

    /// <summary>Keeps a copy of every request the controller sends, then lets it through to the network.</summary>
    private sealed class Tap() : DelegatingHandler(new HttpClientHandler())
    {
        public List<SentRequest> Sent { get; } = [];
        public List<HttpStatusCode> Statuses { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add(await SentRequest.Capture(request, cancellationToken));
            var resp = await base.SendAsync(request, cancellationToken);
            Statuses.Add(resp.StatusCode);
            return resp;
        }
    }

    [LiveHubFact]
    public async Task APluginSignedMarkIsAcceptedAndCannotBeReplayedOrTampered()
    {
        var hub = Environment.GetEnvironmentVariable(UrlVariable)!.TrimEnd('/');
        var (library, state) = FakeLibrary.Create();
        var user = Results.NewUser("live-hub-user");
        var itemId = Guid.NewGuid(); // a fresh fingerprint per run, so reruns never collide with earlier rows
        var video = new TestVideo { Id = itemId, RunTimeTicks = 2L * 60 * 60 * 1000 * TimeSpan.TicksPerMillisecond };
        video.VisibleTo.Add(user.Id);
        state.Items[itemId] = video;

        var keys = HubSigningKeys.FromSecret(RandomNumberGenerator.GetBytes(32));
        var tap = new Tap();
        var controller = new SegmentsController(library, new FakeHttpClientFactory(tap), FakeAuth.Person(user),
            () => new PluginConfiguration { ApiBaseUrl = hub }, keys.For, () => DateTimeOffset.UtcNow, HubRequestSigning.NewNonce)
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
        };

        var request = new SubmitSegmentRequest { ItemId = itemId, StartMs = 60_000, EndMs = 90_000, Category = "nudity", Severity = 2, Action = "skip" };
        var r = await Results.Run(await controller.PostSegment(request, CancellationToken.None), controller.HttpContext);
        output.WriteLine($"plugin -> hub: {r.Status} {r.Body}");
        Assert.Equal(201, r.Status);
        var stored = JsonDocument.Parse(r.Body).RootElement;
        Assert.Equal(keys.For(user.Id).KeyId, stored.GetProperty("submitterId").GetString());
        Assert.Equal("pending", stored.GetProperty("status").GetString());

        var sent = Assert.Single(tap.Sent);
        using var raw = new HttpClient();

        // The identical request again: same nonce, so the hub's replay cache refuses it.
        var replay = await Resend(raw, sent, sent.Bytes);
        output.WriteLine($"replay -> {(int)replay.Status} {replay.Body}");
        Assert.Equal(HttpStatusCode.Unauthorized, replay.Status);
        Assert.Contains("nonce already used", replay.Body, StringComparison.Ordinal);

        // The same signature headers over a body with one value changed (endMs 90000 -> 90001): the body hash no
        // longer matches the signed message, so the signature itself fails.
        var tampered = Encoding.UTF8.GetBytes(sent.Body.Replace("\"endMs\":90000", "\"endMs\":90001", StringComparison.Ordinal));
        Assert.NotEqual(sent.Bytes, tampered);
        var forged = await Resend(raw, sent, tampered);
        output.WriteLine($"tampered -> {(int)forged.Status} {forged.Body}");
        Assert.Equal(HttpStatusCode.Unauthorized, forged.Status);
        Assert.Contains("signature does not verify", forged.Body, StringComparison.Ordinal);
    }

    [LiveHubModFact]
    public async Task CatalogTitleLinkingAutoAlignAndV2CalibrationPlaybackWorkEndToEndAgainstLiveHub()
    {
        var hub = Environment.GetEnvironmentVariable(UrlVariable)!.TrimEnd('/');
        var modSeedHex = Environment.GetEnvironmentVariable(ModSeedVariable)!.Trim();
        var modKey = new HubSigningKey(Convert.FromHexString(modSeedHex));
        var userKeys = HubSigningKeys.FromSecret(RandomNumberGenerator.GetBytes(32));
        var reviewer = Results.NewUser("live-reviewer");
        var reviewerKey = userKeys.For(reviewer.Id);

        const long refDurationMs = 7_200_000; // 2 hours
        const int palScalePpm = 959_041;      // 23.976 -> 25fps PAL speedup
        const long palOffsetMs = 1_200;       // +1.2s shift
        long localDurationMs = TimelineMap.CeilMap(refDurationMs, palScalePpm, palOffsetMs);

        // Use a random high TMDB/IMDb ID per run so repeated runs against a persistent Hub stay isolated.
        int uniqueNum = RandomNumberGenerator.GetInt32(100_000_000, 999_999_999);
        string tmdbId = uniqueNum.ToString();
        string imdbId = $"tt{uniqueNum:D9}";

        var tempFiles = new List<string>();
        string NewMediaFile()
        {
            var path = Path.Combine(Path.GetTempPath(), $"cleanyfin-live-{Guid.NewGuid():N}.mkv");
            var buf = new byte[140_000];
            RandomNumberGenerator.Fill(buf);
            File.WriteAllBytes(path, buf);
            tempFiles.Add(path);
            return path;
        }

        try
        {
            // Reference copy A (23.976fps) and local copy B (25fps PAL + 1.2s offset) of the same film.
            long[] refProfanityStarts = [180_000, 840_000, 1_510_000, 2_260_000, 3_040_000, 3_890_000, 4_620_000, 5_380_000, 6_010_000, 6_520_000];
            var localSrtPath = Path.Combine(Path.GetTempPath(), $"cleanyfin-live-{Guid.NewGuid():N}.srt");
            tempFiles.Add(localSrtPath);
            var srt = new StringBuilder();
            for (int i = 0; i < refProfanityStarts.Length; i++)
            {
                long ls = TimelineMap.FloorMap(refProfanityStarts[i], palScalePpm, palOffsetMs);
                long le = TimelineMap.CeilMap(refProfanityStarts[i] + 1_200, palScalePpm, palOffsetMs);
                string Stamp(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\,fff");
                srt.AppendLine($"{i + 1}\n{Stamp(ls)} --> {Stamp(le)}\nThat is complete bullshit!\n");
            }
            File.WriteAllText(localSrtPath, srt.ToString());

            var refMovie = new LiveMovie(null)
            {
                Id = Guid.NewGuid(),
                Name = "Synthetic Reference Copy",
                Path = NewMediaFile(),
                RunTimeTicks = refDurationMs * TimeSpan.TicksPerMillisecond,
                ProviderIds = new Dictionary<string, string> { ["Tmdb"] = tmdbId, ["Imdb"] = imdbId },
            };
            var localMovie = new LiveMovie(localSrtPath)
            {
                Id = Guid.NewGuid(),
                Name = "Synthetic PAL Local Copy",
                Path = NewMediaFile(),
                RunTimeTicks = localDurationMs * TimeSpan.TicksPerMillisecond,
                ProviderIds = new Dictionary<string, string> { ["Tmdb"] = tmdbId },
            };

            string refFp = Moviehash.Fingerprint(refMovie.Path, refMovie.Id);
            string localFp = Moviehash.Fingerprint(localMovie.Path, localMovie.Id);
            Assert.StartsWith("osh:", refFp, StringComparison.Ordinal);
            Assert.StartsWith("osh:", localFp, StringComparison.Ordinal);
            Assert.NotEqual(refFp, localFp);

            using var raw = new HttpClient();

            // 1. Signed batch submission of 10 symmetrically padded profanity mutes (+/-150ms) + 2 violence skips
            //    (one inside the verified [180s..6520s] profanity window, one late at 6900s outside the window).
            var batchSegments = new List<object>();
            foreach (long s in refProfanityStarts)
            {
                batchSegments.Add(new
                {
                    fingerprint = refFp,
                    durationMs = refDurationMs,
                    startMs = s - 150,
                    endMs = s + 1_200 + 150,
                    category = "profanity",
                    severity = 2,
                    action = "mute",
                    submitterId = reviewerKey.KeyId,
                });
            }
            const long insideSkipStart = 2_600_000;
            const long insideSkipEnd = 2_615_000;
            const long lateSkipStart = 6_900_000; // after last matched profanity (6_521_350) -> MUST be withheld!
            const long lateSkipEnd = 6_915_000;
            batchSegments.Add(new
            {
                fingerprint = refFp,
                durationMs = refDurationMs,
                startMs = insideSkipStart,
                endMs = insideSkipEnd,
                category = "violence",
                severity = 2,
                action = "skip",
                submitterId = reviewerKey.KeyId,
            });
            batchSegments.Add(new
            {
                fingerprint = refFp,
                durationMs = refDurationMs,
                startMs = lateSkipStart,
                endMs = lateSkipEnd,
                category = "violence",
                severity = 2,
                action = "skip",
                submitterId = reviewerKey.KeyId,
            });

            var batchResp = await SendSignedAsync(raw, hub, reviewerKey, "/api/v1/segments/batch", new { segments = batchSegments });
            output.WriteLine($"batch -> {(int)batchResp.Status} {batchResp.Body}");
            Assert.Equal(HttpStatusCode.Created, batchResp.Status);
            using (var doc = JsonDocument.Parse(batchResp.Body))
            {
                Assert.Equal(12, doc.RootElement.GetProperty("submitted").GetInt32());
            }

            // Approve all segments for Copy A as moderator.
            var approveRelease = await SendSignedAsync(raw, hub, modKey, $"/api/v1/releases/{refFp}/status",
                new { status = "approved", reason = "live cross-language test" });
            output.WriteLine($"approve release -> {(int)approveRelease.Status} {approveRelease.Body}");
            Assert.Equal(HttpStatusCode.OK, approveRelease.Status);

            // Helper to build a real MarkingController wired directly to the live Go Hub.
            var clock = new MutableClock(DateTimeOffset.UtcNow);
            var sharedCatalog = new HubCatalog(clock, TimeSpan.FromMinutes(15));
            var tap = new Tap();
            MarkingController MakeController(LiveMovie movie) => new(
                FakeAuth.Person(reviewer),
                httpClientFactory: new FakeHttpClientFactory(tap),
                signingKeys: userKeys)
            {
                ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
                ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = hub },
                FeedbackAccessOverride = (_, user) =>
                {
                    var gov = new Governance("gov:1", [new Member(HouseholdMarking.UserRef(user), [Roles.Reviewer])], [], new ApprovalSettings(true, 365));
                    return (movie, gov);
                },
                HubCatalogOverride = sharedCatalog,
                ClockOverride = () => DateTimeOffset.UtcNow,
                NonceOverride = HubRequestSigning.NewNonce,
            };

            // 2. Opt-in signed title linking via real MarkingController.PublishTitle (201 submitted, then 200 deduplicated).
            var refCtrl = MakeController(refMovie);
            var pub1 = await Results.Run(await refCtrl.PublishTitle(refMovie.Id.ToString("N")), refCtrl.HttpContext);
            output.WriteLine($"publish-title #1 -> {pub1.Status} {pub1.Body}");
            Assert.Equal(200, pub1.Status);
            using (var doc = JsonDocument.Parse(pub1.Body))
            {
                Assert.Equal(2, doc.RootElement.GetProperty("submitted").GetInt32());
                Assert.Equal(0, doc.RootElement.GetProperty("deduplicated").GetInt32());
            }

            var pub2 = await Results.Run(await refCtrl.PublishTitle(refMovie.Id.ToString("N")), refCtrl.HttpContext);
            output.WriteLine($"publish-title #2 -> {pub2.Status} {pub2.Body}");
            Assert.Equal(200, pub2.Status);
            using (var doc = JsonDocument.Parse(pub2.Body))
            {
                Assert.Equal(0, doc.RootElement.GetProperty("submitted").GetInt32());
                Assert.Equal(2, doc.RootElement.GetProperty("deduplicated").GetInt32());
            }

            // Approve both pending title links as moderator.
            using (var titleDump = await raw.GetAsync($"{hub}/api/v1/releases/title/dump?publishedOnly=false"))
            {
                Assert.Equal(HttpStatusCode.OK, titleDump.StatusCode);
                using var doc = JsonDocument.Parse(await titleDump.Content.ReadAsStringAsync());
                int approvedLinks = 0;
                foreach (var row in doc.RootElement.GetProperty("releaseTitles").EnumerateArray())
                {
                    if (row.GetProperty("fingerprint").GetString() != refFp) continue;
                    var linkId = row.GetProperty("id").GetString()!;
                    var approveTitle = await SendSignedAsync(raw, hub, modKey, $"/api/v1/releases/title/{linkId}/status",
                        new { status = "approved", reason = "live cross-language test" });
                    Assert.Equal(HttpStatusCode.OK, approveTitle.Status);
                    approvedLinks++;
                }
                Assert.Equal(2, approvedLinks);
            }

            // 3. Private local catalog discovery on Copy B (200 OK with ETag + zero submitterId, then 304 Not Modified!).
            int sentBeforeCat = tap.Sent.Count;
            var localCtrl = MakeController(localMovie);
            var candRes = await Results.Run(await localCtrl.HubCandidates(localMovie.Id.ToString("N")), localCtrl.HttpContext);
            output.WriteLine($"hub-candidates -> {candRes.Status} {candRes.Body}");
            Assert.Equal(200, candRes.Status);
            using (var doc = JsonDocument.Parse(candRes.Body))
            {
                Assert.True(doc.RootElement.GetProperty("catalogSupported").GetBoolean());
                var cands = doc.RootElement.GetProperty("candidates");
                Assert.Equal(1, cands.GetArrayLength());
                Assert.Equal(refFp, cands[0].GetProperty("fingerprint").GetString());
                Assert.Equal(12, cands[0].GetProperty("segmentCount").GetInt32());
                Assert.Equal(refDurationMs - localDurationMs, cands[0].GetProperty("durationDeltaMs").GetInt64());
            }

            // Verify zero title-specific query params were sent and catalog JSON omits contributor keys.
            var catReq = tap.Sent[sentBeforeCat];
            Assert.Equal("/api/v1/catalog", catReq.Uri.AbsolutePath);
            Assert.Equal(string.Empty, catReq.Uri.Query);
            Assert.Equal(HttpStatusCode.OK, tap.Statuses[sentBeforeCat]);
            using (var rawCatResp = await raw.GetAsync($"{hub}/api/v1/catalog"))
            {
                var rawCatText = await rawCatResp.Content.ReadAsStringAsync();
                Assert.DoesNotContain("submitterId", rawCatText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(reviewerKey.KeyId, rawCatText, StringComparison.OrdinalIgnoreCase);
                Assert.NotNull(rawCatResp.Headers.ETag);
            }

            // Advance clock past refresh window -> HubCatalog sends If-None-Match and real Go Hub returns 304 Not Modified!
            clock.UtcNow += TimeSpan.FromMinutes(20);
            int sentBeforeRevalidate = tap.Sent.Count;
            var candRes2 = await Results.Run(await localCtrl.HubCandidates(localMovie.Id.ToString("N")), localCtrl.HttpContext);
            Assert.Equal(200, candRes2.Status);
            Assert.Equal("/api/v1/catalog", tap.Sent[sentBeforeRevalidate].Uri.AbsolutePath);
            Assert.False(string.IsNullOrEmpty(tap.Sent[sentBeforeRevalidate].Header("If-None-Match")));
            Assert.Equal(HttpStatusCode.NotModified, tap.Statuses[sentBeforeRevalidate]);

            // 4. Zero-second-SRT auto-align on Copy B -> midpoint padding cancels +/-150ms -> PAL 959041 + 1200ms -> signed POST /api/v1/calibrations/v2!
            localCtrl.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { targetFingerprint = refFp, streamIndex = 2 }));
            var autoRes = await Results.Run(await localCtrl.HubAlignAuto(localMovie.Id.ToString("N")), localCtrl.HttpContext);
            output.WriteLine($"hub-align-auto -> {autoRes.Status} {autoRes.Body}");
            Assert.Equal(200, autoRes.Status);
            long alignedOffset;
            using (var doc = JsonDocument.Parse(autoRes.Body))
            {
                var root = doc.RootElement;
                Assert.True(root.GetProperty("matched").GetBoolean());
                Assert.Equal(palScalePpm, root.GetProperty("scalePpm").GetInt32());
                alignedOffset = root.GetProperty("offsetMs").GetInt64();
                Assert.InRange(alignedOffset, palOffsetMs - 25, palOffsetMs + 25);
                Assert.Equal("v2", root.GetProperty("protocol").GetString());
                Assert.Equal(11, root.GetProperty("mappedSegmentCount").GetInt32()); // 10 profanity + 1 inside violence
                Assert.Equal(1, root.GetProperty("withheldSegmentCount").GetInt32()); // late violence withheld!
            }

            localCtrl.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { targetFingerprint = refFp, offsetMs = alignedOffset }));
            var calRes = await Results.Run(await localCtrl.HubCalibrate(localMovie.Id.ToString("N")), localCtrl.HttpContext);
            output.WriteLine($"hub-calibrate (v2) -> {calRes.Status} {calRes.Body}");
            Assert.Equal((200, "{\"hubStatus\":201}"), (calRes.Status, calRes.Body));

            // Approve the pending v2 calibration as moderator.
            string calV2Id;
            using (var pendingV2 = await raw.GetAsync($"{hub}/api/v1/calibrations/v2?fp={Uri.EscapeDataString(localFp)}&includePending=true"))
            {
                Assert.Equal(HttpStatusCode.OK, pendingV2.StatusCode);
                using var doc = JsonDocument.Parse(await pendingV2.Content.ReadAsStringAsync());
                calV2Id = doc.RootElement.GetProperty("calibrations")[0].GetProperty("id").GetString()!;
            }
            var approveV2 = await SendSignedAsync(raw, hub, modKey, $"/api/v1/calibrations/v2/{calV2Id}/status",
                new { status = "approved", reason = "live cross-language test" });
            output.WriteLine($"approve cal v2 -> {(int)approveV2.Status} {approveV2.Body}");
            Assert.Equal(HttpStatusCode.OK, approveV2.Status);

            // 5. Real CleanyfinSegmentProvider playback on Copy B against the live Go Hub!
            var (library, libState) = FakeLibrary.Create();
            libState.Items[localMovie.Id] = localMovie;
            var playbackTap = new Tap();
            var provider = new CleanyfinSegmentProvider(
                new FakeHttpClientFactory(playbackTap),
                library,
                NullLogger<CleanyfinSegmentProvider>.Instance,
                () => new PluginConfiguration { ApiBaseUrl = hub, UseCalibratedHubSegments = true });

            var emitted = await provider.GetMediaSegments(new MediaSegmentGenerationRequest { ItemId = localMovie.Id, ExistingSegments = [] }, CancellationToken.None);
            output.WriteLine($"playback emitted {emitted.Count} segment(s) via {playbackTap.Sent.Count} HTTP request(s)");
            foreach (var r in playbackTap.Sent)
            {
                Assert.DoesNotContain(localFp, r.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(refFp, r.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);
            }
            // Only the inside violence skip maps; all 10 profanity mutes are non-skip and the late 6900s skip is withheld!
            var onlySkip = Assert.Single(emitted);
            long expectedStart = TimelineMap.FloorMap(insideSkipStart, palScalePpm, alignedOffset);
            long expectedEnd = TimelineMap.CeilMap(insideSkipEnd, palScalePpm, alignedOffset);
            Assert.Equal(expectedStart * TimeSpan.TicksPerMillisecond, onlySkip.StartTicks);
            Assert.Equal(expectedEnd * TimeSpan.TicksPerMillisecond, onlySkip.EndTicks);

            // 6. Real takedown on Copy A scrubs catalog + v2 calibration and blocks title resubmission with 451!
            string preTakedownEtag;
            using (var preCat = await raw.GetAsync($"{hub}/api/v1/catalog"))
            {
                preTakedownEtag = preCat.Headers.ETag!.Tag;
            }
            var takedown = await SendSignedAsync(raw, hub, modKey, "/api/v1/takedowns",
                new { fingerprint = refFp, caseRef = "LIVE-TEST-1", reason = "cross-language takedown verification" });
            output.WriteLine($"takedown -> {(int)takedown.Status} {takedown.Body}");
            Assert.Equal(HttpStatusCode.OK, takedown.Status);

            using (var postCatReq = new HttpRequestMessage(HttpMethod.Get, $"{hub}/api/v1/catalog"))
            {
                postCatReq.Headers.TryAddWithoutValidation("If-None-Match", preTakedownEtag);
                using var postCat = await raw.SendAsync(postCatReq);
                Assert.Equal(HttpStatusCode.OK, postCat.StatusCode);
                var body = await postCat.Content.ReadAsStringAsync();
                Assert.DoesNotContain(refFp, body, StringComparison.Ordinal);
            }

            string localPrefix = CleanyfinSegmentProvider.HashFingerprint(localFp)[..5];
            using (var postV2 = await raw.GetAsync($"{hub}/api/v1/calibrations/v2/hash/{localPrefix}"))
            {
                Assert.Equal(HttpStatusCode.OK, postV2.StatusCode);
                Assert.DoesNotContain(calV2Id, await postV2.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            var blockedResub = await Results.Run(await refCtrl.PublishTitle(refMovie.Id.ToString("N")), refCtrl.HttpContext);
            output.WriteLine($"resubmit title after takedown -> {blockedResub.Status} {blockedResub.Body}");
            Assert.Equal(451, blockedResub.Status);
            Assert.Contains("TakedownBlocked", blockedResub.Body, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var f in tempFiles)
            {
                try { File.Delete(f); }
                catch { /* best effort */ }
            }
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendSignedAsync(
        HttpClient client, string hubBase, HubSigningKey key, string path, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, SegmentsController.HubJson);
        using var req = new HttpRequestMessage(HttpMethod.Post, hubBase + path) { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        HubRequestSigning.Sign(req, key, path, bytes, DateTimeOffset.UtcNow, HubRequestSigning.NewNonce());
        using var resp = await client.SendAsync(req);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private static async Task<(HttpStatusCode Status, string Body)> Resend(HttpClient client, SentRequest sent, byte[] body)
    {
        using var message = new HttpRequestMessage(sent.Method, sent.Uri) { Content = new ByteArrayContent(body) };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        foreach (var (name, value) in sent.Headers)
        {
            message.Headers.TryAddWithoutValidation(name, value);
        }

        using var resp = await client.SendAsync(message);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }
}
