using System.Collections.Immutable;
using System.Text;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;

namespace Marking.Contract.Tests;

[Trait("Category", "Marking")]
public sealed class FilterInteropTests
{
    private const string Reviewer = "jf:user:reviewer1";
    private const string Viewer = "jf:user:viewer1";
    private const string BindingRev = "bind:00000000000000000000000000000001:e1";

    private static Governance HouseholdGovernance() => new(
        "gov:test:1",
        [
            new Member(Reviewer, [Roles.Admin, Roles.Reviewer]),
            new Member(Viewer, [Roles.Viewer]),
        ],
        [],
        new ApprovalSettings(true, 365));

    private static Mark MakeMark(string id, long start, long end, string cat, int sev, string action, string? sub = null)
    {
        var m = new Mark(id, 1, BindingRev, start, end, Mark.ReviewerBounds, cat, sub, sev, action,
            MarkingService.Accepted, new([], "refined", Reviewer, MarkingService.HouseholdLicense), Reviewer, null);
        return m with { ContentSha256 = m.ComputeContentSha256() };
    }

    [Fact]
    public void McfExportAndParseRoundTripLosslessly()
    {
        var marks = new[]
        {
            MakeMark("mark:1", 12_345, 15_678, "profanity", 3, "mute"),
            MakeMark("mark:2", 754_000, 760_500, "violence", 2, "skip"),
            MakeMark("mark:3", 3_661_005, 3_665_200, "substance_use", 1, "mark"),
        };

        var mcf = FilterInterop.ExportMcf(marks, durationMs: 3_700_000);
        Assert.StartsWith("WEBVTT MovieContentFilter 1.1.0\n\nNOTE\nSTART 00:00:00.000\nEND 01:01:40.000\n\n", mcf);
        Assert.Contains("00:00:12.345 --> 00:00:15.678\nlanguage=high=audio\n\n", mcf);
        Assert.Contains("00:12:34.000 --> 00:12:40.500\nviolence=medium=both\n\n", mcf);
        Assert.DoesNotContain("drugs", mcf, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dialogue", mcf, StringComparison.OrdinalIgnoreCase);

        var report = FilterInterop.Parse(mcf, "auto");
        Assert.Equal("mcf", report.Format);
        Assert.Equal(2, report.TotalEntries);
        Assert.Equal(0, report.SkippedLines);

        Assert.Equal(12_345, report.Entries[0].StartMs);
        Assert.Equal(15_678, report.Entries[0].EndMs);
        Assert.Equal("profanity", report.Entries[0].Category);
        Assert.Equal(3, report.Entries[0].Severity);
        Assert.Equal("mute", report.Entries[0].Action);

        Assert.Equal(754_000, report.Entries[1].StartMs);
        Assert.Equal("violence", report.Entries[1].Category);
        Assert.Equal(2, report.Entries[1].Severity);
        Assert.Equal("skip", report.Entries[1].Action);
    }

    [Fact]
    public void ParsesUpstreamStyleMcfAndKodiEdlWithOverlapDetection()
    {
        const string upstreamMcf = """
            WEBVTT

            NOTE Upstream MCF sample

            00:01:10.000 --> 00:01:14.500
            Language / High / Mute

            00:05:00.000 --> 00:05:25.000
            Nudity, medium, skip
            """;

        var mcf = FilterInterop.Parse(upstreamMcf, "mcf", existingIntervals: [(70_000, 74_000)]);
        Assert.Equal(2, mcf.TotalEntries);
        Assert.Equal("profanity", mcf.Entries[0].Category);
        Assert.Equal(3, mcf.Entries[0].Severity);
        Assert.Equal("mute", mcf.Entries[0].Action);
        Assert.True(mcf.Entries[0].AlreadyCovered);
        Assert.Equal("nudity", mcf.Entries[1].Category);
        Assert.Equal(2, mcf.Entries[1].Severity);
        Assert.Equal("skip", mcf.Entries[1].Action);
        Assert.False(mcf.Entries[1].AlreadyCovered);

        // Unrecognized MCF categories must be skipped rather than silently coerced into profanity.
        const string unknownMcf = "WEBVTT\n\n00:00:10.000 --> 00:00:15.000\ngambling=medium=video\n";
        var skippedUnknown = FilterInterop.ParseMcf(unknownMcf);
        Assert.Equal(0, skippedUnknown.TotalEntries);
        Assert.Equal(1, skippedUnknown.SkippedLines);

        const string edl = """
            # Kodi/MPlayer EDL
            12.345 15.000 1
            120.500 135.250 0
            200.000 205.000 2
            210.000 215.000 9
            bad line ignored
            """;

        var parsedEdl = FilterInterop.Parse(edl, "auto");
        Assert.Equal("edl", parsedEdl.Format);
        Assert.Equal(3, parsedEdl.TotalEntries);
        Assert.Equal(2, parsedEdl.SkippedLines);
        Assert.Equal((12_345L, 15_000L, "mute", "profanity"),
            (parsedEdl.Entries[0].StartMs, parsedEdl.Entries[0].EndMs, parsedEdl.Entries[0].Action, parsedEdl.Entries[0].Category));
        Assert.Equal((120_500L, 135_250L, "skip"),
            (parsedEdl.Entries[1].StartMs, parsedEdl.Entries[1].EndMs, parsedEdl.Entries[1].Action));
        Assert.Equal("mark", parsedEdl.Entries[2].Action);
    }

    [Fact]
    public void EdlExportProducesStrictThreeColumnKodiFormatAndRoundTrips()
    {
        var marks = new[]
        {
            MakeMark("mark:1", 10_250, 12_500, "profanity", 2, "mute"),
            MakeMark("mark:2", 60_000, 75_000, "violence", 3, "skip"),
            MakeMark("mark:3", 90_000, 95_000, "substance_use", 1, "mark"),
        };

        var edl = FilterInterop.ExportEdl(marks);
        var lines = edl.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("10.250\t12.500\t1", lines[0]);
        Assert.Equal("60.000\t75.000\t0", lines[1]);
        Assert.Equal("90.000\t95.000\t2", lines[2]);

        var reparsed = FilterInterop.ParseEdl(edl);
        Assert.Equal(3, reparsed.TotalEntries);
        Assert.Equal("mute", reparsed.Entries[0].Action);
        Assert.Equal("skip", reparsed.Entries[1].Action);
        Assert.Equal("mark", reparsed.Entries[2].Action);
    }

    [Fact]
    public void ProposeFromImportAuditsRefusesCutAndValidatesRequests()
    {
        var store = new InMemoryMarkingStore();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var svc = new MarkingService(store, HouseholdGovernance(), Taxonomy.Empty, clock);

        Assert.Equal(MarkingRefusal.InvalidValue,
            svc.ProposeFromImport("mark:i1", BindingRev, new(1_000, 2_000, "profanity", null, 2, "mute"), "bad", Reviewer).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue,
            svc.ProposeFromImport("mark:i1", BindingRev, new(1_000, 2_000, "violence", null, 2, "cut"), "import:edl", Reviewer).Reason);
        Assert.Equal(MarkingRefusal.NotPermitted,
            svc.ProposeFromImport("mark:i1", BindingRev, new(1_000, 2_000, "profanity", null, 2, "mute"), "import:mcf", Viewer).Reason);

        var ok = svc.ProposeFromImport("mark:i1", BindingRev, new(1_000, 2_000, "profanity", null, 2, "mute"), "import:mcf", Reviewer);
        Assert.True(ok.Accepted);
        Assert.Equal("import:mcf", ok.Value!.Provenance.Method);
        Assert.Equal(MarkLicenses.ExternalImport, ok.Value.Provenance.License);
        Assert.Equal("proposed", ok.Value.State);
        Assert.True(MarkingDocuments.ParseMark(MarkingDocuments.WriteMark(ok.Value)).Accepted);

        var reqBad = MarkingRequests.ParseFilterImportMarks(Encoding.UTF8.GetBytes("""{"format":"edl","marks":[{"startMs":100,"endMs":200,"category":"violence","severity":2,"action":"cut"}]}"""));
        Assert.Equal(MarkingRefusal.InvalidValue, reqBad.Reason);

        var reqOk = MarkingRequests.ParseFilterImportMarks(Encoding.UTF8.GetBytes("""{"format":"mcf","marks":[{"startMs":100,"endMs":200,"category":"profanity","severity":3,"action":"mute"}]}"""));
        Assert.True(reqOk.Accepted);
        Assert.Equal("mcf", reqOk.Value!.Format);
        Assert.Equal("external", reqOk.Value.Origin);

        var reqSelf = MarkingRequests.ParseFilterImportMarks(Encoding.UTF8.GetBytes("""{"format":"mcf","origin":"self","marks":[{"startMs":100,"endMs":200,"category":"profanity","severity":3,"action":"mute"}]}"""));
        Assert.True(reqSelf.Accepted);
        Assert.Equal("self", reqSelf.Value!.Origin);

        var reqBadOrigin = MarkingRequests.ParseFilterImportMarks(Encoding.UTF8.GetBytes("""{"format":"mcf","origin":"cc0","marks":[{"startMs":100,"endMs":200,"category":"profanity","severity":3,"action":"mute"}]}"""));
        Assert.Equal(MarkingRefusal.InvalidValue, reqBadOrigin.Reason);
    }

    [Fact]
    public void ImportOriginPersistsLicenseAndSurvivesEditsAndAcceptanceWhileAllowingLocalPublishAndExport()
    {
        var store = new InMemoryMarkingStore();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var svc = new MarkingService(store, HouseholdGovernance(), Taxonomy.Empty, clock);

        // Omitted origin defaults closed to external-import.
        var ext = svc.ProposeFromImport("mark:ext", BindingRev, new(1_000, 2_000, "profanity", null, 2, "mute"), "import:mcf", Reviewer);
        Assert.True(ext.Accepted);
        Assert.Equal(MarkLicenses.ExternalImport, ext.Value!.Provenance.License);

        // Explicit self origin records household-original.
        var self = svc.ProposeFromImport("mark:self", BindingRev, new(5_000, 6_000, "profanity", null, 2, "mute"), "import:mcf", Reviewer, origin: "self");
        Assert.True(self.Accepted);
        Assert.Equal(MarkLicenses.HouseholdOriginal, self.Value!.Provenance.License);

        // Editing and accepting an external mark must NEVER wipe or downgrade its external-import license.
        var editedExt = svc.Edit("mark:ext", 1, new(1_100, 2_100, "profanity", null, 3, "skip"), Reviewer);
        Assert.True(editedExt.Accepted);
        Assert.Equal("refined", editedExt.Value!.Provenance.Method);
        Assert.Equal(MarkLicenses.ExternalImport, editedExt.Value.Provenance.License);
        Assert.True(svc.Accept("mark:ext", 2, Reviewer).Accepted);
        Assert.Equal(MarkLicenses.ExternalImport, store.FindMark("mark:ext")!.Provenance.License);

        // Self-created mark keeps household-original across edits and acceptance.
        var editedSelf = svc.Edit("mark:self", 1, new(5_100, 6_100, "profanity", null, 3, "mute"), Reviewer);
        Assert.True(editedSelf.Accepted);
        Assert.Equal(MarkLicenses.HouseholdOriginal, editedSelf.Value!.Provenance.License);
        Assert.True(svc.Accept("mark:self", 2, Reviewer).Accepted);

        // Legacy imported mark stored with household-private license gets upgraded to external-import on edit.
        var legacy = new Mark("mark:legacy", 1, BindingRev, 9_000, 10_000, Mark.ReviewerBounds,
            "profanity", null, 2, "mute", MarkingService.Proposed,
            new([], "import:edl", Reviewer, MarkLicenses.HouseholdPrivate), Reviewer, null);
        legacy = legacy with { ContentSha256 = legacy.ComputeContentSha256() };
        store.PutMark(legacy, clock.GetUtcNow(), Reviewer);
        var editedLegacy = svc.Edit("mark:legacy", 1, new(9_100, 10_100, "profanity", null, 2, "mute"), Reviewer);
        Assert.True(editedLegacy.Accepted);
        Assert.Equal(MarkLicenses.ExternalImport, editedLegacy.Value!.Provenance.License);

        // Local playback publish and local MCF/EDL export continue to include external marks.
        var binding = new SourceBinding("srv-1", "00000000000000000000000000000001", "00000000000000000000000000000001",
            new string('a', 64), 1_000_000, "review:1", BindingRev, 600_000, "source-presentation-zero",
            [new TrackClock(0, "video", 1, 1000, 0, 0)]);
        var published = svc.Publish(binding, Reviewer, "snap:ext:1");
        Assert.True(published.Accepted);
        Assert.Equal(2, published.Value!.Snapshot.Annotations.Length);

        var acceptedMarks = store.LatestMarks().Where(m => m.State == MarkingService.Accepted).ToArray();
        Assert.Contains("00:00:01.100 --> 00:00:02.100", FilterInterop.ExportMcf(acceptedMarks));
        Assert.Contains("1.100\t2.100\t0", FilterInterop.ExportEdl(acceptedMarks));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
