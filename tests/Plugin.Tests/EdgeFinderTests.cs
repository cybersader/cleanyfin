using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Marking;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace PluginTests;

/// <summary>Skips cleanly when ffmpeg is not available on PATH (such as inside stock .NET SDK containers).</summary>
internal sealed class FfmpegFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> HasFfmpeg = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("ffmpeg", "-version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (p is null)
                return false;
            p.WaitForExit(3000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    });

    public FfmpegFactAttribute()
    {
        if (!HasFfmpeg.Value)
            Skip = "ffmpeg is not installed on PATH in this environment.";
    }
}

[Trait("Category", "Plugin")]
public sealed class EdgeFinderTests
{
    private const string ItemId = "00000000000000000000000000000042";

    // Minimal valid JPEG SOI + EOI bytes for fake-media tests.
    private static readonly byte[] TinyJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9];

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cleanyfin-edge-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static Governance Gov(Guid userId, params string[] roles) => new(
        "gov:edge:1",
        [new Member("jf:user:" + userId.ToString("N"), [.. roles])],
        [],
        new ApprovalSettings(true, 365));

    private static Video SampleVideo(string path = "/media/sample.mkv", long runtimeMs = 600_000) => new TestVideo
    {
        Id = Guid.ParseExact(ItemId, "N"),
        Name = "Synthetic Sample",
        Path = path,
        RunTimeTicks = runtimeMs * TimeSpan.TicksPerMillisecond,
    };

    private static HttpContext ContextWithJson(string json, CancellationToken aborted = default)
    {
        var ctx = Results.NewContext();
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        ctx.Request.ContentType = "application/json";
        if (aborted != default)
            ctx.RequestAborted = aborted;
        return ctx;
    }

    // ---------------- address classification ----------------

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.255.255.254", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("10.255.255.254", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.0.1", true)]
    [InlineData("192.168.255.254", true)]
    [InlineData("169.254.1.10", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.100.100.100", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd7a:115c:a1e0::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:10.0.0.5", true)]
    [InlineData("::ffff:172.20.1.2", true)]
    [InlineData("::ffff:192.168.1.9", true)]
    [InlineData("::ffff:169.254.10.1", true)]
    [InlineData("::ffff:100.64.5.6", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("93.184.216.34", false)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.128.0.0", false)]
    [InlineData("172.15.255.255", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.167.1.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2606:4700::1", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("::ffff:100.128.0.1", false)]
    public void ClassifiesAtHomeAndOutsideAddressesIncludingIpv4MappedIpv6(string ipText, bool expectedAtHome)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expectedAtHome, EdgeFinderNetwork.IsAtHomeAddress(ip));
    }

    [Fact]
    public void KeepsOnlyTheStrongestOfSeveralCloseCuts() =>
        Assert.Equal([13_917, 16_833, 20_000], FfmpegEdgeFinderMedia.KeepStrongestCuts(
            [(13_917, 3.9), (16_833, 6.6), (16_875, 3.6), (17_083, 5.1), (20_000, 12.0)]));

    [Fact]
    public void AnyOutsideResolvedIpMarksHostAsOutside()
    {
        Assert.True(EdgeFinderNetwork.AllAtHome([IPAddress.Parse("127.0.0.1"), IPAddress.Parse("192.168.1.5")]));
        Assert.False(EdgeFinderNetwork.AllAtHome([IPAddress.Parse("127.0.0.1"), IPAddress.Parse("93.184.216.34")]));
        Assert.False(EdgeFinderNetwork.AllAtHome([]));
    }

    // ---------------- settings, key file permissions, auth & visibility ----------------

    [Fact]
    public void EdgeFinderRoutesRequireAuthAndMatchContract()
    {
        foreach (var (name, attrType, template) in new[]
        {
            (nameof(MarkingController.GetEdgeFinderSettings), typeof(HttpGetAttribute), "edge-finder/settings"),
            (nameof(MarkingController.PutEdgeFinderSettings), typeof(HttpPutAttribute), "edge-finder/settings"),
            (nameof(MarkingController.FindEdgesPlan), typeof(HttpGetAttribute), "items/{itemId}/find-edges/plan"),
            (nameof(MarkingController.FindEdges), typeof(HttpPostAttribute), "items/{itemId}/find-edges"),
        })
        {
            var method = typeof(MarkingController).GetMethod(name)!;
            Assert.Empty(method.GetCustomAttributes(typeof(AllowAnonymousAttribute), false));
            var attr = method.GetCustomAttributes(attrType, false).Single();
            var actualTemplate = attrType == typeof(HttpGetAttribute) ? ((HttpGetAttribute)attr).Template
                : attrType == typeof(HttpPutAttribute) ? ((HttpPutAttribute)attr).Template
                : ((HttpPostAttribute)attr).Template;
            Assert.Equal(template, actualTemplate);
        }
    }

    [Fact]
    public async Task SettingsKeyPermissionsAndAuthBoundariesAreEnforced()
    {
        var dir = NewTempDir();
        try
        {
            var store = new EdgeFinderSettingsStore(() => dir);
            var audit = new EdgeFinderAuditLog(() => dir);
            var svc = new EdgeFinderService(store, audit, new FixedDnsResolver(IPAddress.Loopback), new FakeMedia([], _ => TinyJpeg));

            // API key refused on all 4 endpoints.
            var apiCtrl = new MarkingController(FakeAuth.ApiKey(), edgeFinderSettings: store, edgeFinderService: svc)
            {
                ControllerContext = new ControllerContext { HttpContext = ContextWithJson("{}") },
            };
            Assert.Equal(403, (await Results.Run(await apiCtrl.GetEdgeFinderSettings(), apiCtrl.HttpContext)).Status);
            apiCtrl.ControllerContext.HttpContext = ContextWithJson("{}");
            Assert.Equal(403, (await Results.Run(await apiCtrl.PutEdgeFinderSettings(), apiCtrl.HttpContext)).Status);
            apiCtrl.ControllerContext.HttpContext = Results.NewContext();
            Assert.Equal(403, (await Results.Run(await apiCtrl.FindEdgesPlan(ItemId), apiCtrl.HttpContext)).Status);
            apiCtrl.ControllerContext.HttpContext = ContextWithJson("""{"atMs":1000}""");
            Assert.Equal(403, (await Results.Run(await apiCtrl.FindEdges(ItemId), apiCtrl.HttpContext)).Status);

            // Non-admin marker cannot read or change settings, but can read plan; viewer cannot read plan or find edges.
            var marker = Results.NewUser("marker");
            var viewer = Results.NewUser("viewer");
            var admin = Results.NewUser("admin");

            var markerCtrl = new MarkingController(FakeAuth.Person(marker), edgeFinderSettings: store, edgeFinderService: svc)
            {
                ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
                EdgeFinderAdminOverride = _ => false,
                EdgeFinderAccessOverride = (_, u) => (SampleVideo(), Gov(u, Roles.Marker), false),
            };
            Assert.Equal(403, (await Results.Run(await markerCtrl.GetEdgeFinderSettings(), markerCtrl.HttpContext)).Status);
            markerCtrl.ControllerContext.HttpContext = ContextWithJson(
                """{"jobs":{"pictures":{"enabled":false,"address":"","model":"","outsideRule":"never"}}}""");
            Assert.Equal(403, (await Results.Run(await markerCtrl.PutEdgeFinderSettings(), markerCtrl.HttpContext)).Status);

            markerCtrl.ControllerContext.HttpContext = Results.NewContext();
            var planRes = await Results.Run(await markerCtrl.FindEdgesPlan(ItemId), markerCtrl.HttpContext);
            Assert.Equal(200, planRes.Status);
            Assert.DoesNotContain("/media/", planRes.Body, StringComparison.Ordinal);

            var viewerCtrl = new MarkingController(FakeAuth.Person(viewer), edgeFinderSettings: store, edgeFinderService: svc)
            {
                ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
                EdgeFinderAccessOverride = (_, u) => (SampleVideo(), Gov(u, Roles.Viewer), false),
            };
            Assert.Equal(403, (await Results.Run(await viewerCtrl.FindEdgesPlan(ItemId), viewerCtrl.HttpContext)).Status);
            viewerCtrl.ControllerContext.HttpContext = ContextWithJson("""{"atMs":1000}""");
            Assert.Equal(403, (await Results.Run(await viewerCtrl.FindEdges(ItemId), viewerCtrl.HttpContext)).Status);

            // Hidden item -> 404; filtered pointer -> 422.
            var hiddenCtrl = new MarkingController(FakeAuth.Person(marker), edgeFinderSettings: store, edgeFinderService: svc)
            {
                ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
                EdgeFinderAccessOverride = (_, u) => (null, Gov(u, Roles.Marker), false),
            };
            Assert.Equal(404, (await Results.Run(await hiddenCtrl.FindEdgesPlan(ItemId), hiddenCtrl.HttpContext)).Status);
            hiddenCtrl.ControllerContext.HttpContext = ContextWithJson("""{"atMs":1000}""");
            Assert.Equal(404, (await Results.Run(await hiddenCtrl.FindEdges(ItemId), hiddenCtrl.HttpContext)).Status);

            var ptrCtrl = new MarkingController(FakeAuth.Person(marker), edgeFinderSettings: store, edgeFinderService: svc)
            {
                ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
                EdgeFinderAccessOverride = (_, u) => (null, Gov(u, Roles.Marker), true),
            };
            var ptrPlan = await Results.Run(await ptrCtrl.FindEdgesPlan(ItemId), ptrCtrl.HttpContext);
            Assert.Equal(422, ptrPlan.Status);
            Assert.Contains("FilteredItemNotSupported", ptrPlan.Body, StringComparison.Ordinal);

            // Admin writes settings + key; key is owner-only (0600) in separate file and never returned.
            const string secretKey = "sk-test-never-leak-this-key-value";
            var adminCtrl = new MarkingController(FakeAuth.Person(admin), edgeFinderSettings: store, edgeFinderService: svc)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = ContextWithJson(
                        "{\"jobs\":{\"pictures\":{\"enabled\":true,\"address\":\"https://vision.example.test/secret/path/v1\",\"model\":\"vision-1\",\"outsideRule\":\"ask\",\"apiKey\":\"" + secretKey + "\"}}}"),
                },
                EdgeFinderAdminOverride = _ => true,
                EdgeFinderAccessOverride = (_, u) => (SampleVideo(), Gov(u, Roles.Admin), false),
            };
            var putRes = await Results.Run(await adminCtrl.PutEdgeFinderSettings(), adminCtrl.HttpContext);
            Assert.Equal(200, putRes.Status);
            Assert.DoesNotContain(secretKey, putRes.Body, StringComparison.Ordinal);
            Assert.True(JsonDocument.Parse(putRes.Body).RootElement.GetProperty("jobs").GetProperty("pictures").GetProperty("hasKey").GetBoolean());

            var settingsFileText = File.ReadAllText(Path.Combine(dir, EdgeFinderSettingsStore.SettingsFileName));
            Assert.DoesNotContain(secretKey, settingsFileText, StringComparison.Ordinal);

            var keyFilePath = Path.Combine(dir, EdgeFinderSettingsStore.PicturesKeyFileName);
            Assert.True(File.Exists(keyFilePath));
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(keyFilePath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            // Plan returns host only: never key, never URL path, never media path.
            adminCtrl.ControllerContext.HttpContext = Results.NewContext();
            var configuredPlan = await Results.Run(await adminCtrl.FindEdgesPlan(ItemId), adminCtrl.HttpContext);
            Assert.Equal(200, configuredPlan.Status);
            Assert.DoesNotContain(secretKey, configuredPlan.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("/secret/path", configuredPlan.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("/media/", configuredPlan.Body, StringComparison.Ordinal);
            var planJson = JsonDocument.Parse(configuredPlan.Body).RootElement;
            Assert.True(planJson.GetProperty("configured").GetBoolean());
            Assert.Equal("vision.example.test", planJson.GetProperty("host").GetString());
            Assert.Equal("ask", planJson.GetProperty("outsideRule").GetString());
            Assert.Equal(EdgeFinderSpan.MaxStills, planJson.GetProperty("maxStills").GetInt32());

            // Clearing the key deletes the file and reports hasKey: false.
            adminCtrl.ControllerContext.HttpContext = ContextWithJson(
                """{"jobs":{"pictures":{"enabled":true,"address":"https://vision.example.test/v1","model":"vision-1","outsideRule":"never","clearKey":true}}}""");
            var cleared = await Results.Run(await adminCtrl.PutEdgeFinderSettings(), adminCtrl.HttpContext);
            Assert.Equal(200, cleared.Status);
            Assert.False(JsonDocument.Parse(cleared.Body).RootElement.GetProperty("jobs").GetProperty("pictures").GetProperty("hasKey").GetBoolean());
            Assert.False(File.Exists(keyFilePath));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------------- fake model server: yes/no, garbage, refusal, slow, huge, redirect, error masking ----------------

    [Fact]
    public async Task FakeModelServerCoversYesNoWideningUnknownRefusalGarbageAndNonPictureCutsOnly()
    {
        var dir = NewTempDir();
        await using var server = new FakeModelServer();
        try
        {
            // Synthetic shot timeline with cuts at 50s, 70s, 73s, 80s, 110s, 120s, 140s.
            // Press at 76s: [70..73] is 3s cutaway (No), [50..70] is Match, [73..80] is Match, [80..110] is Unknown, [110..120] is No.
            var cuts = new long[] { 50_000, 70_000, 73_000, 80_000, 110_000, 120_000, 140_000 };
            var media = new FakeMedia(cuts, ms =>
            {
                // Encode timestamp in a tiny JPEG comment-like marker after SOI? Even simpler: map request index via server callback!
                return TinyJpeg;
            });

            // Track which sample timestamp was extracted so fake server answers per timestamp.
            var extractedMs = new ConcurrentQueue<long>();
            var trackingMedia = new FakeMedia(cuts, ms =>
            {
                extractedMs.Enqueue(ms);
                return TinyJpeg;
            });

            server.Handler = req =>
            {
                // Verify OpenAI-compatible payload structure and key header.
                Assert.Equal("/v1/chat/completions", req.Path);
                Assert.Equal("Bearer home-secret-key", req.Headers.GetValueOrDefault("authorization"));
                using var doc = JsonDocument.Parse(req.Body);
                Assert.Equal("test-vision", doc.RootElement.GetProperty("model").GetString());
                Assert.Equal(0, doc.RootElement.GetProperty("temperature").GetInt32());
                Assert.InRange(doc.RootElement.GetProperty("max_tokens").GetInt32(), 512, 4096); // room for models that reason first
                var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content");
                Assert.StartsWith("Does this film still show ", content[0].GetProperty("text").GetString(), StringComparison.Ordinal);
                Assert.StartsWith("data:image/jpeg;base64,", content[1].GetProperty("image_url").GetProperty("url").GetString(), StringComparison.Ordinal);

                extractedMs.TryDequeue(out var ms);
                // [50s..70s] -> match (yes)
                // [70s..73s] -> cutaway 3s (no)
                // [73s..80s] -> match (yes.)
                // [80s..110s] -> unknown (garbage + refusal)
                // [0..50s] -> no
                if (ms is >= 50_000 and < 70_000)
                    return FakeModelServer.ChatReply("yes");
                if (ms is >= 73_000 and < 80_000)
                    return FakeModelServer.ChatReply("Yes.");
                if (ms is >= 80_000 and < 110_000)
                    return ms < 95_000
                        ? FakeModelServer.ChatReply("I cannot assist with analyzing that image.")
                        : FakeModelServer.ChatRefusalReply("Content policy refusal");
                if (ms is >= 110_000 and < 120_000)
                    return FakeModelServer.ChatReply("purple banana 42");
                return FakeModelServer.ChatReply("no");
            };

            var store = new EdgeFinderSettingsStore(() => dir);
            var audit = new EdgeFinderAuditLog(() => dir);
            store.Save(new EdgeFinderSettingsUpdateRequest(
                new EdgeFinderPictureJobUpdate(true, $"{server.BaseUrl}/v1", "test-vision", "never", "home-secret-key", false)));

            var svc = new EdgeFinderService(store, audit, new FixedDnsResolver(IPAddress.Loopback), trackingMedia);
            var outcome = await svc.FindEdgesAsync(
                "jf:user:00000000000000000000000000000001",
                ItemId,
                "/media/movie.mkv",
                600_000,
                "ffmpeg",
                new FindEdgesRequest(76_000, "violence"),
                CancellationToken.None);

            Assert.Equal(200, outcome.StatusCode);
            Assert.NotNull(outcome.Suggestion);
            Assert.Equal("model", outcome.Suggestion!.Basis);
            Assert.True(outcome.Suggestion.Found);
            // Bridges the 3 s cutaway back to 50 s, and keeps going through every shot the model could not judge (80 to 120 s).
            Assert.Equal(50_000, outcome.Suggestion.StartMs);
            Assert.Equal(120_000, outcome.Suggestion.EndMs);
            Assert.True(outcome.Suggestion.Uncertain);
            Assert.True(outcome.SentStills > 0);
            Assert.Equal("127.0.0.1", outcome.Host);
            // At-home search writes NO edge-finder-audit.jsonl entry!
            Assert.False(File.Exists(Path.Combine(dir, EdgeFinderAuditLog.FileName)));

            // Non-picture category (profanity) uses cuts only and contacts the model server zero times.
            int beforeCount = server.RequestCount;
            var profanity = await svc.FindEdgesAsync(
                "jf:user:00000000000000000000000000000001",
                ItemId,
                "/media/movie.mkv",
                600_000,
                "ffmpeg",
                new FindEdgesRequest(76_000, "profanity"),
                CancellationToken.None);
            Assert.Equal(200, profanity.StatusCode);
            Assert.Equal("cuts", profanity.Suggestion!.Basis);
            Assert.Equal(0, profanity.SentStills);
            Assert.Null(profanity.Host);
            Assert.Equal(beforeCount, server.RequestCount);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task FakeModelServerRejectsRedirectHugeSlowAndMasksUpstreamErrors()
    {
        var dir = NewTempDir();
        await using var server = new FakeModelServer();
        await using var redirectTarget = new FakeModelServer();
        try
        {
            var store = new EdgeFinderSettingsStore(() => dir);
            var audit = new EdgeFinderAuditLog(() => dir);
            store.Save(new EdgeFinderSettingsUpdateRequest(
                new EdgeFinderPictureJobUpdate(true, $"{server.BaseUrl}/v1", "m", "never", null, false)));
            var media = new FakeMedia([10_000, 20_000], _ => TinyJpeg);

            // 1. Redirect is never followed.
            server.Handler = _ => new FakeHttpResponse(302, "", new Dictionary<string, string>
            {
                ["Location"] = $"{redirectTarget.BaseUrl}/v1/chat/completions",
            });
            var svc = new EdgeFinderService(store, audit, new FixedDnsResolver(IPAddress.Loopback), media,
                requestTimeout: TimeSpan.FromSeconds(5));
            var redir = await svc.FindEdgesAsync("jf:user:1", ItemId, "/m.mkv", 60_000, "ffmpeg", new(15_000, "nudity"), CancellationToken.None);
            Assert.Equal(502, redir.StatusCode);
            Assert.Equal("ModelRedirectRefused", redir.Refusal);
            Assert.Equal(0, redirectTarget.RequestCount);

            // 2. Huge body (> 64 KiB) is aborted cleanly.
            server.Handler = _ => new FakeHttpResponse(200, new string('A', 96 * 1024));
            var huge = await svc.FindEdgesAsync("jf:user:1", ItemId, "/m.mkv", 60_000, "ffmpeg", new(15_000, "nudity"), CancellationToken.None);
            Assert.Equal(502, huge.StatusCode);
            Assert.Equal("ModelResponseTooLarge", huge.Refusal);

            // 3. Slow server hits bounded timeout cleanly.
            server.AsyncHandler = async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return FakeModelServer.ChatReply("yes");
            };
            var fastTimeoutSvc = new EdgeFinderService(store, audit, new FixedDnsResolver(IPAddress.Loopback), media,
                requestTimeout: TimeSpan.FromMilliseconds(250), overallTimeout: TimeSpan.FromSeconds(5));
            var slow = await fastTimeoutSvc.FindEdgesAsync("jf:user:1", ItemId, "/m.mkv", 60_000, "ffmpeg", new(15_000, "nudity"), CancellationToken.None);
            Assert.Equal(504, slow.StatusCode);
            Assert.Equal("ModelTimeout", slow.Refusal);

            // 4. Upstream error text is never echoed to caller.
            server.AsyncHandler = null;
            server.Handler = _ => new FakeHttpResponse(500, """{"error":"INTERNAL_SECRET_DIAGNOSTIC_TOKEN"}""");
            var admin = Results.NewUser("admin");
            var ctrl = new MarkingController(FakeAuth.Person(admin), edgeFinderSettings: store, edgeFinderService: svc)
            {
                ControllerContext = new ControllerContext { HttpContext = ContextWithJson("""{"atMs":15000,"category":"nudity"}""") },
                EdgeFinderAccessOverride = (_, u) => (SampleVideo(), Gov(u, Roles.Admin), false),
                EdgeFinderFfmpegOverride = () => "ffmpeg",
                EdgeFinderSkipFileExistsCheck = true,
            };
            var errRes = await Results.Run(await ctrl.FindEdges(ItemId), ctrl.HttpContext);
            Assert.Equal(502, errRes.Status);
            Assert.DoesNotContain("INTERNAL_SECRET_DIAGNOSTIC_TOKEN", errRes.Body, StringComparison.Ordinal);
            Assert.Contains("ModelUnavailable", errRes.Body, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------------- DNS rebinding defense ----------------

    [Fact]
    public async Task ConnectCallbackUsesPinnedIpSoDnsChangeBetweenCheckAndConnectCannotBypassRule()
    {
        var dir = NewTempDir();
        await using var server = new FakeModelServer();
        try
        {
            server.Handler = _ => FakeModelServer.ChatReply("yes");
            var store = new EdgeFinderSettingsStore(() => dir);
            var audit = new EdgeFinderAuditLog(() => dir);
            store.Save(new EdgeFinderSettingsUpdateRequest(
                new EdgeFinderPictureJobUpdate(true, $"http://rebind.home.test:{server.Port}/v1", "m", "never", null, false)));

            // DNS returns 127.0.0.1 on the first lookup, and switches to public IP on any second lookup!
            var dns = new SwitchingDnsResolver(IPAddress.Loopback, IPAddress.Parse("93.184.216.34"));
            var dialedEndpoints = new List<IPEndPoint>();
            var svc = new EdgeFinderService(
                store,
                audit,
                dns,
                new FakeMedia([10_000, 20_000], _ => TinyJpeg),
                connectOverride: async (ep, ct) =>
                {
                    dialedEndpoints.Add(ep);
                    var sock = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    await sock.ConnectAsync(ep, ct);
                    return new NetworkStream(sock, ownsSocket: true);
                });

            var res = await svc.FindEdgesAsync("jf:user:1", ItemId, "/m.mkv", 30_000, "ffmpeg", new(15_000, "violence"), CancellationToken.None);
            Assert.Equal(200, res.StatusCode);
            Assert.Equal(1, dns.Calls);
            Assert.NotEmpty(dialedEndpoints);
            Assert.All(dialedEndpoints, ep => Assert.Equal(IPAddress.Loopback, ep.Address));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------------- outside rules, plain HTTP+key, audit log, untouched audit.jsonl, damaged log resilience ----------------

    [Fact]
    public async Task KeyConsentAndRuleStayWithTheHostTheyWereGivenForAndTheCountSurvivesFailure()
    {
        var dir = NewTempDir();
        await using var server = new FakeModelServer();
        try
        {
            var store = new EdgeFinderSettingsStore(() => dir);
            EdgeFinderSettingsUpdateRequest Set(string address, string rule, string? key = null) =>
                new(new EdgeFinderPictureJobUpdate(true, address, "m", rule, key, false));

            // A key is used only for the scheme, host and port it was entered for.
            Assert.True(store.Save(Set("https://api.a.test/v1", "never", "key-for-a")).HasKey);
            Assert.True(store.Save(Set("https://api.a.test/v2", "never")).HasKey);
            Assert.Equal("key-for-a", store.LoadForSearch().Key);
            Assert.False(store.Save(Set("https://api.b.test/v1", "never")).HasKey);
            Assert.Null(store.LoadForSearch().Key);
            Assert.False(store.Save(Set("https://api.a.test/v1", "never")).HasKey);

            var publicIp = IPAddress.Parse("93.184.216.34");
            var svc = new EdgeFinderService(store, new EdgeFinderAuditLog(() => dir), new FixedDnsResolver(publicIp),
                new FakeMedia([10_000, 13_000, 16_000, 20_000], _ => TinyJpeg),
                connectOverride: (_, ct) => ConnectToLoopbackAsync(server.Port, ct));
            var outside = $"http://api.outside.test:{server.Port}/v1";
            Task<EdgeFinderRunOutcome> Search() => svc.FindEdgesAsync("jf:user:1", ItemId, "/m.mkv", 30_000, "ffmpeg",
                new(15_000, "violence", ConfirmOutsideHost: "api.outside.test"), CancellationToken.None);
            int LoggedSent() => JsonDocument.Parse(File.ReadLines(Path.Combine(dir, EdgeFinderAuditLog.FileName)).Last())
                .RootElement.GetProperty("stillsSent").GetInt32();

            // Agreement for one host is not agreement for another.
            server.Handler = _ => FakeModelServer.ChatReply("yes");
            store.Save(Set($"http://api.other.test:{server.Port}/v1", "ask"));
            Assert.Equal("OutsideConfirmationRequired", (await Search()).Refusal);
            Assert.Equal(0, server.RequestCount);

            // Switching to "never" during a search stops it before the next still.
            store.Save(Set(outside, "ask"));
            server.Handler = _ => { store.Save(Set(outside, "never")); return FakeModelServer.ChatReply("yes"); };
            var stopped = await Search();
            Assert.Equal("EdgeFinderSettingsChanged", stopped.Refusal);
            Assert.Equal(1, stopped.SentStills);
            Assert.Equal(1, server.RequestCount);
            Assert.Equal(1, LoggedSent());

            // A failure after some stills reports how many had already gone out.
            store.Save(Set(outside, "ask"));
            var calls = 0;
            server.Handler = _ => ++calls < 3 ? FakeModelServer.ChatReply("yes") : throw new InvalidOperationException("dropped");
            var failed = await Search();
            Assert.Equal("ModelUnavailable", failed.Refusal);
            Assert.Equal(3, failed.SentStills);
            Assert.Equal(3, LoggedSent());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task OutsideRulesPlainHttpKeyAuditLifecycleAndMarkingStoreIsolation()
    {
        var dir = NewTempDir();
        await using var server = new FakeModelServer();
        try
        {
            // Seed a real PluginMarkingStore so audit.jsonl exists and we can prove its bytes never change.
            var markingStore = new PluginMarkingStore(dir);
            var sampleCapture = new Capture(
                "cap:edge-test-1",
                DateTimeOffset.UtcNow,
                "jf:user:00000000000000000000000000000001",
                "phone-remote",
                new CaptureTarget("srv:1", ItemId, ItemId),
                CaptureClock.Source,
                "point",
                15_000,
                null,
                new CaptureWindow(5_000, 5_000));
            markingStore.AppendCapture(sampleCapture, DateTimeOffset.UtcNow, sampleCapture.Author);
            var auditJsonlPath = Path.Combine(dir, "audit.jsonl");
            var originalAuditBytes = File.ReadAllBytes(auditJsonlPath);

            server.Handler = _ => FakeModelServer.ChatReply("yes");
            var store = new EdgeFinderSettingsStore(() => dir);
            var edgeAudit = new EdgeFinderAuditLog(() => dir);
            var publicIp = IPAddress.Parse("93.184.216.34");
            var media = new FakeMedia([10_000, 20_000], _ => TinyJpeg);

            // Connect override redirects the pinned outside IP to our local fake server so nothing leaves the machine.
            ValueTask<Stream> LoopbackTunnel(IPEndPoint ep, CancellationToken ct)
            {
                Assert.Equal(publicIp, ep.Address);
                return ConnectToLoopbackAsync(server.Port, ct);
            }

            var svc = new EdgeFinderService(store, edgeAudit, new FixedDnsResolver(publicIp), media, connectOverride: LoopbackTunnel);

            // 1. Outside rule "never" refuses and sends nothing.
            store.Save(new EdgeFinderSettingsUpdateRequest(
                new EdgeFinderPictureJobUpdate(true, $"http://api.outside.test:{server.Port}/v1", "m", "never", null, false)));
            var neverRes = await svc.FindEdgesAsync("jf:user:00000000000000000000000000000001", ItemId, "/m.mkv", 30_000, "ffmpeg",
                new(15_000, "violence", ConfirmOutsideHost: "api.outside.test"), CancellationToken.None);
            Assert.Equal(403, neverRes.StatusCode);
            Assert.Equal("OutsideModelNotAllowed", neverRes.Refusal);
            Assert.Equal(0, server.RequestCount);

            // 2. Outside rule "ask" without confirmOutside refuses and sends nothing.
            store.Save(new EdgeFinderSettingsUpdateRequest(
                new EdgeFinderPictureJobUpdate(true, $"http://api.outside.test:{server.Port}/v1", "m", "ask", null, false)));
            var askUnconfirmed = await svc.FindEdgesAsync("jf:user:00000000000000000000000000000001", ItemId, "/m.mkv", 30_000, "ffmpeg",
                new(15_000, "violence"), CancellationToken.None);
            Assert.Equal(409, askUnconfirmed.StatusCode);
            Assert.Equal("OutsideConfirmationRequired", askUnconfirmed.Refusal);
            Assert.Equal(0, server.RequestCount);

            // 3. Plain HTTP + API key to outside address is refused even when confirmed!
            store.Save(new EdgeFinderSettingsUpdateRequest(
                new EdgeFinderPictureJobUpdate(true, $"http://api.outside.test:{server.Port}/v1", "m", "always", "secret-outside-key", false)));
            var httpKey = await svc.FindEdgesAsync("jf:user:00000000000000000000000000000001", ItemId, "/m.mkv", 30_000, "ffmpeg",
                new(15_000, "violence", ConfirmOutsideHost: "api.outside.test"), CancellationToken.None);
            Assert.Equal(422, httpKey.StatusCode);
            Assert.Equal("InsecureOutsideKey", httpKey.Refusal);
            Assert.Equal(0, server.RequestCount);

            // 4. Audit write failure BEFORE first still refuses the search and sends NOTHING!
            store.Save(new EdgeFinderSettingsUpdateRequest(
                new EdgeFinderPictureJobUpdate(true, $"http://api.outside.test:{server.Port}/v1", "m", "ask", null, ClearKey: true)));
            var edgeAuditPath = Path.Combine(dir, EdgeFinderAuditLog.FileName);
            Directory.CreateDirectory(edgeAuditPath); // blocks FileMode.Append
            var auditFail = await svc.FindEdgesAsync("jf:user:00000000000000000000000000000001", ItemId, "/m.mkv", 30_000, "ffmpeg",
                new(15_000, "violence", ConfirmOutsideHost: "api.outside.test"), CancellationToken.None);
            Assert.Equal(503, auditFail.StatusCode);
            Assert.Equal("AuditUnavailable", auditFail.Refusal);
            Assert.Equal(0, server.RequestCount);
            Directory.Delete(edgeAuditPath);

            // 5. Confirmed outside search writes planned + completed entries with same searchId, owner-only permissions, no secrets/paths/titles.
            var confirmed = await svc.FindEdgesAsync("jf:user:00000000000000000000000000000001", ItemId, "/private/secret-film-title.mkv",
                30_000, "ffmpeg", new(15_000, "violence", ConfirmOutsideHost: "api.outside.test"), CancellationToken.None);
            Assert.Equal(200, confirmed.StatusCode);
            Assert.True(server.RequestCount > 0);
            Assert.True(File.Exists(edgeAuditPath));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(edgeAuditPath));
            }
            var lines = File.ReadAllLines(edgeAuditPath);
            Assert.Equal(2, lines.Length);
            var planned = JsonDocument.Parse(lines[0]).RootElement;
            var completed = JsonDocument.Parse(lines[1]).RootElement;
            Assert.Equal(1, planned.GetProperty("version").GetInt32());
            Assert.Equal(1, completed.GetProperty("version").GetInt32());
            Assert.Equal(planned.GetProperty("searchId").GetString(), completed.GetProperty("searchId").GetString());
            Assert.Equal("jf:user:00000000000000000000000000000001", planned.GetProperty("actor").GetString());
            Assert.Equal("pictures", planned.GetProperty("job").GetString());
            Assert.Equal(ItemId, planned.GetProperty("itemId").GetString());
            Assert.Equal("api.outside.test", planned.GetProperty("host").GetString());
            Assert.True(planned.GetProperty("stillsPlanned").GetInt32() >= confirmed.SentStills);
            Assert.Equal(confirmed.SentStills, completed.GetProperty("stillsSent").GetInt32());
            var allAuditText = File.ReadAllText(edgeAuditPath);
            Assert.DoesNotContain("secret-film-title", allAuditText, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-outside-key", allAuditText, StringComparison.Ordinal);
            Assert.DoesNotContain("yes", allAuditText, StringComparison.OrdinalIgnoreCase);

            // 6. audit.jsonl bytes are completely unchanged by outside searches.
            Assert.Equal(originalAuditBytes, File.ReadAllBytes(auditJsonlPath));

            // 7. If the second (post-send) audit write fails, the search result is STILL returned.
            server.Handler = _ =>
            {
                if (File.Exists(edgeAuditPath))
                {
                    File.Delete(edgeAuditPath);
                    Directory.CreateDirectory(edgeAuditPath);
                }
                return FakeModelServer.ChatReply("yes");
            };
            var secondWriteFailed = await svc.FindEdgesAsync("jf:user:00000000000000000000000000000001", ItemId, "/m.mkv",
                30_000, "ffmpeg", new(15_000, "violence", ConfirmOutsideHost: "api.outside.test"), CancellationToken.None);
            Assert.Equal(200, secondWriteFailed.StatusCode);
            Assert.True(secondWriteFailed.Suggestion!.Found);
            Directory.Delete(edgeAuditPath);

            // 8. A damaged edge-finder-audit.jsonl never stops PluginMarkingStore from opening.
            File.WriteAllText(edgeAuditPath, "{not valid json at all\n\0corrupt");
            var reopened = new PluginMarkingStore(dir);
            Assert.Single(reopened.Captures());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task EnforcesSingleFlightAndCancellationOnClientDisconnect()
    {
        var dir = NewTempDir();
        try
        {
            var store = new EdgeFinderSettingsStore(() => dir);
            var audit = new EdgeFinderAuditLog(() => dir);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingMedia = new BlockingMedia(started, release);

            var svc = new EdgeFinderService(store, audit, new FixedDnsResolver(IPAddress.Loopback), blockingMedia);
            using var firstCts = new CancellationTokenSource();
            var firstTask = svc.FindEdgesAsync("jf:user:1", ItemId, "/m.mkv", 60_000, "ffmpeg", new(15_000, "violence"), firstCts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Concurrent second search is refused immediately with 409 SearchAlreadyRunning.
            var second = await svc.FindEdgesAsync("jf:user:2", ItemId, "/m.mkv", 60_000, "ffmpeg", new(15_000, "violence"), CancellationToken.None);
            Assert.Equal(409, second.StatusCode);
            Assert.Equal("SearchAlreadyRunning", second.Refusal);

            // Client disconnect cancels the in-flight search cleanly and releases the slot.
            firstCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstTask);

            // Next search succeeds now that the slot is free.
            release.TrySetResult();
            var quickSvc = new EdgeFinderService(store, audit, new FixedDnsResolver(IPAddress.Loopback), new FakeMedia([10_000, 20_000], _ => TinyJpeg));
            var ok = await quickSvc.FindEdgesAsync("jf:user:1", ItemId, "/m.mkv", 60_000, "ffmpeg", new(15_000, "violence"), CancellationToken.None);
            Assert.Equal(200, ok.StatusCode);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>The trimmer snaps to cuts, so the answer must not pass off the search edge or a 5-second piece as one.</summary>
    [Fact]
    public async Task ShotsSayWhichOfThemBeginOnACameraCut()
    {
        var dir = NewTempDir();
        await using var server = new FakeModelServer();
        try
        {
            server.Handler = _ => FakeModelServer.ChatReply("no");
            var store = new EdgeFinderSettingsStore(() => dir);
            var svc = new EdgeFinderService(store, new EdgeFinderAuditLog(() => dir), new FixedDnsResolver(IPAddress.Loopback),
                new FakeMedia([10_000, 32_000], _ => TinyJpeg));

            async Task<(long Start, bool Cut)[]> Shots(string body)
            {
                var ctrl = new MarkingController(FakeAuth.Person(Results.NewUser("reviewer")), edgeFinderSettings: store, edgeFinderService: svc)
                {
                    ControllerContext = new ControllerContext { HttpContext = ContextWithJson(body) },
                    EdgeFinderAccessOverride = (_, u) => (SampleVideo(runtimeMs: 60_000), Gov(u, Roles.Admin, Roles.Reviewer), false),
                    EdgeFinderFfmpegOverride = () => "ffmpeg",
                    EdgeFinderSkipFileExistsCheck = true,
                };
                var res = await Results.Run(await ctrl.FindEdges(ItemId), ctrl.HttpContext);
                Assert.Equal(200, res.Status);
                return [.. JsonDocument.Parse(res.Body).RootElement.GetProperty("shots").EnumerateArray()
                    .Select(x => (x.GetProperty("startMs").GetInt64(), x.GetProperty("cutStart").GetBoolean()))];
            }

            Assert.Equal([(0, false), (10_000, true), (32_000, true)], await Shots("""{"atMs":15000}"""));

            store.Save(new EdgeFinderSettingsUpdateRequest(
                new EdgeFinderPictureJobUpdate(true, $"http://127.0.0.1:{server.Port}/v1", "m", "never", null, false)));
            var pieces = await Shots("""{"atMs":15000,"category":"nudity"}""");
            Assert.True(pieces.Length > 3);
            Assert.Equal([10_000, 32_000], pieces.Where(x => x.Cut).Select(x => x.Start));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------------- real FFmpeg tests on synthetic lavfi clip ----------------

    [FfmpegFact]
    public async Task RealFfmpegDetectsExactSourceClockCutsWhenSeekingAndExtractsBoundedInMemoryJpeg()
    {
        var dir = NewTempDir();
        try
        {
            var clipPath = Path.Combine(dir, "synthetic.mkv");
            await GenerateSyntheticClipAsync(clipPath);
            var filesBefore = Directory.GetFiles(dir).Order().ToArray();

            // Seek well into the file (15s to 40s) and verify reported cuts stay on exact source clock (20s, 27s, 35s).
            var cuts = await FfmpegEdgeFinderMedia.Shared.DetectCutsAsync("ffmpeg", clipPath, 15_000, 40_000, CancellationToken.None);
            Assert.Equal(3, cuts.Count);
            Assert.InRange(cuts[0], 19_850, 20_150);
            Assert.InRange(cuts[1], 26_850, 27_150);
            Assert.InRange(cuts[2], 34_850, 35_150);

            // Extract a still from the 640x360 clip and verify valid JPEG, max 512 px long side, zero temp files.
            var jpeg = await FfmpegEdgeFinderMedia.Shared.ExtractStillJpegAsync("ffmpeg", clipPath, 23_000, CancellationToken.None);
            Assert.NotNull(jpeg);
            Assert.Equal(0xFF, jpeg![0]);
            Assert.Equal(0xD8, jpeg[1]);
            var (width, height) = ReadJpegDimensions(jpeg);
            Assert.True(width > 0 && height > 0, "JPEG dimensions must be readable");
            Assert.True(Math.Max(width, height) <= 512, $"Long side {Math.Max(width, height)} exceeded 512 px");
            Assert.Equal(512, width);
            Assert.Equal(288, height);
            Assert.Equal(filesBefore, Directory.GetFiles(dir).Order().ToArray());

            // End-to-end with real FFmpeg + local fake model server (matches shots from 20s to 35s).
            await using var server = new FakeModelServer();
            var settingsDir = Path.Combine(dir, "marking");
            Directory.CreateDirectory(settingsDir);
            var store = new EdgeFinderSettingsStore(() => settingsDir);
            var audit = new EdgeFinderAuditLog(() => settingsDir);
            store.Save(new EdgeFinderSettingsUpdateRequest(
                new EdgeFinderPictureJobUpdate(true, $"{server.BaseUrl}/v1", "synthetic-vl", "never", null, false)));

            // Classify stills by decoding their dominant color? Even simpler: blue (20..27s) and smptebars (27..35s)
            // have distinct sizes/bytes from red/green/testsrc2, OR answer "yes" for shots whose midpoint is in [20..35s]
            // by wrapping FfmpegEdgeFinderMedia to record requested sample timestamps while still running real FFmpeg!
            var requestedSamples = new ConcurrentQueue<long>();
            var wrappedMedia = new ObservingFfmpegMedia(requestedSamples);
            server.Handler = _ =>
            {
                requestedSamples.TryDequeue(out var ms);
                return FakeModelServer.ChatReply(ms is >= 20_000 and < 35_000 ? "yes" : "no");
            };

            var svc = new EdgeFinderService(store, audit, new FixedDnsResolver(IPAddress.Loopback), wrappedMedia);
            var outcome = await svc.FindEdgesAsync("jf:user:1", ItemId, clipPath, 45_000, "ffmpeg",
                new(23_000, "violence"), CancellationToken.None);
            Assert.Equal(200, outcome.StatusCode);
            Assert.True(outcome.Suggestion!.Found);
            Assert.InRange(outcome.Suggestion.StartMs!.Value, 19_850, 20_150);
            Assert.InRange(outcome.Suggestion.EndMs!.Value, 34_850, 35_150);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------------- helpers ----------------

    private static async Task GenerateSyntheticClipAsync(string outputPath)
    {
        var info = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        string[] args =
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=red:s=640x360:r=25:d=10",
            "-f", "lavfi", "-i", "testsrc2=s=640x360:r=25:d=10",
            "-f", "lavfi", "-i", "color=c=blue:s=640x360:r=25:d=7",
            "-f", "lavfi", "-i", "smptebars=s=640x360:r=25:d=8",
            "-f", "lavfi", "-i", "color=c=green:s=640x360:r=25:d=10",
            "-filter_complex", "[0:v][1:v][2:v][3:v][4:v]concat=n=5:v=1:a=0[v]",
            "-map", "[v]", "-c:v", "mpeg4", "-q:v", "4", outputPath,
        ];
        foreach (var a in args)
            info.ArgumentList.Add(a);

        using var p = Process.Start(info)!;
        var err = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.True(p.ExitCode == 0, $"ffmpeg clip generation failed: {err}");
    }

    private static (int Width, int Height) ReadJpegDimensions(byte[] jpeg)
    {
        int i = 2;
        while (i + 4 < jpeg.Length)
        {
            if (jpeg[i] != 0xFF)
                break;
            while (i < jpeg.Length && jpeg[i] == 0xFF)
                i++;
            if (i >= jpeg.Length)
                break;
            byte marker = jpeg[i++];
            if (marker is 0xD8 or 0xD9)
                continue;
            if (i + 2 > jpeg.Length)
                break;
            int len = (jpeg[i] << 8) | jpeg[i + 1];
            if (marker is 0xC0 or 0xC1 or 0xC2 && i + 7 <= jpeg.Length)
            {
                int height = (jpeg[i + 3] << 8) | jpeg[i + 4];
                int width = (jpeg[i + 5] << 8) | jpeg[i + 6];
                return (width, height);
            }
            i += len;
        }
        return (0, 0);
    }

    private static async ValueTask<Stream> ConnectToLoopbackAsync(int port, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct);
        return new NetworkStream(socket, ownsSocket: true);
    }

    private sealed class FixedDnsResolver(params IPAddress[] ips) : IEdgeFinderDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Task.FromResult(ips);
    }

    private sealed class SwitchingDnsResolver(IPAddress first, IPAddress second) : IEdgeFinderDnsResolver
    {
        public int Calls { get; private set; }
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<IPAddress[]>(Calls == 1 ? [first] : [second]);
        }
    }

    private sealed class FakeMedia(IReadOnlyList<long> cuts, Func<long, byte[]?> still) : IEdgeFinderMedia
    {
        public Task<IReadOnlyList<long>> DetectCutsAsync(string ffmpegPath, string mediaPath, long windowStartMs, long windowEndMs, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<long>>(cuts.Where(c => c > windowStartMs && c < windowEndMs).ToArray());

        public Task<byte[]?> ExtractStillJpegAsync(string ffmpegPath, string mediaPath, long atMs, CancellationToken cancellationToken) =>
            Task.FromResult(still(atMs));
    }

    private sealed class ObservingFfmpegMedia(ConcurrentQueue<long> samples) : IEdgeFinderMedia
    {
        public Task<IReadOnlyList<long>> DetectCutsAsync(string ffmpegPath, string mediaPath, long windowStartMs, long windowEndMs, CancellationToken cancellationToken) =>
            FfmpegEdgeFinderMedia.Shared.DetectCutsAsync(ffmpegPath, mediaPath, windowStartMs, windowEndMs, cancellationToken);

        public async Task<byte[]?> ExtractStillJpegAsync(string ffmpegPath, string mediaPath, long atMs, CancellationToken cancellationToken)
        {
            var bytes = await FfmpegEdgeFinderMedia.Shared.ExtractStillJpegAsync(ffmpegPath, mediaPath, atMs, cancellationToken);
            if (bytes is not null)
                samples.Enqueue(atMs);
            return bytes;
        }
    }

    private sealed class BlockingMedia(TaskCompletionSource started, TaskCompletionSource release) : IEdgeFinderMedia
    {
        public async Task<IReadOnlyList<long>> DetectCutsAsync(string ffmpegPath, string mediaPath, long windowStartMs, long windowEndMs, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return [];
        }

        public Task<byte[]?> ExtractStillJpegAsync(string ffmpegPath, string mediaPath, long atMs, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(TinyJpeg);
    }

    private sealed record FakeHttpRequest(string Method, string Path, Dictionary<string, string> Headers, string Body);
    private sealed record FakeHttpResponse(int StatusCode, string Body, Dictionary<string, string>? Headers = null);

    /// <summary>Minimal loopback HTTP/1.1 test server supporting custom statuses, headers, slow and huge responses.</summary>
    private sealed class FakeModelServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private int _requests;

        public int Port { get; }
        public string BaseUrl => $"http://127.0.0.1:{Port}";
        public int RequestCount => Volatile.Read(ref _requests);
        public Func<FakeHttpRequest, FakeHttpResponse>? Handler { get; set; }
        public Func<FakeHttpRequest, CancellationToken, Task<FakeHttpResponse>>? AsyncHandler { get; set; }

        public FakeModelServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        public static FakeHttpResponse ChatReply(string text) =>
            new(200, JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content = text } } } }));

        public static FakeHttpResponse ChatRefusalReply(string refusal) =>
            new(200, JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content = (string?)null, refusal } } } }));

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var stream = client.GetStream();
                    var req = await ReadRequestAsync(stream, _cts.Token);
                    if (req is null)
                        return;
                    Interlocked.Increment(ref _requests);

                    FakeHttpResponse resp;
                    if (AsyncHandler is not null)
                        resp = await AsyncHandler(req, _cts.Token);
                    else if (Handler is not null)
                        resp = Handler(req);
                    else
                        resp = ChatReply("no");

                    var bodyBytes = Encoding.UTF8.GetBytes(resp.Body);
                    var sb = new StringBuilder();
                    sb.Append($"HTTP/1.1 {resp.StatusCode} OK\r\n");
                    sb.Append("Content-Type: application/json\r\n");
                    sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
                    sb.Append("Connection: close\r\n");
                    if (resp.Headers is not null)
                    {
                        foreach (var kv in resp.Headers)
                            sb.Append($"{kv.Key}: {kv.Value}\r\n");
                    }
                    sb.Append("\r\n");
                    var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    await stream.WriteAsync(headBytes, _cts.Token);
                    await stream.WriteAsync(bodyBytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
                catch
                {
                    // Client disconnected or test finished.
                }
            }
        }

        private static async Task<FakeHttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var ms = new MemoryStream();
            var buf = new byte[4096];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int n = await stream.ReadAsync(buf, ct);
                if (n <= 0)
                    return null;
                ms.Write(buf, 0, n);
                var data = ms.GetBuffer().AsSpan(0, (int)ms.Length);
                headerEnd = data.IndexOf("\r\n\r\n"u8);
            }

            var all = ms.ToArray();
            var headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
            var lines = headerText.Split("\r\n");
            var first = lines[0].Split(' ');
            var method = first[0];
            var path = first[1];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                    headers[lines[i][..colon].Trim().ToLowerInvariant()] = lines[i][(colon + 1)..].Trim();
            }

            int contentLen = headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var parsed) ? parsed : 0;
            int bodyStart = headerEnd + 4;
            var body = new byte[contentLen];
            int already = Math.Min(contentLen, all.Length - bodyStart);
            if (already > 0)
                Buffer.BlockCopy(all, bodyStart, body, 0, already);
            int offset = already;
            while (offset < contentLen)
            {
                int n = await stream.ReadAsync(body.AsMemory(offset, contentLen - offset), ct);
                if (n <= 0)
                    break;
                offset += n;
            }
            return new FakeHttpRequest(method, path, headers, Encoding.UTF8.GetString(body, 0, offset));
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }
}
