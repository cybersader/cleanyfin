using System;
using System.Collections.Generic;
using System.Linq;

namespace Cleanyfin.Marking;

/// <summary>
/// One strictly ordered, piecewise-linear interval mapping reference release timestamps onto local copy timestamps
/// via exact integer arithmetic:
/// <list type="bullet">
/// <item><description><c>FloorMap(refMs) = (refMs * ScalePpm) / 1_000_000 + OffsetMs</c></description></item>
/// <item><description><c>CeilMap(refMs) = (refMs * ScalePpm + 999_999) / 1_000_000 + OffsetMs</c></description></item>
/// </list>
/// </summary>
public sealed record TimelineInterval(
    long RefStartMs,
    long RefEndMs,
    int ScalePpm,
    long OffsetMs,
    int AnchorCount,
    long MaxResidualMs);

/// <summary>
/// Piecewise-linear timeline calibration map shared across local alignment, Hub submission, and zero-trust playback
/// transformation. Matches the Go Hub v2 calibration wire contract and rounding semantics bit-for-bit.
/// </summary>
public sealed record TimelineMap(IReadOnlyList<TimelineInterval> Intervals, string Method)
{
    public const int ScaleUnityPpm = 1_000_000;
    public const int MinScalePpm = 900_000;
    public const int MaxScalePpm = 1_100_000;
    public const int MaxIntervals = 16;
    public const long MaxOffsetMs = 1_800_000;
    public const long MaxDurationDeltaMs = 1_800_000;
    public const long MaxResidualMs = 500;
    public const int MinAnchorsPerInterval = 2;
    public const int MaxAnchorsPerInterval = 1_000;
    public const int MaxTotalAnchors = 5_000;
    public const long MaxDurationMs = 48L * 60 * 60 * 1000;

    public const long V1MaxOffsetMs = 300_000;
    public const long V1MaxDurationDeltaMs = 300_000;

    public const string MethodSubtitleText = "subtitle_text";
    public const string MethodProfanityTimestamps = "profanity_timestamps";
    public const string MethodAudioChroma = "audio_chroma";

    public static bool IsValidMethod(string? method) =>
        method is MethodSubtitleText or MethodProfanityTimestamps or MethodAudioChroma;

    /// <summary>Exact floor projection from reference time to local time (bit-for-bit identical to Go FloorMapV2).</summary>
    public static long FloorMap(long refMs, int scalePpm, long offsetMs) =>
        checked((refMs * scalePpm) / ScaleUnityPpm + offsetMs);

    /// <summary>Exact ceiling projection from reference time to local time (bit-for-bit identical to Go CeilMapV2).</summary>
    public static long CeilMap(long refMs, int scalePpm, long offsetMs) =>
        checked((refMs * scalePpm + (ScaleUnityPpm - 1L)) / ScaleUnityPpm + offsetMs);

