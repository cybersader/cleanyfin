using Cleanyfin.Marking;

namespace Marking.Contract.Tests;

[Trait("Category", "Marking")]
public sealed class TimelineMapTests
{
    private const long TwoHoursMs = 7_200_000;

    [Fact]
    public void FloorAndCeilMapMatchGoIntegerRoundingBitForBit()
    {
        // Unity scale: exact identity + offset.
        Assert.Equal(5_000L, TimelineMap.FloorMap(0, TimelineMap.ScaleUnityPpm, 5_000));
        Assert.Equal(5_000L, TimelineMap.CeilMap(0, TimelineMap.ScaleUnityPpm, 5_000));
        Assert.Equal(55_800L, TimelineMap.FloorMap(60_000, TimelineMap.ScaleUnityPpm, -4_200));
        Assert.Equal(55_800L, TimelineMap.CeilMap(60_000, TimelineMap.ScaleUnityPpm, -4_200));

        // PAL 23.976 -> 25fps (959_041 ppm): non-integer projections round outward (floor start, ceil end).
        // 1 * 959_041 = 959_041 -> floor = 0, ceil = (959_041 + 999_999) / 1_000_000 = 1.
        Assert.Equal(0L, TimelineMap.FloorMap(1, 959_041, 0));
        Assert.Equal(1L, TimelineMap.CeilMap(1, 959_041, 0));

        // 1_000_000 * 959_041 = exact 959_041 -> floor == ceil == 959_041.
        Assert.Equal(959_041L, TimelineMap.FloorMap(1_000_000, 959_041, 0));
        Assert.Equal(959_041L, TimelineMap.CeilMap(1_000_000, 959_041, 0));

        // 1_000_001 * 959_041 = 959_041_959_041 -> floor = 959_041, ceil = 959_042.
        Assert.Equal(959_041L, TimelineMap.FloorMap(1_000_001, 959_041, 0));
        Assert.Equal(959_042L, TimelineMap.CeilMap(1_000_001, 959_041, 0));

        // Negative offset with fractional scaling (25 -> 23.976, 1_042_708 ppm).
        // 60_001 * 1_042_708 = 62_563_522_708 -> floor = 62_563, ceil = 62_564; minus 2_000 -> 60_563 / 60_564.
        Assert.Equal(60_563L, TimelineMap.FloorMap(60_001, 1_042_708, -2_000));
        Assert.Equal(60_564L, TimelineMap.CeilMap(60_001, 1_042_708, -2_000));
    }

    [Fact]
    public void PalAffineMapValidatesAndMapsSegmentsAccurately()
    {
        const long refDur = 9_000_000; // 2.5 hours
        const int palScale = 959_041;  // 23.976 / 25
        long localDur = TimelineMap.CeilMap(refDur, palScale, 0); // 8_631_369 ms (~368.6s shorter!)

        var map = new TimelineMap(
            [new TimelineInterval(0, refDur, palScale, 0, 20, 4)],
            TimelineMap.MethodSubtitleText);

        Assert.True(map.Validate(localDur, refDur, out var err), err);
        Assert.False(map.IsPureV1ConstantOffset(localDur, refDur, out _));

        // Map a segment near the end of the 2.5h film: [8_000_000, 8_010_000].
        Assert.True(map.TryMapSegment(8_000_000, 8_010_000, localDur, out long ms, out long me));
        Assert.Equal(TimelineMap.FloorMap(8_000_000, palScale, 0), ms);
        Assert.Equal(TimelineMap.CeilMap(8_010_000, palScale, 0), me);
    }

