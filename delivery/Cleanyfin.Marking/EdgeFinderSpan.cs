using System.Collections.Immutable;

namespace Cleanyfin.Marking;

public enum ShotVerdict
{
    Unchecked,
    Match,
    No,
    Unknown,
}

/// <summary>A shot, or one piece of a long shot. <c>CutStart</c> is false when it starts inside a shot, not on a camera cut.</summary>
public sealed record EdgeShot(long StartMs, long EndMs, ShotVerdict Verdict = ShotVerdict.Unchecked, bool CutStart = true)
{
    /// <summary>Where the one still for this shot is taken.</summary>
    public long StillMs => StartMs + (EndMs - StartMs) / 2;
}

public sealed record SearchWindow(long StartMs, long EndMs);

public sealed record EdgeSuggestion(
    long? StartMs,
    long? EndMs,
    string Basis,
    bool Found,
    bool MayContinueBefore,
    bool MayContinueAfter,
    bool Uncertain,
    ImmutableArray<EdgeShot> Shots,
    bool EstimatedStart = false,
    bool EstimatedEnd = false);

/// <summary>
/// Pure windowing, shot construction, still sampling, and scene-boundary logic for the edge finder.
/// Contains no I/O, networking, or media decoding so every rule in docs/design/edge-finder.md can be tested directly.
/// </summary>
public static class EdgeFinderSpan
{
    public const long InitialHalfWindowMs = 60_000;
    public const long MaxTotalWindowMs = 300_000;
    public const long AnchorLookbackMs = 15_000;
    public const long MaxGapMs = 4_000;
    /// <summary>Inside one uncut shot, a single piece without a match doesn't end the scene; two in a row do.</summary>
    public const long MaxGapInsideShotMs = 6_500;
    public const long LongShotThresholdMs = 10_000;
    public const long LongShotIntervalMs = 5_000;
    public const long NoModelReactionLookbackMs = 3_000;
    public const int MaxStills = 24;

    public static readonly ImmutableArray<string> SupportedPictureCategories =
        ["nudity", "sex_scene", "violence", "gore", "disturbing", "substance_use"];

    public static bool SupportsPictureModel(string? category) =>
        category is not null && SupportedPictureCategories.Contains(category);

    public static string VerdictName(ShotVerdict verdict) => verdict switch
    {
        ShotVerdict.Match => "match",
        ShotVerdict.No => "no",
        ShotVerdict.Unknown => "unknown",
        _ => "unchecked",
    };

    /// <summary>First search covers 60 s before the press and 60 s after, clamped to [0, durationMs].</summary>
    public static SearchWindow ComputeInitialWindow(long atMs, long? durationMs)
    {
        var clampedAt = ClampToDuration(atMs, durationMs);
        var start = Math.Max(0, clampedAt - InitialHalfWindowMs);
        var end = clampedAt + InitialHalfWindowMs;
        if (durationMs is > 0 && end > durationMs.Value)
            end = durationMs.Value;
        if (end <= start)
            end = start + 1;
        return new SearchWindow(start, end);
    }

    /// <summary>
    /// Widens the initial window once to at most 5 minutes (300 s) total. When only one side reached the edge,
    /// that side receives the available expansion budget; when both sides reached their edges, expansion splits evenly
    /// and any unused budget from hitting 0 or durationMs rolls over to the other side.
    /// </summary>
    public static SearchWindow ComputeWidenedWindow(SearchWindow initial, long atMs, long? durationMs, bool widenBefore, bool widenAfter)
    {
        var currentLen = Math.Max(0, initial.EndMs - initial.StartMs);
        var budget = Math.Max(0, MaxTotalWindowMs - currentLen);
        if (budget == 0 || (!widenBefore && !widenAfter))
            return initial;

        long start = initial.StartMs;
        long end = initial.EndMs;

        if (widenBefore && !widenAfter)
        {
            start = Math.Max(0, start - budget);
        }
        else if (!widenBefore && widenAfter)
        {
            end = AddClamped(end, budget, durationMs);
        }
        else
        {
            long halfBefore = budget / 2;
            long halfAfter = budget - halfBefore;

            long actualBefore = Math.Min(start, halfBefore);
            long unusedBefore = halfBefore - actualBefore;

            long wantedAfter = halfAfter + unusedBefore;
            long newEnd = AddClamped(end, wantedAfter, durationMs);
            long actualAfter = newEnd - end;
            long unusedAfter = wantedAfter - actualAfter;

            start = Math.Max(0, start - actualBefore - unusedAfter);
            end = newEnd;
        }

        if (end - start > MaxTotalWindowMs)
        {
            var clampedAt = ClampToDuration(atMs, durationMs);
            start = Math.Max(0, clampedAt - MaxTotalWindowMs / 2);
            end = AddClamped(start, MaxTotalWindowMs, durationMs);
        }

        return new SearchWindow(start, end);
    }

