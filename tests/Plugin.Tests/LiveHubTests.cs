using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Signing;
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

/// <summary>
/// The plugin's real submission path against the real Go hub: a signed mark is stored (201) under the user's key id,
/// and the same request replayed, or re-sent with one body byte changed, is refused (401).
/// </summary>
[Trait("Category", "LiveHub")]
public class LiveHubTests(ITestOutputHelper output)
{
    internal const string UrlVariable = "CLEANYFIN_LIVE_HUB_URL";

    /// <summary>Keeps a copy of every request the controller sends, then lets it through to the network.</summary>
    private sealed class Tap() : DelegatingHandler(new HttpClientHandler())
    {
        public List<SentRequest> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add(await SentRequest.Capture(request, cancellationToken));
            return await base.SendAsync(request, cancellationToken);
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
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = Results.NewContext() },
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
