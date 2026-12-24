using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Cleanyfin.Marking;

/// <summary>Only timing evidence crosses the alignment boundary. Offset is local time minus reference time.</summary>
public abstract record AlignmentResult
{
    public sealed record Matched(
        long OffsetMs,
        double Confidence,
        int MatchedCues,
        long SpreadMs,
        double DriftMsPerHour,
        TimelineMap? Map = null,
        int ScalePpm = TimelineMap.ScaleUnityPpm) : AlignmentResult;

    public sealed record Refused(AlignmentRefusal Reason) : AlignmentResult;
}

public enum AlignmentRefusal { EmptySubtitles, TooFewMatches, AmbiguousOffset, SpeedOrCutMismatch }

/// <summary>
/// Finds independent timing anchors across two copies of a release before fitting a constant shift, a global speed
/// ratio (such as PAL 25fps speedup), or strictly ordered piecewise intervals (such as theatrical vs. extended cuts).
/// Never fits only one arbitrary cluster when the rest of the film disagrees or scenes are reordered.
/// </summary>
public static partial class SubtitleAlignment
{
    public const long MaxOffsetMs = TimelineMap.MaxOffsetMs;
    private const int MinAnchors = 5;
    private const int MinPiecewiseAnchorsPerInterval = 4;
    private const int MinTimestampEvents = 6;
    private const long TimestampDedupeMs = 250;
    private const long TimestampWindowMs = 600;
    private const long TimestampMatchToleranceMs = 350;
    private const int MaxOccurrences = 24;
    private const int RadiusMs = 250;

    private static readonly int[] SeededScalePpms =
    [
        959_041,   // 23.976 / 25 (NTSC film -> PAL 25fps)
        959_040,   // exact 23.976 / 25 decimal
        1_042_708, // 25 / 23.976 (PAL 25fps -> NTSC film)
        960_000,   // 24 / 25
        1_041_667, // 25 / 24
        999_001,   // 23.976 / 24
        1_001_000, // 24 / 23.976
    ];

    private static readonly int[] TimestampSeededScales =
    [
        TimelineMap.ScaleUnityPpm,
        959_041,
        1_042_708,
        960_000,
        1_041_667,
    ];

    private sealed record Cue(long StartMs, long EndMs, HashSet<string> Tokens);
    private readonly record struct Anchor(long RefTime, long LocalTime)
    {
        public long Delta => LocalTime - RefTime;
    }