    /// <summary>
    /// Clamps a desired reference interval <c>[desiredRefStartMs, desiredRefEndMs]</c> to the widest sub-range whose
    /// projected local start and end stay strictly inside <c>[0, sourceDurationMs]</c> and <c>[0, targetDurationMs]</c>.
    /// </summary>
    public static bool TryClampInterval(
        long desiredRefStartMs,
        long desiredRefEndMs,
        int scalePpm,
        long offsetMs,
        long sourceDurationMs,
        long targetDurationMs,
        out long clampedRefStartMs,
        out long clampedRefEndMs)
    {
        clampedRefStartMs = 0;
        clampedRefEndMs = 0;
        if (scalePpm < MinScalePpm || scalePpm > MaxScalePpm
            || offsetMs < -MaxOffsetMs || offsetMs > MaxOffsetMs
            || sourceDurationMs <= 0 || sourceDurationMs > MaxDurationMs
            || targetDurationMs <= 0 || targetDurationMs > MaxDurationMs)
        {
            return false;
        }

        try
        {
            long minRefStart = offsetMs >= 0
                ? 0L
                : checked(((-offsetMs) * ScaleUnityPpm + scalePpm - 1L) / scalePpm);

            long budget = checked(sourceDurationMs - offsetMs);
            if (budget <= 0)
            {
                return false;
            }

            long maxRefEnd = Math.Min(targetDurationMs, checked((budget * ScaleUnityPpm) / scalePpm));
            long start = Math.Max(Math.Max(0L, desiredRefStartMs), minRefStart);
            long end = Math.Min(desiredRefEndMs, maxRefEnd);
            if (start >= end)
            {
                return false;
            }

            long localStart = FloorMap(start, scalePpm, offsetMs);
            long localEnd = CeilMap(end, scalePpm, offsetMs);
            if (localStart < 0 || localEnd <= localStart || localEnd > sourceDurationMs)
            {
                return false;
            }

            clampedRefStartMs = start;
            clampedRefEndMs = end;
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    /// <summary>Validates all Go Hub v2 calibration invariants against the local source and target durations.</summary>
    public bool Validate(long sourceDurationMs, long targetDurationMs) =>
        Validate(sourceDurationMs, targetDurationMs, out _);

    /// <summary>Validates all Go Hub v2 calibration invariants, returning a machine-readable diagnostic on failure.</summary>
    public bool Validate(long sourceDurationMs, long targetDurationMs, out string? error)
    {
        if (sourceDurationMs <= 0 || sourceDurationMs > MaxDurationMs)
        {
            error = "sourceDurationMs out of range";
            return false;
        }

        if (targetDurationMs <= 0 || targetDurationMs > MaxDurationMs)
        {
            error = "targetDurationMs out of range";
            return false;
        }

        if (Math.Abs(sourceDurationMs - targetDurationMs) > MaxDurationDeltaMs)
        {
            error = "duration delta exceeds limit";
            return false;
        }

        if (!IsValidMethod(Method))
        {
            error = "invalid method";
            return false;
        }

        if (Intervals is null || Intervals.Count < 1 || Intervals.Count > MaxIntervals)
        {
            error = "interval count out of range";
            return false;
        }

        int totalAnchors = 0;
        long prevRefEnd = 0;
        long prevLocalEnd = 0;
        bool hasPrev = false;

        foreach (var iv in Intervals)
        {
            if (iv is null)
            {
                error = "null interval";
                return false;
            }

            if (iv.RefStartMs < 0 || iv.RefStartMs >= iv.RefEndMs || iv.RefEndMs > targetDurationMs)
            {
                error = "reference interval bounds out of range";
                return false;
            }

            if (iv.ScalePpm < MinScalePpm || iv.ScalePpm > MaxScalePpm)
            {
                error = "scalePpm out of range";
                return false;
            }

            if (iv.OffsetMs < -MaxOffsetMs || iv.OffsetMs > MaxOffsetMs)
            {
                error = "offsetMs out of range";
                return false;
            }

            if (iv.AnchorCount < MinAnchorsPerInterval || iv.AnchorCount > MaxAnchorsPerInterval)
            {
                error = "anchorCount out of range";
                return false;
            }

            if (iv.MaxResidualMs < 0 || iv.MaxResidualMs > MaxResidualMs)
            {
                error = "maxResidualMs out of range";
                return false;
            }

            totalAnchors += iv.AnchorCount;
            if (totalAnchors > MaxTotalAnchors)
            {
                error = "total anchor count exceeds limit";
                return false;
            }

            long localStart;
            long localEnd;
            try
            {
                localStart = FloorMap(iv.RefStartMs, iv.ScalePpm, iv.OffsetMs);
                localEnd = CeilMap(iv.RefEndMs, iv.ScalePpm, iv.OffsetMs);
            }
            catch (OverflowException)
            {
                error = "projected interval overflowed";
                return false;
            }

            if (localStart < 0 || localStart >= localEnd || localEnd > sourceDurationMs)
            {
                error = "mapped local interval bounds out of range";
                return false;
            }

            if (hasPrev)
            {
                if (iv.RefStartMs < prevRefEnd)
                {
                    error = "reference intervals overlap or are out of order";
                    return false;
                }

                if (localStart < prevLocalEnd)
                {
                    error = "mapped local intervals overlap or are out of order";
                    return false;
                }
            }

            prevRefEnd = iv.RefEndMs;
            prevLocalEnd = localEnd;
            hasPrev = true;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Maps a target segment onto the local timeline if and only if the entire segment lies inside one verified
    /// interval and its projected bounds remain strictly within <c>[0, sourceDurationMs]</c>. Segments outside
    /// verified intervals or crossing an uncovered cut gap are withheld.
    /// </summary>
    public bool TryMapSegment(
        long segStartMs,
        long segEndMs,
        long sourceDurationMs,
        out long mappedStartMs,
        out long mappedEndMs)
    {
        mappedStartMs = 0;
        mappedEndMs = 0;

        if (segStartMs < 0 || segEndMs <= segStartMs || sourceDurationMs <= 0 || Intervals is null)
        {
            return false;
        }

        foreach (var iv in Intervals)
        {
            if (iv is null)
            {
                continue;
            }

            if (segStartMs >= iv.RefStartMs && segEndMs <= iv.RefEndMs)
            {
                if (iv.ScalePpm < MinScalePpm || iv.ScalePpm > MaxScalePpm)
                {
                    return false;
                }

                try
                {
                    long ms = FloorMap(segStartMs, iv.ScalePpm, iv.OffsetMs);
                    long me = CeilMap(segEndMs, iv.ScalePpm, iv.OffsetMs);
                    if (ms < 0 || me <= ms || me > sourceDurationMs)
                    {
                        return false;
                    }

                    mappedStartMs = ms;
                    mappedEndMs = me;
                    return true;
                }
                catch (OverflowException)
                {
                    return false;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// True when this map is a pure full-film constant shift compatible with v1 <c>/api/v1/calibrations</c>
    /// (single unity-scale interval covering <c>[0, targetDurationMs]</c> with offset and runtime delta within +/- 5 minutes).
    /// </summary>
    public bool IsPureV1ConstantOffset(long sourceDurationMs, long targetDurationMs, out long offsetMs)
    {
        if (Intervals is { Count: 1 }
            && Intervals[0] is { } iv
            && iv.ScalePpm == ScaleUnityPpm
            && Math.Abs(iv.OffsetMs) <= V1MaxOffsetMs
            && Math.Abs(sourceDurationMs - targetDurationMs) <= V1MaxDurationDeltaMs)
        {
            long fullStart = Math.Max(0, -iv.OffsetMs);
            long fullEnd = Math.Min(targetDurationMs, sourceDurationMs - iv.OffsetMs);
            if (iv.RefStartMs == fullStart && iv.RefEndMs == fullEnd)
            {
                offsetMs = iv.OffsetMs;
                return true;
            }
        }

        offsetMs = 0;
        return false;
    }

    /// <summary>True when two interval lists produce identical coordinate mappings across all intervals.</summary>
    public static bool IntervalsAgree(IReadOnlyList<TimelineInterval> a, IReadOnlyList<TimelineInterval> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].RefStartMs != b[i].RefStartMs
                || a[i].RefEndMs != b[i].RefEndMs
                || a[i].ScalePpm != b[i].ScalePpm
                || a[i].OffsetMs != b[i].OffsetMs)
            {
                return false;
            }
        }

        return true;
    }
}
