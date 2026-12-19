using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging.Abstractions;

namespace PluginTests;

/// <summary>C-2, C-3, C-9: what the provider asks the hub for, and which hub segments it lets through.</summary>
[Trait("Category", "Plugin")]
public class SegmentProviderTests
{
    private const long TwoHoursMs = 2 * 60 * 60 * 1000;
    private static readonly Guid ItemId = Guid.Parse("0b5e1a6c-2f4d-4e8a-9c3b-7d1e0f2a4b6c");
    private static readonly string Fp = "jf:" + ItemId.ToString("N");

    private static object Seg(long start, long end, string? action = "skip", string? category = "nudity") =>
        new { startMs = start, endMs = end, action, category };

    private static string Bucket(params object[] mine) => JsonSerializer.Serialize(new
    {
        prefix = CleanyfinSegmentProvider.HashFingerprint(Fp)[..5],
        byFingerprint = new Dictionary<string, object[]>
        {
            [Fp] = mine,
            // Someone else's title that shares the prefix: never ours to emit.
            ["osh:00000000deadbeef"] = [Seg(1_000, 2_000)],
        },
    });

    private static async Task<(IReadOnlyList<MediaSegmentDto> Segments, RecordingHandler Handler)> Run(
        string hubBody, long? runtimeMs = TwoHoursMs, PluginConfiguration? config = null, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new RecordingHandler(_ => RecordingHandler.Reply(status, hubBody));
        var (library, state) = FakeLibrary.Create();
        state.Items[ItemId] = new TestVideo { Id = ItemId, RunTimeTicks = runtimeMs * TimeSpan.TicksPerMillisecond };
        config ??= new PluginConfiguration { ApiBaseUrl = "http://hub.test" };
        var provider = new CleanyfinSegmentProvider(
            new FakeHttpClientFactory(handler), library, NullLogger<CleanyfinSegmentProvider>.Instance, () => config);
        var segments = await provider.GetMediaSegments(new MediaSegmentGenerationRequest { ItemId = ItemId, ExistingSegments = [] }, CancellationToken.None);
        return (segments, handler);
    }

    [Fact]
    public void HashMatchesTheHubsLowercaseSha256()
    {
        // Known vector: SHA-256("abc"). The Go hub stores hex.EncodeToString(sha256.Sum256(fp)).
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", CleanyfinSegmentProvider.HashFingerprint("abc"));
    }

    [Fact]
    public async Task LookupSendsOnlyAFiveCharacterHashPrefix()
    {
        var (segments, handler) = await Run(Bucket(Seg(60_000, 90_000)));

        var hash = CleanyfinSegmentProvider.HashFingerprint(Fp);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"http://hub.test/api/v1/segments/hash/{hash[..5]}", request.Uri.AbsoluteUri);
        foreach (var leak in new[] { Fp, Uri.EscapeDataString(Fp), ItemId.ToString("N"), ItemId.ToString(), hash, hash[..6] })
        {
            Assert.DoesNotContain(leak, request.Uri.OriginalString, StringComparison.OrdinalIgnoreCase);
        }

        // Only the exact fingerprint's segment comes back, not the neighbour that shares the prefix.
        var only = Assert.Single(segments);
        Assert.Equal(ItemId, only.ItemId);
        Assert.Equal(60_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(90_000 * TimeSpan.TicksPerMillisecond, only.EndTicks);
        // The default type: Wholphin skips Commercial segments and ignores Unknown ones.
        Assert.Equal(MediaSegmentType.Commercial, only.Type);
    }

