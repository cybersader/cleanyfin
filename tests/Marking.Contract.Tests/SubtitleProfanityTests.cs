using System.Collections.Immutable;
using System.Text;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;

namespace Marking.Contract.Tests;

[Trait("Category", "Marking")]
public sealed class SubtitleProfanityTests
{
    private const string Reviewer = "jf:user:reviewer1";
    private const string Viewer = "jf:user:viewer1";
    private const string BindingRev = "bind:00000000000000000000000000000001:e1";

    private static Governance HouseholdGovernance(bool selfApproval = true) => new(
        "gov:test:1",
        [
            new Member(Reviewer, [Roles.Admin, Roles.Reviewer]),
            new Member(Viewer, [Roles.Viewer]),
        ],
        [],
        new ApprovalSettings(selfApproval, 365));

    private static SourceBinding SampleBinding() => new(
        "srv-1",
        "00000000000000000000000000000001",
        "00000000000000000000000000000001",
        new string('a', 64),
        1_000_000,
        "review:1",
        BindingRev,
        600_000,
        "source-presentation-zero",
        [new TrackClock(0, "video", 1, 1000, 0, 0)]);

    [Fact]
    public void ParsesSrtAndVttWithTagsEntitiesAndBlocks()
    {
        const string vtt = """
            WEBVTT

            NOTE ignore this comment
            with multiple lines

            STYLE
            ::cue { color: white; }

            cue-1
            00:01.250 --> 00:03.500 align:start line:90%
            <i>What the</i> <b>hell</b> &amp; damn!

            01:02:03.05 --> 01:02:05.900
            {\an8}Don&apos;t touch that f***ing switch!
            """;

        var vttCues = SubtitleParser.Parse(vtt);
        Assert.Equal(2, vttCues.Length);
        Assert.Equal(1250, vttCues[0].StartMs);
        Assert.Equal(3500, vttCues[0].EndMs);
        Assert.Equal("What the hell & damn!", vttCues[0].Text);
        Assert.Equal(3_723_050, vttCues[1].StartMs);
        Assert.Equal(3_725_900, vttCues[1].EndMs);
        Assert.Equal("Don't touch that f***ing switch!", vttCues[1].Text);

        const string srt = "\uFEFF1\r\n00:00:10,000 --> 00:00:12,400\r\n<font color=\"#fff\">Bullshit</font>\r\nline two\r\n\r\n";
        var srtCues = SubtitleParser.Parse(srt);
        Assert.Single(srtCues);
        Assert.Equal(10_000, srtCues[0].StartMs);
        Assert.Equal(12_400, srtCues[0].EndMs);
        Assert.Equal("Bullshit line two", srtCues[0].Text);
    }

    [Fact]
    public void AvoidsScunthorpeAndSubstringFalsePositives()
    {
        var cues = new[]
        {
            new SubtitleCue(1, 1_000, 3_000, "A classic assassin sat in the cockpit watching a peacock near Scunthorpe."),
            new SubtitleCue(2, 4_000, 6_000, "Hello, assume you pass the scrap shell across the grass in class."),
            new SubtitleCue(3, 7_000, 9_000, "Charles Dickens described a prickly therapist with a bloody nose and a mishit."),
            new SubtitleCue(4, 10_000, 12_000, "Markdown *fun* and math 5*5 = 25 and *bass* notes should never trigger."),
        };

        var report = ProfanityScanner.Scan(cues, minSeverity: 1, padMs: 0);
        Assert.Equal(4, report.CueCount);
        Assert.Empty(report.Suggestions);
    }

    [Fact]
    public void CatchesWhisperMaskedTokensSlangAndSanitizesTinyCues()
    {
        var cues = new[]
        {
            new SubtitleCue(1, 1_000, 1_010, "That is s**t, b***h!"),
            new SubtitleCue(2, 2_000, 3_000, "Don't f*ck around, mfer."),
            new SubtitleCue(3, 4_000, 5_000, "Oh d**n, what a wanker and arsehole!"),
        };

        var report = ProfanityScanner.Scan(cues, minSeverity: 1, padMs: 0);
        Assert.Equal(3, report.Suggestions.Length);
        Assert.True(report.Suggestions[0].EndMs - report.Suggestions[0].StartMs >= 150);
        Assert.Contains("shit", report.Suggestions[0].MatchedTerms);
        Assert.Contains("bitch", report.Suggestions[0].MatchedTerms);
        Assert.Contains("fuck", report.Suggestions[1].MatchedTerms);
        Assert.Contains("motherfucker", report.Suggestions[1].MatchedTerms);
        Assert.Contains("damn", report.Suggestions[2].MatchedTerms);
        Assert.Contains("wanker", report.Suggestions[2].MatchedTerms);
        Assert.Contains("asshole", report.Suggestions[2].MatchedTerms);
    }

