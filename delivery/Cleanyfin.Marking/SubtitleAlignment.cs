using System.Text.RegularExpressions;

namespace Cleanyfin.Marking;

/// <summary>Only timing evidence crosses the alignment boundary. Offset is local time minus reference time.</summary>
public abstract record AlignmentResult
{
    public sealed record Matched(long OffsetMs, double Confidence, int MatchedCues, long SpreadMs, double DriftMsPerHour) : AlignmentResult;
    public sealed record Refused(AlignmentRefusal Reason) : AlignmentResult;
}

public enum AlignmentRefusal { EmptySubtitles, TooFewMatches, AmbiguousOffset, SpeedOrCutMismatch }

/// <summary>Find independent dialogue anchors before fitting a constant offset. Never fit only the winning
/// cluster: that would hide a speed change or a second cut in the rest of the film.</summary>
public static partial class SubtitleAlignment
{
    public const long MaxOffsetMs = 300_000;
    private const int MinAnchors = 5;
    private const int MaxOccurrences = 24;
    private const int RadiusMs = 250;

    private sealed record Cue(long StartMs, long EndMs, HashSet<string> Tokens);
    private readonly record struct Anchor(long Time, long Delta);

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
            foreach (var token in to[j].Tokens)
            {
                if (!index.TryGetValue(token, out var hits)) index[token] = hits = [];
                if (hits.Count <= MaxOccurrences) hits.Add(j);
            }

        var best = new int[from.Length];
        Array.Fill(best, -1);
        var candidates = new HashSet<int>();
        for (int i = 0; i < from.Length; i++)
        {
            var cue = from[i];
            if (cue.Tokens.Count < 2) continue;
            candidates.Clear();
            foreach (var token in cue.Tokens)
                if (index.TryGetValue(token, out var hits) && hits.Count <= MaxOccurrences)
                    candidates.UnionWith(hits);

            double highest = 0;
            foreach (int j in candidates)
            {
                var other = to[j];
                if (Math.Abs(cue.StartMs - other.StartMs) > MaxOffsetMs) continue;
                int shared = cue.Tokens.Count(other.Tokens.Contains);
                double score = (double)shared / (cue.Tokens.Count + other.Tokens.Count - shared);
                if (score < 0.7 || score < highest) continue;
                // Never break a tie by choosing the nearest timestamp: that biases the result toward zero.
                best[i] = score == highest ? -1 : j;
                highest = score;
            }
        }
        return best;
    }

    public static AlignmentResult Estimate(string localSubtitleText, string referenceSubtitleText, long? localDurationMs = null)
    {
        var local = Parse(localSubtitleText);
        if (localDurationMs is > 0)
            local = local.Where(c => c.StartMs < localDurationMs).ToArray();
        var reference = Parse(referenceSubtitleText);
        if (local.Length == 0 || reference.Length == 0)
            return new AlignmentResult.Refused(AlignmentRefusal.EmptySubtitles);

        var forward = BestMatches(reference, local);
        var reverse = BestMatches(local, reference);
        var anchors = forward.Select((j, i) => (i, j))
            .Where(p => p.j >= 0 && reverse[p.j] == p.i)
            .Select(p => new Anchor(reference[p.i].StartMs, local[p.j].StartMs - reference[p.i].StartMs))
            .DistinctBy(a => a.Time).ToArray();
        if (anchors.Length < MinAnchors)
            return new AlignmentResult.Refused(AlignmentRefusal.TooFewMatches);

        // A sliding 500 ms bin avoids splitting one peak at an arbitrary bucket boundary.
        var sorted = anchors.Select(a => a.Delta).Order().ToArray();
        var peak = Peak(sorted);
        long offset = Median(peak);
        var others = sorted.Where(d => Math.Abs(d - offset) > 2 * RadiusMs).ToArray();
        int runnerUp = Peak(others).Length;
        if (runnerUp >= 2 && runnerUp * 2 >= peak.Length)
            return new AlignmentResult.Refused(AlignmentRefusal.AmbiguousOffset);

        int n = Math.Max(1, anchors.Length / 3);
        var early = anchors[..n];
        var late = anchors[^n..];
        long change = Median(late.Select(a => a.Delta).Order().ToArray()) - Median(early.Select(a => a.Delta).Order().ToArray());
        long elapsed = late[n / 2].Time - early[n / 2].Time;
        double drift = change * 3_600_000d / elapsed;
        if (runnerUp >= 3 || peak.Length * 5 < anchors.Length * 4 ||
            (Math.Abs(change) > 100 && Math.Abs(drift) > 500) || Math.Abs(change) > RadiusMs)
            return new AlignmentResult.Refused(AlignmentRefusal.SpeedOrCutMismatch);

        // Matching the prologue alone is not evidence for the rest of the release.
        var inliers = anchors.Where(a => Math.Abs(a.Delta - offset) <= RadiusMs).ToArray();
        long localStart = localDurationMs is > 0 ? 0 : local[0].StartMs;
        long localEnd = localDurationMs is > 0 ? localDurationMs.Value : local[^1].StartMs;
        if (inliers.Length < MinAnchors ||
            !CoversTimeline(inliers[0].Time, inliers[^1].Time, reference[0].StartMs, reference[^1].StartMs) ||
            !CoversTimeline(inliers[0].Time + inliers[0].Delta, inliers[^1].Time + inliers[^1].Delta, localStart, localEnd))
            return new AlignmentResult.Refused(AlignmentRefusal.TooFewMatches);

        long spread = inliers.Max(a => a.Delta) - inliers.Min(a => a.Delta);
        // A consensus score, not a probability: reward additional anchors, agreement and tight timing.
        double confidence = Math.Min(1, 0.6 + inliers.Length / 40d) * inliers.Length / anchors.Length * (1 - spread / 1000d);
        return new AlignmentResult.Matched(offset, Math.Round(confidence, 3), inliers.Length, spread, Math.Round(drift, 1));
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
