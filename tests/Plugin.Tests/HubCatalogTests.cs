using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Cleanyfin.Marking;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Signing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.AspNetCore.Mvc;

namespace PluginTests;

[Trait("Category", "Plugin")]
public sealed class HubCatalogTests : IDisposable
{
    private const string PrimaryHub = "https://primary.example.com/hub";
    private const string MirrorHub = "https://mirror.example.org";
    private const long LocalRuntimeMs = 8_340_000;
    private const string OtherFpA = "osh:1111111111111111";
    private const string OtherFpB = "osh:2222222222222222";
    private const string OtherFpC = "osh:3333333333333333";
    private const string UnrelatedFp = "osh:9999999999999999";

    private readonly User _reviewer = Results.NewUser("reviewer");
    private readonly HubSigningKeys _keys = HubSigningKeys.FromSecret(Convert.FromHexString(SigningTests.Golden.Seed));
    private readonly List<string> _tempFiles = [];

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await SentRequest.Capture(request, cancellationToken));
            return await fn(request, cancellationToken);
        }
    }

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Ignore temp cleanup failure in tests.
            }
        }
    }

    private string NewTempMediaFile(byte seed)
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        File.WriteAllBytes(path, [seed, 2, 3, 4, 5, 6, 7, 8]);
        return path;
    }

    private static string SampleCatalogJson(params object[] releases) => JsonSerializer.Serialize(new
    {
        generatedAtUnix = 1700000000L,
        count = releases.Length,
        releases,
    });

    private static object CatalogEntry(
        string fingerprint,
        long durationMs,
        int segmentCount,
        Dictionary<string, int> categories,
        params (string Scheme, string Id)[] externalIds) => new
        {
            fingerprint,
            durationMs,
            segmentCount,
            categories,
            externalIds = externalIds.Select(e => new { scheme = e.Scheme, id = e.Id }).ToArray(),
        };

    [Fact]
    public async Task ETagCachingAnd304NotModifiedAvoidExtraFetchesAndCoalesceConcurrentCallers()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_765_000_000));
        var catalog = new HubCatalog(clock, TimeSpan.FromMinutes(15));
        int fetchCount = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new AsyncHandler(async (req, _) =>
        {
            int n = Interlocked.Increment(ref fetchCount);
            if (n == 1)
            {
                await gate.Task;
                var resp = RecordingHandler.Reply(HttpStatusCode.OK, SampleCatalogJson(
                    CatalogEntry(OtherFpA, 8_335_000, 38, new() { ["profanity"] = 32, ["violence"] = 6 }, ("tmdb_movie", "550"))));
                resp.Headers.ETag = new EntityTagHeaderValue("\"catalog-v1\"");
                return resp;
            }

            if (req.Headers.TryGetValues("If-None-Match", out var inm) && inm.Contains("\"catalog-v1\""))
            {
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }

            var updated = RecordingHandler.Reply(HttpStatusCode.OK, SampleCatalogJson(
                CatalogEntry(OtherFpA, 8_335_000, 40, new() { ["profanity"] = 40 }, ("tmdb_movie", "550"))));
            updated.Headers.ETag = new EntityTagHeaderValue("\"catalog-v2\"");
            return updated;
        });

        using var client = new HttpClient(handler);
        string[] bases = [PrimaryHub];

        // Concurrent initial callers coalesce into one single GET /api/v1/catalog.
        var t1 = catalog.GetAsync(client, bases, CancellationToken.None);
        var t2 = catalog.GetAsync(client, bases, CancellationToken.None);
        gate.SetResult();
        var s1 = await t1;
        var s2 = await t2;

        Assert.Equal(1, fetchCount);
        Assert.True(s1.Supported);
        Assert.Equal("\"catalog-v1\"", s1.ETag);
        Assert.Single(s1.Releases);
        Assert.Equal(s1.FetchedAt, s2.FetchedAt);
        Assert.Equal($"{PrimaryHub}/api/v1/catalog", handler.Requests[0].Uri.AbsoluteUri);
        Assert.DoesNotContain("If-None-Match", handler.Requests[0].Headers.Keys);

        // Within 15-minute window: zero network requests.
        clock.UtcNow += TimeSpan.FromMinutes(10);
        var cached = await catalog.GetAsync(client, bases, CancellationToken.None);
        Assert.Equal(1, fetchCount);
        Assert.Single(cached.Releases);

        // Past 15-minute window: revalidates with If-None-Match, gets 304, preserves entries, refreshes FetchedAt.
        clock.UtcNow += TimeSpan.FromMinutes(6);
        var revalidated = await catalog.GetAsync(client, bases, CancellationToken.None);
        Assert.Equal(2, fetchCount);
        Assert.Equal("\"catalog-v1\"", handler.Requests[1].Header("If-None-Match"));
        Assert.True(revalidated.Supported);
        Assert.Single(revalidated.Releases);
        Assert.Equal(OtherFpA, revalidated.Releases[0].Fingerprint);
        Assert.Equal(clock.UtcNow, revalidated.FetchedAt);

        // Immediately after 304 refresh: cached again for another 15 minutes.
        clock.UtcNow += TimeSpan.FromMinutes(5);
        _ = await catalog.GetAsync(client, bases, CancellationToken.None);
        Assert.Equal(2, fetchCount);

        // Explicit forceRefresh bypasses interval and sends If-None-Match immediately.
        _ = await catalog.GetAsync(client, bases, CancellationToken.None, forceRefresh: true);
        Assert.Equal(3, fetchCount);
        Assert.Equal("\"catalog-v1\"", handler.Requests[2].Header("If-None-Match"));
    }

    [Fact]
    public async Task LocalMatchingMakesZeroPerTitleQueriesAndFailsOverAcrossErrorsTimeout5xxAndInvalidJson()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_765_000_000));
        var catalog = new HubCatalog(clock) { PerMirrorTimeout = TimeSpan.FromMilliseconds(80) };

        var handler = new AsyncHandler(async (req, ct) =>
        {
            var host = req.RequestUri!.Host;
            if (host == "down.test")
                throw new HttpRequestException("connection refused");
            if (host == "slow.test")
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            if (host == "err503.test")
                return RecordingHandler.Reply(HttpStatusCode.ServiceUnavailable, """{"error":"restarting"}""");
            if (host == "corrupt.test")
                return RecordingHandler.Reply(HttpStatusCode.OK, """{"notCatalog":true}""");

            return RecordingHandler.Reply(HttpStatusCode.OK, SampleCatalogJson(
                CatalogEntry(OtherFpA, 8_335_000, 38, new() { ["language"] = 32, ["violence"] = 6 }, ("tmdb_movie", "550"), ("imdb", "tt0137523")),
                CatalogEntry(OtherFpB, 7_200_000, 12, new() { ["profanity"] = 12 }, ("tmdb_movie", "603"))));
        });

        using var client = new HttpClient(handler);
        string[] mirrors =
        [
            "https://down.test",
            "https://slow.test",
            "https://err503.test",
            "https://corrupt.test",
            "https://healthy.test",
        ];

        var snap = await catalog.GetAsync(client, mirrors, CancellationToken.None);
        Assert.True(snap.Supported);
        Assert.Equal(["down.test", "slow.test", "err503.test", "corrupt.test", "healthy.test"],
            handler.Requests.Select(r => r.Uri.Host).ToArray());
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("/api/v1/catalog", r.Uri.AbsolutePath);
            Assert.Empty(r.Uri.Query);
        });

        // Match multiple distinct movies locally: zero additional HTTP requests ever leave Jellyfin.
        var matchMovie1 = HubCatalog.MatchCandidates(snap, [new("tmdb_movie", "550")], "osh:aaaaaaaaaaaaaaaa", LocalRuntimeMs);
        var matchMovie2 = HubCatalog.MatchCandidates(snap, [new("tmdb_movie", "603")], "osh:bbbbbbbbbbbbbbbb", 7_200_000);
        var matchMovie3 = HubCatalog.MatchCandidates(snap, [new("imdb", "tt0137523")], "osh:cccccccccccccccc", LocalRuntimeMs);

        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal(OtherFpA, Assert.Single(matchMovie1).Fingerprint);
        Assert.Equal(OtherFpB, Assert.Single(matchMovie2).Fingerprint);
        Assert.Equal(OtherFpA, Assert.Single(matchMovie3).Fingerprint);
    }

    [Fact]
    public async Task OlderHubReturning404StopsCleanlyWithoutFailover()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_765_000_000));
        var catalog = new HubCatalog(clock);
        var handler = new AsyncHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "old.test")
                return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.NotFound, """{"error":"not found"}"""));
            return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.OK, SampleCatalogJson()));
        });

        using var client = new HttpClient(handler);
        var snap = await catalog.GetAsync(client, ["https://old.test", "https://mirror.test"], CancellationToken.None);

        Assert.False(snap.Supported);
        Assert.Empty(snap.Releases);
        var only = Assert.Single(handler.Requests);
        Assert.Equal("old.test", only.Uri.Host);
    }

    [Fact]
    public async Task OversizedCatalogResponseFailsOverToNextMirror()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_765_000_000));
        var catalog = new HubCatalog(clock);
        var handler = new AsyncHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "huge.test")
            {
                var oversized = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[HubCatalog.MaxCatalogBytes + 1]),
                };
                return Task.FromResult(oversized);
            }

            return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.OK, SampleCatalogJson(
                CatalogEntry(OtherFpA, LocalRuntimeMs, 15, new() { ["profanity"] = 15 }, ("tmdb_movie", "550")))));
        });

        using var client = new HttpClient(handler);
        var snap = await catalog.GetAsync(client, ["https://huge.test", "https://healthy.test"], CancellationToken.None);

        Assert.True(snap.Supported);
        Assert.Single(snap.Releases);
        Assert.Equal(["huge.test", "healthy.test"], handler.Requests.Select(r => r.Uri.Host).ToArray());
    }

    [Fact]
    public void ExtractExternalIdsEnforcesMovieOnlyTmdbGuardAndNormalizesImdb()
    {
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            ProviderIds = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tmdb"] = " 550 ",
                ["IMDB"] = " TT0137523 ",
            },
        };
        var movieIds = HubCatalog.ExtractExternalIds(movie);
        Assert.Equal([new CatalogExternalId("tmdb_movie", "550"), new CatalogExternalId("imdb", "tt0137523")], movieIds);

        // Critical guard: TV Episode TMDB ID must NEVER map to tmdb_movie, while globally unique IMDb tt ID maps cleanly.
        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            ProviderIds = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Tmdb"] = "550",
                ["Imdb"] = "TT0959621",
            },
        };
        var episodeIds = HubCatalog.ExtractExternalIds(episode);
        var onlyEpisodeId = Assert.Single(episodeIds);
        Assert.Equal(new CatalogExternalId("imdb", "tt0959621"), onlyEpisodeId);

        // Reject malformed IDs defensively.
        var badMovie = new Movie
        {
            Id = Guid.NewGuid(),
            ProviderIds = new Dictionary<string, string>
            {
                ["Tmdb"] = "0550",
                ["Imdb"] = "nm0000123",
            },
        };
        Assert.Empty(HubCatalog.ExtractExternalIds(badMovie));
    }

    [Fact]
    public void MatchCandidatesExcludesCurrentFingerprintFiltersMalformedEntriesAndSortsByClosestRuntime()
    {
        const string currentFp = "osh:0123456789abcdef";
        var snap = new CatalogSnapshot(
            Supported: true,
            GeneratedAtUnix: 1700000000,
            ETag: "\"v1\"",
            FetchedAt: DateTimeOffset.UtcNow,
            Releases:
            [
                // Own fingerprint: must be excluded.
                new(currentFp, LocalRuntimeMs, 99, new Dictionary<string, int> { ["profanity"] = 99 }, [new("tmdb_movie", "550")]),
                // Invalid jf: fingerprint: must be dropped defensively.
                new("jf:00000000000000000000000000000001", LocalRuntimeMs, 50, new Dictionary<string, int> { ["profanity"] = 50 }, [new("tmdb_movie", "550")]),
                // Zero segment count / invalid duration: must be dropped defensively.
                new("osh:4444444444444444", LocalRuntimeMs, 0, new Dictionary<string, int>(), [new("tmdb_movie", "550")]),
                new("osh:5555555555555555", 0, 10, new Dictionary<string, int> { ["profanity"] = 10 }, [new("tmdb_movie", "550")]),
                // Farther runtime (+12s), high segment count.
                new(OtherFpC, LocalRuntimeMs + 12_000, 60, new Dictionary<string, int> { ["profanity"] = 60 }, [new("tmdb_movie", "550")]),
                // Tied closest runtime (-5s), fewer segments.
                new(OtherFpB, LocalRuntimeMs - 5_000, 20, new Dictionary<string, int> { ["profanity"] = 20, ["bad key!"] = 5, ["violence"] = 0 }, [new("imdb", "tt0137523")]),
                // Tied closest runtime (+5s), more segments -> wins tie over OtherFpB.
                new(OtherFpA, LocalRuntimeMs + 5_000, 45, new Dictionary<string, int> { ["profanity"] = 42, ["violence"] = 3 }, [new("tmdb_movie", "550")]),
                // Unrelated movie -> excluded.
                new(UnrelatedFp, LocalRuntimeMs, 80, new Dictionary<string, int> { ["profanity"] = 80 }, [new("tmdb_movie", "999")]),
            ]);

        var matches = HubCatalog.MatchCandidates(
            snap,
            [new("tmdb_movie", "550"), new("imdb", "tt0137523")],
            currentFp,
            LocalRuntimeMs);

        Assert.Equal([OtherFpA, OtherFpB, OtherFpC], matches.Select(m => m.Fingerprint).ToArray());
        Assert.Equal(+5_000L, matches[0].DurationDeltaMs);
        Assert.Equal(-5_000L, matches[1].DurationDeltaMs);
        Assert.Equal(+12_000L, matches[2].DurationDeltaMs);
        // Invalid category keys and zero counts sanitized out.
        Assert.Equal(["profanity"], matches[1].Categories.Keys.ToArray());
    }

    private MarkingController CreateController(
        Video? video,
        HttpMessageHandler handler,
        string apiBaseUrl,
        string role = Roles.Reviewer,
        bool apiKey = false,
        HubCatalog? catalog = null,
        Func<string>? nonce = null)
    {
        var auth = apiKey ? FakeAuth.ApiKey() : FakeAuth.Person(_reviewer);
        return new MarkingController(auth, httpClientFactory: new FakeHttpClientFactory(handler), signingKeys: _keys)
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
            ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = apiBaseUrl },
            FeedbackAccessOverride = (_, user) =>
            {
                var gov = new Governance("gov:1", [new Member(HouseholdMarking.UserRef(user), [role])], [], new ApprovalSettings(true, 365));
                return (video, gov);
            },
            HubCatalogOverride = catalog ?? new HubCatalog(new MutableTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_765_000_000))),
            ClockOverride = () => DateTimeOffset.FromUnixTimeSeconds(1_765_000_000),
            NonceOverride = nonce ?? (() => SigningTests.Golden.Nonce),
        };
    }

    [Fact]
    public async Task HubCandidatesReturnsLocalMatchesHandlesMissingIdsUnconfiguredHub404AndMarkerRole()
    {
        var mediaPath = NewTempMediaFile(42);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Private Movie Title",
            Path = mediaPath,
            RunTimeTicks = LocalRuntimeMs * TimeSpan.TicksPerMillisecond,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "550", ["Imdb"] = "tt0137523" },
        };
        var currentFp = Moviehash.Fingerprint(movie.Path, movie.Id);

        var handler = new AsyncHandler((req, _) =>
        {
            Assert.Equal("/hub/api/v1/catalog", req.RequestUri!.AbsolutePath);
            return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.OK, SampleCatalogJson(
                CatalogEntry(currentFp, LocalRuntimeMs, 10, new() { ["profanity"] = 10 }, ("tmdb_movie", "550")),
                CatalogEntry(OtherFpA, LocalRuntimeMs - 5_000, 38, new() { ["profanity"] = 32, ["violence"] = 6 }, ("tmdb_movie", "550")))));
        });

        // 1) Reviewer with matching candidates.
        var sharedCatalog = new HubCatalog(new MutableTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_765_000_000)));
        var controller = CreateController(movie, handler, $"{PrimaryHub}, {MirrorHub}", Roles.Reviewer, catalog: sharedCatalog);
        var res = await Results.Run(await controller.HubCandidates(movie.Id.ToString("N")), controller.HttpContext);
        Assert.Equal(200, res.Status);
        using (var doc = JsonDocument.Parse(res.Body))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("catalogSupported").GetBoolean());
            Assert.Equal(currentFp, root.GetProperty("fingerprint").GetString());
            Assert.True(root.GetProperty("canPublishTitle").GetBoolean());
            Assert.Equal(2, root.GetProperty("localExternalIds").GetArrayLength());
            var cand = Assert.Single(root.GetProperty("candidates").EnumerateArray());
            Assert.Equal(OtherFpA, cand.GetProperty("fingerprint").GetString());
            Assert.Equal(-5_000L, cand.GetProperty("durationDeltaMs").GetInt64());
            Assert.Equal(38, cand.GetProperty("segmentCount").GetInt32());
            Assert.Equal(32, cand.GetProperty("categories").GetProperty("profanity").GetInt32());
            Assert.Equal(6, cand.GetProperty("categories").GetProperty("violence").GetInt32());
        }
        Assert.Single(handler.Requests);
        Assert.DoesNotContain("Private", handler.Requests[0].Uri.OriginalString, StringComparison.OrdinalIgnoreCase);

        // 2) Marker role (MayMark without MayReview) can discover candidates, but canPublishTitle is false.
        var markerController = CreateController(movie, handler, $"{PrimaryHub}, {MirrorHub}", Roles.Marker, catalog: sharedCatalog);
        var markerRes = await Results.Run(await markerController.HubCandidates(movie.Id.ToString("N")), markerController.HttpContext);
        Assert.Equal(200, markerRes.Status);
        using (var doc = JsonDocument.Parse(markerRes.Body))
        {
            Assert.False(doc.RootElement.GetProperty("canPublishTitle").GetBoolean());
            Assert.Single(doc.RootElement.GetProperty("candidates").EnumerateArray());
        }
        Assert.Single(handler.Requests); // Served from local cache.

        // 3) Movie missing provider IDs -> empty candidates, canPublishTitle false.
        var noIdMovie = new Movie { Id = Guid.NewGuid(), Name = "Home Video", Path = mediaPath, RunTimeTicks = LocalRuntimeMs * TimeSpan.TicksPerMillisecond };
        var noIdController = CreateController(noIdMovie, handler, $"{PrimaryHub}, {MirrorHub}", Roles.Reviewer, catalog: sharedCatalog);
        var noIdRes = await Results.Run(await noIdController.HubCandidates(noIdMovie.Id.ToString("N")), noIdController.HttpContext);
        Assert.Equal(200, noIdRes.Status);
        using (var doc = JsonDocument.Parse(noIdRes.Body))
        {
            Assert.True(doc.RootElement.GetProperty("catalogSupported").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("canPublishTitle").GetBoolean());
            Assert.Empty(doc.RootElement.GetProperty("localExternalIds").EnumerateArray());
            Assert.Empty(doc.RootElement.GetProperty("candidates").EnumerateArray());
        }

        // 4) Unconfigured Hub -> 409 HubNotConfigured with zero HTTP calls.
        var unconfHandler = new AsyncHandler((_, _) => throw new InvalidOperationException("should not call hub"));
        var unconfController = CreateController(movie, unconfHandler, "");
        var unconfRes = await Results.Run(await unconfController.HubCandidates(movie.Id.ToString("N")), unconfController.HttpContext);
        Assert.Equal(409, unconfRes.Status);
        Assert.Contains("HubNotConfigured", unconfRes.Body);
        Assert.Empty(unconfHandler.Requests);

        // 5) Older Hub returning 404 -> 200 OK with catalogSupported: false.
        var oldHandler = new AsyncHandler((_, _) => Task.FromResult(RecordingHandler.Reply(HttpStatusCode.NotFound, "{}")));
        var oldController = CreateController(movie, oldHandler, PrimaryHub);
        var oldRes = await Results.Run(await oldController.HubCandidates(movie.Id.ToString("N")), oldController.HttpContext);
        Assert.Equal(200, oldRes.Status);
        using (var doc = JsonDocument.Parse(oldRes.Body))
        {
            Assert.False(doc.RootElement.GetProperty("catalogSupported").GetBoolean());
            Assert.Empty(doc.RootElement.GetProperty("candidates").EnumerateArray());
        }
    }

    [Fact]
    public async Task PublishTitleEnforcesRoleAndMetadataGuardsAndSignsExactWirePayloadToPrimaryOnly()
    {
        var mediaPath = NewTempMediaFile(99);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Private Movie Title",
            Path = mediaPath,
            RunTimeTicks = LocalRuntimeMs * TimeSpan.TicksPerMillisecond,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "550", ["Imdb"] = "TT0137523" },
        };
        var expectedFp = Moviehash.Fingerprint(movie.Path, movie.Id);
        Assert.StartsWith("osh:", expectedFp);

        // Guard 1: Marker (not Reviewer) refused 403 NotPermitted before any HTTP call.
        var noCallHandler = new AsyncHandler((_, _) => throw new InvalidOperationException("should not hit wire"));
        var markerCtrl = CreateController(movie, noCallHandler, $"{PrimaryHub}, {MirrorHub}", Roles.Marker);
        var markerRes = await Results.Run(await markerCtrl.PublishTitle(movie.Id.ToString("N")), markerCtrl.HttpContext);
        Assert.Equal(403, markerRes.Status);
        Assert.Contains("NotPermitted", markerRes.Body);

        // Guard 2: API key refused 403 NotAPerson.
        var apiKeyCtrl = CreateController(movie, noCallHandler, PrimaryHub, apiKey: true);
        var apiKeyRes = await Results.Run(await apiKeyCtrl.PublishTitle(movie.Id.ToString("N")), apiKeyCtrl.HttpContext);
        Assert.Equal(403, apiKeyRes.Status);
        Assert.Contains("NotAPerson", apiKeyRes.Body);

        // Guard 3: jf: fingerprint (missing/unreadable file) refused 409 MoviehashUnavailable.
        var jfMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Path = Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N") + ".mkv"),
            RunTimeTicks = LocalRuntimeMs * TimeSpan.TicksPerMillisecond,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "550" },
        };
        var jfCtrl = CreateController(jfMovie, noCallHandler, PrimaryHub);
        var jfRes = await Results.Run(await jfCtrl.PublishTitle(jfMovie.Id.ToString("N")), jfCtrl.HttpContext);
        Assert.Equal(409, jfRes.Status);
        Assert.Contains("MoviehashUnavailable", jfRes.Body);

        // Guard 4: Missing provider IDs refused 409 MissingExternalId.
        var noIdsMovie = new Movie { Id = Guid.NewGuid(), Path = mediaPath, RunTimeTicks = LocalRuntimeMs * TimeSpan.TicksPerMillisecond };
        var noIdsCtrl = CreateController(noIdsMovie, noCallHandler, PrimaryHub);
        var noIdsRes = await Results.Run(await noIdsCtrl.PublishTitle(noIdsMovie.Id.ToString("N")), noIdsCtrl.HttpContext);
        Assert.Equal(409, noIdsRes.Status);
        Assert.Contains("MissingExternalId", noIdsRes.Body);

        // Guard 5: Unknown runtime refused 409 UnknownDuration.
        var noRuntimeMovie = new Movie { Id = Guid.NewGuid(), Path = mediaPath, RunTimeTicks = null, ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "550" } };
        var noRuntimeCtrl = CreateController(noRuntimeMovie, noCallHandler, PrimaryHub);
        var noRuntimeRes = await Results.Run(await noRuntimeCtrl.PublishTitle(noRuntimeMovie.Id.ToString("N")), noRuntimeCtrl.HttpContext);
        Assert.Equal(409, noRuntimeRes.Status);
        Assert.Contains("UnknownDuration", noRuntimeRes.Body);
        Assert.Empty(noCallHandler.Requests);

        // Happy path: submits both tmdb_movie (201 Created -> submitted) and imdb (200 OK -> deduplicated)
        // ONLY to PrimaryHub, never MirrorHub, with valid Ed25519 signatures and exact JSON fields.
        int reqIdx = 0;
        var okHandler = new AsyncHandler((req, _) =>
        {
            int n = ++reqIdx;
            var status = n == 1 ? HttpStatusCode.Created : HttpStatusCode.OK;
            return Task.FromResult(RecordingHandler.Reply(status, """{"status":"ok"}"""));
        });
        int nonceCounter = 0;
        var okCtrl = CreateController(movie, okHandler, $"{PrimaryHub}, {MirrorHub}", Roles.Reviewer,
            nonce: () => $"nonce0000000000000000{++nonceCounter}");
        var okRes = await Results.Run(await okCtrl.PublishTitle(movie.Id.ToString("N")), okCtrl.HttpContext);
        Assert.Equal(200, okRes.Status);

        using (var doc = JsonDocument.Parse(okRes.Body))
        {
            var root = doc.RootElement;
            Assert.Equal(expectedFp, root.GetProperty("fingerprint").GetString());
            Assert.Equal(1, root.GetProperty("submitted").GetInt32());
            Assert.Equal(1, root.GetProperty("deduplicated").GetInt32());
            var links = root.GetProperty("links");
            Assert.Equal(2, links.GetArrayLength());
            Assert.Equal(("tmdb_movie", "550", "submitted"), (links[0].GetProperty("scheme").GetString(), links[0].GetProperty("id").GetString(), links[0].GetProperty("status").GetString()));
            Assert.Equal(("imdb", "tt0137523", "deduplicated"), (links[1].GetProperty("scheme").GetString(), links[1].GetProperty("id").GetString(), links[1].GetProperty("status").GetString()));
        }

        Assert.Equal(2, okHandler.Requests.Count);
        var key = _keys.For(_reviewer.Id);
        for (int i = 0; i < 2; i++)
        {
            var sent = okHandler.Requests[i];
            Assert.Equal(HttpMethod.Post, sent.Method);
            Assert.Equal($"{PrimaryHub}/api/v1/releases/title", sent.Uri.AbsoluteUri);
            Assert.Equal(key.PublicKeyBase64, sent.Header(HubRequestSigning.HeaderKey));
            Assert.Equal(SigningTests.Golden.Timestamp, sent.Header(HubRequestSigning.HeaderTimestamp));
            var sentNonce = sent.Header(HubRequestSigning.HeaderNonce);
            var msg = HubRequestSigning.CanonicalMessage("POST", "/api/v1/releases/title", SigningTests.Golden.Timestamp, sentNonce, sent.Bytes);
            Assert.Equal(Convert.ToBase64String(Ed25519.Sign(key.Seed, msg)), sent.Header(HubRequestSigning.HeaderSignature));

            using var bodyDoc = JsonDocument.Parse(sent.Body);
            var fields = bodyDoc.RootElement;
            Assert.Equal(5, fields.EnumerateObject().Count());
            Assert.Equal(expectedFp, fields.GetProperty("fingerprint").GetString());
            Assert.Equal(i == 0 ? "tmdb_movie" : "imdb", fields.GetProperty("scheme").GetString());
            Assert.Equal(i == 0 ? "550" : "tt0137523", fields.GetProperty("externalId").GetString());
            Assert.Equal(LocalRuntimeMs, fields.GetProperty("durationMs").GetInt64());
            Assert.Equal(key.KeyId, fields.GetProperty("submitterId").GetString());
            Assert.DoesNotContain("Private", sent.Body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 404, "HubDoesNotSupportCatalog")]
    [InlineData(HttpStatusCode.MethodNotAllowed, 409, "HubReadOnly")]
    [InlineData(HttpStatusCode.Forbidden, 502, "HubForbidden")]
    [InlineData(HttpStatusCode.TooManyRequests, 429, "HubRateLimited")]
    [InlineData(HttpStatusCode.UnavailableForLegalReasons, 451, "TakedownBlocked")]
    public async Task PublishTitleMapsUpstreamErrorsCleanlyWithoutRelayingRawBodies(
        HttpStatusCode upstreamStatus, int expectedStatus, string expectedRefusal)
    {
        var mediaPath = NewTempMediaFile(7);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Path = mediaPath,
            RunTimeTicks = LocalRuntimeMs * TimeSpan.TicksPerMillisecond,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "550" },
        };

        var handler = new AsyncHandler((_, _) =>
            Task.FromResult(RecordingHandler.Reply(upstreamStatus, """{"error":"secret upstream diagnostics"}""")));
        var ctrl = CreateController(movie, handler, PrimaryHub);
        var res = await Results.Run(await ctrl.PublishTitle(movie.Id.ToString("N")), ctrl.HttpContext);

        Assert.Equal(expectedStatus, res.Status);
        Assert.Contains(expectedRefusal, res.Body);
        Assert.DoesNotContain("secret upstream diagnostics", res.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReviewPageEmbedsCatalogDiscoveryAndOptInTitleLinkControlsWithoutMiddleDots()
    {
        static string ReadEmbedded(string name)
        {
            using var s = typeof(Plugin).Assembly.GetManifestResourceStream("Cleanyfin.Marking.Web." + name)!;
            return new StreamReader(s).ReadToEnd();
        }

        var html = ReadEmbedded("review.html");
        var js = ReadEmbedded("review.js");
        var css = ReadEmbedded("marking.css");

        Assert.Contains("id=\"hubCandidatesSection\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"hubCandidatesList\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"hubPublishTitleBtn\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"hubLinkTitleWrap\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"hubLinkTitle\"", html, StringComparison.Ordinal);
        Assert.Contains("contributor key ID", html, StringComparison.Ordinal);

        Assert.Contains("hub-candidates", js, StringComparison.Ordinal);
        Assert.Contains("hub-align-auto", js, StringComparison.Ordinal);
        Assert.Contains("publish-title", js, StringComparison.Ordinal);
        Assert.Contains("Auto-align", js, StringComparison.Ordinal);
        Assert.Contains("Use this copy", js, StringComparison.Ordinal);
        Assert.DoesNotContain("if (showLinkTitle && !state.hubLinkTitleTouched) linkBox.checked = true", js, StringComparison.Ordinal);
        Assert.Contains("const wantsLinkTitle = Boolean(", js, StringComparison.Ordinal);
        Assert.Contains("#hubCandidatesList", css, StringComparison.Ordinal);
        Assert.Contains(".hub-candidate-actions", css, StringComparison.Ordinal);

        foreach (var text in new[] { html, js, css })
        {
            Assert.DoesNotContain('\u00B7', text);
            Assert.DoesNotContain('\u2022', text);
            Assert.DoesNotContain('\u2219', text);
        }
    }

    [Fact]
    public async Task PrimaryOutageWithOlderMirror404KeepsCachedCatalogAndAppliesFailureCooldown()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.Parse("2026-12-23T20:00:00Z"));
        var catalog = new HubCatalog(clock, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(1));
        var catalogJson = """
            {"generatedAtUnix":1700000000,"count":1,"releases":[
              {"fingerprint":"osh:aaaaaaaaaaaaaaaa","durationMs":7200000,"segmentCount":5,"categories":{"profanity":5},
               "externalIds":[{"scheme":"tmdb_movie","id":"550"}]}
            ]}
            """;

        bool primaryDown = false;
        int primaryCalls = 0;
        int mirrorCalls = 0;
        var handler = new AsyncHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.StartsWith(PrimaryHub, StringComparison.Ordinal))
            {
                primaryCalls++;
                if (primaryDown)
                {
                    return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.BadGateway, "upstream error"));
                }

                var ok = RecordingHandler.Reply(HttpStatusCode.OK, catalogJson);
                ok.Headers.TryAddWithoutValidation("ETag", "\"etag-1\"");
                return Task.FromResult(ok);
            }

            mirrorCalls++;
            return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.NotFound, "legacy mirror"));
        });
        using var client = new HttpClient(handler);
        var bases = new[] { PrimaryHub, MirrorHub };

        var first = await catalog.GetAsync(client, bases, CancellationToken.None);
        Assert.True(first.Supported);
        Assert.Single(first.Releases);
        Assert.Equal(1, primaryCalls);
        Assert.Equal(0, mirrorCalls);

        // Expire cache, take primary down (502), older fallback mirror returns 404.
        // Must KEEP the valid cached catalog (never overwrite with Supported=false).
        clock.UtcNow += TimeSpan.FromMinutes(20);
        primaryDown = true;
        var duringOutage = await catalog.GetAsync(client, bases, CancellationToken.None);
        Assert.True(duringOutage.Supported);
        Assert.Single(duringOutage.Releases);
        Assert.Equal(2, primaryCalls);
        Assert.Equal(1, mirrorCalls);

        // Within failure cooldown (30s later), callers return cached catalog immediately without hitting network.
        clock.UtcNow += TimeSpan.FromSeconds(30);
        var cooled = await catalog.GetAsync(client, bases, CancellationToken.None);
        Assert.True(cooled.Supported);
        Assert.Equal(2, primaryCalls);
        Assert.Equal(1, mirrorCalls);

        // After failure cooldown (61s total) and primary recovery, refresh succeeds cleanly.
        primaryDown = false;
        clock.UtcNow += TimeSpan.FromSeconds(31);
        var recovered = await catalog.GetAsync(client, bases, CancellationToken.None);
        Assert.True(recovered.Supported);
        Assert.Equal(3, primaryCalls);
    }

    [Fact]
    public async Task PublishTitleReportsPartialSuccessWhenSecondExternalIdFails()
    {
        var mediaPath = NewTempMediaFile(9);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Path = mediaPath,
            RunTimeTicks = LocalRuntimeMs * TimeSpan.TicksPerMillisecond,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "550", ["Imdb"] = "tt0137523" },
        };

        int n = 0;
        var handler = new AsyncHandler((_, _) =>
        {
            n++;
            return Task.FromResult(n == 1
                ? RecordingHandler.Reply(HttpStatusCode.Created, """{"status":"pending"}""")
                : RecordingHandler.Reply(HttpStatusCode.TooManyRequests, """{"error":"slow down"}"""));
        });
        int nonceCounter = 0;
        var ctrl = CreateController(movie, handler, PrimaryHub, Roles.Reviewer, nonce: () => $"pnonce00000000000000{++nonceCounter}");
        var res = await Results.Run(await ctrl.PublishTitle(movie.Id.ToString("N")), ctrl.HttpContext);

        Assert.Equal(200, res.Status);
        using var doc = JsonDocument.Parse(res.Body);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("submitted").GetInt32());
        Assert.Equal(0, root.GetProperty("deduplicated").GetInt32());
        Assert.Equal(1, root.GetProperty("failed").GetInt32());
        Assert.Equal("HubRateLimited", root.GetProperty("failedReason").GetString());
        Assert.Equal("submitted", root.GetProperty("links")[0].GetProperty("status").GetString());
        Assert.Equal("failed", root.GetProperty("links")[1].GetProperty("status").GetString());
    }
}
