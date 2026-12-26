using System.Collections.Immutable;
using System.Text;
using Cleanyfin.Marking;

namespace Marking.Contract.Tests;

[Trait("Category", "Marking")]
public class EdgeFinderSpanTests
{
    [Fact]
    public void CutsOnlyFlagsEndsWhereOnlyTheSearchStopped()
    {
        var window = new SearchWindow(15_000, 135_000);
        var none = EdgeFinderSpan.SolveCutsOnly(EdgeFinderSpan.BuildShots(window, []), 75_000, 600_000);
        Assert.False(none.Found);
        var openEnd = EdgeFinderSpan.SolveCutsOnly(EdgeFinderSpan.BuildShots(window, [60_000]), 75_000, 600_000);
        Assert.True(openEnd is { Found: true, StartMs: 60_000, MayContinueBefore: false, MayContinueAfter: true });
        // The end of the film is a real end.
        Assert.False(EdgeFinderSpan.SolveCutsOnly(EdgeFinderSpan.BuildShots(window, [60_000]), 75_000, 135_000).MayContinueAfter);
    }

    [Fact]
    public void UncheckedShotsBeyondABriefCutawayMeanTheSceneMayContinue()
    {
        var window = new SearchWindow(0, 20_000);
        ImmutableArray<EdgeShot> shots = [new(0, 5_000, ShotVerdict.No), new(5_000, 10_000, ShotVerdict.Match),
            new(10_000, 12_000, ShotVerdict.No), new(12_000, 14_000, ShotVerdict.Unchecked), new(14_000, 20_000, ShotVerdict.Unchecked)];
        var result = EdgeFinderSpan.SolveFromVerdicts(shots, 7_000, window, 20_000);
        Assert.Equal(10_000, result.EndMs);
        Assert.True(result.MayContinueAfter);
        Assert.False(result.MayContinueBefore);
    }

    [Fact]
    public void InitialWindowCoversSixtySecondsBeforeAndAfterClampedToDuration()
    {
        var mid = EdgeFinderSpan.ComputeInitialWindow(180_000, 600_000);
        Assert.Equal(new SearchWindow(120_000, 240_000), mid);

        var nearStart = EdgeFinderSpan.ComputeInitialWindow(20_000, 600_000);
        Assert.Equal(new SearchWindow(0, 80_000), nearStart);

        var nearEnd = EdgeFinderSpan.ComputeInitialWindow(580_000, 600_000);
        Assert.Equal(new SearchWindow(520_000, 600_000), nearEnd);

        var shortClip = EdgeFinderSpan.ComputeInitialWindow(10_000, 25_000);
        Assert.Equal(new SearchWindow(0, 25_000), shortClip);
    }

    [Fact]
    public void WideningHappensOnceToAtMostFiveMinutesTotal()
    {
        var initial = new SearchWindow(240_000, 360_000); // 120s around 300s

        var beforeOnly = EdgeFinderSpan.ComputeWidenedWindow(initial, 300_000, 900_000, widenBefore: true, widenAfter: false);
        Assert.Equal(new SearchWindow(60_000, 360_000), beforeOnly);
        Assert.Equal(EdgeFinderSpan.MaxTotalWindowMs, beforeOnly.EndMs - beforeOnly.StartMs);

        var afterOnly = EdgeFinderSpan.ComputeWidenedWindow(initial, 300_000, 900_000, widenBefore: false, widenAfter: true);
        Assert.Equal(new SearchWindow(240_000, 540_000), afterOnly);
        Assert.Equal(EdgeFinderSpan.MaxTotalWindowMs, afterOnly.EndMs - afterOnly.StartMs);

        var both = EdgeFinderSpan.ComputeWidenedWindow(initial, 300_000, 900_000, widenBefore: true, widenAfter: true);
        Assert.Equal(new SearchWindow(150_000, 450_000), both);
        Assert.Equal(EdgeFinderSpan.MaxTotalWindowMs, both.EndMs - both.StartMs);

        // When one side hits 0, leftover budget goes to the other side while staying <= 5 minutes.
        var nearStartInit = new SearchWindow(20_000, 140_000);
        var nearStartBoth = EdgeFinderSpan.ComputeWidenedWindow(nearStartInit, 80_000, 900_000, widenBefore: true, widenAfter: true);
        Assert.Equal(new SearchWindow(0, 300_000), nearStartBoth);
        Assert.Equal(EdgeFinderSpan.MaxTotalWindowMs, nearStartBoth.EndMs - nearStartBoth.StartMs);
    }