    [Fact]
    public void PiecewiseMapWithholdsSegmentsInsideOrCrossingCutGaps()
    {
        // Extended cut: 60s inserted between ref 1_800_000 and ref 1_900_000 (uncovered gap).
        var map = new TimelineMap(
            [
                new TimelineInterval(10_000, 1_800_000, TimelineMap.ScaleUnityPpm, 0, 10, 15),
                new TimelineInterval(1_900_000, 7_100_000, TimelineMap.ScaleUnityPpm, 60_000, 14, 20),
            ],
            TimelineMap.MethodSubtitleText);

        long sourceDur = TwoHoursMs + 60_000;
        Assert.True(map.Validate(sourceDur, TwoHoursMs, out var err), err);
        Assert.False(map.IsPureV1ConstantOffset(sourceDur, TwoHoursMs, out _));

        // Inside interval 0 -> maps with 0 shift.
        Assert.True(map.TryMapSegment(60_000, 75_000, sourceDur, out long s0, out long e0));
        Assert.Equal((60_000L, 75_000L), (s0, e0));

        // Inside interval 1 -> maps with +60_000 shift.
        Assert.True(map.TryMapSegment(2_000_000, 2_015_000, sourceDur, out long s1, out long e1));
        Assert.Equal((2_060_000L, 2_075_000L), (s1, e1));

        // Before interval 0 -> withheld.
        Assert.False(map.TryMapSegment(1_000, 5_000, sourceDur, out _, out _));

        // Entirely inside cut gap (1_800_000..1_900_000) -> withheld.
        Assert.False(map.TryMapSegment(1_820_000, 1_840_000, sourceDur, out _, out _));

        // Crossing out of interval 0 into cut gap -> withheld.
        Assert.False(map.TryMapSegment(1_795_000, 1_805_000, sourceDur, out _, out _));

        // Crossing from cut gap into interval 1 -> withheld.
        Assert.False(map.TryMapSegment(1_895_000, 1_905_000, sourceDur, out _, out _));

        // Spanning across the cut gap from interval 0 to interval 1 -> withheld.
        Assert.False(map.TryMapSegment(1_790_000, 1_910_000, sourceDur, out _, out _));

        // After interval 1 -> withheld.
        Assert.False(map.TryMapSegment(7_110_000, 7_120_000, sourceDur, out _, out _));
    }