    [GeneratedRegex(@"^[-–— ]*(?:\[[^\]]{1,32}\]|[\p{L}\d .'-]{1,32}:)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex Speaker();

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    // Bound work per candidate even for malformed, paragraph-sized cues.
    private static Cue[] Parse(string text) => SubtitleParser.Parse(text).Select(c =>
    {
        var body = Speaker().Replace(c.Text, "").Replace("'", "", StringComparison.Ordinal).ToLowerInvariant();
        return new Cue(c.StartMs, c.EndMs, Word().Matches(body).Select(m => m.Value).ToHashSet(StringComparer.Ordinal));
    }).Where(c => c.Tokens.Count is > 0 and <= 64).OrderBy(c => c.StartMs).ToArray();

    // Index uncommon words only. Common words still count toward Jaccard similarity, but cannot generate
    // a quadratic number of candidate pairs (e.g. thousands of cues containing "the").
    private static int[] BestMatches(Cue[] from, Cue[] to)
    {
        var index = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int j = 0; j < to.Length; j++)
        {
            foreach (var token in to[j].Tokens)
            {
                if (!index.TryGetValue(token, out var hits))
                {
                    index[token] = hits = [];
                }

                if (hits.Count <= MaxOccurrences)
                {
                    hits.Add(j);
                }
            }
        }

        var best = new int[from.Length];
        Array.Fill(best, -1);
        var candidates = new HashSet<int>();
        for (int i = 0; i < from.Length; i++)
        {
            var cue = from[i];
            if (cue.Tokens.Count < 2)
            {
                continue;
            }

            candidates.Clear();
            foreach (var token in cue.Tokens)
            {
                if (index.TryGetValue(token, out var hits) && hits.Count <= MaxOccurrences)
                {
                    candidates.UnionWith(hits);
                }
            }

            double highest = 0;
            foreach (int j in candidates)
            {
                var other = to[j];
                if (Math.Abs(cue.StartMs - other.StartMs) > TimelineMap.MaxOffsetMs)
                {
                    continue;
                }

                int shared = cue.Tokens.Count(other.Tokens.Contains);
                double score = (double)shared / (cue.Tokens.Count + other.Tokens.Count - shared);
                if (score < 0.7 || score < highest)
                {
                    continue;
                }

                // Never break a tie by choosing the nearest timestamp: that biases the result toward zero.
                best[i] = score == highest ? -1 : j;
                highest = score;
            }
        }

        return best;
    }

    public static AlignmentResult Estimate(
        string localSubtitleText,
        string referenceSubtitleText,
        long? localDurationMs = null,
        long? referenceDurationMs = null)
    {
        var local = Parse(localSubtitleText);
        if (localDurationMs is > 0)
        {
            local = local.Where(c => c.StartMs < localDurationMs.Value).ToArray();
        }

        var reference = Parse(referenceSubtitleText);
        if (referenceDurationMs is > 0)
        {
            reference = reference.Where(c => c.StartMs < referenceDurationMs.Value).ToArray();
        }

        if (local.Length == 0 || reference.Length == 0)
        {
            return new AlignmentResult.Refused(AlignmentRefusal.EmptySubtitles);
        }

        if (localDurationMs is > 0 && referenceDurationMs is > 0
            && Math.Abs(localDurationMs.Value - referenceDurationMs.Value) > TimelineMap.MaxDurationDeltaMs)
        {
            return new AlignmentResult.Refused(AlignmentRefusal.SpeedOrCutMismatch);
        }

        var forward = BestMatches(reference, local);
        var reverse = BestMatches(local, reference);
        var anchors = forward.Select((j, i) => (i, j))
            .Where(p => p.j >= 0 && reverse[p.j] == p.i)
            .Select(p => new Anchor(reference[p.i].StartMs, local[p.j].StartMs))
            .DistinctBy(a => a.RefTime)
            .ToArray();

        if (anchors.Length < MinAnchors)
        {
            return new AlignmentResult.Refused(AlignmentRefusal.TooFewMatches);
        }

        long localStart = localDurationMs is > 0 ? 0 : local[0].StartMs;
        long localEnd = localDurationMs is > 0 ? localDurationMs.Value : local[^1].StartMs;
        long refStart = reference[0].StartMs;
        long refEnd = reference[^1].StartMs;

        // Pass 1: strict constant offset (scalePpm = 1_000_000).
        var constant = TryFitConstant(anchors, local, reference, localDurationMs, referenceDurationMs, localStart, localEnd, refStart, refEnd, out var pass1Refusal);
        if (constant is not null)
        {
            return constant;
        }

        // Pass 2: global affine model (PAL 23.976<->25fps, 24<->25fps, or continuous linear speed).
        var affine = TryFitGlobalAffine(anchors, local, reference, localDurationMs, referenceDurationMs, localStart, localEnd, refStart, refEnd);
        if (affine is not null)
        {
            return affine;
        }

        // Pass 3: piecewise linear model (theatrical vs. extended cuts with uncovered cut gaps).
        var piecewise = TryFitPiecewise(anchors, local, reference, localDurationMs, referenceDurationMs, localStart, localEnd, refStart, refEnd, out bool sawReordered);
        if (piecewise is not null)
        {
            return piecewise;
        }

        return new AlignmentResult.Refused(sawReordered ? AlignmentRefusal.SpeedOrCutMismatch : pass1Refusal);
    }

    private const double MinTimestampConfidence = 0.35;

    private readonly record struct TimedEvent(long AnchorMs, long StartMs, long EndMs);

    /// <summary>
    /// Text-free alignment using only local profanity cue start times and a target Hub copy's approved profanity
    /// segment start times. Requires no second subtitle file and transmits zero dialogue text.
    /// </summary>
    public static AlignmentResult EstimateFromTimestamps(
        IReadOnlyList<long> localEventStartsMs,
        IReadOnlyList<long> refEventStartsMs,
        long localDurationMs,
        long refDurationMs)
    {
        if (localEventStartsMs is null || refEventStartsMs is null)
        {
            return new AlignmentResult.Refused(AlignmentRefusal.TooFewMatches);
        }

        var local = DeduplicateEvents(localEventStartsMs.Select(t => new TimedEvent(t, t, t)), localDurationMs);
        var reference = DeduplicateEvents(refEventStartsMs.Select(t => new TimedEvent(t, t, t)), refDurationMs);
        return EstimateFromTimedEvents(local, reference, localDurationMs, refDurationMs);
    }

    /// <summary>
    /// Text-free alignment over profanity spans <c>(StartMs, EndMs)</c>. Matches on span midpoints so symmetric
    /// review padding (such as 150 ms or 300 ms lead-in/out) cancels to zero offset, while bounding the verified
    /// output interval strictly to the first and last matched reference spans.
    /// </summary>
    public static AlignmentResult EstimateFromSpans(
        IReadOnlyList<(long StartMs, long EndMs)> localSpans,
        IReadOnlyList<(long StartMs, long EndMs)> refSpans,
        long localDurationMs,
        long refDurationMs)
    {
        if (localSpans is null || refSpans is null)
        {
            return new AlignmentResult.Refused(AlignmentRefusal.TooFewMatches);
        }

        var local = DeduplicateEvents(
            localSpans.Where(s => s.StartMs >= 0 && s.EndMs > s.StartMs)
                .Select(s => new TimedEvent(s.StartMs + (s.EndMs - s.StartMs) / 2, s.StartMs, s.EndMs)),
            localDurationMs);
        var reference = DeduplicateEvents(
            refSpans.Where(s => s.StartMs >= 0 && s.EndMs > s.StartMs)
                .Select(s => new TimedEvent(s.StartMs + (s.EndMs - s.StartMs) / 2, s.StartMs, s.EndMs)),
            refDurationMs);
        return EstimateFromTimedEvents(local, reference, localDurationMs, refDurationMs);
    }

    private static TimedEvent[] DeduplicateEvents(IEnumerable<TimedEvent> events, long durationMs)
    {
        var valid = events
            .Where(e => e.StartMs >= 0 && e.AnchorMs >= 0 && e.EndMs <= durationMs)
            .OrderBy(e => e.AnchorMs)
            .ThenBy(e => e.StartMs)
            .ToArray();
        if (valid.Length == 0)
        {
            return [];
        }

        var deduped = new List<TimedEvent>(valid.Length) { valid[0] };
        for (int i = 1; i < valid.Length; i++)
        {
            var prev = deduped[^1];
            var cur = valid[i];
            if (cur.AnchorMs - prev.AnchorMs <= RadiusMs)
            {
                deduped[^1] = new TimedEvent(
                    prev.AnchorMs,
                    Math.Min(prev.StartMs, cur.StartMs),
                    Math.Max(prev.EndMs, cur.EndMs));
            }
            else
            {
                deduped.Add(cur);
            }
        }

        return deduped.ToArray();
    }

    private static AlignmentResult EstimateFromTimedEvents(
        TimedEvent[] localEvents,
        TimedEvent[] refEvents,
        long localDurationMs,
        long refDurationMs)
    {
        if (localDurationMs <= 0 || localDurationMs > TimelineMap.MaxDurationMs
            || refDurationMs <= 0 || refDurationMs > TimelineMap.MaxDurationMs)
        {
            return new AlignmentResult.Refused(AlignmentRefusal.TooFewMatches);
        }

        if (Math.Abs(localDurationMs - refDurationMs) > TimelineMap.MaxDurationDeltaMs)
        {
            return new AlignmentResult.Refused(AlignmentRefusal.SpeedOrCutMismatch);
        }

        if (localEvents.Length < MinTimestampEvents || refEvents.Length < MinTimestampEvents)
        {
            return new AlignmentResult.Refused(AlignmentRefusal.TooFewMatches);
        }

        var local = localEvents.Select(e => e.AnchorMs).ToArray();
        var reference = refEvents.Select(e => e.AnchorMs).ToArray();
        long totalRefSpan = reference[^1] - reference[0];
        if (totalRefSpan <= 0)
        {
            return new AlignmentResult.Refused(AlignmentRefusal.TooFewMatches);
        }

        var candidateScales = new List<int>(TimestampSeededScales);
        int durationScale = (int)Math.Round(localDurationMs * (double)TimelineMap.ScaleUnityPpm / refDurationMs);
        if (durationScale >= TimelineMap.MinScalePpm && durationScale <= TimelineMap.MaxScalePpm
            && !candidateScales.Contains(durationScale))
        {
            candidateScales.Add(durationScale);
        }

        bool sawAmbiguous = false;
        bool sawCutOrSpeed = false;
        AlignmentResult.Matched? bestMatch = null;
        long bestMaxResidual = long.MaxValue;
        int bestMatchedCount = -1;

        foreach (int scalePpm in candidateScales)
        {
            var deltas = new List<long>();
            for (int j = 0; j < reference.Length; j++)
            {
                long mappedRef = TimelineMap.FloorMap(reference[j], scalePpm, 0);
                long minLocal = mappedRef - TimelineMap.MaxOffsetMs;
                long maxLocal = mappedRef + TimelineMap.MaxOffsetMs;

                int lo = LowerBound(local, minLocal);
                for (int i = lo; i < local.Length && local[i] <= maxLocal; i++)
                {
                    deltas.Add(local[i] - mappedRef);
                }
            }

            if (deltas.Count < MinTimestampEvents)
            {
                continue;
            }

            deltas.Sort();
            var window = DenseWindow(deltas, TimestampWindowMs);
            if (window.Length < MinTimestampEvents)
            {
                continue;
            }

            long initialOffset = Median(window);
            if (Math.Abs(initialOffset) > TimelineMap.MaxOffsetMs)
            {
                continue;
            }

            var initialPairs = MatchOneToOne(local, reference, scalePpm, initialOffset, TimestampMatchToleranceMs);
            if (initialPairs.Count < MinTimestampEvents)
            {
                continue;
            }

            long refinedOffset = Median(initialPairs.Select(p => local[p.LocalIdx] - TimelineMap.FloorMap(reference[p.RefIdx], scalePpm, 0)).Order().ToArray());
            if (Math.Abs(refinedOffset) > TimelineMap.MaxOffsetMs)
            {
                continue;
            }

            var matchedPairs = MatchOneToOne(local, reference, scalePpm, refinedOffset, TimestampMatchToleranceMs);
            if (matchedPairs.Count < MinTimestampEvents)
            {
                continue;
            }

            // Require at least half of the smaller event set to match so unrelated films cannot align by chance.
            if (matchedPairs.Count * 2 < Math.Min(local.Length, reference.Length))
            {
                continue;
            }

            long maxResidual = 0;
            long minDelta = long.MaxValue;
            long maxDelta = long.MinValue;
            long minMatchedRef = long.MaxValue;
            long maxMatchedRef = long.MinValue;
            int firstMatchedRefIdx = int.MaxValue;
            int lastMatchedRefIdx = -1;
            long minMatchedStart = long.MaxValue;
            long maxMatchedEnd = long.MinValue;

            foreach (var p in matchedPairs)
            {
                long refTs = reference[p.RefIdx];
                long mapped = TimelineMap.FloorMap(refTs, scalePpm, refinedOffset);
                long residual = Math.Abs(local[p.LocalIdx] - mapped);
                if (residual > maxResidual) maxResidual = residual;
                long d = local[p.LocalIdx] - TimelineMap.FloorMap(refTs, scalePpm, 0);
                if (d < minDelta) minDelta = d;
                if (d > maxDelta) maxDelta = d;
                if (refTs < minMatchedRef) minMatchedRef = refTs;
                if (refTs > maxMatchedRef) maxMatchedRef = refTs;
                if (p.RefIdx < firstMatchedRefIdx) firstMatchedRefIdx = p.RefIdx;
                if (p.RefIdx > lastMatchedRefIdx) lastMatchedRefIdx = p.RefIdx;
                if (refEvents[p.RefIdx].StartMs < minMatchedStart) minMatchedStart = refEvents[p.RefIdx].StartMs;
                if (refEvents[p.RefIdx].EndMs > maxMatchedEnd) maxMatchedEnd = refEvents[p.RefIdx].EndMs;
            }

            if (maxResidual > TimelineMap.MaxResidualMs)
            {
                continue;
            }

            // Require matched timestamps to span at least half of the reference event span so intro-only matches fail.
            long matchedRefSpan = maxMatchedRef - minMatchedRef;
            if (matchedRefSpan * 2 < totalRefSpan)
            {
                continue;
            }

            // Refuse when a run of leading or trailing reference events failed to match (indicates an unverified cut).
            int unmatchedLead = firstMatchedRefIdx;
            int unmatchedTail = refEvents.Length - 1 - lastMatchedRefIdx;
            if (unmatchedLead >= 3 || unmatchedTail >= 3)
            {
                sawCutOrSpeed = true;
                continue;
            }

            // Check runner-up peak outside the winning cluster's neighborhood.
            var otherDeltas = new List<long>();
            foreach (long d in deltas)
            {
                if (Math.Abs(d - refinedOffset) > TimestampWindowMs)
                {
                    otherDeltas.Add(d);
                }
            }

            int runnerUpCount = 0;
            if (otherDeltas.Count >= 2)
            {
                var runnerWindow = DenseWindow(otherDeltas, TimestampWindowMs);
                if (runnerWindow.Length >= 2)
                {
                    long runnerOffset = Median(runnerWindow);
                    runnerUpCount = MatchOneToOne(local, reference, scalePpm, runnerOffset, TimestampMatchToleranceMs).Count;
                }
            }

            if (runnerUpCount * 2 >= matchedPairs.Count)
            {
                sawAmbiguous = true;
                continue;
            }

            // Bound the verified interval strictly to the first and last matched reference spans (never extrapolate past a cut).
            if (!TimelineMap.TryClampInterval(minMatchedStart, maxMatchedEnd, scalePpm, refinedOffset, localDurationMs, refDurationMs, out long ivStart, out long ivEnd))
            {
                continue;
            }

            var interval = new TimelineInterval(
                ivStart,
                ivEnd,
                scalePpm,
                refinedOffset,
                Math.Min(matchedPairs.Count, TimelineMap.MaxAnchorsPerInterval),
                maxResidual);
            var map = new TimelineMap([interval], TimelineMap.MethodProfanityTimestamps);
            if (!map.Validate(localDurationMs, refDurationMs))
            {
                continue;
            }

            long spread = maxDelta - minDelta;
            double coverageRatio = (double)matchedPairs.Count / Math.Min(local.Length, reference.Length);
            double confidence = Math.Clamp(
                Math.Min(1.0, 0.55 + matchedPairs.Count / 30.0) * Math.Min(1.0, coverageRatio) * Math.Max(0.1, 1.0 - spread / 1000.0),
                0.0,
                1.0);
            if (confidence < MinTimestampConfidence)
            {
                continue;
            }

            double drift = Math.Round((scalePpm - TimelineMap.ScaleUnityPpm) * 3.6, 1);

            bool better = bestMatch is null
                || matchedPairs.Count > bestMatchedCount
                || (matchedPairs.Count == bestMatchedCount && maxResidual < bestMaxResidual)
                || (matchedPairs.Count == bestMatchedCount && maxResidual == bestMaxResidual
                    && scalePpm == TimelineMap.ScaleUnityPpm && bestMatch.ScalePpm != TimelineMap.ScaleUnityPpm);

            if (better)
            {
                bestMatchedCount = matchedPairs.Count;
                bestMaxResidual = maxResidual;
                bestMatch = new AlignmentResult.Matched(
                    refinedOffset,
                    Math.Round(confidence, 3),
                    matchedPairs.Count,
                    spread,
                    drift,
                    map,
                    scalePpm);
            }
        }

        if (bestMatch is not null)
        {
            return bestMatch;
        }

        return new AlignmentResult.Refused(
            sawAmbiguous ? AlignmentRefusal.AmbiguousOffset
            : sawCutOrSpeed ? AlignmentRefusal.SpeedOrCutMismatch
            : AlignmentRefusal.TooFewMatches);
    }

    private static AlignmentResult.Matched? TryFitConstant(
        Anchor[] anchors,
        Cue[] local,
        Cue[] reference,
        long? localDurationMs,
        long? referenceDurationMs,
        long localStart,
        long localEnd,
        long refStart,
        long refEnd,
        out AlignmentRefusal refusal)
    {
        refusal = AlignmentRefusal.SpeedOrCutMismatch;
        var sorted = anchors.Select(a => a.Delta).Order().ToArray();
        var peak = Peak(sorted);
        long offset = Median(peak);
        if (Math.Abs(offset) > TimelineMap.MaxOffsetMs)
        {
            refusal = AlignmentRefusal.TooFewMatches;
            return null;
        }

        var others = sorted.Where(d => Math.Abs(d - offset) > 2 * RadiusMs).ToArray();
        int runnerUp = Peak(others).Length;
        if (runnerUp >= 2 && runnerUp * 2 >= peak.Length)
        {
            refusal = AlignmentRefusal.AmbiguousOffset;
            return null;
        }

        int n = Math.Max(1, anchors.Length / 3);
        var early = anchors[..n];
        var late = anchors[^n..];
        long change = Median(late.Select(a => a.Delta).Order().ToArray()) - Median(early.Select(a => a.Delta).Order().ToArray());
        long elapsed = late[n / 2].RefTime - early[n / 2].RefTime;
        double drift = elapsed > 0 ? change * 3_600_000d / elapsed : 0;
        if (runnerUp >= 3 || peak.Length * 5 < anchors.Length * 4 ||
            (Math.Abs(change) > 100 && Math.Abs(drift) > 500) || Math.Abs(change) > RadiusMs)
        {
            refusal = AlignmentRefusal.SpeedOrCutMismatch;
            return null;
        }

        // Matching the prologue alone is not evidence for the rest of the release.
        var inliers = anchors.Where(a => Math.Abs(a.Delta - offset) <= RadiusMs).ToArray();
        if (inliers.Length < MinAnchors ||
            !CoversTimeline(inliers[0].RefTime, inliers[^1].RefTime, refStart, refEnd) ||
            !CoversTimeline(inliers[0].LocalTime, inliers[^1].LocalTime, localStart, localEnd))
        {
            refusal = AlignmentRefusal.TooFewMatches;
            return null;
        }

        // Reject single-interval fit when leading/trailing cues are shifted (e.g. an early or late cut) or runtimes conflict.
        if (HasUnmatchedEdgeRun(anchors, TimelineMap.ScaleUnityPpm, offset)
            || HasConflictingEndRuntime(localDurationMs, referenceDurationMs, TimelineMap.ScaleUnityPpm, offset))
        {
            refusal = AlignmentRefusal.SpeedOrCutMismatch;
            return null;
        }

        if (!TryBuildVerifiedSpanInterval(inliers[0].RefTime, inliers[^1].RefTime, localDurationMs, referenceDurationMs, local, reference, TimelineMap.ScaleUnityPpm, offset, out long ivStart, out long ivEnd))
        {
            refusal = AlignmentRefusal.SpeedOrCutMismatch;
            return null;
        }

        long maxResidual = inliers.Max(a => Math.Abs(a.Delta - offset));
        var interval = new TimelineInterval(
            ivStart,
            ivEnd,
            TimelineMap.ScaleUnityPpm,
            offset,
            Math.Min(inliers.Length, TimelineMap.MaxAnchorsPerInterval),
            maxResidual);
        var map = new TimelineMap([interval], TimelineMap.MethodSubtitleText);

        long spread = inliers.Max(a => a.Delta) - inliers.Min(a => a.Delta);
        // A consensus score, not a probability: reward additional anchors, agreement and tight timing.
        double confidence = Math.Min(1, 0.6 + inliers.Length / 40d) * inliers.Length / anchors.Length * (1 - spread / 1000d);
        return new AlignmentResult.Matched(
            offset,
            Math.Round(confidence, 3),
            inliers.Length,
            spread,
            Math.Round(drift, 1),
            map,
            TimelineMap.ScaleUnityPpm);
    }

    private static AlignmentResult.Matched? TryFitGlobalAffine(
        Anchor[] anchors,
        Cue[] local,
        Cue[] reference,
        long? localDurationMs,
        long? referenceDurationMs,
        long localStart,
        long localEnd,
        long refStart,
        long refEnd)
    {
        var candidateScales = new HashSet<int>(SeededScalePpms);
        if (localDurationMs is > 0 && referenceDurationMs is > 0)
        {
            int ratio = (int)Math.Round(localDurationMs.Value * (double)TimelineMap.ScaleUnityPpm / referenceDurationMs.Value);
            if (ratio >= TimelineMap.MinScalePpm && ratio <= TimelineMap.MaxScalePpm)
            {
                candidateScales.Add(ratio);
            }
        }

        AddTheilSenScaleCandidates(anchors, candidateScales);

        AlignmentResult.Matched? best = null;
        int bestInlierCount = -1;
        long bestMaxResidual = long.MaxValue;
        long bestSpread = long.MaxValue;

        var evaluatedScales = new HashSet<int>();
        var queue = new Queue<int>(candidateScales);

        while (queue.Count > 0)
        {
            int scalePpm = queue.Dequeue();
            if (scalePpm < TimelineMap.MinScalePpm || scalePpm > TimelineMap.MaxScalePpm || !evaluatedScales.Add(scalePpm))
            {
                continue;
            }

            var residuals = anchors.Select(a => a.LocalTime - TimelineMap.FloorMap(a.RefTime, scalePpm, 0)).ToArray();
            var sorted = residuals.Order().ToArray();
            var peak = Peak(sorted);
            if (peak.Length < MinAnchors)
            {
                continue;
            }

            long offset = Median(peak);
            if (Math.Abs(offset) > TimelineMap.MaxOffsetMs)
            {
                continue;
            }

            var inliers = anchors.Where(a => Math.Abs(a.LocalTime - TimelineMap.FloorMap(a.RefTime, scalePpm, offset)) <= RadiusMs).ToArray();
            if (inliers.Length >= MinAnchors)
            {
                // Enqueue OLS-refined scale once for tightest fit.
                if (TryComputeOlsScalePpm(inliers, out int refinedScale) && !evaluatedScales.Contains(refinedScale))
                {
                    queue.Enqueue(refinedScale);
                }
            }

            if (inliers.Length < MinAnchors || inliers.Length * 5 < anchors.Length * 4)
            {
                continue;
            }

            var others = sorted.Where(r => Math.Abs(r - offset) > 2 * RadiusMs).ToArray();
            int runnerUp = Peak(others).Length;
            if (runnerUp >= 3 || (runnerUp >= 2 && runnerUp * 2 >= inliers.Length))
            {
                continue;
            }

            if (!CoversTimeline(inliers[0].RefTime, inliers[^1].RefTime, refStart, refEnd) ||
                !CoversTimeline(inliers[0].LocalTime, inliers[^1].LocalTime, localStart, localEnd))
            {
                continue;
            }

            long maxResidual = inliers.Max(a => Math.Abs(a.LocalTime - TimelineMap.FloorMap(a.RefTime, scalePpm, offset)));
            if (maxResidual > RadiusMs)
            {
                continue;
            }

            if (HasUnmatchedEdgeRun(anchors, scalePpm, offset)
                || HasConflictingEndRuntime(localDurationMs, referenceDurationMs, scalePpm, offset))
            {
                continue;
            }

            if (!TryBuildVerifiedSpanInterval(inliers[0].RefTime, inliers[^1].RefTime, localDurationMs, referenceDurationMs, local, reference, scalePpm, offset, out long ivStart, out long ivEnd))
            {
                continue;
            }

            var inlierDeltas = inliers.Select(a => a.LocalTime - TimelineMap.FloorMap(a.RefTime, scalePpm, 0)).ToArray();
            long spread = inlierDeltas.Max() - inlierDeltas.Min();

            bool better = best is null
                || inliers.Length > bestInlierCount
                || (inliers.Length == bestInlierCount && maxResidual < bestMaxResidual)
                || (inliers.Length == bestInlierCount && maxResidual == bestMaxResidual && spread < bestSpread);

            if (!better)
            {
                continue;
            }

            var interval = new TimelineInterval(
                ivStart,
                ivEnd,
                scalePpm,
                offset,
                Math.Min(inliers.Length, TimelineMap.MaxAnchorsPerInterval),
                maxResidual);
            var map = new TimelineMap([interval], TimelineMap.MethodSubtitleText);

            double confidence = Math.Clamp(
                Math.Min(1, 0.6 + inliers.Length / 40d) * inliers.Length / anchors.Length * Math.Max(0.1, 1 - spread / 1000d),
                0.0,
                1.0);
            double drift = Math.Round((scalePpm - TimelineMap.ScaleUnityPpm) * 3.6, 1);

            bestInlierCount = inliers.Length;
            bestMaxResidual = maxResidual;
            bestSpread = spread;
            best = new AlignmentResult.Matched(
                offset,
                Math.Round(confidence, 3),
                inliers.Length,
                spread,
                drift,
                map,
                scalePpm);
        }

        return best;
    }

    private static AlignmentResult.Matched? TryFitPiecewise(
        Anchor[] anchors,
        Cue[] local,
        Cue[] reference,
        long? localDurationMs,
        long? referenceDurationMs,
        long localStart,
        long localEnd,
        long refStart,
        long refEnd,
        out bool sawReordered)
    {
        sawReordered = false;
        var baseScales = new List<int> { TimelineMap.ScaleUnityPpm };
        foreach (int s in SeededScalePpms)
        {
            if (!baseScales.Contains(s)) baseScales.Add(s);
        }

        if (TryComputeMedianLocalSlopePpm(anchors, out int localSlope) && !baseScales.Contains(localSlope))
        {
            baseScales.Add(localSlope);
        }

        AlignmentResult.Matched? best = null;
        int bestTotalInliers = -1;
        int bestIntervalCount = int.MaxValue;
        long bestMaxResidual = long.MaxValue;

        foreach (int baseScale in baseScales)
        {
            var residuals = new long[anchors.Length];
            for (int k = 0; k < anchors.Length; k++)
            {
                residuals[k] = anchors[k].LocalTime - TimelineMap.FloorMap(anchors[k].RefTime, baseScale, 0);
            }

            // Partition ordered anchors into contiguous runs sharing a consistent offset within RadiusMs.
            var rawRuns = new List<List<int>>();
            int idx = 0;
            while (idx < anchors.Length)
            {
                var run = new List<int> { idx };
                long curOffset = residuals[idx];
                idx++;
                while (idx < anchors.Length)
                {
                    if (Math.Abs(residuals[idx] - curOffset) <= RadiusMs)
                    {
                        run.Add(idx);
                        curOffset = Median(run.Select(r => residuals[r]).Order().ToArray());
                        idx++;
                    }
                    else if (run.Count >= 2 && idx + 1 < anchors.Length && Math.Abs(residuals[idx + 1] - curOffset) <= RadiusMs)
                    {
                        // Skip one isolated outlier cue without splitting a clean run.
                        idx++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (run.Count >= MinPiecewiseAnchorsPerInterval)
                {
                    rawRuns.Add(run);
                }
            }

            if (rawRuns.Count < 2 || rawRuns.Count > TimelineMap.MaxIntervals)
            {
                continue;
            }

            var intervals = new List<TimelineInterval>(rawRuns.Count);
            var allInliers = new List<Anchor>();
            long worstResidual = 0;
            long worstSpread = 0;
            bool failed = false;

            foreach (var run in rawRuns)
            {
                long offset = Median(run.Select(r => residuals[r]).Order().ToArray());
                if (Math.Abs(offset) > TimelineMap.MaxOffsetMs)
                {
                    failed = true;
                    break;
                }

                long firstRunRef = anchors[run[0]].RefTime;
                long lastRunRef = anchors[run[^1]].RefTime;

                var spanAnchors = anchors.Where(a => a.RefTime >= firstRunRef && a.RefTime <= lastRunRef).ToArray();
                var spanInliers = spanAnchors
                    .Where(a => Math.Abs(a.LocalTime - TimelineMap.FloorMap(a.RefTime, baseScale, offset)) <= RadiusMs)
                    .ToArray();

                if (spanInliers.Length < MinPiecewiseAnchorsPerInterval
                    || spanInliers.Length * 5 < spanAnchors.Length * 4)
                {
                    failed = true;
                    break;
                }

                // Reject conflicting runner-up peaks inside this interval's span.
                var spanOtherResiduals = spanAnchors
                    .Select(a => a.LocalTime - TimelineMap.FloorMap(a.RefTime, baseScale, 0))
                    .Where(r => Math.Abs(r - offset) > 2 * RadiusMs)
                    .Order()
                    .ToArray();
                int spanRunnerUp = Peak(spanOtherResiduals).Length;
                if (spanRunnerUp >= 2)
                {
                    failed = true;
                    break;
                }

                // Bound the interval strictly to [firstAnchorRefMs, lastAnchorRefMs] so cut gaps stay uncovered.
                long ivRefStart = spanInliers[0].RefTime;
                long ivRefEnd = spanInliers[^1].RefTime;
                if (ivRefStart < 0 || ivRefStart >= ivRefEnd)
                {
                    failed = true;
                    break;
                }

                if (referenceDurationMs is > 0 && ivRefEnd > referenceDurationMs.Value)
                {
                    failed = true;
                    break;
                }

                long ivLocalStart = TimelineMap.FloorMap(ivRefStart, baseScale, offset);
                long ivLocalEnd = TimelineMap.CeilMap(ivRefEnd, baseScale, offset);
                if (ivLocalStart < 0 || ivLocalEnd <= ivLocalStart)
                {
                    failed = true;
                    break;
                }

                if (localDurationMs is > 0 && ivLocalEnd > localDurationMs.Value)
                {
                    failed = true;
                    break;
                }

                // Enforce strict monotonicity across intervals in BOTH reference and local time (refuses reordered scenes).
                if (intervals.Count > 0)
                {
                    var prev = intervals[^1];
                    long prevLocalEnd = TimelineMap.CeilMap(prev.RefEndMs, prev.ScalePpm, prev.OffsetMs);
                    if (ivRefStart <= prev.RefEndMs || ivLocalStart < prevLocalEnd)
                    {
                        if (ivLocalStart < prevLocalEnd)
                        {
                            sawReordered = true;
                        }
                        failed = true;
                        break;
                    }
                }

                long maxRes = spanInliers.Max(a => Math.Abs(a.LocalTime - TimelineMap.FloorMap(a.RefTime, baseScale, offset)));
                if (maxRes > RadiusMs)
                {
                    failed = true;
                    break;
                }

                var spanDeltas = spanInliers.Select(a => a.LocalTime - TimelineMap.FloorMap(a.RefTime, baseScale, 0)).ToArray();
                long spread = spanDeltas.Max() - spanDeltas.Min();
                if (maxRes > worstResidual) worstResidual = maxRes;
                if (spread > worstSpread) worstSpread = spread;

                intervals.Add(new TimelineInterval(
                    ivRefStart,
                    ivRefEnd,
                    baseScale,
                    offset,
                    Math.Min(spanInliers.Length, TimelineMap.MaxAnchorsPerInterval),
                    maxRes));
                allInliers.AddRange(spanInliers);
            }

            if (failed || intervals.Count < 2 || intervals.Count > TimelineMap.MaxIntervals)
            {
                continue;
            }

            // Require at least 70% total anchor coverage across all accepted intervals.
            if (allInliers.Count * 10 < anchors.Length * 7)
            {
                continue;
            }

            if (!CoversTimeline(allInliers[0].RefTime, allInliers[^1].RefTime, refStart, refEnd) ||
                !CoversTimeline(allInliers[0].LocalTime, allInliers[^1].LocalTime, localStart, localEnd))
            {
                continue;
            }

            long effectiveSourceDur = localDurationMs is > 0
                ? localDurationMs.Value
                : Math.Max(local[^1].EndMs, intervals.Max(iv => TimelineMap.CeilMap(iv.RefEndMs, iv.ScalePpm, iv.OffsetMs)));
            long effectiveTargetDur = referenceDurationMs is > 0
                ? referenceDurationMs.Value
                : Math.Max(reference[^1].EndMs, intervals[^1].RefEndMs);

            var map = new TimelineMap(intervals, TimelineMap.MethodSubtitleText);
            if (!map.Validate(effectiveSourceDur, effectiveTargetDur))
            {
                continue;
            }

            bool better = best is null
                || allInliers.Count > bestTotalInliers
                || (allInliers.Count == bestTotalInliers && intervals.Count < bestIntervalCount)
                || (allInliers.Count == bestTotalInliers && intervals.Count == bestIntervalCount && worstResidual < bestMaxResidual)
                || (allInliers.Count == bestTotalInliers && intervals.Count == bestIntervalCount && worstResidual == bestMaxResidual
                    && baseScale == TimelineMap.ScaleUnityPpm && best.ScalePpm != TimelineMap.ScaleUnityPpm);

            if (!better)
            {
                continue;
            }

            double confidence = Math.Clamp(
                Math.Min(1, 0.6 + allInliers.Count / 40d) * allInliers.Count / anchors.Length * Math.Max(0.1, 1 - worstSpread / 1000d),
                0.0,
                1.0);
            double drift = Math.Round((baseScale - TimelineMap.ScaleUnityPpm) * 3.6, 1);

            bestTotalInliers = allInliers.Count;
            bestIntervalCount = intervals.Count;
            bestMaxResidual = worstResidual;
            best = new AlignmentResult.Matched(
                intervals[0].OffsetMs,
                Math.Round(confidence, 3),
                allInliers.Count,
                worstSpread,
                drift,
                map,
                baseScale);
        }

        return best;
    }

    private static bool HasUnmatchedEdgeRun(Anchor[] anchors, int scalePpm, long offsetMs)
    {
        if (anchors.Length == 0)
        {
            return false;
        }

        int firstInlier = -1;
        int lastInlier = -1;
        for (int i = 0; i < anchors.Length; i++)
        {
            long res = Math.Abs(anchors[i].LocalTime - TimelineMap.FloorMap(anchors[i].RefTime, scalePpm, offsetMs));
            if (res <= RadiusMs)
            {
                if (firstInlier < 0) firstInlier = i;
                lastInlier = i;
            }
        }

        if (firstInlier < 0)
        {
            return true;
        }

        int leadOutliers = firstInlier;
        int tailOutliers = anchors.Length - 1 - lastInlier;
        if (leadOutliers >= 2 || tailOutliers >= 2)
        {
            return true;
        }

        // Even a single leading or trailing mutual-best dialogue anchor shifted by >2 seconds signals a cut.
        if (leadOutliers == 1 && Math.Abs(anchors[0].LocalTime - TimelineMap.FloorMap(anchors[0].RefTime, scalePpm, offsetMs)) > 2_000)
        {
            return true;
        }

        if (tailOutliers == 1 && Math.Abs(anchors[^1].LocalTime - TimelineMap.FloorMap(anchors[^1].RefTime, scalePpm, offsetMs)) > 2_000)
        {
            return true;
        }

        return false;
    }

    private static bool HasConflictingEndRuntime(long? localDurationMs, long? referenceDurationMs, int scalePpm, long offsetMs)
    {
        if (localDurationMs is not > 0 || referenceDurationMs is not > 0)
        {
            return false;
        }

        long mappedEnd = TimelineMap.FloorMap(referenceDurationMs.Value, scalePpm, offsetMs);
        return Math.Abs(mappedEnd - localDurationMs.Value) > 10_000;
    }

    private static bool TryBuildVerifiedSpanInterval(
        long firstInlierRefMs,
        long lastInlierRefMs,
        long? localDurationMs,
        long? referenceDurationMs,
        Cue[] local,
        Cue[] reference,
        int scalePpm,
        long offsetMs,
        out long refStartMs,
        out long refEndMs)
    {
        long targetDur = referenceDurationMs is > 0
            ? referenceDurationMs.Value
            : Math.Max(reference[^1].EndMs, lastInlierRefMs);
        long mappedLastEnd = TimelineMap.CeilMap(lastInlierRefMs, scalePpm, offsetMs);
        long sourceDur = localDurationMs is > 0
            ? localDurationMs.Value
            : Math.Max(local[^1].EndMs, mappedLastEnd);

        return TimelineMap.TryClampInterval(
            firstInlierRefMs,
            lastInlierRefMs,
            scalePpm,
            offsetMs,
            sourceDur,
            targetDur,
            out refStartMs,
            out refEndMs);
    }

    private static bool TryBuildGlobalIntervalBounds(
        long? localDurationMs,
        long? referenceDurationMs,
        Cue[] local,
        Cue[] reference,
        int scalePpm,
        long offsetMs,
        out long refStartMs,
        out long refEndMs)
    {
        if (localDurationMs is > 0 && referenceDurationMs is > 0)
        {
            return TimelineMap.TryClampInterval(
                0,
                referenceDurationMs.Value,
                scalePpm,
                offsetMs,
                localDurationMs.Value,
                referenceDurationMs.Value,
                out refStartMs,
                out refEndMs);
        }

        if (localDurationMs is > 0)
        {
            long budget = localDurationMs.Value - offsetMs;
            if (budget <= 0)
            {
                refStartMs = 0;
                refEndMs = 0;
                return false;
            }

            long estimatedTargetDur = Math.Max(reference[^1].EndMs, checked((budget * TimelineMap.ScaleUnityPpm) / scalePpm));
            estimatedTargetDur = Math.Min(estimatedTargetDur, TimelineMap.MaxDurationMs);
            return TimelineMap.TryClampInterval(
                0,
                estimatedTargetDur,
                scalePpm,
                offsetMs,
                localDurationMs.Value,
                estimatedTargetDur,
                out refStartMs,
                out refEndMs);
        }

        long minRefStart = offsetMs >= 0
            ? 0L
            : checked(((-offsetMs) * TimelineMap.ScaleUnityPpm + scalePpm - 1L) / scalePpm);
        long desiredEnd = referenceDurationMs is > 0 ? referenceDurationMs.Value : Math.Max(reference[^1].EndMs, minRefStart + 1);
        if (minRefStart >= desiredEnd)
        {
            refStartMs = 0;
            refEndMs = 0;
            return false;
        }

        refStartMs = minRefStart;
        refEndMs = desiredEnd;
        return TimelineMap.FloorMap(refStartMs, scalePpm, offsetMs) >= 0
            && TimelineMap.CeilMap(refEndMs, scalePpm, offsetMs) > TimelineMap.FloorMap(refStartMs, scalePpm, offsetMs);
    }

    private static void AddTheilSenScaleCandidates(Anchor[] anchors, HashSet<int> target)
    {
        // Downsample evenly to at most 80 anchors so pairwise slope computation stays fast.
        Anchor[] sample;
        if (anchors.Length <= 80)
        {
            sample = anchors;
        }
        else
        {
            sample = new Anchor[80];
            for (int i = 0; i < 80; i++)
            {
                sample[i] = anchors[(int)((long)i * (anchors.Length - 1) / 79)];
            }
        }

        var slopes = new List<int>();
        for (int i = 0; i < sample.Length; i++)
        {
            for (int j = i + 1; j < sample.Length; j++)
            {
                long dRef = sample[j].RefTime - sample[i].RefTime;
                if (dRef < 60_000)
                {
                    continue;
                }

                long dLoc = sample[j].LocalTime - sample[i].LocalTime;
                if (dLoc <= 0)
                {
                    continue;
                }

                long ppm = (long)Math.Round(dLoc * (double)TimelineMap.ScaleUnityPpm / dRef);
                if (ppm >= TimelineMap.MinScalePpm && ppm <= TimelineMap.MaxScalePpm)
                {
                    slopes.Add((int)ppm);
                }
            }
        }

        if (slopes.Count == 0)
        {
            return;
        }

        slopes.Sort();
        target.Add(slopes[slopes.Count / 2]);
        target.Add(slopes[slopes.Count / 4]);
        target.Add(slopes[(slopes.Count * 3) / 4]);
    }

    private static bool TryComputeMedianLocalSlopePpm(Anchor[] anchors, out int slopePpm)
    {
        var slopes = new List<int>();
        for (int i = 0; i + 1 < anchors.Length; i++)
        {
            long dRef = anchors[i + 1].RefTime - anchors[i].RefTime;
            long dLoc = anchors[i + 1].LocalTime - anchors[i].LocalTime;
            if (dRef < 10_000 || dLoc <= 0)
            {
                continue;
            }

            long ppm = (long)Math.Round(dLoc * (double)TimelineMap.ScaleUnityPpm / dRef);
            if (ppm >= TimelineMap.MinScalePpm && ppm <= TimelineMap.MaxScalePpm)
            {
                slopes.Add((int)ppm);
            }
        }

        if (slopes.Count < 3)
        {
            slopePpm = TimelineMap.ScaleUnityPpm;
            return false;
        }

        slopes.Sort();
        slopePpm = slopes[slopes.Count / 2];
        return true;
    }

    private static bool TryComputeOlsScalePpm(Anchor[] inliers, out int scalePpm)
    {
        scalePpm = TimelineMap.ScaleUnityPpm;
        if (inliers.Length < 2)
        {
            return false;
        }

        double meanX = inliers.Average(a => (double)a.RefTime);
        double meanY = inliers.Average(a => (double)a.LocalTime);
        double cov = 0;
        double varX = 0;
        foreach (var a in inliers)
        {
            double dx = a.RefTime - meanX;
            cov += dx * (a.LocalTime - meanY);
            varX += dx * dx;
        }

        if (varX <= 0)
        {
            return false;
        }

        long ppm = (long)Math.Round((cov / varX) * TimelineMap.ScaleUnityPpm);
        if (ppm < TimelineMap.MinScalePpm || ppm > TimelineMap.MaxScalePpm)
        {
            return false;
        }

        scalePpm = (int)ppm;
        return true;
    }

    private static long[] DeduplicateTimestamps(IReadOnlyList<long> raw, long durationMs)
    {
        var sorted = raw.Where(t => t >= 0 && t <= durationMs).Order().ToArray();
        if (sorted.Length == 0)
        {
            return [];
        }

        var kept = new List<long>(sorted.Length) { sorted[0] };
        long last = sorted[0];
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] - last > TimestampDedupeMs)
            {
                kept.Add(sorted[i]);
                last = sorted[i];
            }
        }

        return kept.ToArray();
    }