    [Fact]
    public void HandlesAdversarialBacktrackingInputInLinearTimeAndDropsPastRuntime()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var adversarial = new[]
        {
            new SubtitleCue(1, 1_000, 2_000, "m*f" + new string('*', 50_000) + "1"),
            new SubtitleCue(2, 3_000, 4_000, "n*" + new string('g', 50_000) + "1"),
            new SubtitleCue(3, 50_000, 52_000, "motherf***er and bulls**t and goddammit"),
        };
        var report = ProfanityScanner.Scan(adversarial, minSeverity: 1, padMs: 0, durationMs: 10_000);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1_000, $"Expected linear-time scan, took {sw.ElapsedMilliseconds} ms");
        // Cue 3 starts past durationMs (10s) so it is dropped; cues 1 & 2 do not match and finish fast.
        Assert.Empty(report.Suggestions);

        // Verify cue 3 matches when inside durationMs.
        var inRange = ProfanityScanner.Scan([adversarial[2]], minSeverity: 2, padMs: 0, durationMs: 60_000);
        Assert.Single(inRange.Suggestions);
        Assert.Contains("motherfucker", inRange.Suggestions[0].MatchedTerms);
        Assert.Contains("bullshit", inRange.Suggestions[0].MatchedTerms);
        Assert.Contains("goddamn", inRange.Suggestions[0].MatchedTerms);
    }

    [Fact]
    public void MatchesSeverityTiersCensoredSpellingsPaddingAndOverlaps()
    {
        var cues = new[]
        {
            new SubtitleCue(1, 100, 1_500, "Damn, what the hell happened?"),
            new SubtitleCue(2, 5_000, 7_000, "That is total sh*t, son of a bitch!"),
            new SubtitleCue(3, 10_000, 11_900, "Get out of the f***ing building!"),
        };

        // Min severity 2 skips mild cue 1, catches strong cue 2 and extreme cue 3.
        var strong = ProfanityScanner.Scan(cues, minSeverity: 2, padMs: 200, durationMs: 12_000,
            existingIntervals: [(4_500, 5_500)]);
        Assert.Equal(2, strong.Suggestions.Length);

        var s2 = strong.Suggestions[0];
        Assert.Equal(2, s2.CueIndex);
        Assert.Equal(4_800, s2.StartMs);
        Assert.Equal(7_200, s2.EndMs);
        Assert.Equal(2, s2.Severity);
        Assert.True(s2.AlreadyCovered);
        Assert.Contains("shit", s2.MatchedTerms);
        Assert.Contains("son of a bitch", s2.MatchedTerms);

        var s3 = strong.Suggestions[1];
        Assert.Equal(3, s3.CueIndex);
        Assert.Equal(9_800, s3.StartMs);
        Assert.Equal(12_000, s3.EndMs); // clamped to durationMs
        Assert.Equal(3, s3.Severity);
        Assert.False(s3.AlreadyCovered);
        Assert.Contains("fuck", s3.MatchedTerms);

        // Min severity 1 includes mild cue 1 clamped at 0.
        var mild = ProfanityScanner.Scan(cues, minSeverity: 1, padMs: 200);
        Assert.Equal(3, mild.Suggestions.Length);
        Assert.Equal(0, mild.Suggestions[0].StartMs);
        Assert.Equal(1, mild.Suggestions[0].Severity);
    }

    [Fact]
    public void ProposeFromSubtitleRoundTripsAcceptsAndPublishesCleanly()
    {
        var store = new InMemoryMarkingStore();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 19, 20, 0, 0, TimeSpan.Zero));
        var svc = new MarkingService(store, HouseholdGovernance(selfApproval: true), Taxonomy.Empty, clock);

        // Viewers cannot create subtitle marks; cut action is refused for cue-level suggestions.
        var deniedViewer = svc.ProposeFromSubtitle("mark:sub:1", BindingRev, new(1_000, 3_000, "profanity", null, 3, "skip"), Viewer);
        Assert.Equal(MarkingRefusal.NotPermitted, deniedViewer.Reason);

        var deniedCut = svc.ProposeFromSubtitle("mark:sub:1", BindingRev, new(1_000, 3_000, "profanity", null, 3, "cut"), Reviewer);
        Assert.Equal(MarkingRefusal.InvalidValue, deniedCut.Reason);

        // Valid skip mark starts proposed with provenance method auto:subtitle, then accepts and publishes.
        var created = svc.ProposeFromSubtitle("mark:sub:1", BindingRev, new(1_000, 3_000, "profanity", null, 3, "skip"), Reviewer);
        Assert.True(created.Accepted);
        var mark = created.Value!;
        Assert.Equal("proposed", mark.State);
        Assert.Equal("auto:subtitle", mark.Provenance.Method);
        Assert.Empty(mark.Provenance.From);
        Assert.Equal(Mark.ReviewerBounds, mark.BoundsSource);

        var reparsed = MarkingDocuments.ParseMark(MarkingDocuments.WriteMark(mark));
        Assert.True(reparsed.Accepted);

        var accepted = svc.Accept(mark.Ref, mark.Rev, Reviewer);
        Assert.True(accepted.Accepted);

        var published = svc.Publish(SampleBinding(), Reviewer, "snap:sub:1");
        Assert.True(published.Accepted);
        var ann = Assert.Single(published.Value!.Snapshot.Annotations);
        Assert.Equal("profanity", ann.Category);
        Assert.Equal("skip", ann.Action);
        Assert.Equal(1_000, ann.StartMs);
        Assert.Equal(3_000, ann.EndMs);
    }

    [Fact]
    public void RequestParsersValidateSubtitleScanMarksAndBatchAccept()
    {
        var okStream = MarkingRequests.ParseSubtitleScan(Encoding.UTF8.GetBytes("""{"streamIndex":2,"minSeverity":2,"padMs":150}"""));
        Assert.True(okStream.Accepted);
        Assert.Equal(2, okStream.Value!.StreamIndex);

        var bothGiven = MarkingRequests.ParseSubtitleScan(Encoding.UTF8.GetBytes("""{"streamIndex":2,"subtitleText":"WEBVTT"}"""));
        Assert.Equal(MarkingRefusal.ConflictingInput, bothGiven.Reason);

        var neitherGiven = MarkingRequests.ParseSubtitleScan(Encoding.UTF8.GetBytes("""{"minSeverity":2}"""));
        Assert.Equal(MarkingRefusal.ConflictingInput, neitherGiven.Reason);

        var cutMarks = MarkingRequests.ParseSubtitleMarks(Encoding.UTF8.GetBytes("""{"marks":[{"startMs":1000,"endMs":2000,"severity":2,"action":"cut"}]}"""));
        Assert.Equal(MarkingRefusal.InvalidValue, cutMarks.Reason);

        var okMarks = MarkingRequests.ParseSubtitleMarks(Encoding.UTF8.GetBytes("""{"marks":[{"startMs":1000,"endMs":2000,"severity":3,"action":"skip"}]}"""));
        Assert.True(okMarks.Accepted);
        Assert.Equal("profanity", okMarks.Value!.Marks[0].Category);

        var dupAccept = MarkingRequests.ParseAcceptBatch(Encoding.UTF8.GetBytes("""{"marks":[{"ref":"mark:1","rev":1},{"ref":"mark:1","rev":1}]}"""));
        Assert.Equal(MarkingRefusal.DuplicateReference, dupAccept.Reason);

        var okAccept = MarkingRequests.ParseAcceptBatch(Encoding.UTF8.GetBytes("""{"marks":[{"ref":"mark:1","rev":1},{"ref":"mark:2","rev":3}]}"""));
        Assert.True(okAccept.Accepted);
        Assert.Equal(2, okAccept.Value!.Marks.Length);
    }

    [Fact]
    public void StripsSpeakerPrefixesAndFlagsSdhBracketsAndWholeWordHomographs()
    {
        // Speaker prefixes at cue start or dialogue turns must never trigger false positives.
        var speakerOnly = new[]
        {
            new SubtitleCue(1, 1_000, 3_000, "DICK: Look out!"),
            new SubtitleCue(2, 4_000, 6_000, "- COCKNEY MAN: Blimey"),
            new SubtitleCue(3, 7_000, 9_000, "DR. DICK (O.S.): Stay back."),
            new SubtitleCue(4, 10_000, 12_000, "- DICK: Watch it! - COCKNEY MAN: Blimey"),
        };
        var speakerReport = ProfanityScanner.Scan(speakerOnly, minSeverity: 1, padMs: 0);
        Assert.Empty(speakerReport.Suggestions);

        // Genuine profanity after a speaker prefix matches only the spoken dialogue, keeping full preview text.
        var spokenAfterSpeaker = ProfanityScanner.Scan([new SubtitleCue(1, 1_000, 3_000, "DICK: What the fuck!")], minSeverity: 1, padMs: 0);
        var s = Assert.Single(spokenAfterSpeaker.Suggestions);
        Assert.Equal("fuck", Assert.Single(s.MatchedTerms));
        Assert.Empty(s.Flags);
        Assert.Equal("DICK: What the fuck!", s.PreviewText);

        // Non-homograph profanity before a colon ("Bullshit: you never called.") is preserved and flagged as speaker-prefix.
        var profanityBeforeColon = ProfanityScanner.Scan([new SubtitleCue(1, 1_000, 3_000, "Bullshit: you never called.")], minSeverity: 2, padMs: 0);
        var bs = Assert.Single(profanityBeforeColon.Suggestions);
        Assert.Equal("bullshit", Assert.Single(bs.MatchedTerms));
        Assert.Contains(ProfanityScanner.FlagSpeakerPrefix, bs.Flags);

        // Persisted review flags round-trip through mark-v1 serialization without storing subtitle text.
        var parsedWithFlags = MarkingRequests.ParseSubtitleMarks(Encoding.UTF8.GetBytes("""{"marks":[{"startMs":1000,"endMs":2000,"severity":2,"action":"skip","flags":["homograph","speaker-prefix"]}]}"""));
        Assert.True(parsedWithFlags.Accepted);
        var flagStore = new InMemoryMarkingStore();
        var flagSvc = new MarkingService(flagStore, HouseholdGovernance(selfApproval: true), Taxonomy.Empty, new FixedClock(new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero)));
        var flaggedMark = flagSvc.ProposeFromSubtitle("mark:sub:flag1", BindingRev, parsedWithFlags.Value!.Marks[0], Reviewer);
        Assert.True(flaggedMark.Accepted);
        var reparsedFlagged = MarkingDocuments.ParseMark(MarkingDocuments.WriteMark(flaggedMark.Value!));
        Assert.True(reparsedFlagged.Accepted);
        Assert.Equal(["homograph", "speaker-prefix"], reparsedFlagged.Value!.Provenance.Flags.ToArray());

        // The stored line holds only the fields v0.2.0 knows, so going back never locks a household out of its marks.
        var stored = MarkingDocuments.WriteStoredMark(flaggedMark.Value!);
        using (var line = System.Text.Json.JsonDocument.Parse(stored))
        {
            var provenance = line.RootElement.GetProperty("provenance");
            Assert.Equal(["from", "method", "by", "license"], provenance.EnumerateObject().Select(p => p.Name));
            Assert.Equal(["flag:homograph", "flag:speaker-prefix"], provenance.GetProperty("from").EnumerateArray().Select(r => r.GetString()));
        }
        var reopened = MarkingDocuments.ParseMark(stored).Value!;
        Assert.Equal(["homograph", "speaker-prefix"], reopened.Provenance.Flags.ToArray());
        Assert.Empty(reopened.Provenance.From);

        // SDH bracket matches are flagged "sdh" (and "homograph" when applicable), while spoken hits outside brackets are not flagged "sdh".
        var sdhCues = new[]
        {
            new SubtitleCue(1, 1_000, 2_000, "[cock crowing]"),
            new SubtitleCue(2, 3_000, 4_000, "(man shouts bullshit)"),
            new SubtitleCue(3, 5_000, 6_000, "[sighs] What the fuck!"),
        };
        var sdhReport = ProfanityScanner.Scan(sdhCues, minSeverity: 1, padMs: 0);
        Assert.Equal(3, sdhReport.Suggestions.Length);
        Assert.Contains(ProfanityScanner.FlagSdh, sdhReport.Suggestions[0].Flags);
        Assert.Contains(ProfanityScanner.FlagHomograph, sdhReport.Suggestions[0].Flags);
        Assert.Equal(ProfanityScanner.FlagSdh, Assert.Single(sdhReport.Suggestions[1].Flags));
        Assert.Empty(sdhReport.Suggestions[2].Flags);

        // All six whole-word homographs are flagged "homograph", including "fag" under the slur rule.
        var homographs = new[]
        {
            new SubtitleCue(1, 1_000, 2_000, "Hey Dick, come here."),
            new SubtitleCue(2, 3_000, 4_000, "Cock the hammer now."),
            new SubtitleCue(3, 5_000, 6_000, "To hell and back."),
            new SubtitleCue(4, 7_000, 8_000, "He rode an ass into Jerusalem."),
            new SubtitleCue(5, 9_000, 10_000, "Got a fag, mate?"),
            new SubtitleCue(6, 11_000, 12_000, "Here pussy cat."),
        };
        var homoReport = ProfanityScanner.Scan(homographs, minSeverity: 1, padMs: 0);
        Assert.Equal(6, homoReport.Suggestions.Length);
        Assert.All(homoReport.Suggestions, sug => Assert.Contains(ProfanityScanner.FlagHomograph, sug.Flags));

        // Unambiguous terms (e.g. dickhead, dumbass, faggot, fuck) do not get the homograph flag.
        var unambiguous = new[]
        {
            new SubtitleCue(1, 1_000, 2_000, "Total dickhead move."),
            new SubtitleCue(2, 3_000, 4_000, "What a dumbass."),
            new SubtitleCue(3, 5_000, 6_000, "Stop fucking around."),
        };
        var unambReport = ProfanityScanner.Scan(unambiguous, minSeverity: 1, padMs: 0);
        Assert.Equal(3, unambReport.Suggestions.Length);
        Assert.All(unambReport.Suggestions, sug => Assert.Empty(sug.Flags));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
