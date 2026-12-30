using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Marking;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging.Abstractions;

namespace PluginTests;

/// <summary>
/// C-4 and the household bridge: a published household snapshot becomes native skip segments only when its exact bytes
/// are on the verified marking record, and a publish refreshes segments without overwriting other providers.
/// </summary>
[Trait("Category", "Plugin")]
public sealed class HouseholdSegmentTests : IDisposable
{
    private const long TwoHoursMs = 2 * 60 * 60 * 1000;
    private const string Actor = "jf:user:3b1c0000000000000000000000000001";
    private static readonly Guid ItemId = Guid.Parse("0b5e1a6c-2f4d-4e8a-9c3b-7d1e0f2a4b6c");
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cleanyfin-household-" + Guid.NewGuid().ToString("N"));
    private string Shelf => Path.Combine(_dir, "shelf");
    private string Record => Path.Combine(_dir, "marking");
    private string SnapshotPath => Path.Combine(Shelf, "snapshots", ItemId.ToString("N") + ".json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static AcceptedAnnotation Note(string name, string action, long start, long end, string category = "violence")
    {
        var a = new AcceptedAnnotation("home:t:" + name, new string('0', 64), category, 2, action, start, end);
        return a with { ContentSha256 = a.ComputeContentSha256() };
    }

    private static readonly AcceptedAnnotation[] Mixed =
    [
        Note("skip", "skip", 60_000, 70_000),
        Note("cut", "cut", 120_000, 125_000, "nudity"),
        Note("mute", "mute", 200_000, 201_000, "profanity"),
        Note("mark", "mark", 300_000, 310_000),
    ];

    private static byte[] SnapshotBytes(string rev, DateTimeOffset expires, Guid? item = null, params AcceptedAnnotation[] notes)
    {
        var id = (item ?? ItemId).ToString("N");
        var binding = new SourceBinding("home-A", id, id, new string('a', 64), 1_240_000, "review:test:1", "bind:" + id + ":e1",
            TwoHoursMs, "source-presentation-zero",
            [new TrackClock(0, "video", 1, 12800, 0, 0), new TrackClock(1, "audio", 1, 48000, 0, 0)]);
        var snapshot = new AcceptedAnnotationSnapshot(rev, PlanValidator.ReviewedCoverage, Now.AddMinutes(-5), expires, binding,
            (notes.Length == 0 ? Mixed : notes).ToImmutableArray());
        var bytes = MarkingDocuments.WriteSnapshot(snapshot);
        Assert.True(ResolverInputReader.ParseSnapshot(bytes).Accepted);
        return bytes;
    }

    /// <summary>What <see cref="MarkingService.Publish"/> leaves behind: the file, and its digest on the audit chain.</summary>
    private byte[] Publish(string rev, DateTimeOffset? expires = null, Guid? item = null, bool audited = true, params AcceptedAnnotation[] notes)
    {
        var bytes = SnapshotBytes(rev, expires ?? Now.AddDays(30), item, notes);
        Directory.CreateDirectory(Path.GetDirectoryName(SnapshotPath)!);
        File.WriteAllBytes(SnapshotPath, bytes);
        var store = new PluginMarkingStore(Record);
        if (audited)
        {
            store.AppendAudit(Now.AddMinutes(-5), Actor, AuditTypes.SnapshotPublish, rev, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }

        return bytes;
    }

    private HouseholdSnapshots Household(DateTimeOffset? at = null) => new(() => Shelf, () => Record, new FixedClock(at ?? Now));

    private async Task<(IReadOnlyList<MediaSegmentDto> Segments, RecordingHandler Hub)> Run(
        PluginConfiguration config, string hubBody = "{}", DateTimeOffset? at = null)
    {
        var hub = new RecordingHandler(_ => RecordingHandler.Reply(HttpStatusCode.OK, hubBody));
        var (library, state) = FakeLibrary.Create();
        state.Items[ItemId] = new TestVideo { Id = ItemId, RunTimeTicks = TwoHoursMs * TimeSpan.TicksPerMillisecond };
        var provider = new CleanyfinSegmentProvider(new FakeHttpClientFactory(hub), library,
            NullLogger<CleanyfinSegmentProvider>.Instance, () => config, Household(at));
        var segments = await provider.GetMediaSegments(new MediaSegmentGenerationRequest { ItemId = ItemId, ExistingSegments = [] }, CancellationToken.None);
        return (segments, hub);
    }

    private static PluginConfiguration LocalOnly(string? type = null, string categories = "") =>
        new() { ApiBaseUrl = "   ", SegmentType = type ?? "Commercial", SegmentCategories = categories };

    private static long[] Starts(IEnumerable<MediaSegmentDto> s) => s.Select(x => x.StartTicks / TimeSpan.TicksPerMillisecond).ToArray();

    // ---------------- the verified snapshot ----------------

    [Fact]
    public async Task AnAuditedSnapshotEmitsSkipAndCutButNeverMuteOrMark()
    {
        Publish("home:snap:1");
        var (segments, hub) = await Run(LocalOnly());

        Assert.Equal([60_000L, 120_000L], Starts(segments));
        Assert.All(segments, s => Assert.Equal(MediaSegmentType.Commercial, s.Type));
        Assert.All(segments, s => Assert.Equal(ItemId, s.ItemId));
        Assert.Equal(70_000 * TimeSpan.TicksPerMillisecond, segments[0].EndTicks);
        // A blank hub URL is household-only: nothing leaves the server.
        Assert.Empty(hub.Requests);
    }

    [Fact]
    public async Task ATamperedSnapshotIsRefused()
    {
        var bytes = Publish("home:snap:1");
        // Same length, one mark moved: the bytes no longer match the digest on the record.
        var text = System.Text.Encoding.UTF8.GetString(bytes).Replace("60000", "50000", StringComparison.Ordinal);
        File.WriteAllText(SnapshotPath, text);

        Assert.Equal(HouseholdSnapshots.Unaudited, Household().Read(ItemId).Refusal);
        Assert.Empty((await Run(LocalOnly())).Segments);
    }

    [Fact]
    public async Task ASnapshotWithNoPublishEventIsRefused()
    {
        Publish("home:snap:1", audited: false);
        Assert.Equal(HouseholdSnapshots.Unaudited, Household().Read(ItemId).Refusal);
        Assert.Empty((await Run(LocalOnly())).Segments);

        // No marking record at all is the same answer.
        Directory.Delete(Record, true);
        Assert.Equal(HouseholdSnapshots.Unaudited, Household().Read(ItemId).Refusal);
    }

    [Fact]
    public async Task AnExpiredSnapshotIsRefused()
    {
        Publish("home:snap:1", expires: Now.AddHours(1));
        Assert.NotNull(Household().Read(ItemId).Snapshot);
        Assert.Equal(HouseholdSnapshots.Expired, Household(Now.AddHours(1)).Read(ItemId).Refusal);
        Assert.Empty((await Run(LocalOnly(), at: Now.AddHours(2))).Segments);
    }

    [Fact]
    public void APublishThatFailedOnDiskIsRefused()
    {
        var bytes = Publish("home:snap:1");
        new PluginMarkingStore(Record).AppendAudit(Now.AddMinutes(-4), Actor, AuditTypes.SnapshotPublishFailed, "home:snap:1",
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
        Assert.Equal(HouseholdSnapshots.Unaudited, Household().Read(ItemId).Refusal);
    }

    [Fact]
    public void ABrokenAuditChainIsRefused()
    {
        Publish("home:snap:1");
        File.AppendAllText(Path.Combine(Record, "audit.jsonl"), "{\"not\":\"an event\"}\n");
        Assert.Equal(HouseholdSnapshots.AuditUnreadable, Household().Read(ItemId).Refusal);
    }

    [Fact]
    public void AnotherItemsSnapshotUnderThisNameIsRefused()
    {
        Publish("home:snap:1", item: Guid.Parse("11111111-1111-4111-8111-111111111111"));
        Assert.Equal(HouseholdSnapshots.OtherItem, Household().Read(ItemId).Refusal);
    }

    [Fact]
    public void NoSnapshotIsAbsentNotAnError()
    {
        Assert.Equal(HouseholdSnapshots.Absent, Household().Read(ItemId).Refusal);
        Assert.Equal(HouseholdSnapshots.Absent, new HouseholdSnapshots(() => null, () => null, TimeProvider.System).Read(ItemId).Refusal);
    }

    [Fact]
    public async Task LocalMarksKeepTheSpanAndCategoryLimits()
    {
        AcceptedAnnotation[] notes =
        [
            Note("long", "skip", 1_000_000, 1_000_000 + (10 * 60 * 1000) + 1), // longer than the span cap
            Note("gore", "cut", 30_000, 31_000, "gore"),
            Note("nude", "skip", 40_000, 41_000, "nudity"),
        ];
        Publish("home:snap:1", notes: notes);
        var (segments, _) = await Run(LocalOnly(categories: "nudity"));

        Assert.Equal([40_000L], Starts(segments));
        Assert.Equal(1, CleanyfinSegmentProvider.NativeSkipCount(
            notes, TwoHoursMs * TimeSpan.TicksPerMillisecond, CleanyfinSegmentProvider.ParseCategories("nudity")));
        Assert.Equal(2, CleanyfinSegmentProvider.NativeSkipCount(notes, TwoHoursMs * TimeSpan.TicksPerMillisecond, null));
    }

    [Fact]
    public async Task AnApprovedSceneEndingAtRoundedUpEditionDurationIsEmitted()
    {
        // A 23.976 fps film whose ffprobe duration has fractional milliseconds: EditionLayout.DurationMs rounds up to
        // 6_006_042 ms, while Jellyfin's RunTimeTicks (60_060_417_080) truncates down to 6_006_041 ms.
        const long durationUs = 6_006_041_708;
        const long runTimeTicks = durationUs * 10;
        var layout = new EditionLayout("matroska,webm", 0, durationUs,
            [new LayoutStream(0, "video", "h264", 1, 1000, 0), new LayoutStream(1, "audio", "aac", 1, 48000, 0)]);
        Assert.Equal(6_006_042, layout.DurationMs);

        var id = ItemId.ToString("N");
        var binding = new SourceBinding("home-A", id, id, new string('a', 64), 1_240_000, "review:test:1", "bind:" + id + ":e1",
            layout.DurationMs, "source-presentation-zero", layout.Clocks());
        AcceptedAnnotation[] notes =
        [
            Note("end-skip", "skip", 5_990_000, layout.DurationMs, "violence"),
            Note("end-mute", "mute", 6_000_000, layout.DurationMs, "profanity"),
        ];
        var snapshot = new AcceptedAnnotationSnapshot("home:snap:end", PlanValidator.ReviewedCoverage, Now.AddMinutes(-5),
            Now.AddDays(30), binding, notes.ToImmutableArray());
        var bytes = MarkingDocuments.WriteSnapshot(snapshot);
        Assert.True(ResolverInputReader.ParseSnapshot(bytes).Accepted);

        Directory.CreateDirectory(Path.GetDirectoryName(SnapshotPath)!);
        File.WriteAllBytes(SnapshotPath, bytes);
        new PluginMarkingStore(Record).AppendAudit(Now.AddMinutes(-5), Actor, AuditTypes.SnapshotPublish, "home:snap:end",
            Convert.ToHexStringLower(SHA256.HashData(bytes)));

        var hub = new RecordingHandler(_ => RecordingHandler.Reply(HttpStatusCode.OK, "{}"));
        var (library, state) = FakeLibrary.Create();
        var video = new TestVideo { Id = ItemId, RunTimeTicks = runTimeTicks };
        state.Items[ItemId] = video;
        var index = new Jellyfin.Plugin.Cleanyfin.Profiles.CleanyfinSegmentIndex(() => Record, Household());
        var provider = new CleanyfinSegmentProvider(new FakeHttpClientFactory(hub), library,
            NullLogger<CleanyfinSegmentProvider>.Instance, () => LocalOnly(), Household(), index);

        var segments = await provider.GetMediaSegments(
            new MediaSegmentGenerationRequest { ItemId = ItemId, ExistingSegments = [] }, CancellationToken.None);

        var skip = Assert.Single(segments);
        Assert.Equal(5_990_000 * TimeSpan.TicksPerMillisecond, skip.StartTicks);
        Assert.Contains(index.GetForItem(ItemId, video, LocalOnly())!,
            s => s.Action == CleanyfinSegmentProvider.MuteAction && s.StartTicks == 6_000_000 * TimeSpan.TicksPerMillisecond);

        // Fresh segment index without a prior scan (pre-scan fallback) must emit both as well.
        var freshIndex = new Jellyfin.Plugin.Cleanyfin.Profiles.CleanyfinSegmentIndex(() => Path.Combine(_dir, "empty-index"), Household());
        var fallback = freshIndex.GetForItem(ItemId, video, LocalOnly());
        Assert.NotNull(fallback);
        Assert.Equal(2, fallback!.Count);

        var report = new JsonObject();
        SegmentRefresh.Describe(report, snapshot, runTimeTicks, LocalOnly(), refreshed: true);
        Assert.Equal(1, (int)report["emittedSkipSegments"]!);
        Assert.Equal(1, (int)report["emittedMutes"]!);
    }

    // ---------------- merging with the hub ----------------

    [Fact]
    public async Task HubSegmentsMergeWithoutDuplicatingAnIdenticalSpan()
    {
        Publish("home:snap:1");
        var fp = "jf:" + ItemId.ToString("N");
        var body = new JsonObject
        {
            ["byFingerprint"] = new JsonObject
            {
                [fp] = new JsonArray(
                    new JsonObject { ["startMs"] = 60_000, ["endMs"] = 70_000, ["durationMs"] = TwoHoursMs, ["action"] = "skip", ["category"] = "violence" },
                    new JsonObject { ["startMs"] = 400_000, ["endMs"] = 405_000, ["durationMs"] = TwoHoursMs, ["action"] = "skip", ["category"] = "gore" },
                    new JsonObject { ["startMs"] = 500_000, ["endMs"] = 505_000, ["durationMs"] = TwoHoursMs, ["action"] = "cut", ["category"] = "gore" }),
            },
        }.ToJsonString();
        var (segments, hub) = await Run(new PluginConfiguration { ApiBaseUrl = "http://hub.test" }, body);

        Assert.Single(hub.Requests);
        // Household skip + cut, then the hub's one new skip; the hub's duplicate and its cut are not emitted again.
        Assert.Equal([60_000L, 120_000L, 400_000L], Starts(segments));
    }

    [Fact]
    public async Task AFailingHubStillLeavesTheHouseholdMarks()
    {
        Publish("home:snap:1");
        var (segments, _) = await Run(new PluginConfiguration { ApiBaseUrl = "http://hub.test" }, "<html>down</html>");
        Assert.Equal([60_000L, 120_000L], Starts(segments));
    }

    // ---------------- segment type ----------------

    [Fact]
    public void SegmentTypeDefaultsToCommercial()
    {
        Assert.Equal("Commercial", new PluginConfiguration().SegmentType);
        Assert.Equal(MediaSegmentType.Commercial, CleanyfinSegmentProvider.EffectiveSegmentType(new PluginConfiguration().SegmentType));
    }

    [Theory]
    [InlineData("Unknown", MediaSegmentType.Unknown)]
    [InlineData("unknown", MediaSegmentType.Unknown)]
    [InlineData(" Intro ", MediaSegmentType.Intro)]
    [InlineData("Outro", MediaSegmentType.Outro)]
    [InlineData("Preview", MediaSegmentType.Preview)]
    [InlineData("Recap", MediaSegmentType.Recap)]
    [InlineData(null, MediaSegmentType.Commercial)]
    [InlineData("", MediaSegmentType.Commercial)]
    [InlineData("Skip", MediaSegmentType.Commercial)]
    [InlineData("0", MediaSegmentType.Commercial)]
    [InlineData("5", MediaSegmentType.Commercial)]
    public void SegmentTypeIsOneOfTheListedNamesOrCommercial(string? configured, MediaSegmentType expected) =>
        Assert.Equal(expected, CleanyfinSegmentProvider.EffectiveSegmentType(configured));

    [Fact]
    public async Task UnknownIsAnOptInType()
    {
        Publish("home:snap:1");
        var (segments, _) = await Run(LocalOnly("Unknown"));
        Assert.All(segments, s => Assert.Equal(MediaSegmentType.Unknown, s.Type));
        Assert.Equal(2, segments.Count);
    }

    // ---------------- publish: refresh and report ----------------

    [Fact]
    public async Task PublishRefreshesSegmentsWithoutOverwritingOtherProviders()
    {
        var (manager, state) = FakeSegmentManager.Create();
        var (library, _) = FakeLibrary.Create();
        var video = new TestVideo { Id = ItemId };

        Assert.True(await SegmentRefresh.RunAsync(manager, library, video, null, CancellationToken.None));
        var refresh = Assert.Single(state.Refreshes);
        Assert.Same(video, refresh.Item);
        Assert.False(refresh.ForceOverwrite);
    }

    [Fact]
    public async Task AFailedRefreshIsReportedNotThrown()
    {
        var (manager, state) = FakeSegmentManager.Create();
        state.Fail = new InvalidOperationException("database busy");
        var (library, _) = FakeLibrary.Create();
        var video = new TestVideo { Id = ItemId };

        Assert.False(await SegmentRefresh.RunAsync(manager, library, video, null, CancellationToken.None));
        Assert.False(await SegmentRefresh.RunAsync(null, library, video, null, CancellationToken.None));
        Assert.Single(state.Refreshes);
    }

    [Fact]
    public void PublishReportsEmittedSkipsTypeAndRefresh()
    {
        var snapshot = ResolverInputReader.ParseSnapshot(SnapshotBytes("home:snap:1", Now.AddDays(1))).Value!;
        var result = new JsonObject { ["annotations"] = snapshot.Annotations.Length };
        SegmentRefresh.Describe(result, snapshot, TwoHoursMs * TimeSpan.TicksPerMillisecond,
            new PluginConfiguration { SegmentType = "Intro" }, refreshed: true);

        Assert.Equal(2, (int)result["emittedSkipSegments"]!);
        Assert.Equal(2, (int)result["notNativelySkippable"]!);
        Assert.Equal("Intro", (string)result["segmentType"]!);
        Assert.True((bool)result["segmentsRefreshed"]!);

        SegmentRefresh.Describe(result, snapshot, null, new PluginConfiguration { SegmentType = "bogus" }, refreshed: false);
        Assert.Equal("Commercial", (string)result["segmentType"]!);
        Assert.False((bool)result["segmentsRefreshed"]!);
    }

    [Fact]
    public void PublishCountsOnlyTheMutesThePlayersMayUse()
    {
        AcceptedAnnotation[] notes =
        [
            Note("m1", "mute", 10_000, 12_000, "profanity"), Note("m2", "mute", 20_000, 22_000, "crude"),
            Note("s1", "skip", 30_000, 40_000, "violence"), Note("n1", "mark", 50_000, 60_000, "crude"),
        ];
        var snapshot = ResolverInputReader.ParseSnapshot(SnapshotBytes("home:snap:1", Now.AddDays(1), null, notes)).Value!;
        int[] Counts(string categories)
        {
            var result = new JsonObject();
            SegmentRefresh.Describe(result, snapshot, TwoHoursMs * TimeSpan.TicksPerMillisecond,
                new PluginConfiguration { SegmentCategories = categories }, refreshed: true);
            return [(int)result["emittedSkipSegments"]!, (int)result["emittedMutes"]!, (int)result["notes"]!];
        }

        Assert.Equal([1, 2, 1], Counts(""));
        Assert.Equal([1, 1, 1], Counts("profanity, violence"));
        Assert.Equal([1, 0, 1], Counts("violence"));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
