using System.Collections.Immutable;

namespace Cleanyfin.Marking;

public enum ShotVerdict
{
    Unchecked,
    Match,
    No,
    Unknown,
}

public sealed record EdgeShot(long StartMs, long EndMs, ShotVerdict Verdict = ShotVerdict.Unchecked);

public sealed record SearchWindow(long StartMs, long EndMs);

public sealed record EdgeSuggestion(
    long? StartMs,
    long? EndMs,
    string Basis,
    bool Found,
    bool MayContinueBefore,
    bool MayContinueAfter,
    bool Uncertain,
    ImmutableArray<EdgeShot> Shots);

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
    /// Merges newly detected cuts from a widened prefix and/or suffix into existing shots without losing already-evaluated
    /// verdicts. When there is no real cut near the old window boundary, the adjacent boundary shot extends cleanly to the
    /// real camera cut instead of keeping an artificial window seam.
    /// </summary>
    public static ImmutableArray<EdgeShot> MergeWidenedShots(
        ImmutableArray<EdgeShot> existing,
        SearchWindow oldWindow,
        SearchWindow newWindow,
        IEnumerable<long> prefixCutsMs,
        IEnumerable<long> suffixCutsMs,
        long boundaryToleranceMs = 250)
    {
        if (existing.IsDefaultOrEmpty)
            return BuildShots(newWindow, prefixCutsMs.Concat(suffixCutsMs));

        var list = existing.ToList();

        if (newWindow.StartMs < oldWindow.StartMs)
        {
            var preAll = prefixCutsMs.Distinct().Order().ToArray();
            bool cutAtOldStart = preAll.Any(c => Math.Abs(c - oldWindow.StartMs) <= boundaryToleranceMs);
            var interiorPre = preAll.Where(c => c > newWindow.StartMs && c < oldWindow.StartMs - boundaryToleranceMs).ToArray();

            var prefixShots = new List<EdgeShot>();
            long prev = newWindow.StartMs;
            foreach (var c in interiorPre)
            {
                prefixShots.Add(new EdgeShot(prev, c));
                prev = c;
            }

            if (cutAtOldStart)
            {
                if (prev < oldWindow.StartMs)
                    prefixShots.Add(new EdgeShot(prev, oldWindow.StartMs));
            }
            else
            {
                // No camera cut at the old window seam: extend the first existing shot back to the real cut.
                list[0] = list[0] with { StartMs = prev };
            }

            if (prefixShots.Count > 0)
                list.InsertRange(0, prefixShots);
        }

        if (newWindow.EndMs > oldWindow.EndMs)
        {
            var sufAll = suffixCutsMs.Distinct().Order().ToArray();
            bool cutAtOldEnd = sufAll.Any(c => Math.Abs(c - oldWindow.EndMs) <= boundaryToleranceMs);
            var interiorSuf = sufAll.Where(c => c > oldWindow.EndMs + boundaryToleranceMs && c < newWindow.EndMs).ToArray();

            var suffixShots = new List<EdgeShot>();
            if (cutAtOldEnd)
            {
                long prev = oldWindow.EndMs;
                foreach (var c in interiorSuf)
                {
                    suffixShots.Add(new EdgeShot(prev, c));
                    prev = c;
                }
                if (prev < newWindow.EndMs)
                    suffixShots.Add(new EdgeShot(prev, newWindow.EndMs));
            }
            else
            {
                long extendedEnd = interiorSuf.Length > 0 ? interiorSuf[0] : newWindow.EndMs;
                list[^1] = list[^1] with { EndMs = extendedEnd };
                long prev = extendedEnd;
                for (int i = 1; i < interiorSuf.Length; i++)
                {
                    suffixShots.Add(new EdgeShot(prev, interiorSuf[i]));
                    prev = interiorSuf[i];
                }
                if (prev < newWindow.EndMs)
                    suffixShots.Add(new EdgeShot(prev, newWindow.EndMs));
            }

            if (suffixShots.Count > 0)
                list.AddRange(suffixShots);
        }

        return [.. list];
    }

    /// <summary>
    /// One still per shot; for shots longer than 10 s, one still about every 5 s centered inside each slice so stills
    /// avoid sitting directly on cut transitions.
    /// </summary>
    public static ImmutableArray<long> SampleTimesMs(EdgeShot shot)
    {
        var len = shot.EndMs - shot.StartMs;
        if (len <= 0)
            return [shot.StartMs];
        if (len <= LongShotThresholdMs)
            return [shot.StartMs + len / 2];

        int count = Math.Max(2, (int)Math.Round(len / (double)LongShotIntervalMs, MidpointRounding.AwayFromZero));
        var builder = ImmutableArray.CreateBuilder<long>(count);
        for (int i = 0; i < count; i++)
        {
            long sample = shot.StartMs + (long)Math.Round((i + 0.5) * len / count, MidpointRounding.AwayFromZero);
            sample = Math.Clamp(sample, shot.StartMs, Math.Max(shot.StartMs, shot.EndMs - 1));
            builder.Add(sample);
        }
        return builder.MoveToImmutable();
    }

    /// <summary>A shot matches if any still matches; otherwise unknown if any still was unknown; otherwise no.</summary>
    public static ShotVerdict CombineStillVerdicts(IEnumerable<ShotVerdict> verdicts)
    {
        bool sawUnknown = false;
        bool sawAny = false;
        foreach (var v in verdicts)
        {
            if (v == ShotVerdict.Match)
                return ShotVerdict.Match;
            if (v == ShotVerdict.Unknown)
                sawUnknown = true;
            if (v != ShotVerdict.Unchecked)
                sawAny = true;
        }
        if (!sawAny)
            return ShotVerdict.Unchecked;
        return sawUnknown ? ShotVerdict.Unknown : ShotVerdict.No;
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
            long gap = shots[leftMatch].StartMs - shots[i].EndMs;
            if (gap > MaxGapMs)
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
            long gap = shots[i].StartMs - shots[rightMatch].EndMs;
            if (gap > MaxGapMs)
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
            }
        }

        if (anchorIdx < 0)
            return new EdgeSuggestion(null, null, "model", false, false, false, anchorSawUnknown, shots);

        var (leftIdx, rightIdx) = GrowMatchesWithGaps(shots, anchorIdx);

        bool uncertain = false;
        while (leftIdx > 0 && shots[leftIdx - 1].Verdict == ShotVerdict.Unknown)
        {
            leftIdx--;
            uncertain = true;
        }
        while (rightIdx < shots.Length - 1 && shots[rightIdx + 1].Verdict == ShotVerdict.Unknown)
        {
            rightIdx++;
            uncertain = true;
        }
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
        for (int i = leftIdx - 1; i >= 0 && shots[leftIdx].StartMs - shots[i].EndMs <= MaxGapMs; i--)
            uncheckedBefore |= shots[i].Verdict == ShotVerdict.Unchecked;
        bool gapCouldBridgeBefore = !touchesBeforeEdge && !uncheckedBefore
            && window.StartMs > 0
            && shots[leftIdx].StartMs - window.StartMs <= MaxGapMs;
        bool mayContinueBefore = touchesBeforeEdge || uncheckedBefore || gapCouldBridgeBefore;

        bool hasMoreVideoAfter = durationMs is null || durationMs.Value <= 0 || window.EndMs < durationMs.Value;
        bool touchesAfterEdge = rightIdx == shots.Length - 1 && hasMoreVideoAfter;
        bool uncheckedAfter = false;
        for (int i = rightIdx + 1; i < shots.Length && shots[i].StartMs - shots[rightIdx].EndMs <= MaxGapMs; i++)
            uncheckedAfter |= shots[i].Verdict == ShotVerdict.Unchecked;
        bool gapCouldBridgeAfter = !touchesAfterEdge && !uncheckedAfter
            && hasMoreVideoAfter
            && window.EndMs - shots[rightIdx].EndMs <= MaxGapMs;
        bool mayContinueAfter = touchesAfterEdge || uncheckedAfter || gapCouldBridgeAfter;

        return new EdgeSuggestion(
            shots[leftIdx].StartMs,
            shots[rightIdx].EndMs,
            "model",
            true,
            mayContinueBefore,
            mayContinueAfter,
            uncertain,
            shots);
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

    private static (int LeftMatch, int RightMatch) GrowMatchesWithGaps(ImmutableArray<EdgeShot> shots, int anchorIdx)
    {
        int left = anchorIdx;
        while (true)
        {
            int nextMatch = -1;
            for (int i = left - 1; i >= 0; i--)
            {
                long gap = shots[left].StartMs - shots[i].EndMs;
                if (gap > MaxGapMs)
                    break;
                if (shots[i].Verdict == ShotVerdict.Match)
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
                long gap = shots[i].StartMs - shots[right].EndMs;
                if (gap > MaxGapMs)
                    break;
                if (shots[i].Verdict == ShotVerdict.Match)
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
