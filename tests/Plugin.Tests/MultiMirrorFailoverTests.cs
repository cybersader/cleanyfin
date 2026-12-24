using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging.Abstractions;

namespace PluginTests;

/// <summary>
/// Multi-hub and read-only mirror failover tests: ordered URL parsing, failover on network/timeout/5xx,
/// non-failover on client 4xx refusals, full R04 calibration failover, and R08/R09 invariant preservation.
/// </summary>
[Trait("Category", "Plugin")]
public class MultiMirrorFailoverTests
{
    private const long TwoHoursMs = 2 * 60 * 60 * 1000;
    private static readonly Guid ItemId = Guid.Parse("7b3a91c0-4d8e-4c2b-9a10-5e6f7a8b9c0d");
    private static readonly string Fp = "jf:" + ItemId.ToString("N");
    private const string TargetFp = "osh:2233445566778899";

    private static object Seg(long start, long end, string? action = "skip", string? category = "nudity",
        string[]? endorsedBy = null, string[]? endorsedByIds = null, bool curatorLocked = false, long durationMs = TwoHoursMs) =>
        new { startMs = start, endMs = end, durationMs, action, category, endorsedBy, endorsedByIds, curatorLocked };

    private static string Bucket(params object[] mine) => JsonSerializer.Serialize(new
    {
        prefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5],
        byFingerprint = new Dictionary<string, object[]>
        {
            [Fp] = mine,
            ["osh:00000000deadbeef"] = [Seg(1_000, 2_000)],
        },
    });

    private static async Task<(IReadOnlyList<MediaSegmentDto> Segments, List<SentRequest> Requests)> RunAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
        PluginConfiguration config,
        TimeSpan? perMirrorTimeout = null)
    {
        var requests = new List<SentRequest>();
        var handler = new AsyncStubHandler(async (req, ct) =>
        {
            requests.Add(await SentRequest.Capture(req, ct));
            return await respond(req, ct);
        });
        var (library, state) = FakeLibrary.Create();
        state.Items[ItemId] = new TestVideo { Id = ItemId, RunTimeTicks = TwoHoursMs * TimeSpan.TicksPerMillisecond };
        var provider = new CleanyfinSegmentProvider(
            new FakeHttpClientFactory(handler), library, NullLogger<CleanyfinSegmentProvider>.Instance, () => config);
        if (perMirrorTimeout is { } timeout)
        {
            provider.PerMirrorTimeout = timeout;
        }

        var segments = await provider.GetMediaSegments(
            new MediaSegmentGenerationRequest { ItemId = ItemId, ExistingSegments = [] },
            CancellationToken.None);
        return (segments, requests);
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }

    [Fact]
    public void ParseHubUrlsValidatesSchemesDeduplicatesInOrderCapsAtFiveAndExtractsPrimary()
    {
        // Backwards compatible single URL with trailing slash.
        Assert.Equal(["https://hub.example.org"], PluginConfiguration.ParseHubUrls(" https://hub.example.org/ "));
        Assert.Equal("https://hub.example.org", PluginConfiguration.PrimaryUrl(" https://hub.example.org/ "));

        // Comma and newline separated, malformed entries rejected, duplicates removed preserving order, capped at 5.
        var raw = string.Join("\n",
            "ftp://bad.example.org, https://primary.example.org/sub/",
            "file:///etc/passwd",
            "https://PRIMARY.example.org/sub", // duplicate of primary
            "http://mirror1.example.org:8080",
            "https://user:pass@secret.example.org", // userinfo rejected
            "https://bad.example.org?q=1", // query rejected
            "https://bad.example.org#frag", // fragment rejected
            "https://mirror2.example.org, https://mirror3.example.org",
            "https://mirror4.example.org",
            "https://mirror5-over-cap.example.org");

        var parsed = PluginConfiguration.ParseHubUrls(raw);
        Assert.Equal(
            [
                "https://primary.example.org/sub",
                "http://mirror1.example.org:8080",
                "https://mirror2.example.org",
                "https://mirror3.example.org",
                "https://mirror4.example.org",
            ],
            parsed);
        Assert.Equal("https://primary.example.org/sub", PluginConfiguration.PrimaryUrl(raw));

        // Only malformed schemes -> empty list and empty primary.
        Assert.Empty(PluginConfiguration.ParseHubUrls("ftp://a.test, javascript:alert(1), not-a-url"));
        Assert.Equal(string.Empty, PluginConfiguration.PrimaryUrl("ftp://a.test"));
    }

    [Fact]
    public async Task FailsOverAcrossNetworkError5xxAndTimeoutWhilePreservingR08AndR09()
    {
        var hash = CleanyfinSegmentProvider.HashFingerprint(Fp);
        var config = new PluginConfiguration
        {
            ApiBaseUrl = "https://hub1.test, https://hub2.test, https://hub3.test, https://hub4.test",
            SubscribedCurators = "family-clean",
            CuratorsOnly = true,
        };

        var (segments, requests) = await RunAsync(async (req, ct) =>
        {
            var host = req.RequestUri!.Host;
            if (host == "hub1.test")
            {
                throw new HttpRequestException("connection refused");
            }

            if (host == "hub2.test")
            {
                return RecordingHandler.Reply(HttpStatusCode.ServiceUnavailable, """{"error":"restarting"}""");
            }

            if (host == "hub3.test")
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }

            // hub4.test succeeds; include both an unendorsed community skip (must be dropped by CuratorsOnly)
            // and a subscribed curator skip (must survive).
            return RecordingHandler.Reply(HttpStatusCode.OK, Bucket(
                Seg(30_000, 40_000, category: "nudity"),
                Seg(60_000, 90_000, category: "nudity", endorsedBy: ["family-clean"], curatorLocked: true)));
        }, config, perMirrorTimeout: TimeSpan.FromMilliseconds(80));

        // Tried hubs 1 -> 2 -> 3 -> 4 in strict order.
        Assert.Equal(["hub1.test", "hub2.test", "hub3.test", "hub4.test"], requests.Select(r => r.Uri.Host).ToArray());

        // R08 k-anonymity preserved on every mirror: only 5-char hash prefix sent, never full fingerprint or hash.
        foreach (var req in requests)
        {
            Assert.Equal($"/api/v1/segments/hash/{hash[..5]}", req.Uri.AbsolutePath);
            Assert.Contains("?curators=family-clean&curatorsOnly=true", req.Uri.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain(Fp, req.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(hash[..6], req.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);
        }

        // R09 zero-trust CuratorsOnly enforced on fallback mirror's reply.
        var only = Assert.Single(segments);
        Assert.Equal(60_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(90_000 * TimeSpan.TicksPerMillisecond, only.EndTicks);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task DoesNotFailOverOnClient4xxRefusal(HttpStatusCode clientError)
    {
        var config = new PluginConfiguration
        {
            ApiBaseUrl = "https://primary.test, https://mirror.test",
            SubscribedCurators = "unknown-curator",
        };

        var (segments, requests) = await RunAsync((req, _) =>
        {
            if (req.RequestUri!.Host == "primary.test")
            {
                return Task.FromResult(RecordingHandler.Reply(clientError, """{"error":"client refused"}"""));
            }

            return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.OK, Bucket(Seg(60_000, 90_000))));
        }, config);

        Assert.Empty(segments);
        var onlyReq = Assert.Single(requests);
        Assert.Equal("primary.test", onlyReq.Uri.Host);
    }

    [Fact]
    public async Task CalibrationLookupFailsOverCleanlyAsASelfConsistentUnit()
    {
        var fpPrefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5];
        var targetPrefix = CleanyfinSegmentProvider.HashFingerprint(TargetFp)[..5];
        var calBody = JsonSerializer.Serialize(new
        {
            prefix = fpPrefix,
            byFingerprint = new Dictionary<string, object[]>
            {
                [Fp] = [new { targetFingerprint = TargetFp, offsetMs = 1_500L, sourceDurationMs = TwoHoursMs, targetDurationMs = TwoHoursMs, anchorCount = 3 }],
            },
        });
        var targetBody = JsonSerializer.Serialize(new
        {
            prefix = targetPrefix,
            byFingerprint = new Dictionary<string, object[]>
            {
                [TargetFp] = [Seg(40_000, 50_000, category: "nudity")],
            },
        });

        var config = new PluginConfiguration
        {
            ApiBaseUrl = "https://primary.test, https://mirror.test",
            UseCalibratedHubSegments = true,
        };

        var (segments, requests) = await RunAsync((req, _) =>
        {
            var host = req.RequestUri!.Host;
            var path = req.RequestUri.AbsolutePath;
            if (host == "primary.test")
            {
                // Primary returns empty direct bucket, then 502 on calibrations -> must fail over cleanly to mirror.test!
                if (path == $"/api/v1/segments/hash/{fpPrefix}")
                    return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.OK, Bucket()));
                return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.BadGateway, """{"error":"upstream timeout"}"""));
            }

            if (path == $"/api/v1/segments/hash/{fpPrefix}")
                return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.OK, Bucket()));
            if (path == $"/api/v1/calibrations/hash/{fpPrefix}")
                return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.OK, calBody));
            if (path == $"/api/v1/segments/hash/{targetPrefix}")
                return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.OK, targetBody));
            return Task.FromResult(RecordingHandler.Reply(HttpStatusCode.NotFound, "{}"));
        }, config);

        // Primary got segments + v2 calibrations (502), then mirror ran full self-consistent lookup (segments + v2 404 + v1 calibrations + target).
        Assert.Equal(6, requests.Count);
        Assert.Equal(["primary.test", "primary.test", "mirror.test", "mirror.test", "mirror.test", "mirror.test"], requests.Select(r => r.Uri.Host).ToArray());

        var only = Assert.Single(segments);
        Assert.Equal(41_500 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(51_500 * TimeSpan.TicksPerMillisecond, only.EndTicks);
    }

    [Fact]
    public void ConfigPageAllowsCommaSeparatedMirrorUrlsAndExplainsPrimaryOnlyWrites()
    {
        using var s = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Cleanyfin.Configuration.configPage.html")!;
        var html = new StreamReader(s).ReadToEnd();
        Assert.Contains("id=\"ApiBaseUrl\" name=\"ApiBaseUrl\" type=\"text\"", html, StringComparison.Ordinal);
        Assert.Contains("fallback mirror URLs", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cleanyfinValidateHubUrls", html, StringComparison.Ordinal);
        Assert.DoesNotContain('·', html);
    }
}