    private static int LowerBound(long[] sorted, long value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (sorted[mid] < value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static long[] DenseWindow(List<long> sorted, long widthMs)
    {
        int bestStart = 0, bestCount = 0, left = 0;
        for (int right = 0; right < sorted.Count; right++)
        {
            while (sorted[right] - sorted[left] > widthMs) left++;
            int count = right - left + 1;
            if (count > bestCount)
            {
                bestStart = left;
                bestCount = count;
            }
        }

        var result = new long[bestCount];
        for (int i = 0; i < bestCount; i++)
        {
            result[i] = sorted[bestStart + i];
        }
        return result;
    }

    private static List<(int LocalIdx, int RefIdx)> MatchOneToOne(
        long[] local,
        long[] reference,
        int scalePpm,
        long offsetMs,
        long toleranceMs)
    {
        var candidates = new List<(long Error, int RefIdx, int LocalIdx)>();
        for (int j = 0; j < reference.Length; j++)
        {
            long target = TimelineMap.FloorMap(reference[j], scalePpm, offsetMs);
            int lo = LowerBound(local, target - toleranceMs);
            for (int i = lo; i < local.Length && local[i] <= target + toleranceMs; i++)
            {
                candidates.Add((Math.Abs(local[i] - target), j, i));
            }
        }

        candidates.Sort((a, b) =>
        {
            int cmp = a.Error.CompareTo(b.Error);
            if (cmp != 0) return cmp;
            cmp = a.RefIdx.CompareTo(b.RefIdx);
            return cmp != 0 ? cmp : a.LocalIdx.CompareTo(b.LocalIdx);
        });

        var usedLocal = new bool[local.Length];
        var usedRef = new bool[reference.Length];
        var matched = new List<(int LocalIdx, int RefIdx)>();

        foreach (var (_, refIdx, localIdx) in candidates)
        {
            if (usedRef[refIdx] || usedLocal[localIdx])
            {
                continue;
            }

            usedRef[refIdx] = true;
            usedLocal[localIdx] = true;
            matched.Add((localIdx, refIdx));
        }

        return matched;
    }

    private static bool CoversTimeline(long first, long last, long start, long end) =>
        end > start && first <= start + (end - start) / 3 && last >= end - (end - start) / 3;

    private static long Median(long[] sorted) => (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;

    private static long[] Peak(long[] sorted)
    {
        int start = 0, count = 0, left = 0;
        for (int right = 0; right < sorted.Length; right++)
        {
            while (sorted[right] - sorted[left] > 2 * RadiusMs) left++;
            if (right - left + 1 > count)
            {
                start = left;
                count = right - left + 1;
            }
        }
        return sorted[start..(start + count)];
    }
}