    /// <summary>Partitions [window.StartMs, window.EndMs] into contiguous shots along strictly interior cut times.</summary>
    public static ImmutableArray<EdgeShot> BuildShots(SearchWindow window, IEnumerable<long> cutTimesMs)
    {
        if (window.EndMs <= window.StartMs)
            return [];

        var cuts = cutTimesMs
            .Where(t => t > window.StartMs && t < window.EndMs)
            .Distinct()
            .Order()
            .ToArray();

        var builder = ImmutableArray.CreateBuilder<EdgeShot>(cuts.Length + 1);
        long prev = window.StartMs;
        foreach (var cut in cuts)
        {
            builder.Add(new EdgeShot(prev, cut));
            prev = cut;
        }
        builder.Add(new EdgeShot(prev, window.EndMs));
        return builder.MoveToImmutable();
    }

    /// <summary>
    /// Splits unchecked shots longer than 10 s into pieces of about 5 s that are judged one by one. A long "shot" often
    /// hides a cut or a slow fade the detector missed, so one matching still must not stand for all of it.
    /// </summary>
    public static ImmutableArray<EdgeShot> SplitLongShots(ImmutableArray<EdgeShot> shots)
    {
        var result = ImmutableArray.CreateBuilder<EdgeShot>();
        foreach (var shot in shots)
        {
            var len = shot.EndMs - shot.StartMs;
            if (shot.Verdict != ShotVerdict.Unchecked || len <= LongShotThresholdMs)
            {
                result.Add(shot);
                continue;
            }

            var count = Math.Max(2, (int)Math.Round(len / (double)LongShotIntervalMs, MidpointRounding.AwayFromZero));
            for (var i = 0; i < count; i++)
                result.Add(new EdgeShot(shot.StartMs + len * i / count, shot.StartMs + len * (i + 1) / count,
                    CutStart: i == 0 && shot.CutStart));
        }
        return result.ToImmutable();
    }

    /// <summary>
    /// Adds the shots found by widening. Shots already judged keep their exact range, so an answer never spreads to
    /// footage nobody looked at. Where the old window ended inside a shot, the seam is marked as not a camera cut.
    /// </summary>
    public static ImmutableArray<EdgeShot> MergeWidenedShots(
        ImmutableArray<EdgeShot> existing,
        SearchWindow oldWindow,
        SearchWindow newWindow,
        IEnumerable<long> prefixCutsMs,
        IEnumerable<long> suffixCutsMs,
        long boundaryToleranceMs = 250)
    {
        var merged = existing;
        if (newWindow.StartMs < oldWindow.StartMs)
        {
            var cuts = prefixCutsMs.ToArray();
            merged = merged.SetItem(0, merged[0] with { CutStart = cuts.Any(c => Math.Abs(c - oldWindow.StartMs) <= boundaryToleranceMs) });
            merged = merged.InsertRange(0, BuildShots(new SearchWindow(newWindow.StartMs, oldWindow.StartMs),
                cuts.Where(c => c < oldWindow.StartMs - boundaryToleranceMs)));
        }
        if (newWindow.EndMs > oldWindow.EndMs)
        {
            var cuts = suffixCutsMs.ToArray();
            var added = BuildShots(new SearchWindow(oldWindow.EndMs, newWindow.EndMs),
                cuts.Where(c => c > oldWindow.EndMs + boundaryToleranceMs));
            merged = merged.AddRange(added.SetItem(0, added[0] with { CutStart = cuts.Any(c => Math.Abs(c - oldWindow.EndMs) <= boundaryToleranceMs) }));
        }
        return merged;
    }

