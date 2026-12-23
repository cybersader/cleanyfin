using System.Net;
using System.Text;
using System.Text.Json;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Signing;
using Microsoft.AspNetCore.Mvc;

namespace PluginTests;

/// <summary>Ed25519-signed sharing of accepted household marks to the configured community hub.</summary>
[Trait("Category", "Plugin")]
public sealed class HubShareTests
{
    private static readonly byte[] SeedBytes = Convert.FromHexString(SigningTests.Golden.Seed);
    private static readonly HubSigningKey Key = new(SeedBytes);
    private static readonly DateTimeOffset FixedNow = DateTimeOffset.FromUnixTimeSeconds(1765000000);
    private const string Fingerprint = "osh:0123456789abcdef";
    private static readonly string HashPrefix = CleanyfinSegmentProvider.HashFingerprint(Fingerprint)[..CleanyfinSegmentProvider.HashPrefixLength];

    private static Mark MakeMark(string id, long start, long end, string cat, int sev, string action,
        string state = MarkingService.Accepted, string bindingRev = "bind:00000000000000000000000000000001:e1", string? sub = null)
    {
        var m = new Mark(id, 1, bindingRev, start, end, Mark.ReviewerBounds,
            cat, sub, sev, action, state,
            new([], "refined", "jf:user:reviewer1", MarkingService.HouseholdLicense), "jf:user:reviewer1", null);
        return m with { ContentSha256 = m.ComputeContentSha256() };
    }