    [Fact]
    public async Task OutOfRangeAndOverflowingSpansAreDropped()
    {
        var (segments, _) = await Run(Bucket(
            Seg(-1, 5_000),                                  // negative start
            Seg(10_000, 10_000),                             // empty
            Seg(20_000, 10_000),                             // reversed
            Seg(TwoHoursMs - 5_000, TwoHoursMs + 1),         // ends after the runtime
            Seg(0, 99_999_999),                              // the whole-film takeover from C-2
            Seg(1_000_000, 1_000_000 + 10 * 60 * 1000 + 1),  // longer than 10 minutes
            Seg(long.MaxValue / 2, long.MaxValue),           // would overflow StartMs * TicksPerMillisecond
            Seg(long.MinValue, 0),
            Seg(30_000, 40_000)));                           // the one legitimate span

        var only = Assert.Single(segments);
        Assert.Equal(30_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
        Assert.Equal(40_000 * TimeSpan.TicksPerMillisecond, only.EndTicks);
    }

    [Fact]
    public async Task ASpanOverTwentyPercentOfAShortRuntimeIsDropped()
    {
        const long episodeMs = 20 * 60 * 1000; // 20% = 4 minutes
        var (segments, _) = await Run(Bucket(Seg(0, 4 * 60 * 1000 + 1), Seg(60_000, 60_000 + 4 * 60 * 1000)), episodeMs);

        var only = Assert.Single(segments);
        Assert.Equal(60_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
    }

    [Fact]
    public async Task WithoutARuntimeTheAbsoluteCapAndOverflowGuardStillHold()
    {
        var (segments, _) = await Run(
            Bucket(Seg(long.MaxValue - 1_000, long.MaxValue), Seg(0, 10 * 60 * 1000 + 1), Seg(5_000, 6_000)),
            runtimeMs: null);

        var only = Assert.Single(segments);
        Assert.Equal(5_000 * TimeSpan.TicksPerMillisecond, only.StartTicks);
    }

    [Fact]
    public async Task MixedActionsEmitOnlySkip()
    {
        var (segments, _) = await Run(Bucket(
            Seg(1_000, 2_000, "skip"),
            Seg(3_000, 4_000, "mark"),
            Seg(5_000, 6_000, "mute"),
            Seg(7_000, 8_000, null),
            Seg(9_000, 10_000, "skip-all"),
            Seg(11_000, 12_000, "SKIP")));

        Assert.Equal(
            new[] { 1_000L, 11_000L }.Select(ms => ms * TimeSpan.TicksPerMillisecond),
            segments.Select(s => s.StartTicks));
    }

    [Fact]
    public async Task ConfiguredCategoriesFilterSkips()
    {
        var config = new PluginConfiguration { ApiBaseUrl = "http://hub.test", SegmentCategories = " gore , Nudity " };
        var (segments, _) = await Run(
            Bucket(Seg(1_000, 2_000, category: "nudity"), Seg(3_000, 4_000, category: "profanity"), Seg(5_000, 6_000, category: null), Seg(7_000, 8_000, category: "gore")),
            config: config);

        Assert.Equal(
            new[] { 1_000L, 7_000L }.Select(ms => ms * TimeSpan.TicksPerMillisecond),
            segments.Select(s => s.StartTicks));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>")]
    [InlineData(HttpStatusCode.OK, "{\"byFingerprint\":null}")]
    public async Task AFailingHubMeansNoSegmentsAndNoThrow(HttpStatusCode status, string body)
    {
        var (segments, _) = await Run(body, status: status);
        Assert.Empty(segments);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankHubUrlMeansNoLookupAtAll(string blank)
    {
        var (segments, handler) = await Run(Bucket(Seg(60_000, 90_000)), config: new PluginConfiguration { ApiBaseUrl = blank });
        Assert.Empty(handler.Requests);
        Assert.Empty(segments);
    }

    [Fact]
    public async Task HubSegmentsUseTheConfiguredType()
    {
        var (segments, _) = await Run(Bucket(Seg(60_000, 90_000)), config: new PluginConfiguration { ApiBaseUrl = "http://hub.test", SegmentType = "Recap" });
        Assert.Equal(MediaSegmentType.Recap, Assert.Single(segments).Type);
    }

    [Fact]
    public async Task AnOversizedHubReplyIsRefused()
    {
        var huge = Bucket(Enumerable.Range(0, 120_000).Select(i => Seg(1_000, 2_000)).ToArray());
        Assert.True(huge.Length > CleanyfinSegmentProvider.MaxResponseBytes);
        var (segments, _) = await Run(huge);
        Assert.Empty(segments);
    }
}
