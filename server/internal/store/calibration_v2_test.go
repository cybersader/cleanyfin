package store

import (
	"errors"
	"math"
	"testing"
)

func cutCalibrationV2() CalibrationV2 {
	return CalibrationV2{
		SourceFingerprint: "osh:0123456789abcdef", TargetFingerprint: "osh:fedcba9876543210",
		SourceDurationMs: 7_190_000, TargetDurationMs: 7_200_000, Method: "subtitle_text",
		Intervals: []CalibrationInterval{
			{RefStartMs: 0, RefEndMs: 100_000, ScalePpm: ScaleUnityPpm, AnchorCount: 2, MaxResidualMs: 500},
			{RefStartMs: 110_000, RefEndMs: 7_200_000, ScalePpm: ScaleUnityPpm, OffsetMs: -10_000, AnchorCount: 1000},
		},
	}
}

func TestValidateCalibrationV2(t *testing.T) {
	c := cutCalibrationV2()
	if err := ValidateCalibrationV2(c); err != nil {
		t.Fatalf("piecewise cut: %v", err)
	}
	for _, tc := range []struct {
		scale    int
		duration int64
		method   string
	}{
		{959041, 6_905_096, "profanity_timestamps"}, {1042708, 7_507_498, "audio_chroma"},
		{MinScalePpm, 6_480_000, "subtitle_text"}, {MaxScalePpm, 7_920_000, "subtitle_text"},
	} {
		cal := cutCalibrationV2()
		cal.SourceDurationMs, cal.Method = tc.duration, tc.method
		cal.Intervals = []CalibrationInterval{{RefEndMs: cal.TargetDurationMs, ScalePpm: tc.scale, AnchorCount: 3}}
		if err := ValidateCalibrationV2(cal); err != nil {
			t.Errorf("scale %d: %v", tc.scale, err)
		}
	}
	makeIntervals := func(n, anchors int) []CalibrationInterval {
		out := make([]CalibrationInterval, n)
		for i := range out {
			out[i] = CalibrationInterval{RefStartMs: int64(i), RefEndMs: int64(i + 1), ScalePpm: ScaleUnityPpm, AnchorCount: anchors}
		}
		return out
	}
	for _, intervals := range [][]CalibrationInterval{makeIntervals(16, 2), makeIntervals(5, 1000)} {
		c.Intervals = intervals
		if err := ValidateCalibrationV2(c); err != nil {
			t.Errorf("valid upper bound: %v", err)
		}
	}
	for name, mutate := range map[string]func(*CalibrationV2){
		"bad source":              func(c *CalibrationV2) { c.SourceFingerprint = "bad" },
		"bad target":              func(c *CalibrationV2) { c.TargetFingerprint = "" },
		"same release":            func(c *CalibrationV2) { c.TargetFingerprint = c.SourceFingerprint },
		"bad identity":            func(c *CalibrationV2) { c.SubmitterID = "unknown" },
		"bad status":              func(c *CalibrationV2) { c.Status = "published" },
		"bad method":              func(c *CalibrationV2) { c.Method = "manual" },
		"source zero":             func(c *CalibrationV2) { c.SourceDurationMs = 0 },
		"oversized":               func(c *CalibrationV2) { c.SourceDurationMs, c.TargetDurationMs = MaxDurationMs+1, MaxDurationMs+1 },
		"duration delta":          func(c *CalibrationV2) { c.SourceDurationMs = c.TargetDurationMs + MaxV2DurationDeltaMs + 1 },
		"negative duration delta": func(c *CalibrationV2) { c.TargetDurationMs = c.SourceDurationMs + MaxV2DurationDeltaMs + 1 },
		"empty":                   func(c *CalibrationV2) { c.Intervals = nil },
		"interval count":          func(c *CalibrationV2) { c.Intervals = makeIntervals(17, 2) },
		"too many anchors":        func(c *CalibrationV2) { c.Intervals = makeIntervals(6, 1000) },
		"negative start":          func(c *CalibrationV2) { c.Intervals[0].RefStartMs = -1 },
		"zero span":               func(c *CalibrationV2) { c.Intervals[0].RefEndMs = 0 },
		"past reference":          func(c *CalibrationV2) { c.TargetDurationMs-- },
		"scale low":               func(c *CalibrationV2) { c.Intervals[0].ScalePpm = 899999 },
		"scale high":              func(c *CalibrationV2) { c.Intervals = c.Intervals[:1]; c.Intervals[0].ScalePpm = 1100001 },
		"offset low":              func(c *CalibrationV2) { c.Intervals[1].RefStartMs = 3_000_000; c.Intervals[1].OffsetMs = -1_800_001 },
		"offset high":             func(c *CalibrationV2) { c.Intervals = c.Intervals[:1]; c.Intervals[0].OffsetMs = 1_800_001 },
		"too few anchors":         func(c *CalibrationV2) { c.Intervals[0].AnchorCount = 1 },
		"anchor limit":            func(c *CalibrationV2) { c.Intervals[0].AnchorCount = 1001 },
		"residual low":            func(c *CalibrationV2) { c.Intervals[0].MaxResidualMs = -1 },
		"residual high":           func(c *CalibrationV2) { c.Intervals[0].MaxResidualMs = 501 },
		"local underflow":         func(c *CalibrationV2) { c.Intervals[0].OffsetMs = -1 },
		"local overflow":          func(c *CalibrationV2) { c.SourceDurationMs-- },
		"reference overlap only": func(c *CalibrationV2) {
			c.Intervals[1].RefStartMs = 99_999
			c.Intervals[1].OffsetMs = 1
			c.SourceDurationMs = 7_200_001
		},
		"local overlap only": func(c *CalibrationV2) { c.Intervals[1].OffsetMs-- },
		"reordered scenes":   func(c *CalibrationV2) { c.Intervals[0].OffsetMs = 200_000; c.Intervals[1].RefEndMs = 120_000 },
		"rounding overlap":   func(c *CalibrationV2) { c.Intervals = makeIntervals(2, 2); c.Intervals[0].ScalePpm = 1_000_001 },
		"unbounded input": func(c *CalibrationV2) {
			c.Intervals[1].RefEndMs = math.MaxInt64
			c.Intervals[1].OffsetMs = math.MinInt64
		},
	} {
		t.Run(name, func(t *testing.T) {
			cal := cutCalibrationV2()
			mutate(&cal)
			if err := ValidateCalibrationV2(cal); !errors.Is(err, ErrInvalidCalibration) {
				t.Fatalf("expected invalid calibration, got %v", err)
			}
		})
	}
}