    [Fact]
    public void ValidateRejectsReorderedOverlappingAndOutOfBoundsMaps()
    {
        // Reordered in local time (monotone in ref time, backwards in local time).
        var reordered = new TimelineMap(
            [
                new TimelineInterval(100_000, 1_000_000, TimelineMap.ScaleUnityPpm, 1_500_000, 5, 10),
                new TimelineInterval(2_000_000, 3_000_000, TimelineMap.ScaleUnityPpm, -1_500_000, 5, 10),
            ],
            TimelineMap.MethodSubtitleText);
        Assert.False(reordered.Validate(TwoHoursMs, TwoHoursMs));

        // Overlapping in reference time.
        var refOverlap = new TimelineMap(
            [
                new TimelineInterval(0, 1_000_000, TimelineMap.ScaleUnityPpm, 0, 5, 0),
                new TimelineInterval(999_999, 2_000_000, TimelineMap.ScaleUnityPpm, 50_000, 5, 0),
            ],
            TimelineMap.MethodSubtitleText);
        Assert.False(refOverlap.Validate(TwoHoursMs, TwoHoursMs));

        // Overlapping in mapped local time (even when disjoint in ref time).
        var localOverlap = new TimelineMap(
            [
                new TimelineInterval(0, 1_000_000, TimelineMap.ScaleUnityPpm, 100_000, 5, 0),
                new TimelineInterval(1_050_000, 2_000_000, TimelineMap.ScaleUnityPpm, 0, 5, 0),
            ],
            TimelineMap.MethodSubtitleText);
        Assert.False(localOverlap.Validate(TwoHoursMs, TwoHoursMs));

        // Invalid method.
        var badMethod = new TimelineMap([new TimelineInterval(0, TwoHoursMs, TimelineMap.ScaleUnityPpm, 0, 5, 0)], "manual_guess");
        Assert.False(badMethod.Validate(TwoHoursMs, TwoHoursMs));

        // Scale out of bounds.
        var badScaleLow = new TimelineMap([new TimelineInterval(0, TwoHoursMs, TimelineMap.MinScalePpm - 1, 0, 5, 0)], TimelineMap.MethodSubtitleText);
        Assert.False(badScaleLow.Validate(TwoHoursMs, TwoHoursMs));
        var badScaleHigh = new TimelineMap([new TimelineInterval(0, 1_000_000, TimelineMap.MaxScalePpm + 1, 0, 5, 0)], TimelineMap.MethodSubtitleText);
        Assert.False(badScaleHigh.Validate(TwoHoursMs, TwoHoursMs));

        // Residual > 500ms, anchors < 2, anchors > 1000, total anchors > 5000, > 16 intervals.
        Assert.False(new TimelineMap([new TimelineInterval(0, TwoHoursMs, TimelineMap.ScaleUnityPpm, 0, 5, 501)], TimelineMap.MethodSubtitleText).Validate(TwoHoursMs, TwoHoursMs));
        Assert.False(new TimelineMap([new TimelineInterval(0, TwoHoursMs, TimelineMap.ScaleUnityPpm, 0, 1, 0)], TimelineMap.MethodSubtitleText).Validate(TwoHoursMs, TwoHoursMs));
        Assert.False(new TimelineMap([new TimelineInterval(0, TwoHoursMs, TimelineMap.ScaleUnityPpm, 0, 1_001, 0)], TimelineMap.MethodSubtitleText).Validate(TwoHoursMs, TwoHoursMs));

        var tooManyTotalAnchors = Enumerable.Range(0, 6)
            .Select(i => new TimelineInterval(i * 1_000_000L, i * 1_000_000L + 500_000L, TimelineMap.ScaleUnityPpm, 0, 900, 0))
            .ToArray();
        Assert.False(new TimelineMap(tooManyTotalAnchors, TimelineMap.MethodSubtitleText).Validate(TwoHoursMs, TwoHoursMs));

        var tooManyIntervals = Enumerable.Range(0, 17)
            .Select(i => new TimelineInterval(i * 100_000L, i * 100_000L + 50_000L, TimelineMap.ScaleUnityPpm, 0, 2, 0))
            .ToArray();
        Assert.False(new TimelineMap(tooManyIntervals, TimelineMap.MethodSubtitleText).Validate(TwoHoursMs, TwoHoursMs));

        // Duration delta > 30 min.
        Assert.False(new TimelineMap([new TimelineInterval(0, 1_000_000, TimelineMap.ScaleUnityPpm, 0, 5, 0)], TimelineMap.MethodSubtitleText)
            .Validate(TwoHoursMs, TwoHoursMs + TimelineMap.MaxDurationDeltaMs + 1));
    }

    [Fact]
    public void PureV1ConstantOffsetClassificationDistinguishesV1FromV2()
    {
        // Pure full-film unity constant offset (+12.5s, source = target + 12.5s) -> v1.
        long target = 3_587_500;
        long source = 3_600_000;
        var pureV1 = new TimelineMap([new TimelineInterval(0, target, TimelineMap.ScaleUnityPpm, 12_500, 10, 0)], TimelineMap.MethodSubtitleText);
        Assert.True(pureV1.IsPureV1ConstantOffset(source, target, out long off));
        Assert.Equal(12_500L, off);

        // Large constant shift (> 5 min) -> v2.
        var largeShift = new TimelineMap([new TimelineInterval(0, 3_200_000, TimelineMap.ScaleUnityPpm, 400_000, 10, 0)], TimelineMap.MethodSubtitleText);
        Assert.False(largeShift.IsPureV1ConstantOffset(3_600_000, 3_200_000, out _));

        // Clamped negative full-film constant shift (-5s, source = target - 5s) -> v1.
        var clampedStart = new TimelineMap([new TimelineInterval(5_000, 3_600_000, TimelineMap.ScaleUnityPpm, -5_000, 10, 0)], TimelineMap.MethodProfanityTimestamps);
        Assert.True(clampedStart.IsPureV1ConstantOffset(3_595_000, 3_600_000, out long negOff));
        Assert.Equal(-5_000L, negOff);

        // Anchor-bounded sub-film constant shift (does not extrapolate outside verified anchors) -> v2.
        var anchorBounded = new TimelineMap([new TimelineInterval(120_000, 3_400_000, TimelineMap.ScaleUnityPpm, 5_000, 10, 0)], TimelineMap.MethodProfanityTimestamps);
        Assert.False(anchorBounded.IsPureV1ConstantOffset(3_605_000, 3_600_000, out _));

        // PAL scale -> v2.
        var pal = new TimelineMap([new TimelineInterval(0, target, 959_041, 0, 10, 0)], TimelineMap.MethodSubtitleText);
        Assert.False(pal.IsPureV1ConstantOffset(source, target, out _));

        // Multi-interval piecewise -> v2.
        var piecewise = new TimelineMap(
            [
                new TimelineInterval(0, 1_000_000, TimelineMap.ScaleUnityPpm, 0, 5, 0),
                new TimelineInterval(1_100_000, target, TimelineMap.ScaleUnityPpm, 10_000, 5, 0),
            ],
            TimelineMap.MethodSubtitleText);
        Assert.False(piecewise.IsPureV1ConstantOffset(source, target, out _));
    }