    [Fact]
    public void LongShotsAreJudgedInPiecesSoAMissedCutDoesNotStretchTheScene()
    {
        ImmutableArray<EdgeShot> shortShot = [new(10_000, 20_000)];
        Assert.Equal(shortShot.ToArray(), EdgeFinderSpan.SplitLongShots(shortShot).ToArray());

        // A 60 s "shot" that hides the end of the scene at 31 s.
        var pieces = EdgeFinderSpan.SplitLongShots([new(10_000, 20_000), new(20_000, 80_000)]);
        Assert.Equal(13, pieces.Length);
        Assert.True(pieces[1].CutStart);
        Assert.All(pieces.Skip(2), p => Assert.False(p.CutStart));
        while (EdgeFinderSpan.NextShotToEvaluate(pieces, 25_000) is { } next)
            pieces = pieces.SetItem(next, pieces[next] with { Verdict = pieces[next].StillMs is >= 20_000 and < 31_000 ? ShotVerdict.Match : ShotVerdict.No });
        var result = EdgeFinderSpan.SolveFromVerdicts(pieces, 25_000, new SearchWindow(0, 80_000), 80_000);
        Assert.Equal(20_000, result.StartMs);
        Assert.InRange(result.EndMs!.Value, 31_000, 36_000);
        Assert.True(result is { EstimatedEnd: true, EstimatedStart: false, MayContinueAfter: false });
        Assert.True(pieces.Count(p => p.Verdict != ShotVerdict.Unchecked) <= 6);
    }

    [Fact]
    public void OnePieceWithoutAMatchDoesNotEndASceneInsideAnUncutShot()
    {
        var pieces = EdgeFinderSpan.SplitLongShots([new(0, 30_000)]);
        ShotVerdict[] verdicts = [ShotVerdict.Match, ShotVerdict.No, ShotVerdict.Match, ShotVerdict.No, ShotVerdict.No, ShotVerdict.Unchecked];
        pieces = [.. pieces.Select((p, i) => p with { Verdict = verdicts[i] })];
        var result = EdgeFinderSpan.SolveFromVerdicts(pieces, 2_000, new SearchWindow(0, 30_000), 30_000);
        Assert.InRange(result.EndMs!.Value, 15_000, 18_000);
        Assert.False(result.MayContinueAfter);
    }

    [Fact]
    public void RefusedPiecesDoNotEndTheSceneEarly()
    {
        var pieces = EdgeFinderSpan.SplitLongShots([new(0, 5_000), new(5_000, 35_000), new(35_000, 40_000), new(40_000, 50_000)]);
        while (EdgeFinderSpan.NextShotToEvaluate(pieces, 2_000) is { } next)
            pieces = pieces.SetItem(next, pieces[next] with
            {
                Verdict = pieces[next].StillMs switch { < 5_000 => ShotVerdict.Match, < 35_000 => ShotVerdict.Unknown, < 40_000 => ShotVerdict.Match, _ => ShotVerdict.No },
            });
        var result = EdgeFinderSpan.SolveFromVerdicts(pieces, 2_000, new SearchWindow(0, 50_000), 50_000);
        Assert.Equal(40_000, result.EndMs);
        Assert.True(result.Uncertain);
    }

    [Fact]
    public void RunningOutOfStillsBeforeTheLookbackEndsIsReported()
    {
        ImmutableArray<EdgeShot> shots = [new(0, 10_000), new(10_000, 20_000, ShotVerdict.No), new(20_000, 30_000, ShotVerdict.No)];
        var result = EdgeFinderSpan.SolveFromVerdicts(shots, 22_000, new SearchWindow(0, 30_000), 30_000);
        Assert.True(result is { Found: false, MayContinueBefore: true });
    }