    private static HttpResponseMessage EmptyHashPrefixReply() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"prefix\":\"" + HashPrefix + "\",\"byFingerprint\":{}}", Encoding.UTF8, "application/json"),
    };

    [Fact]
    public async Task SignsAcceptedMarksWithVerifiedEd25519MapsCutToSkipStripsSubcategoryAndSkipsInvalidSpans()
    {
        var posts = new List<(HttpRequestMessage Req, byte[] Body, Dictionary<string, string> Headers)>();
        string? preflightUrl = null;
        var handler = new StubHandler((req, bodyBytes) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                preflightUrl = req.RequestUri!.ToString();
                return EmptyHashPrefixReply();
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in req.Headers)
                headers[h.Key] = string.Join(",", h.Value);
            posts.Add((req, bodyBytes, headers));
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"id":"seg1","status":"pending"}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = new HttpClient(handler);
        var marks = new[]
        {
            // cut maps to skip and household subcategory must never leave the household
            MakeMark("mark:1", 60_000, 90_000, "nudity", 2, "cut", sub: "household:private-note"),
            // valid mute mark
            MakeMark("mark:2", 120_000, 125_000, "profanity", 3, "mute"),
            // span > 20% of 600s runtime (150s = 25%) -> skipped locally without hitting hub
            MakeMark("mark:3", 200_000, 350_000, "violence", 2, "skip"),
        };

        int n = 0;
        var res = await HubShare.ShareAsync(
            client,
            "https://hub.example.com/prefix/",
            Key,
            Fingerprint,
            durationMs: 600_000,
            marks,
            () => FixedNow,
            () => $"nonce00000000000{++n}",
            CancellationToken.None);

        Assert.Equal($"https://hub.example.com/prefix/api/v1/segments/hash/{HashPrefix}?includePending=true", preflightUrl);
        Assert.Equal(Key.KeyId, res.KeyId);
        Assert.Equal(Fingerprint, res.Fingerprint);
        Assert.Equal(2, res.Submitted);
        Assert.Equal(0, res.AlreadyShared);
        Assert.Equal(1, res.Skipped);
        Assert.Equal(0, res.Failed);
        Assert.Null(res.StoppedReason);
        Assert.Equal(2, posts.Count);

        // First mark: cut -> skip, subcategory stripped, Ed25519 signature matches canonical message byte-for-byte.
        var body0 = Encoding.UTF8.GetString(posts[0].Body);
        Assert.Equal("https://hub.example.com/prefix/api/v1/segments", posts[0].Req.RequestUri!.ToString());
        Assert.DoesNotContain("private-note", body0, StringComparison.Ordinal);
        Assert.DoesNotContain("subcategory", body0, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(body0))
        {
            Assert.Equal("skip", doc.RootElement.GetProperty("action").GetString());
            Assert.Equal(Key.KeyId, doc.RootElement.GetProperty("submitterId").GetString());
        }

        Assert.Equal(Key.PublicKeyBase64, posts[0].Headers["X-Cleanyfin-Key"]);
        Assert.Equal("1765000000", posts[0].Headers["X-Cleanyfin-Timestamp"]);
        Assert.Equal("nonce000000000001", posts[0].Headers["X-Cleanyfin-Nonce"]);
        var expectedSig0 = Convert.ToBase64String(Ed25519.Sign(SeedBytes,
            HubRequestSigning.CanonicalMessage("POST", HubRequestSigning.SegmentsPath, "1765000000", "nonce000000000001", posts[0].Body)));
        Assert.Equal(expectedSig0, posts[0].Headers["X-Cleanyfin-Signature"]);

        // Second mark got a distinct nonce and verified Ed25519 signature.
        var expectedSig1 = Convert.ToBase64String(Ed25519.Sign(SeedBytes,
            HubRequestSigning.CanonicalMessage("POST", HubRequestSigning.SegmentsPath, "1765000000", "nonce000000000002", posts[1].Body)));
        Assert.Equal(expectedSig1, posts[1].Headers["X-Cleanyfin-Signature"]);
        Assert.NotEqual(expectedSig0, expectedSig1);
    }

    [Fact]
    public async Task DeduplicatesAgainstExistingHubSegmentsSoRateLimitRetriesResumeCleanly()
    {
        var hubStored = new List<JsonElement>();
        int postCalls = 0;
        int failOnPostNumber = 2; // simulate 429 on 2nd POST during first attempt

        var handler = new StubHandler((req, bodyBytes) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                var json = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["prefix"] = HashPrefix,
                    ["byFingerprint"] = new Dictionary<string, object> { [Fingerprint] = hubStored },
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            postCalls++;
            if (postCalls == failOnPostNumber)
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"rate limited"}""", Encoding.UTF8, "application/json"),
                };
            }

            using var doc = JsonDocument.Parse(bodyBytes);
            hubStored.Add(doc.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"id":"seg","status":"pending"}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = new HttpClient(handler);
        var marks = new[]
        {
            MakeMark("mark:1", 10_000, 12_000, "profanity", 2, "mute"),
            MakeMark("mark:2", 20_000, 22_000, "profanity", 3, "mute"),
            MakeMark("mark:3", 30_000, 32_000, "violence", 2, "skip"),
        };

        // First attempt: mark:1 succeeds, mark:2 hits 429 -> stops cleanly.
        var first = await HubShare.ShareAsync(client, "https://hub.example.com", Key, Fingerprint, 600_000, marks,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);
        Assert.Equal((1, 0, 1, "HubRateLimited"), (first.Submitted, first.AlreadyShared, first.Failed, first.StoppedReason));

        // Second attempt (retry): mark:1 is skipped via k-anonymity preflight; mark:2 and mark:3 submit cleanly.
        failOnPostNumber = -1;
        var second = await HubShare.ShareAsync(client, "https://hub.example.com", Key, Fingerprint, 600_000, marks,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);
        Assert.Equal((2, 1, 0, (string?)null), (second.Submitted, second.AlreadyShared, second.Failed, second.StoppedReason));
        Assert.Equal(3, hubStored.Count);

        // Third attempt (accidental double click): 0 new POSTs, all 3 reported already on hub.
        int callsBeforeThird = postCalls;
        var third = await HubShare.ShareAsync(client, "https://hub.example.com", Key, Fingerprint, 600_000, marks,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);
        Assert.Equal(callsBeforeThird, postCalls);
        Assert.Equal((0, 3, 0, (string?)null), (third.Submitted, third.AlreadyShared, third.Failed, third.StoppedReason));
    }

    [Theory]
    [InlineData(HttpStatusCode.MethodNotAllowed, "HubReadOnly")]
    [InlineData(HttpStatusCode.TooManyRequests, "HubRateLimited")]
    [InlineData(HttpStatusCode.Forbidden, "HubForbidden")]
    [InlineData(HttpStatusCode.Unauthorized, "HubUnauthorized")]
    [InlineData(HttpStatusCode.InsufficientStorage, "HubStorageFull")]
    [InlineData(HttpStatusCode.BadGateway, "UpstreamUnavailable")]
    public async Task HaltsImmediatelyOnTerminalHubStatus(HttpStatusCode status, string expectedReason)
    {
        int postCalls = 0;
        var handler = new StubHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
                return EmptyHashPrefixReply();
            postCalls++;
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"error":"nope"}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = new HttpClient(handler);
        var marks = new[]
        {
            MakeMark("mark:1", 10_000, 12_000, "profanity", 2, "mute"),
            MakeMark("mark:2", 20_000, 22_000, "profanity", 2, "mute"),
            MakeMark("mark:3", 30_000, 32_000, "profanity", 2, "mute"),
        };

        var res = await HubShare.ShareAsync(client, "https://mirror.example.com", Key, Fingerprint, 600_000, marks,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);

        Assert.Equal(1, postCalls);
        Assert.Equal(0, res.Submitted);
        Assert.Equal(1, res.Failed);
        Assert.Equal(expectedReason, res.StoppedReason);
    }

    [Fact]
    public async Task ContinuesAfterNonTerminal400AndEnforcesBatchLimit()
    {
        int postCalls = 0;
        var handler = new StubHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
                return EmptyHashPrefixReply();
            postCalls++;
            // Reject the very first POST with 400; subsequent ones succeed.
            return postCalls == 1
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"bad"}""") }
                : new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"id":"ok"}""") };
        });

        using var client = new HttpClient(handler);
        var marks = Enumerable.Range(0, HubShare.MaxBatch + 5)
            .Select(i => MakeMark($"mark:{i}", i * 2_000L, i * 2_000L + 1_000L, "profanity", 2, "mute"))
            .ToArray();

        var res = await HubShare.ShareAsync(client, "https://hub.example.com", Key, Fingerprint, 7_200_000, marks,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);

        Assert.Equal(HubShare.MaxBatch, postCalls);
        Assert.Equal(HubShare.MaxBatch - 1, res.Submitted);
        Assert.Equal(1, res.Failed);
        Assert.Equal(5, res.Skipped);
        Assert.Equal("BatchLimitReached", res.StoppedReason);
    }

    [Fact]
    public void ResolveHubMetaSkipsKeyCreationInHouseholdOnlyModeAndSelectShareableMarksEnforcesGovernanceAndBinding()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "cleanyfin-hubmeta-" + Guid.NewGuid().ToString("N"));
        try
        {
            var keys = new HubSigningKeys(() => tempDir);
            var userId = Guid.NewGuid();

            // Household-only mode must NOT create or touch the secret directory on disk.
            var (configuredOff, keyOff) = HubShare.ResolveHubMeta("", keys, userId);
            Assert.False(configuredOff);
            Assert.Null(keyOff);
            Assert.False(Directory.Exists(tempDir));

            // With a hub URL configured, the user's ed25519 key id is derived cleanly.
            var (configuredOn, keyOn) = HubShare.ResolveHubMeta("https://hub.example.com", keys, userId);
            Assert.True(configuredOn);
            Assert.Matches("^ed25519:[0-9a-f]{32}$", keyOn);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }

        // Governance + binding filter: only reviewers may share, and only accepted marks on the active binding count.
        var gov = new Governance("gov:1", [
            new Member("jf:user:reviewer", [Roles.Reviewer]),
            new Member("jf:user:marker", [Roles.Marker]),
        ], [], new ApprovalSettings(true, 365));

        const string activeBinding = "bind:00000000000000000000000000000001:e2";
        const string staleBinding = "bind:00000000000000000000000000000001:e1";
        var pool = new[]
        {
            MakeMark("m1", 20_000, 22_000, "profanity", 2, "mute", MarkingService.Accepted, activeBinding),
            MakeMark("m2", 10_000, 12_000, "violence", 3, "skip", MarkingService.Proposed, activeBinding),
            MakeMark("m3", 5_000, 7_000, "nudity", 2, "skip", MarkingService.Accepted, staleBinding),
        };

        var denied = HubShare.SelectShareableMarks(gov, "jf:user:marker", activeBinding, pool);
        Assert.False(denied.Permitted);
        Assert.Empty(denied.Marks);

        var allowed = HubShare.SelectShareableMarks(gov, "jf:user:reviewer", activeBinding, pool);
        Assert.True(allowed.Permitted);
        Assert.Single(allowed.Marks);
        Assert.Equal("m1", allowed.Marks[0].Ref);
    }

    [Fact]
    public async Task MarkingControllerShareHubRefusesApiKeysAndUnconfiguredHub()
    {
        var apiKeyController = new MarkingController(FakeAuth.ApiKey())
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
            ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = "https://hub.example.com" },
        };
        var apiKeyRes = await Results.Run(await apiKeyController.ShareHub("00000000000000000000000000000001"), apiKeyController.HttpContext);
        Assert.Equal(403, apiKeyRes.Status);
        Assert.Contains("NotAPerson", apiKeyRes.Body);

        var person = Results.NewUser("reviewer");
        var unconfiguredController = new MarkingController(FakeAuth.Person(person))
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
            ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = "" },
        };
        var unconfRes = await Results.Run(await unconfiguredController.ShareHub("00000000000000000000000000000001"), unconfiguredController.HttpContext);
        Assert.Equal(409, unconfRes.Status);
        Assert.Contains("HubNotConfigured", unconfRes.Body);

        // Multi-URL ApiBaseUrl with malformed primary/mirror only exposes valid primary URL; all-malformed behaves as unconfigured.
        var malformedController = new MarkingController(FakeAuth.Person(person))
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
            ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = "ftp://invalid.example.com, javascript:alert(1)" },
        };
        var malformedRes = await Results.Run(await malformedController.ShareHub("00000000000000000000000000000001"), malformedController.HttpContext);
        Assert.Equal(409, malformedRes.Status);
        Assert.Contains("HubNotConfigured", malformedRes.Body);

        Assert.Equal("https://hub.example.com", PluginConfiguration.PrimaryUrl("https://hub.example.com/, https://mirror.example.org/"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, byte[], HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return respond(request, body);
        }
    }
}