func TestMapSegmentV2OutwardRoundingAndCuts(t *testing.T) {
	if got := CeilMapV2(MaxDurationMs, MaxScalePpm, MaxV2OffsetMs); got != 191_880_000 {
		t.Fatalf("maximum input: %d", got)
	}
	for _, tc := range []struct {
		scale                                  int
		offset, start, end, wantStart, wantEnd int64
	}{
		{959041, 0, 12001, 12002, 11509, 11511},
		{1042708, -400, 12001, 12002, 12113, 12115},
		{959041, -200, 999999, 1000000, 958840, 958841},
		{ScaleUnityPpm, 400, 0, 1, 400, 401},
	} {
		intervals := []CalibrationInterval{{RefEndMs: 1_000_000, ScalePpm: tc.scale, OffsetMs: tc.offset}}
		a, b, ok := MapSegmentV2(intervals, tc.start, tc.end, 2_000_000)
		if !ok || a != tc.wantStart || b != tc.wantEnd {
			t.Errorf("%+v mapped to (%d,%d,%v)", tc, a, b, ok)
		}
	}
	c := cutCalibrationV2()
	check := func(start, end, wantStart, wantEnd int64, wantOK bool) {
		t.Helper()
		a, b, ok := MapSegmentV2(c.Intervals, start, end, c.SourceDurationMs)
		if a != wantStart || b != wantEnd || ok != wantOK {
			t.Errorf("[%d,%d) mapped to (%d,%d,%v)", start, end, a, b, ok)
		}
	}
	check(0, 100_000, 0, 100_000, true)
	check(110_000, 7_200_000, 100_000, 7_190_000, true)
	for _, seg := range [][2]int64{{-1, 1}, {0, 0}, {30, 10}, {99_999, 110_001}, {100_000, 110_000}, {100_000, 110_001}, {99_999, 100_001}, {7_199_000, 7_200_001}} {
		check(seg[0], seg[1], 0, 0, false)
	}
	c.Intervals[1].RefStartMs, c.Intervals[1].OffsetMs = 100_000, 0
	check(99_999, 100_001, 0, 0, false)
	check(7_190_000, 7_190_001, 0, 0, false)
	c.Intervals[0].OffsetMs = -1
	check(0, 2, 0, 0, false)
}