    /// <summary>Whether the footage between two shots is short enough to belong to the same scene.</summary>
    private static bool WithinGap(ImmutableArray<EdgeShot> shots, int earlier, int later)
    {
        var insideOneShot = true;
        for (var i = earlier + 1; i <= later; i++)
            insideOneShot &= !shots[i].CutStart;
        return shots[later].StartMs - shots[earlier].EndMs <= (insideOneShot ? MaxGapInsideShotMs : MaxGapMs);
    }

    /// <summary>
    /// With no picture model: returns the cut before the press (looking back a few seconds for reaction time) and the
    /// cut after, with basis "cuts". Never claims to have found the full scene. An end where only the search stopped is
    /// flagged as "may continue"; with no cut on either side there is nothing to suggest.
    /// </summary>
    public static EdgeSuggestion SolveCutsOnly(ImmutableArray<EdgeShot> shots, long atMs, long? durationMs = null)
    {
        if (shots.IsDefaultOrEmpty)
            return new EdgeSuggestion(null, null, "cuts", false, false, false, false, []);

        int pressIdx = FindShotIndex(shots, atMs);
        long lookbackTarget = Math.Max(shots[0].StartMs, atMs - NoModelReactionLookbackMs);
        int startIdx = FindShotIndex(shots, lookbackTarget);

        long startMs = shots[startIdx].StartMs;
        long endMs = shots[pressIdx].EndMs;
        if (endMs <= startMs)
            return new EdgeSuggestion(null, null, "cuts", false, false, false, false, shots);

        bool openStart = startIdx == 0 && startMs > 0;
        bool openEnd = pressIdx == shots.Length - 1 && (durationMs is not > 0 || endMs < durationMs.Value);
        if (openStart && openEnd)
            return new EdgeSuggestion(null, null, "cuts", false, true, true, false, shots);

        return new EdgeSuggestion(startMs, endMs, "cuts", true, openStart, openEnd, false, shots);
    }

    /// <summary>
    /// Picks the next unchecked shot to send to the picture model, working outward from the press:
    /// 1. Check the shot at the press.
    /// 2. If it did not match, check backward within the 15 s look-back until a match is found.
    /// 3. Once an anchor match exists, expand alternately left and right while unchecked shots remain within a 4 s gap
    ///    of the matched scene boundary.
    /// Returns null when no further shot in this window can change the result.
    /// </summary>
    public static int? NextShotToEvaluate(ImmutableArray<EdgeShot> shots, long atMs)
    {
        if (shots.IsDefaultOrEmpty)
            return null;

        int pressIdx = FindShotIndex(shots, atMs);
        if (shots[pressIdx].Verdict == ShotVerdict.Unchecked)
            return pressIdx;

        int anchorIdx = -1;
        if (shots[pressIdx].Verdict == ShotVerdict.Match)
        {
            anchorIdx = pressIdx;
        }
        else
        {
            for (int i = pressIdx - 1; i >= 0; i--)
            {
                if (atMs - shots[i].EndMs > AnchorLookbackMs)
                    break;
                if (shots[i].Verdict == ShotVerdict.Match)
                {
                    anchorIdx = i;
                    break;
                }
                if (shots[i].Verdict == ShotVerdict.Unchecked)
                    return i;
            }
        }

        if (anchorIdx < 0)
            return null;

        var (leftMatch, rightMatch) = GrowMatchesWithGaps(shots, anchorIdx);

        int? leftCandidate = null;
        for (int i = leftMatch - 1; i >= 0; i--)
        {
            if (!WithinGap(shots, i, leftMatch))
                break;
            if (shots[i].Verdict == ShotVerdict.Unchecked)
            {
                leftCandidate = i;
                break;
            }
        }

        int? rightCandidate = null;
        for (int i = rightMatch + 1; i < shots.Length; i++)
        {
            if (!WithinGap(shots, rightMatch, i))
                break;
            if (shots[i].Verdict == ShotVerdict.Unchecked)
            {
                rightCandidate = i;
                break;
            }
        }

        if (leftCandidate is null)
            return rightCandidate;
        if (rightCandidate is null)
            return leftCandidate;

        int leftDist = anchorIdx - leftCandidate.Value;
        int rightDist = rightCandidate.Value - anchorIdx;
        return leftDist <= rightDist ? leftCandidate : rightCandidate;
    }

