package store

import (
	"context"
	"database/sql"
	"errors"
	"path/filepath"
	"testing"
)

func TestInsertSegmentIdempotentDeduplicatesByNaturalKey(t *testing.T) {
	st, err := Open(filepath.Join(t.TempDir(), "dedupe.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()

	base := Segment{
		Fingerprint: "osh:1111222233334444", DurationMs: 600_000,
		StartMs: 10_000, EndMs: 12_000, Category: "profanity", Severity: 3, Action: "mute",
		SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
	}

	first, created, err := st.InsertSegmentIdempotent(context.Background(), base)
	if err != nil || !created {
		t.Fatalf("first insert: created=%v err=%v", created, err)
	}

	// Exact retry from the same submitter returns the original row without duplicating.
	dup, created, err := st.InsertSegmentIdempotent(context.Background(), base)
	if err != nil || created || dup.ID != first.ID {
		t.Fatalf("dup insert: created=%v id=%s want=%s err=%v", created, dup.ID, first.ID, err)
	}

	// Hide the first row; an identical retry still returns the hidden row, whereas a
	// corrected durationMs inserts a distinct row.
	if _, err := st.SetStatus(context.Background(), first.ID, "mod", StatusHidden, "wrong duration", 0); err != nil {
		t.Fatal(err)
	}
	hiddenRetry, created, err := st.InsertSegmentIdempotent(context.Background(), base)
	if err != nil || created || hiddenRetry.ID != first.ID || hiddenRetry.Status != StatusHidden {
		t.Fatalf("hidden retry: created=%v seg=%+v err=%v", created, hiddenRetry, err)
	}
	corrected := base
	corrected.DurationMs = 700_000
	fixedSeg, created, err := st.InsertSegmentIdempotent(context.Background(), corrected)
	if err != nil || !created || fixedSeg.ID == first.ID || fixedSeg.DurationMs != 700_000 {
		t.Fatalf("corrected duration insert: created=%v seg=%+v err=%v", created, fixedSeg, err)
	}

	// Different submitter creates its own row.
	other := base
	other.SubmitterID = "ed25519:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
	second, created, err := st.InsertSegmentIdempotent(context.Background(), other)
	if err != nil || !created || second.ID == first.ID {
		t.Fatalf("other submitter insert: created=%v id=%s err=%v", created, second.ID, err)
	}
}

func TestCalibrationValidationLifecyclePaginationAndOffsetBounds(t *testing.T) {
	st, err := Open(filepath.Join(t.TempDir(), "cal.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()

	src := "osh:aaaa0000bbbb1111"
	dst := "osh:cccc2222dddd3333"
	key := "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"

	// Invalid R04 calibrations are refused cleanly.
	badCases := []Calibration{
		{SourceFingerprint: src, TargetFingerprint: src, OffsetMs: 0, SourceDurationMs: 600_000, TargetDurationMs: 600_000, AnchorCount: 3, SubmitterID: key},
		{SourceFingerprint: src, TargetFingerprint: dst, OffsetMs: MaxCalibrationOffsetMs + 1, SourceDurationMs: 600_000, TargetDurationMs: 600_000, AnchorCount: 3, SubmitterID: key},
		{SourceFingerprint: src, TargetFingerprint: dst, OffsetMs: 1000, SourceDurationMs: 600_000, TargetDurationMs: 600_000 + MaxCalibrationDurationDeltaMs + 1, AnchorCount: 3, SubmitterID: key},
		{SourceFingerprint: src, TargetFingerprint: dst, OffsetMs: 1000, SourceDurationMs: 600_000, TargetDurationMs: 600_000, AnchorCount: 1, SubmitterID: key},
	}
	for i, bc := range badCases {
		if _, _, err := st.InsertCalibrationIdempotent(context.Background(), bc); !errors.Is(err, ErrInvalidCalibration) {
			t.Fatalf("bad case %d: got err=%v, want ErrInvalidCalibration", i, err)
		}
	}

	good := Calibration{
		SourceFingerprint: src, TargetFingerprint: dst, OffsetMs: 1_500,
		SourceDurationMs: 601_500, TargetDurationMs: 600_000, AnchorCount: 4, SubmitterID: key,
	}
	cal, created, err := st.InsertCalibrationIdempotent(context.Background(), good)
	if err != nil || !created || cal.Status != StatusPending {
		t.Fatalf("insert cal: created=%v status=%s err=%v", created, cal.Status, err)
	}
	// Idempotent retry returns the same row.
	again, created, err := st.InsertCalibrationIdempotent(context.Background(), good)
	if err != nil || created || again.ID != cal.ID {
		t.Fatalf("retry cal: created=%v id=%s want=%s err=%v", created, again.ID, cal.ID, err)
	}

	// Pending calibration is hidden from default lookups until moderator approves it.
	if got, _ := st.CalibrationsBySource(context.Background(), src, false); len(got) != 0 {
		t.Fatalf("pending calibration leaked into default lookup: %+v", got)
	}
	approved, err := st.SetCalibrationStatus(context.Background(), cal.ID, "mod", StatusApproved, "4 audio anchors verified")
	if err != nil || approved.Status != StatusApproved {
		t.Fatalf("approve cal: %+v err=%v", approved, err)
	}
	if logEntries, err := st.ModerationLog(context.Background(), cal.ID); err != nil || len(logEntries) != 1 || logEntries[0].TargetKind != "calibration" {
		t.Fatalf("moderation log = %+v err=%v", logEntries, err)
	}

	// Indexed hash-prefix lookup finds the approved calibration.
	prefix := HashFingerprint(src)[:6]
	byHash, err := st.CalibrationsByHashPrefix(context.Background(), prefix, false)
	if err != nil || len(byHash) != 1 || byHash[0].ID != cal.ID {
		t.Fatalf("hash prefix lookup = %+v err=%v", byHash, err)
	}

	// Offset application drops underflows, overflows, AND segments that exceed the 20% span cap on SourceDurationMs.
	shrunk := approved
	shrunk.OffsetMs = -5_000
	shrunk.SourceDurationMs = 400_000 // 20% cap = 80_000 ms
	shifted := ApplyCalibrationOffset([]Segment{
		{ID: "1", Fingerprint: dst, DurationMs: 600_000, StartMs: 2_000, EndMs: 4_000},     // underflows -> dropped
		{ID: "2", Fingerprint: dst, DurationMs: 600_000, StartMs: 20_000, EndMs: 40_000},   // 20s <= 80s -> kept [15s, 35s]
		{ID: "3", Fingerprint: dst, DurationMs: 600_000, StartMs: 50_000, EndMs: 170_000},  // 120s > 20% of 400s -> dropped!
		{ID: "4", Fingerprint: dst, DurationMs: 600_000, StartMs: 395_000, EndMs: 410_000}, // exceeds 400s -> dropped
	}, shrunk)
	if len(shifted) != 1 || shifted[0].ID != "2" || shifted[0].StartMs != 15_000 || shifted[0].EndMs != 35_000 || shifted[0].Fingerprint != src || shifted[0].DurationMs != 400_000 {
		t.Fatalf("unexpected shifted segments: %+v", shifted)
	}

	// Multi-page calibration dump pagination covers every row once in id order.
	for i := 1; i <= 4; i++ {
		c := good
		c.OffsetMs = int64(2_000 + i*100)
		if _, _, err := st.InsertCalibrationIdempotent(context.Background(), c); err != nil {
			t.Fatal(err)
		}
	}
	seen := map[string]bool{}
	cursor := ""
	pages := 0
	for {
		pages++
		page, next, err := st.DumpCalibrationsPage(context.Background(), cursor, 2)
		if err != nil {
			t.Fatal(err)
		}
		for _, c := range page {
			if seen[c.ID] {
				t.Fatalf("duplicate calibration id %s in dump", c.ID)
			}
			seen[c.ID] = true
		}
		if next == "" {
			break
		}
		cursor = next
	}
	if len(seen) != 5 || pages != 3 {
		t.Fatalf("dump paginated %d rows across %d pages, want 5 across 3", len(seen), pages)
	}
}

func TestMigratesLegacyDatabaseWithoutCalibrationTable(t *testing.T) {
	path := filepath.Join(t.TempDir(), "legacy.db")
	raw, err := sql.Open("sqlite", path)
	if err != nil {
		t.Fatal(err)
	}
	// Create an old schema lacking the calibration table entirely.
	if _, err := raw.Exec(`CREATE TABLE segment (id TEXT PRIMARY KEY, fingerprint TEXT NOT NULL, duration_ms INTEGER NOT NULL, start_ms INTEGER NOT NULL, end_ms INTEGER NOT NULL, category TEXT NOT NULL, severity INTEGER NOT NULL, action TEXT NOT NULL, submitter_id TEXT NOT NULL, votes INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL DEFAULT 'pending', created_at INTEGER NOT NULL);`); err != nil {
		t.Fatal(err)
	}
	_ = raw.Close()

	st, err := Open(path)
	if err != nil {
		t.Fatalf("open legacy db: %v", err)
	}
	defer st.Close()

	cal, created, err := st.InsertCalibrationIdempotent(context.Background(), Calibration{
		SourceFingerprint: "osh:1111111111111111", TargetFingerprint: "osh:2222222222222222",
		OffsetMs: 500, SourceDurationMs: 600_500, TargetDurationMs: 600_000, AnchorCount: 2,
		SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
	})
	if err != nil || !created || cal.ID == "" {
		t.Fatalf("calibration insert after legacy migration failed: created=%v err=%v", created, err)
	}
}