    [Fact]
    public void CutsOnlyModeLooksBackBrieflyForReactionTime()
    {
        var window = new SearchWindow(0, 40_000);
        var shots = EdgeFinderSpan.BuildShots(window, [10_000, 18_000, 25_000]);

        // Press 1 s after cut at 18s: reaction look-back reaches 16s -> starts at 10s, ends at 25s.
        var latePress = EdgeFinderSpan.SolveCutsOnly(shots, 19_000);
        Assert.True(latePress.Found);
        Assert.Equal("cuts", latePress.Basis);
        Assert.Equal(10_000, latePress.StartMs);
        Assert.Equal(25_000, latePress.EndMs);

        // Press 5 s into shot [18s, 25s]: stays inside [18s, 25s].
        var midShot = EdgeFinderSpan.SolveCutsOnly(shots, 23_000);
        Assert.True(midShot.Found);
        Assert.Equal(18_000, midShot.StartMs);
        Assert.Equal(25_000, midShot.EndMs);
    }

    [Fact]
    public void AnchorLookbackFindsMatchWithinFifteenSecondsAndRefusesBeyondFifteenSeconds()
    {
        var window = new SearchWindow(0, 60_000);
        // Matching shot ends at 16s; press is at 30s (14s later -> within 15s).
        ImmutableArray<EdgeShot> within =
        [
            new(0, 10_000, ShotVerdict.No),
            new(10_000, 16_000, ShotVerdict.Match),
            new(16_000, 25_000, ShotVerdict.No),
            new(25_000, 35_000, ShotVerdict.No),
            new(35_000, 60_000, ShotVerdict.Unchecked),
        ];
        var found = EdgeFinderSpan.SolveFromVerdicts(within, 30_000, window, 600_000);
        Assert.True(found.Found);
        Assert.Equal(10_000, found.StartMs);
        Assert.Equal(16_000, found.EndMs);

        // Matching shot ends at 14s; press is at 30s (16s later -> outside 15s -> found = false).
        ImmutableArray<EdgeShot> tooFar =
        [
            new(0, 10_000, ShotVerdict.No),
            new(10_000, 14_000, ShotVerdict.Match),
            new(14_000, 25_000, ShotVerdict.No),
            new(25_000, 35_000, ShotVerdict.No),
            new(35_000, 60_000, ShotVerdict.Unchecked),
        ];
        var missed = EdgeFinderSpan.SolveFromVerdicts(tooFar, 30_000, window, 600_000);
        Assert.False(missed.Found);
        Assert.Null(missed.StartMs);
        Assert.Null(missed.EndMs);
    }

    [Fact]
    public void BridgesCutawayGapsUpToFourSecondsAndStopsAtLargerGaps()
    {
        var window = new SearchWindow(0, 60_000);
        // Gap of 4,000 ms is bridged; gap of 4,500 ms splits the scene.
        ImmutableArray<EdgeShot> shots =
        [
            new(0, 10_000, ShotVerdict.No),
            new(10_000, 15_000, ShotVerdict.Match),
            new(15_000, 19_000, ShotVerdict.No),      // 4,000 ms cutaway -> bridged!
            new(19_000, 25_000, ShotVerdict.Match),   // press here at 22s
            new(25_000, 29_500, ShotVerdict.No),      // 4,500 ms gap -> NOT bridged!
            new(29_500, 35_000, ShotVerdict.Match),
            new(35_000, 60_000, ShotVerdict.No),
        ];
        var res = EdgeFinderSpan.SolveFromVerdicts(shots, 22_000, window, 600_000);
        Assert.True(res.Found);
        Assert.Equal(10_000, res.StartMs);
        Assert.Equal(25_000, res.EndMs);
        Assert.False(res.Uncertain);
        Assert.False(res.MayContinueBefore);
        Assert.False(res.MayContinueAfter);
    }