    /// <summary>
    /// Computes suggested start and end bounds from evaluated shot verdicts:
    /// - Anchors on the shot at the press or the nearest matching shot in the 15 s before it.
    /// - Grows both directions while shots match, bridging gaps up to 4 s between matching shots.
    /// - Includes any adjacent unknown shot(s) next to the scene and sets Uncertain = true.
    /// - Returns Found = false without guessing if no shot matched.
    /// </summary>
    public static EdgeSuggestion SolveFromVerdicts(
        ImmutableArray<EdgeShot> shots,
        long atMs,
        SearchWindow window,
        long? durationMs)
    {
        if (shots.IsDefaultOrEmpty)
            return new EdgeSuggestion(null, null, "model", false, false, false, false, []);

        int pressIdx = FindShotIndex(shots, atMs);
        int anchorIdx = -1;
        bool anchorSawUnknown = false;
        bool ranOut = false; // the still limit was reached before the look-back was finished

        if (shots[pressIdx].Verdict == ShotVerdict.Match)
        {
            anchorIdx = pressIdx;
        }
        else
        {
            if (shots[pressIdx].Verdict == ShotVerdict.Unknown)
                anchorSawUnknown = true;

            for (int i = pressIdx - 1; i >= 0; i--)
            {
                if (atMs - shots[i].EndMs > AnchorLookbackMs)
                    break;
                if (shots[i].Verdict == ShotVerdict.Match)
                {
                    anchorIdx = i;
                    break;
                }
                if (shots[i].Verdict == ShotVerdict.Unknown)
                    anchorSawUnknown = true;
                ranOut |= shots[i].Verdict == ShotVerdict.Unchecked;
            }
        }

        if (anchorIdx < 0)
            return new EdgeSuggestion(null, null, "model", false, ranOut, false, anchorSawUnknown, shots);

        var (leftIdx, rightIdx) = GrowMatchesWithGaps(shots, anchorIdx);

        bool uncertain = false;
        for (int i = leftIdx; i <= rightIdx; i++)
        {
            if (shots[i].Verdict == ShotVerdict.Unknown)
            {
                uncertain = true;
                break;
            }
        }

        // Check whether the scene could still continue past the left or right boundary of what was checked.
        bool touchesBeforeEdge = leftIdx == 0 && window.StartMs > 0;
        // A brief cutaway may sit between the scene and shots that were never checked, so look across the whole gap.
        bool uncheckedBefore = false;
        for (int i = leftIdx - 1; i >= 0 && WithinGap(shots, i, leftIdx); i--)
            uncheckedBefore |= shots[i].Verdict == ShotVerdict.Unchecked;
        bool gapCouldBridgeBefore = !touchesBeforeEdge && !uncheckedBefore
            && window.StartMs > 0
            && shots[leftIdx].StartMs - window.StartMs <= MaxGapMs;
        bool mayContinueBefore = touchesBeforeEdge || uncheckedBefore || gapCouldBridgeBefore;

        bool hasMoreVideoAfter = durationMs is null || durationMs.Value <= 0 || window.EndMs < durationMs.Value;
        bool touchesAfterEdge = rightIdx == shots.Length - 1 && hasMoreVideoAfter;
        bool uncheckedAfter = false;
        for (int i = rightIdx + 1; i < shots.Length && WithinGap(shots, rightIdx, i); i++)
            uncheckedAfter |= shots[i].Verdict == ShotVerdict.Unchecked;
        bool gapCouldBridgeAfter = !touchesAfterEdge && !uncheckedAfter
            && hasMoreVideoAfter
            && window.EndMs - shots[rightIdx].EndMs <= MaxGapMs;
        bool mayContinueAfter = touchesAfterEdge || uncheckedAfter || gapCouldBridgeAfter;

        // An edge inside an uncut shot is only known to lie between two stills. Take the outer one, so nothing that
        // matched is left out, and say the edge is an estimate.
        bool estimatedStart = leftIdx > 0 && !shots[leftIdx].CutStart;
        bool estimatedEnd = rightIdx < shots.Length - 1 && !shots[rightIdx + 1].CutStart;
        long startMs = estimatedStart && shots[leftIdx - 1].Verdict == ShotVerdict.No ? shots[leftIdx - 1].StillMs : shots[leftIdx].StartMs;
        long endMs = estimatedEnd && shots[rightIdx + 1].Verdict == ShotVerdict.No ? shots[rightIdx + 1].StillMs : shots[rightIdx].EndMs;

        return new EdgeSuggestion(
            startMs,
            endMs,
            "model",
            true,
            mayContinueBefore,
            mayContinueAfter,
            uncertain,
            shots,
            estimatedStart,
            estimatedEnd);
    }

