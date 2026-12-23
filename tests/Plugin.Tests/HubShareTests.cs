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

/// <summary>Ed25519-signed batch sharing of accepted household marks to the configured community hub.</summary>
[Trait("Category", "Plugin")]
public sealed class HubShareTests
{
    private static readonly byte[] SeedBytes = Convert.FromHexString(SigningTests.Golden.Seed);
    private static readonly HubSigningKey Key = new(SeedBytes);
    private static readonly DateTimeOffset FixedNow = DateTimeOffset.FromUnixTimeSeconds(1765000000);
    private const string Fingerprint = "osh:0123456789abcdef";

    private static Mark MakeMark(string id, long start, long end, string cat, int sev, string action,
        string state = MarkingService.Accepted, string bindingRev = "bind:00000000000000000000000000000001:e1",
        string? sub = null, string method = "refined", string license = MarkLicenses.HouseholdPrivate, int rev = 1)
    {
        var m = new Mark(id, rev, bindingRev, start, end, Mark.ReviewerBounds,
            cat, sub, sev, action, state,
            new([], method, "jf:user:reviewer1", license), "jf:user:reviewer1", null);
        return m with { ContentSha256 = m.ComputeContentSha256() };
    }

    [Fact]
    public async Task SignsBatchWithVerifiedEd25519MapsCutToSkipStripsSubcategorySkipsInvalidSpansAndAvoidsPendingPrefetch()
    {
        var requests = new List<(HttpRequestMessage Req, byte[] Body, Dictionary<string, string> Headers)>();
        var handler = new StubHandler((req, bodyBytes) =>
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in req.Headers)
                headers[h.Key] = string.Join(",", h.Value);
            requests.Add((req, bodyBytes, headers));
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"created":2,"deduplicated":0}""", Encoding.UTF8, "application/json"),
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

        // Never performs GET /api/v1/segments/hash/{prefix}?includePending=true.
        Assert.Single(requests);
        Assert.Equal(HttpMethod.Post, requests[0].Req.Method);
        Assert.Equal("https://hub.example.com/prefix/api/v1/segments/batch", requests[0].Req.RequestUri!.ToString());

        Assert.Equal(Key.KeyId, res.KeyId);
        Assert.Equal(Fingerprint, res.Fingerprint);
        Assert.Equal(2, res.Submitted);
        Assert.Equal(0, res.AlreadyShared);
        Assert.Equal(1, res.Skipped);
        Assert.Equal(0, res.Failed);
        Assert.Equal(0, res.ExcludedExternal);
        Assert.Null(res.StoppedReason);

        var body0 = Encoding.UTF8.GetString(requests[0].Body);
        Assert.DoesNotContain("private-note", body0, StringComparison.Ordinal);
        Assert.DoesNotContain("subcategory", body0, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(body0))
        {
            var segs = doc.RootElement.GetProperty("segments");
            Assert.Equal(2, segs.GetArrayLength());
            Assert.Equal("skip", segs[0].GetProperty("action").GetString());
            Assert.Equal(Key.KeyId, segs[0].GetProperty("submitterId").GetString());
            Assert.Equal("mute", segs[1].GetProperty("action").GetString());
        }

        Assert.Equal(Key.PublicKeyBase64, requests[0].Headers["X-Cleanyfin-Key"]);
        Assert.Equal("1765000000", requests[0].Headers["X-Cleanyfin-Timestamp"]);
        Assert.Equal("nonce000000000001", requests[0].Headers["X-Cleanyfin-Nonce"]);
        var expectedSig = Convert.ToBase64String(Ed25519.Sign(SeedBytes,
            HubRequestSigning.CanonicalMessage("POST", HubRequestSigning.SegmentsBatchPath, "1765000000", "nonce000000000001", requests[0].Body)));
        Assert.Equal(expectedSig, requests[0].Headers["X-Cleanyfin-Signature"]);
    }

    [Fact]
    public async Task ChunksBatchSubmissionsBy100EnforcesMaxBatchAndParsesBatchDeduplication()
    {
        var chunkSizes = new List<int>();
        var handler = new StubHandler((req, bodyBytes) =>
        {
            Assert.Equal("/api/v1/segments/batch", req.RequestUri!.AbsolutePath);
            using var doc = JsonDocument.Parse(bodyBytes);
            int count = doc.RootElement.GetProperty("segments").GetArrayLength();
            chunkSizes.Add(count);
            // Simulate 10 deduplicated in the first large chunk, all created in subsequent chunks.
            int dedup = chunkSizes.Count == 1 && count >= 10 ? 10 : 0;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"created":{{count - dedup}},"deduplicated":{{dedup}}}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = new HttpClient(handler);
        var marks255 = Enumerable.Range(0, 255)
            .Select(i => MakeMark($"mark:{i}", i * 2_000L, i * 2_000L + 1_000L, "profanity", 2, "mute"))
            .ToArray();

        // A 255-mark film completes in one click across three 100-item chunks.
        var confirmed = new HashSet<HubShare.SegmentKey>();
        var res255 = await HubShare.ShareAsync(client, "https://hub.example.com", Key, Fingerprint, 7_200_000, marks255,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None, confirmedKeys: confirmed);

        Assert.Equal([100, 100, 55], chunkSizes);
        Assert.Equal(245, res255.Submitted);
        Assert.Equal(10, res255.AlreadyShared);
        Assert.Equal(0, res255.Skipped);
        Assert.Equal(0, res255.Failed);
        Assert.Null(res255.StoppedReason);
        Assert.Equal(255, confirmed.Count);

        // Above MaxBatch (2000), BatchLimitReached is reported and a second click resumes and finishes the remainder.
        chunkSizes.Clear();
        confirmed.Clear();
        var hugeMarks = Enumerable.Range(0, HubShare.MaxBatch + 5)
            .Select(i => MakeMark($"huge:{i}", i * 2_000L, i * 2_000L + 1_000L, "profanity", 2, "mute"))
            .ToArray();
        var pass1 = await HubShare.ShareAsync(client, "https://hub.example.com", Key, Fingerprint, 10_000_000, hugeMarks,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None, confirmedKeys: confirmed);
        Assert.Equal(20, chunkSizes.Count);
        Assert.Equal(5, pass1.Skipped);
        Assert.Equal("BatchLimitReached", pass1.StoppedReason);

        chunkSizes.Clear();
        var pass2 = await HubShare.ShareAsync(client, "https://hub.example.com", Key, Fingerprint, 10_000_000, hugeMarks,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None, confirmedKeys: confirmed);
        Assert.Equal([5], chunkSizes);
        Assert.Equal(5, pass2.Submitted);
        Assert.Equal(HubShare.MaxBatch, pass2.AlreadyShared);
        Assert.Null(pass2.StoppedReason);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public async Task FallsBackGracefullyToSequentialPostsWhenHubReturns404Or405OnBatchEndpoint(HttpStatusCode batchStatus)
    {
        int batchAttempts = 0;
        var singlePaths = new List<string>();
        var seenBodies = new HashSet<string>(StringComparer.Ordinal);
        var handler = new StubHandler((req, bodyBytes) =>
        {
            if (req.RequestUri!.AbsolutePath == HubRequestSigning.SegmentsBatchPath)
            {
                batchAttempts++;
                return new HttpResponseMessage(batchStatus)
                {
                    Content = new StringContent("""{"error":"not supported"}""", Encoding.UTF8, "application/json"),
                };
            }

            singlePaths.Add(req.RequestUri.AbsolutePath);
            var key = Encoding.UTF8.GetString(bodyBytes);
            if (!seenBodies.Add(key))
            {
                var dup = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"seg-dup","status":"pending"}""", Encoding.UTF8, "application/json"),
                };
                dup.Headers.Add("X-Cleanyfin-Deduplicated", "true");
                return dup;
            }

            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"id":"seg-new","status":"pending"}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = new HttpClient(handler);
        var marks = new[]
        {
            MakeMark("mark:1", 10_000, 12_000, "profanity", 2, "mute"),
            MakeMark("mark:2", 20_000, 22_000, "profanity", 3, "mute"),
            MakeMark("mark:3", 30_000, 32_000, "violence", 2, "skip"),
        };

        // First call falls back from /batch -> sequential /segments and creates all 3.
        var first = await HubShare.ShareAsync(client, "https://legacy-hub.example.com", Key, Fingerprint, 600_000, marks,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);
        Assert.Equal(1, batchAttempts);
        Assert.Equal(3, singlePaths.Count);
        Assert.All(singlePaths, p => Assert.Equal(HubRequestSigning.SegmentsPath, p));
        Assert.Equal((3, 0, 0, (string?)null), (first.Submitted, first.AlreadyShared, first.Failed, first.StoppedReason));

        // Second call (retry) relies on Hub's natural-key deduplication (200 + X-Cleanyfin-Deduplicated: true).
        var second = await HubShare.ShareAsync(client, "https://legacy-hub.example.com", Key, Fingerprint, 600_000, marks,
            () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);
        Assert.Equal((0, 3, 0, (string?)null), (second.Submitted, second.AlreadyShared, second.Failed, second.StoppedReason));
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
            Assert.Equal(HttpMethod.Post, req.Method);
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

        // 405 tries /batch then falls back once to /segments before recognizing HubReadOnly; all others halt on the single /batch call.
        Assert.Equal(status == HttpStatusCode.MethodNotAllowed ? 2 : 1, postCalls);
        Assert.Equal(0, res.Submitted);
        Assert.True(res.Failed >= 1);
        Assert.Equal(expectedReason, res.StoppedReason);
    }

    [Fact]
    public async Task RefusesExternalImportsEvenAfterEditingAndBlocksLegacyRev1ImportsWhileAllowingSelfImports()
    {
        var store = new InMemoryMarkingStore();
        var gov = new Governance("gov:1", [new Member("jf:user:reviewer1", [Roles.Reviewer])], [], new ApprovalSettings(true, 365));
        var svc = new MarkingService(store, gov, Taxonomy.Empty, TimeProvider.System);
        const string activeBinding = "bind:00000000000000000000000000000001:e2";

        // 1) External import, edited (rev 2 method becomes "refined") and accepted -> MUST remain blocked!
        Assert.True(svc.ProposeFromImport("mark:ext", activeBinding, new(10_000, 12_000, "profanity", null, 2, "mute"), "import:mcf", "jf:user:reviewer1").Accepted);
        Assert.True(svc.Edit("mark:ext", 1, new(10_100, 12_100, "profanity", null, 3, "skip"), "jf:user:reviewer1").Accepted);
        Assert.True(svc.Accept("mark:ext", 2, "jf:user:reviewer1").Accepted);

        // 2) Legacy imported mark (rev 1 import:edl + household-private, rev 2 refined + household-private) -> MUST be blocked via rev-1 check!
        var legacyRev1 = MakeMark("mark:legacy", 20_000, 22_000, "profanity", 2, "mute",
            MarkingService.Proposed, activeBinding, method: "import:edl", license: MarkLicenses.HouseholdPrivate, rev: 1);
        store.PutMark(legacyRev1, FixedNow, "jf:user:reviewer1");
        var legacyRev2 = MakeMark("mark:legacy", 20_100, 22_100, "profanity", 2, "mute",
            MarkingService.Proposed, activeBinding, method: "refined", license: MarkLicenses.HouseholdPrivate, rev: 2);
        store.PutMark(legacyRev2, FixedNow, "jf:user:reviewer1");
        Assert.True(svc.Accept("mark:legacy", 2, "jf:user:reviewer1").Accepted);

        // 3) Self-created import (origin: "self" -> household-original) -> ALLOWED!
        Assert.True(svc.ProposeFromImport("mark:self", activeBinding, new(30_000, 32_000, "profanity", null, 2, "mute"), "import:mcf", "jf:user:reviewer1", origin: "self").Accepted);
        Assert.True(svc.Accept("mark:self", 1, "jf:user:reviewer1").Accepted);

        // 4) Ordinary subtitle mark (auto:subtitle + household-private) -> ALLOWED!
        Assert.True(svc.ProposeFromSubtitle("mark:sub", activeBinding, new(40_000, 42_000, "profanity", null, 2, "mute"), "jf:user:reviewer1").Accepted);
        Assert.True(svc.Accept("mark:sub", 1, "jf:user:reviewer1").Accepted);

        var selected = HubShare.SelectShareableMarks(gov, "jf:user:reviewer1", activeBinding, store.LatestMarks(), store);
        Assert.True(selected.Permitted);
        Assert.Equal(2, selected.ExcludedExternal);
        Assert.Equal(["mark:self", "mark:sub"], selected.Marks.Select(m => m.Ref).ToArray());

        // Defense in depth: even if all latest marks are passed straight into ShareAsync, external marks never hit the wire.
        var sentCount = 0;
        var handler = new StubHandler((_, bodyBytes) =>
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            sentCount += doc.RootElement.GetProperty("segments").GetArrayLength();
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"created":2,"deduplicated":0}""", Encoding.UTF8, "application/json"),
            };
        });
        using var client = new HttpClient(handler);
        var res = await HubShare.ShareAsync(client, "https://hub.example.com", Key, Fingerprint, 600_000,
            store.LatestMarks(), () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None, store);
        Assert.Equal(2, sentCount);
        Assert.Equal(2, res.Submitted);
        Assert.Equal(2, res.ExcludedExternal);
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
        Assert.Equal(0, denied.ExcludedExternal);

        var allowed = HubShare.SelectShareableMarks(gov, "jf:user:reviewer", activeBinding, pool);
        Assert.True(allowed.Permitted);
        Assert.Single(allowed.Marks);
        Assert.Equal("m1", allowed.Marks[0].Ref);
        Assert.Equal(0, allowed.ExcludedExternal);
    }

    [Fact]
    public async Task MarkingControllerShareHubRefusesApiKeysMissingCc0AndUnconfiguredHub()
    {
        static Microsoft.AspNetCore.Http.HttpContext WithCc0Body(string json)
        {
            var ctx = Results.NewContext();
            ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
            ctx.Request.ContentType = "application/json";
            return ctx;
        }

        var apiKeyController = new MarkingController(FakeAuth.ApiKey())
        {
            ControllerContext = new ControllerContext { HttpContext = WithCc0Body("""{"cc0":true}""") },
            ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = "https://hub.example.com" },
        };
        var apiKeyRes = await Results.Run(await apiKeyController.ShareHub("00000000000000000000000000000001"), apiKeyController.HttpContext);
        Assert.Equal(403, apiKeyRes.Status);
        Assert.Contains("NotAPerson", apiKeyRes.Body);

        var person = Results.NewUser("reviewer");
        // Missing or false cc0 dedication must be refused server-side even before Hub lookup.
        var noCc0Controller = new MarkingController(FakeAuth.Person(person))
        {
            ControllerContext = new ControllerContext { HttpContext = WithCc0Body("{}") },
            ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = "https://hub.example.com" },
        };
        var noCc0Res = await Results.Run(await noCc0Controller.ShareHub("00000000000000000000000000000001"), noCc0Controller.HttpContext);
        Assert.Equal(400, noCc0Res.Status);
        Assert.Contains("Cc0ConfirmationRequired", noCc0Res.Body);

        var unconfiguredController = new MarkingController(FakeAuth.Person(person))
        {
            ControllerContext = new ControllerContext { HttpContext = WithCc0Body("""{"cc0":true}""") },
            ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = "" },
        };
        var unconfRes = await Results.Run(await unconfiguredController.ShareHub("00000000000000000000000000000001"), unconfiguredController.HttpContext);
        Assert.Equal(409, unconfRes.Status);
        Assert.Contains("HubNotConfigured", unconfRes.Body);

        // Multi-URL ApiBaseUrl with malformed primary/mirror only exposes valid primary URL; all-malformed behaves as unconfigured.
        var malformedController = new MarkingController(FakeAuth.Person(person))
        {
            ControllerContext = new ControllerContext { HttpContext = WithCc0Body("""{"cc0":true}""") },
            ConfigurationOverride = () => new PluginConfiguration { ApiBaseUrl = "ftp://invalid.example.com, javascript:alert(1)" },
        };
        var malformedRes = await Results.Run(await malformedController.ShareHub("00000000000000000000000000000001"), malformedController.HttpContext);
        Assert.Equal(409, malformedRes.Status);
        Assert.Contains("HubNotConfigured", malformedRes.Body);

        Assert.Equal("https://hub.example.com", PluginConfiguration.PrimaryUrl("https://hub.example.com/, https://mirror.example.org/"));
    }

    [Fact]
    public async Task RejectsNonJson200BatchReplyDistinguishesPendingQuotaAndResumesLegacyShares()
    {
        // 1. HTML login page returned with HTTP 200 must fail closed as UpstreamInvalid, never count as submitted.
        var htmlHandler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><body>Login</body></html>", Encoding.UTF8, "text/html"),
        });
        using var htmlClient = new HttpClient(htmlHandler);
        var threeMarks = new[]
        {
            MakeMark("m1", 10_000, 12_000, "profanity", 2, "mute"),
            MakeMark("m2", 20_000, 22_000, "profanity", 2, "mute"),
            MakeMark("m3", 30_000, 32_000, "profanity", 2, "mute"),
        };
        var htmlRes = await HubShare.ShareAsync(htmlClient, "https://hub.example.com", Key, Fingerprint, 600_000,
            threeMarks, () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);
        Assert.Equal(0, htmlRes.Submitted);
        Assert.Equal(3, htmlRes.Failed);
        Assert.Equal("UpstreamInvalid", htmlRes.StoppedReason);

        // 2. 429 with pending_quota_exceeded maps to PendingQuotaExceeded (not HubRateLimited).
        var quotaHandler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"error":"new keys may hold at most 600 pending rows","code":"pending_quota_exceeded"}""", Encoding.UTF8, "application/json"),
        });
        using var quotaClient = new HttpClient(quotaHandler);
        var quotaRes = await HubShare.ShareAsync(quotaClient, "https://hub.example.com", Key, Fingerprint, 600_000,
            threeMarks, () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);
        Assert.Equal("PendingQuotaExceeded", quotaRes.StoppedReason);

        // 3. Partial batch with 451 takedown surfaces RejectionSummary instead of dropping the reason.
        var partialHandler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent("""{"submitted":2,"duplicates":0,"rejected":1,"results":[{"index":0,"status":201,"id":"a"},{"index":1,"status":201,"id":"b"},{"index":2,"status":451,"code":"takedown_blocked","error":"removed"}]}""", Encoding.UTF8, "application/json"),
        });
        using var partialClient = new HttpClient(partialHandler);
        var partialRes = await HubShare.ShareAsync(partialClient, "https://hub.example.com", Key, Fingerprint, 600_000,
            threeMarks, () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None);
        Assert.Equal(2, partialRes.Submitted);
        Assert.Equal(1, partialRes.Failed);
        Assert.Contains("takedown", partialRes.RejectionSummary, StringComparison.OrdinalIgnoreCase);

        // 4. Legacy non-batch Hub that rate-limits after 2 marks resumes and finishes mark #3 via confirmedKeys.
        int singleSent = 0;
        var legacyHandler = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == HubRequestSigning.SegmentsBatchPath)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            singleSent++;
            if (singleSent == 3)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"slow down"}""", Encoding.UTF8, "application/json"),
                };
                limited.Headers.Add("Retry-After", "60");
                return limited;
            }
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"id":"ok","status":"pending"}""", Encoding.UTF8, "application/json"),
            };
        });
        using var legacyClient = new HttpClient(legacyHandler);
        var confirmed = new HashSet<HubShare.SegmentKey>();
        var firstPass = await HubShare.ShareAsync(legacyClient, "https://legacy.example.com", Key, Fingerprint, 600_000,
            threeMarks, () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None, confirmedKeys: confirmed);
        Assert.Equal(2, firstPass.Submitted);
        Assert.Equal("HubRateLimited", firstPass.StoppedReason);
        Assert.Equal(2, confirmed.Count);

        var secondPass = await HubShare.ShareAsync(legacyClient, "https://legacy.example.com", Key, Fingerprint, 600_000,
            threeMarks, () => FixedNow, HubRequestSigning.NewNonce, CancellationToken.None, confirmedKeys: confirmed);
        Assert.Equal(1, secondPass.Submitted);
        Assert.Equal(2, secondPass.AlreadyShared);
        Assert.Null(secondPass.StoppedReason);
        Assert.Equal(3, confirmed.Count);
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