    [Fact]
    public void AdjacentUnknownShotIsIncludedAndMarkedUncertain()
    {
        var window = new SearchWindow(0, 60_000);
        ImmutableArray<EdgeShot> shots =
        [
            new(0, 10_000, ShotVerdict.No),
            new(10_000, 16_000, ShotVerdict.Unknown),
            new(16_000, 24_000, ShotVerdict.Match),
            new(24_000, 30_000, ShotVerdict.No),
            new(30_000, 60_000, ShotVerdict.Unchecked),
        ];
        var res = EdgeFinderSpan.SolveFromVerdicts(shots, 20_000, window, 600_000);
        Assert.True(res.Found);
        Assert.Equal(10_000, res.StartMs);
        Assert.Equal(24_000, res.EndMs);
        Assert.True(res.Uncertain);
    }

    [Fact]
    public void MayContinueFlagsReflectWindowEdgesAndUncheckedNeighbors()
    {
        var window = new SearchWindow(60_000, 180_000);
        ImmutableArray<EdgeShot> touchesBoth =
        [
            new(60_000, 120_000, ShotVerdict.Match),
            new(120_000, 180_000, ShotVerdict.Match),
        ];
        var res = EdgeFinderSpan.SolveFromVerdicts(touchesBoth, 110_000, window, 600_000);
        Assert.True(res.Found);
        Assert.True(res.MayContinueBefore);
        Assert.True(res.MayContinueAfter);

        // At movie start (0) and movie end (180s), mayContinue is false.
        var fullMovie = new SearchWindow(0, 180_000);
        ImmutableArray<EdgeShot> fullShots = [new(0, 180_000, ShotVerdict.Match)];
        var fullRes = EdgeFinderSpan.SolveFromVerdicts(fullShots, 90_000, fullMovie, 180_000);
        Assert.False(fullRes.MayContinueBefore);
        Assert.False(fullRes.MayContinueAfter);
    }

    [Fact]
    public void OutwardEvaluationChecksPressThenLookbackThenStopsWhenNoMatch()
    {
        var window = new SearchWindow(0, 60_000);
        var shots = EdgeFinderSpan.BuildShots(window, [5_000, 15_000, 25_000, 35_000, 45_000]).ToArray();
        // Press at 30_000 -> shot index 3 ([25s, 35s]).
        Assert.Equal(3, EdgeFinderSpan.NextShotToEvaluate([.. shots], 30_000));
        shots[3] = shots[3] with { Verdict = ShotVerdict.No };

        // Next checks index 2 ([15s, 25s], ends 5s before 30s).
        Assert.Equal(2, EdgeFinderSpan.NextShotToEvaluate([.. shots], 30_000));
        shots[2] = shots[2] with { Verdict = ShotVerdict.No };

        // Index 1 ([5s, 15s]) ends at 15s -> exactly 15s before 30s -> checked!
        Assert.Equal(1, EdgeFinderSpan.NextShotToEvaluate([.. shots], 30_000));
        shots[1] = shots[1] with { Verdict = ShotVerdict.No };

        // Index 0 ([0, 5s]) ends 25s before 30s -> outside 15s -> stop! Do NOT waste stills on rest of window.
        Assert.Null(EdgeFinderSpan.NextShotToEvaluate([.. shots], 30_000));
    }

    [Fact]
    public void MergeWidenedShotsNeverSpreadsAnAnswerToNewFootage()
    {
        var oldWindow = new SearchWindow(60_000, 180_000);
        var newWindow = new SearchWindow(0, 300_000);
        ImmutableArray<EdgeShot> existing =
        [
            new(60_000, 90_000, ShotVerdict.Match),
            new(90_000, 180_000, ShotVerdict.Match),
        ];

        // No cut at 60s (real cut is at 50s); cut at 180s IS real; cut at 210s in suffix.
        var merged = EdgeFinderSpan.MergeWidenedShots(existing, oldWindow, newWindow, [20_000, 50_000], [180_000, 210_000]);
        Assert.Equal(
            [
                new EdgeShot(0, 20_000, ShotVerdict.Unchecked),
                new EdgeShot(20_000, 50_000, ShotVerdict.Unchecked),
                new EdgeShot(50_000, 60_000, ShotVerdict.Unchecked),
                new EdgeShot(60_000, 90_000, ShotVerdict.Match, CutStart: false),
                new EdgeShot(90_000, 180_000, ShotVerdict.Match),
                new EdgeShot(180_000, 210_000, ShotVerdict.Unchecked),
                new EdgeShot(210_000, 300_000, ShotVerdict.Unchecked),
            ],
            merged.ToArray());
    }