    /// <summary>Returns whether the initial search reached a window edge that widening could usefully expand.</summary>
    public static (bool WidenBefore, bool WidenAfter) ShouldWiden(
        ImmutableArray<EdgeShot> shots,
        EdgeSuggestion initialResult,
        SearchWindow initialWindow,
        long? durationMs)
    {
        if (!initialResult.Found || shots.IsDefaultOrEmpty)
            return (false, false);

        // Only widen a side if we actually reached the window edge (not if we ran out of stills before the edge).
        bool reachedLeftEdge = initialWindow.StartMs > 0
            && shots[0].Verdict != ShotVerdict.Unchecked
            && initialResult.StartMs is { } start
            && start - initialWindow.StartMs <= MaxGapMs;

        bool hasMoreAfter = durationMs is null || durationMs.Value <= 0 || initialWindow.EndMs < durationMs.Value;
        bool reachedRightEdge = hasMoreAfter
            && shots[^1].Verdict != ShotVerdict.Unchecked
            && initialResult.EndMs is { } end
            && initialWindow.EndMs - end <= MaxGapMs;

        return (reachedLeftEdge, reachedRightEdge);
    }

    internal static int FindShotIndex(ImmutableArray<EdgeShot> shots, long ms)
    {
        if (ms <= shots[0].StartMs)
            return 0;
        for (int i = 0; i < shots.Length; i++)
        {
            if (ms >= shots[i].StartMs && ms < shots[i].EndMs)
                return i;
        }
        return shots.Length - 1;
    }

    // A model is most likely to refuse the most explicit stills, so shots it could not judge right next to the scene count
    // as part of it, and the search goes on until the model clearly says no.
    private static (int LeftMatch, int RightMatch) GrowMatchesWithGaps(ImmutableArray<EdgeShot> shots, int anchorIdx)
    {
        int left = anchorIdx;
        while (true)
        {
            int nextMatch = -1;
            for (int i = left - 1; i >= 0; i--)
            {
                if (!WithinGap(shots, i, left))
                    break;
                if (shots[i].Verdict == ShotVerdict.Match || (shots[i].Verdict == ShotVerdict.Unknown && i == left - 1))
                {
                    nextMatch = i;
                    break;
                }
            }
            if (nextMatch < 0)
                break;
            left = nextMatch;
        }

        int right = anchorIdx;
        while (true)
        {
            int nextMatch = -1;
            for (int i = right + 1; i < shots.Length; i++)
            {
                if (!WithinGap(shots, right, i))
                    break;
                if (shots[i].Verdict == ShotVerdict.Match || (shots[i].Verdict == ShotVerdict.Unknown && i == right + 1))
                {
                    nextMatch = i;
                    break;
                }
            }
            if (nextMatch < 0)
                break;
            right = nextMatch;
        }

        return (left, right);
    }

    private static long ClampToDuration(long ms, long? durationMs)
    {
        if (ms < 0)
            ms = 0;
        if (durationMs is > 0 && ms > durationMs.Value)
            ms = durationMs.Value;
        return ms;
    }

    private static long AddClamped(long value, long delta, long? durationMs)
    {
        long sum = value > long.MaxValue - delta ? long.MaxValue : value + delta;
        if (durationMs is > 0 && sum > durationMs.Value)
            sum = durationMs.Value;
        return sum;
    }
}
