using System.Net;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;

namespace PluginTests;

/// <summary>C-8: the fingerprint and segment routes act only for the signed-in person, on items that person may see.</summary>
[Trait("Category", "Plugin")]
public class ControllerTests
{
    private const long RuntimeMs = 2 * 60 * 60 * 1000;
    private static readonly Guid Visible = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid Restricted = Guid.Parse("66666666-7777-4888-9999-aaaaaaaaaaaa");
    private static readonly Guid ServerHidden = Guid.Parse("bbbbbbbb-cccc-4ddd-8eee-ffffffffffff");

    private readonly User _adult = Results.NewUser("adult");
    private readonly User _child = Results.NewUser("child");
    private readonly ILibraryManager _library;

    public ControllerTests()
    {
        (_library, var state) = FakeLibrary.Create();
        foreach (var id in new[] { Visible, Restricted, ServerHidden })
        {
            var video = new TestVideo { Id = id, RunTimeTicks = RuntimeMs * TimeSpan.TicksPerMillisecond };
            video.VisibleTo.Add(_adult.Id);
            if (id != Restricted)
            {
                video.VisibleTo.Add(_child.Id);
            }

            state.Items[id] = video;
        }

        // Outside the child's libraries: the user-scoped lookup itself returns nothing.
        state.HiddenFrom.Add((ServerHidden, _child.Id));
    }