    [Fact]
    public void StrictRequestParsingEnforcesClosedSchemasAndAddressRules()
    {
        var validFind = MarkingRequests.ParseFindEdges(Encoding.UTF8.GetBytes("""{"atMs":12345,"category":"violence","confirmOutsideHost":"api.example.com"}"""));
        Assert.True(validFind.Accepted);
        Assert.Equal(12345, validFind.Value!.AtMs);
        Assert.Equal("violence", validFind.Value.Category);
        Assert.Equal("api.example.com", validFind.Value.ConfirmOutsideHost);

        // Non-picture core category is valid (runtime handles cuts-only).
        var profanity = MarkingRequests.ParseFindEdges(Encoding.UTF8.GetBytes("""{"atMs":5000,"category":"profanity"}"""));
        Assert.True(profanity.Accepted);
        Assert.Equal("profanity", profanity.Value!.Category);

        // Unknown category, unknown field, negative timestamp, float timestamp are all refused.
        Assert.Equal(MarkingRefusal.UnknownCategory, MarkingRequests.ParseFindEdges(Encoding.UTF8.GetBytes("""{"atMs":100,"category":"bogus"}""")).Reason);
        Assert.Equal(MarkingRefusal.UnknownField, MarkingRequests.ParseFindEdges(Encoding.UTF8.GetBytes("""{"atMs":100,"extra":1}""")).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseFindEdges(Encoding.UTF8.GetBytes("""{"atMs":-1}""")).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseFindEdges(Encoding.UTF8.GetBytes("""{"atMs":100.5}""")).Reason);

        // Settings validation: valid, unknown job, userinfo, non-http scheme, conflicting key/clearKey, enabled without model.
        var okSettings = MarkingRequests.ParseEdgeFinderSettings(Encoding.UTF8.GetBytes(
            """{"jobs":{"pictures":{"enabled":true,"address":"http://127.0.0.1:11434/v1/","model":"qwen2.5vl","outsideRule":"never","apiKey":"secret-val"}}}"""));
        Assert.True(okSettings.Accepted);
        Assert.Equal("http://127.0.0.1:11434/v1", okSettings.Value!.Pictures.Address);

        Assert.Equal(MarkingRefusal.UnknownField, MarkingRequests.ParseEdgeFinderSettings(Encoding.UTF8.GetBytes(
            """{"jobs":{"pictures":{"enabled":false,"address":"","model":"","outsideRule":"never"},"sound":{"enabled":false}}}""")).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseEdgeFinderSettings(Encoding.UTF8.GetBytes(
            """{"jobs":{"pictures":{"enabled":true,"address":"https://user:pass@api.example.com/v1","model":"m","outsideRule":"ask"}}}""")).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseEdgeFinderSettings(Encoding.UTF8.GetBytes(
            """{"jobs":{"pictures":{"enabled":true,"address":"ftp://example.com/v1","model":"m","outsideRule":"ask"}}}""")).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseEdgeFinderSettings(Encoding.UTF8.GetBytes(
            """{"jobs":{"pictures":{"enabled":true,"address":"https://api.example.com/v1?x=1","model":"m","outsideRule":"ask"}}}""")).Reason);
        Assert.Equal(MarkingRefusal.ConflictingInput, MarkingRequests.ParseEdgeFinderSettings(Encoding.UTF8.GetBytes(
            """{"jobs":{"pictures":{"enabled":true,"address":"https://api.example.com/v1","model":"m","outsideRule":"ask","apiKey":"k","clearKey":true}}}""")).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseEdgeFinderSettings(Encoding.UTF8.GetBytes(
            """{"jobs":{"pictures":{"enabled":true,"address":"","model":"m","outsideRule":"never"}}}""")).Reason);
    }
}