    [Fact]
    public void EstimateFromTimestampsHandlesConstantShiftPalSpeedupAndRefusesInvalidInputs()
    {
        // 1. Constant shift (+5_000 ms) across a 2-hour film.
        long[] refEvents = [120_000, 480_000, 910_000, 1_540_000, 2_320_000, 3_190_000, 4_250_000, 5_110_000, 6_040_000, 6_810_000];
        long[] localConst = refEvents.Select((t, idx) => t + 5_000 + (idx % 3 - 1) * 30).ToArray();

        var constMatch = Assert.IsType<AlignmentResult.Matched>(
            SubtitleAlignment.EstimateFromTimestamps(localConst, refEvents, TwoHoursMs + 5_000, TwoHoursMs));
        Assert.Equal(5_000L, constMatch.OffsetMs);
        Assert.Equal(TimelineMap.ScaleUnityPpm, constMatch.ScalePpm);
        Assert.Equal(10, constMatch.MatchedCues);
        Assert.NotNull(constMatch.Map);
        Assert.Equal(TimelineMap.MethodProfanityTimestamps, constMatch.Map!.Method);
        // Interval stays strictly bounded to the verified matched events (never extrapolates past an unverified cut).
        Assert.Equal(refEvents[0], constMatch.Map.Intervals[0].RefStartMs);
        Assert.Equal(refEvents[^1], constMatch.Map.Intervals[0].RefEndMs);
        Assert.False(constMatch.Map.IsPureV1ConstantOffset(TwoHoursMs + 5_000, TwoHoursMs, out _));

        // 2. PAL 25fps speedup (23.976 / 25 = 959_041 ppm) on a 2.5h film (>300s drift at the end!).
        const long longRefDur = 9_000_000;
        long longLocalDur = TimelineMap.CeilMap(longRefDur, 959_041, 0);
        long[] longRefEvents = [180_000, 950_000, 1_840_000, 2_910_000, 4_120_000, 5_380_000, 6_490_000, 7_520_000, 8_410_000, 8_820_000];
        long[] localPal = longRefEvents.Select(t => TimelineMap.FloorMap(t, 959_041, 1_200)).ToArray();

        var palMatch = Assert.IsType<AlignmentResult.Matched>(
            SubtitleAlignment.EstimateFromTimestamps(localPal, longRefEvents, longLocalDur + 1_200, longRefDur));
        Assert.Equal(959_041, palMatch.ScalePpm);
        Assert.Equal(1_200L, palMatch.OffsetMs);
        Assert.Equal(10, palMatch.MatchedCues);
        Assert.NotNull(palMatch.Map);
        Assert.Equal(TimelineMap.MethodProfanityTimestamps, palMatch.Map!.Method);
        Assert.False(palMatch.Map.IsPureV1ConstantOffset(longLocalDur + 1_200, longRefDur, out _));

        // 3. Refuses too few events (< 6, or < 6 after 250ms deduplication).
        Assert.Equal(AlignmentRefusal.TooFewMatches,
            Assert.IsType<AlignmentResult.Refused>(
                SubtitleAlignment.EstimateFromTimestamps(localConst[..5], refEvents[..5], TwoHoursMs, TwoHoursMs)).Reason);
        long[] clustered = [100_000, 100_100, 100_200, 200_000, 300_000, 400_000, 500_000];
        Assert.Equal(AlignmentRefusal.TooFewMatches,
            Assert.IsType<AlignmentResult.Refused>(
                SubtitleAlignment.EstimateFromTimestamps(clustered, clustered, TwoHoursMs, TwoHoursMs)).Reason);

        // 4. Refuses intro-only matches (< 50% of reference event span).
        long[] introOnlyLocal = [125_000, 185_000, 245_000, 305_000, 365_000, 425_000, 485_000];
        long[] fullFilmRef = [120_000, 180_000, 240_000, 300_000, 360_000, 420_000, 480_000, 3_500_000, 5_000_000, 6_800_000];
        Assert.Equal(AlignmentRefusal.TooFewMatches,
            Assert.IsType<AlignmentResult.Refused>(
                SubtitleAlignment.EstimateFromTimestamps(introOnlyLocal, fullFilmRef, TwoHoursMs, TwoHoursMs)).Reason);

        // 5. Refuses periodic ambiguous timestamps (equally strong runner-up peak).
        long[] periodic = Enumerable.Range(1, 12).Select(i => i * 60_000L).ToArray();
        Assert.Equal(AlignmentRefusal.AmbiguousOffset,
            Assert.IsType<AlignmentResult.Refused>(
                SubtitleAlignment.EstimateFromTimestamps(periodic, periodic, TwoHoursMs, TwoHoursMs)).Reason);

        // 6. Refuses random uncorrelated timestamps.
        long[] randomA = [91_000, 417_000, 1_103_000, 2_089_000, 3_412_000, 4_777_000, 5_901_000, 6_612_000];
        long[] randomB = [215_000, 882_000, 1_654_000, 2_731_000, 3_905_000, 5_144_000, 6_098_000, 7_005_000];
        Assert.Equal(AlignmentRefusal.TooFewMatches,
            Assert.IsType<AlignmentResult.Refused>(
                SubtitleAlignment.EstimateFromTimestamps(randomA, randomB, TwoHoursMs, TwoHoursMs)).Reason);

        // 7. Refuses late cut after event 15 of 20 (5 trailing events shifted by +60s).
        long[] twentyRef = Enumerable.Range(0, 20).Select(i => 180_000L + i * 320_000L).ToArray();
        long[] twentyLateCut = twentyRef.Select((t, i) => i >= 15 ? t + 60_000L : t).ToArray();
        var lateCutRes = Assert.IsType<AlignmentResult.Refused>(
            SubtitleAlignment.EstimateFromTimestamps(twentyLateCut, twentyRef, TwoHoursMs + 60_000, TwoHoursMs));
        Assert.Equal(AlignmentRefusal.SpeedOrCutMismatch, lateCutRes.Reason);

        // 8. Span midpoint alignment cancels symmetric padding (150ms and 300ms) to exact 0 ms offset.
        var localSpans = refEvents.Select(t => (t, t + 1_200)).ToArray();
        var refPadded150 = refEvents.Select(t => (t - 150, t + 1_200 + 150)).ToArray();
        var spanMatch150 = Assert.IsType<AlignmentResult.Matched>(
            SubtitleAlignment.EstimateFromSpans(localSpans, refPadded150, TwoHoursMs, TwoHoursMs));
        Assert.Equal(0L, spanMatch150.OffsetMs);
        Assert.Equal(refPadded150[0].Item1, spanMatch150.Map!.Intervals[0].RefStartMs);
        Assert.Equal(refPadded150[^1].Item2, spanMatch150.Map.Intervals[0].RefEndMs);

        var refPadded300 = refEvents.Select(t => (t - 300, t + 1_200 + 300)).ToArray();
        var spanMatch300 = Assert.IsType<AlignmentResult.Matched>(
            SubtitleAlignment.EstimateFromSpans(localSpans, refPadded300, TwoHoursMs, TwoHoursMs));
        Assert.Equal(0L, spanMatch300.OffsetMs);
    }
}