    private static T WithContext<T>(T controller)
        where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = Results.NewContext() };
        return controller;
    }

    private static void AssertJson(string? contentType)
    {
        Assert.NotNull(contentType);
        Assert.StartsWith("application/json", contentType, StringComparison.Ordinal);
    }

    private static string Error(string body) => JsonDocument.Parse(body).RootElement.GetProperty("error").GetString()!;

    // ---------------- /Cleanyfin/Fingerprint ----------------

    private async Task<(int Status, string? ContentType, string Body)> Fingerprint(IAuthorizationContextFactory who, Guid item)
    {
        var c = WithContext(new FingerprintController(_library, who()));
        var r = await Results.Run(await c.GetFingerprint(item), c.HttpContext);
        return (r.Status, r.ContentType, r.Body);
    }

    private delegate MediaBrowser.Controller.Net.IAuthorizationContext IAuthorizationContextFactory();

    [Fact]
    public async Task FingerprintResolvesForAVisibleItem()
    {
        var (status, type, body) = await Fingerprint(() => FakeAuth.Person(_child), Visible);
        Assert.Equal(200, status);
        AssertJson(type);
        Assert.Equal("jf:" + Visible.ToString("N"), JsonDocument.Parse(body).RootElement.GetProperty("Fingerprint").GetString());
    }

    [Theory]
    [InlineData("restricted")]
    [InlineData("server-hidden")]
    [InlineData("missing")]
    public async Task ARestrictedUserGetsTheSame404AsForAMissingItem(string which)
    {
        var item = which switch { "restricted" => Restricted, "server-hidden" => ServerHidden, _ => Guid.NewGuid() };
        var (status, type, body) = await Fingerprint(() => FakeAuth.Person(_child), item);
        Assert.Equal(404, status);
        AssertJson(type);
        Assert.Equal("NotFound", Error(body));

        // The adult, whose access covers it, still resolves the restricted title.
        if (which == "restricted")
        {
            Assert.Equal(200, (await Fingerprint(() => FakeAuth.Person(_adult), item)).Status);
        }
    }

    [Fact]
    public async Task FingerprintRefusesAnApiKeyWithNoPerson()
    {
        var (status, type, body) = await Fingerprint(FakeAuth.ApiKey, Visible);
        Assert.Equal(403, status);
        AssertJson(type);
        Assert.Equal("NotAPerson", Error(body));
    }

    // ---------------- /Cleanyfin/Segments ----------------

    private static SubmitSegmentRequest Mark(Guid item, string submitter = "someone-elses-pseudonym") => new()
    {
        ItemId = item,
        StartMs = 60_000,
        EndMs = 90_000,
        Category = "nudity",
        Severity = 2,
        Action = "skip",
        SubmitterId = submitter,
    };

    private async Task<(int Status, string? ContentType, string Body, RecordingHandler Hub, Microsoft.AspNetCore.Http.IHeaderDictionary Headers)> Post(
        User user, SubmitSegmentRequest request, Func<HttpRequestMessage, HttpResponseMessage>? hub = null, PluginConfiguration? config = null)
    {
        var handler = new RecordingHandler(hub ?? (_ => RecordingHandler.Reply(HttpStatusCode.Created, """{"id":"seg-1","status":"pending"}""")));
        config ??= new PluginConfiguration { ApiBaseUrl = "http://hub.test/" };
        var c = WithContext(new SegmentsController(_library, new FakeHttpClientFactory(handler), FakeAuth.Person(user), () => config));
        var r = await Results.Run(await c.PostSegment(request, CancellationToken.None), c.HttpContext);
        return (r.Status, r.ContentType, r.Body, handler, r.Headers);
    }

    private static JsonElement Forwarded(RecordingHandler hub)
    {
        var sent = Assert.Single(hub.Requests);
        Assert.Equal("http://hub.test/api/v1/segments", sent.Uri.AbsoluteUri);
        return JsonDocument.Parse(sent.Body).RootElement;
    }

    [Fact]
    public async Task TheConfiguredSubmitterIsForwardedAndTheBodyValueIgnored()
    {
        var config = new PluginConfiguration { ApiBaseUrl = "http://hub.test", SubmitterId = " household-7 " };
        var (status, type, body, hub, headers) = await Post(_child, Mark(Visible), config: config);

        Assert.Equal(201, status);
        AssertJson(type);
        Assert.Equal("nosniff", headers["X-Content-Type-Options"].ToString());
        Assert.Equal("seg-1", JsonDocument.Parse(body).RootElement.GetProperty("id").GetString());
        var sent = Forwarded(hub);
        Assert.Equal("household-7", sent.GetProperty("submitterId").GetString());
        Assert.Equal("jf:" + Visible.ToString("N"), sent.GetProperty("fingerprint").GetString());
        Assert.Equal(RuntimeMs, sent.GetProperty("durationMs").GetInt64());
        Assert.DoesNotContain("someone-elses-pseudonym", hub.Requests[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAConfiguredSubmitterEachUserGetsAStableDerivedPseudonym()
    {
        string Sent(RecordingHandler h) => Forwarded(h).GetProperty("submitterId").GetString()!;

        var child1 = Sent((await Post(_child, Mark(Visible, "anonymous"))).Hub);
        var child2 = Sent((await Post(_child, Mark(Visible, "adult"))).Hub);
        var adult = Sent((await Post(_adult, Mark(Visible, "anonymous"))).Hub);

        Assert.Equal(child1, child2);
        Assert.NotEqual(child1, adult);
        Assert.Matches("^jfu-[0-9a-f]{24}$", child1);
        Assert.DoesNotContain(_child.Id.ToString("N"), child1, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("restricted")]
    [InlineData("server-hidden")]
    public async Task ARestrictedUserCannotSubmitForAnItemOutsideTheirAccess(string which)
    {
        var (status, type, body, hub, _) = await Post(_child, Mark(which == "restricted" ? Restricted : ServerHidden));
        Assert.Equal(404, status);
        AssertJson(type);
        Assert.Equal("NotFound", Error(body));
        Assert.Empty(hub.Requests);
    }

    [Theory]
    [InlineData(-1, 1_000)]
    [InlineData(5_000, 5_000)]
    [InlineData(0, RuntimeMs + 1)]
    public async Task ASpanOutsideTheItemIsRefusedBeforeTheHub(long start, long end)
    {
        var request = Mark(Visible);
        request.StartMs = start;
        request.EndMs = end;
        var (status, type, body, hub, _) = await Post(_adult, request);
        Assert.Equal(400, status);
        AssertJson(type);
        Assert.Equal("InvalidSpan", Error(body));
        Assert.Empty(hub.Requests);
    }

    [Fact]
    public async Task AJsonReplyLabelledHtmlIsRelayedAsJson()
    {
        var (status, type, body, _, _) = await Post(_adult, Mark(Visible),
            _ => RecordingHandler.Reply(HttpStatusCode.BadRequest, """{"error":"bad category"}""", "text/html"));
        Assert.Equal(400, status);
        AssertJson(type);
        Assert.Equal("bad category", Error(body));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "<script>alert(document.cookie)</script>", "text/html")]
    [InlineData(HttpStatusCode.InternalServerError, """{"error":"db at 10.0.0.5 down"}""", "application/json")]
    [InlineData(HttpStatusCode.Found, "{}", "application/json")]
    public async Task ANonJsonOrServerErrorReplyBecomesAFixedCode(HttpStatusCode upstream, string upstreamBody, string upstreamType)
    {
        var (status, type, body, _, _) = await Post(_adult, Mark(Visible), _ => RecordingHandler.Reply(upstream, upstreamBody, upstreamType));
        Assert.Equal(502, status);
        AssertJson(type);
        Assert.Equal("""{"error":"UpstreamInvalid"}""", body);
    }

    [Fact]
    public async Task AnUpstreamExceptionIsNotEchoed()
    {
        var (status, type, body, _, _) = await Post(_adult, Mark(Visible),
            _ => throw new HttpRequestException("Connection refused (hub-internal.corp.example:8080)"));
        Assert.Equal(502, status);
        AssertJson(type);
        Assert.Equal("""{"error":"UpstreamUnavailable"}""", body);
        Assert.DoesNotContain("hub-internal", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SegmentsRefusesAnApiKeyWithNoPerson()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("must not be called"));
        var c = WithContext(new SegmentsController(_library, new FakeHttpClientFactory(handler), FakeAuth.ApiKey(), () => null));
        var r = await Results.Run(await c.PostSegment(Mark(Visible), CancellationToken.None), c.HttpContext);
        Assert.Equal(403, r.Status);
        AssertJson(r.ContentType);
        Assert.Empty(handler.Requests);
    }
}
