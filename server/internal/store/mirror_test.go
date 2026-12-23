package store

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"path/filepath"
	"testing"
	"time"
)

func TestReplaceMirrorSegmentsAtomicAndQueryableByHash(t *testing.T) {
	st, err := Open(filepath.Join(t.TempDir(), "mirror.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()

	fp := "osh:abcdef0123456789"
	good := []Segment{
		{
			ID: "00000000000000000000000000000001", Fingerprint: fp,
			DurationMs: 600_000, StartMs: 10_000, EndMs: 12_000,
			Category: "profanity", Severity: 3, Action: "mute",
			SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
			Status:      StatusApproved, CreatedAt: 1_700_000_000,
		},
		{
			ID: "00000000000000000000000000000002", Fingerprint: fp,
			DurationMs: 600_000, StartMs: 50_000, EndMs: 60_000,
			Category: "violence", Severity: 2, Action: "skip",
			SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
			Status:      StatusHidden, CreatedAt: 1_700_000_001,
		},
	}

	if err := st.ReplaceMirrorSegments(context.Background(), "https://hub.example", good, MirrorReplaceOptions{}); err != nil {
		t.Fatal(err)
	}

	// Approved segment is served both by exact fingerprint and by k-anonymity hash prefix.
	segs, err := st.SegmentsByFingerprint(context.Background(), fp, false)
	if err != nil || len(segs) != 1 || segs[0].ID != good[0].ID {
		t.Fatalf("exact lookup = %+v, err=%v", segs, err)
	}
	sum := sha256.Sum256([]byte(fp))
	prefix := hex.EncodeToString(sum[:])[:8]
	byHash, err := st.SegmentsByHashPrefix(context.Background(), prefix, false)
	if err != nil || len(byHash) != 1 || byHash[0].ID != good[0].ID {
		t.Fatalf("hash prefix lookup = %+v, err=%v", byHash, err)
	}

	meta, err := st.MirrorInfo(context.Background())
	if err != nil || meta.SourceURL != "https://hub.example" || meta.SegmentCount != 2 {
		t.Fatalf("mirror info = %+v, err=%v", meta, err)
	}

	// An invalid batch (bad fp, span > 20%, bad submitter key) must fail without touching mirror data.
	invalidBatches := [][]Segment{
		{good[0], {
			ID: "00000000000000000000000000000003", Fingerprint: "not-a-fp",
			DurationMs: 600_000, StartMs: 1_000, EndMs: 2_000,
			Category: "profanity", Severity: 1, Action: "mute",
			SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Status: StatusApproved,
		}},
		{{
			ID: "00000000000000000000000000000004", Fingerprint: fp,
			DurationMs: 100_000, StartMs: 0, EndMs: 50_000, // 50% > 20% cap
			Category: "violence", Severity: 2, Action: "skip",
			SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Status: StatusApproved,
		}},
		{{
			ID: "00000000000000000000000000000005", Fingerprint: fp,
			DurationMs: 600_000, StartMs: 1_000, EndMs: 2_000,
			Category: "profanity", Severity: 1, Action: "mute",
			SubmitterID: "not-a-key-id", Status: StatusApproved,
		}},
	}
	for i, batch := range invalidBatches {
		if err := st.ReplaceMirrorSegments(context.Background(), "https://hub.example", batch, MirrorReplaceOptions{}); !errors.Is(err, ErrInvalidMirrorSegment) {
			t.Fatalf("case %d: expected ErrInvalidMirrorSegment, got %v", i, err)
		}
	}
	stillThere, err := st.SegmentsByFingerprint(context.Background(), fp, false)
	if err != nil || len(stillThere) != 1 {
		t.Fatalf("mirror data lost after failed sync: %+v, err=%v", stillThere, err)
	}

	// Empty sync against a non-empty mirror is refused unless AllowEmpty is explicitly set.
	if err := st.ReplaceMirrorSegments(context.Background(), "https://hub.example", nil, MirrorReplaceOptions{}); !errors.Is(err, ErrEmptyMirrorSync) {
		t.Fatalf("expected ErrEmptyMirrorSync, got %v", err)
	}
	if err := st.ReplaceMirrorSegments(context.Background(), "https://hub.example", nil, MirrorReplaceOptions{AllowEmpty: true}); err != nil {
		t.Fatalf("AllowEmpty should clear mirror, got %v", err)
	}
}

func TestReplaceMirrorRefusesLiveHubDBUnlessForce(t *testing.T) {
	st, err := Open(filepath.Join(t.TempDir(), "live-hub.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()

	if _, err := st.InsertSegment(context.Background(), Segment{
		Fingerprint: "osh:abcdef0123456789", DurationMs: 600_000, StartMs: 1_000, EndMs: 2_000,
		Category: "profanity", Severity: 1, Action: "mute",
		SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
	}); err != nil {
		t.Fatal(err)
	}

	incoming := []Segment{{
		ID: "00000000000000000000000000000009", Fingerprint: "osh:abcdef0123456789",
		DurationMs: 600_000, StartMs: 5_000, EndMs: 6_000,
		Category: "profanity", Severity: 2, Action: "mute",
		SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Status: StatusApproved,
	}}
	if err := st.ReplaceMirrorSegments(context.Background(), "https://hub.example", incoming, MirrorReplaceOptions{}); !errors.Is(err, ErrNotAMirrorDB) {
		t.Fatalf("expected ErrNotAMirrorDB on live hub DB, got %v", err)
	}
	if err := st.ReplaceMirrorSegments(context.Background(), "https://hub.example", incoming, MirrorReplaceOptions{Force: true}); err != nil {
		t.Fatalf("Force should permit overwrite, got %v", err)
	}
}

func TestConcurrentReadsDoNotStallDuringWriteTransaction(t *testing.T) {
	st, err := Open(filepath.Join(t.TempDir(), "wal-concurrent.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()

	fp := "osh:abcdef0123456789"
	seed := []Segment{{
		ID: "00000000000000000000000000000001", Fingerprint: fp,
		DurationMs: 600_000, StartMs: 10_000, EndMs: 12_000,
		Category: "profanity", Severity: 2, Action: "mute",
		SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
		Status:      StatusApproved, CreatedAt: 1_700_000_000,
	}}
	if err := st.ReplaceMirrorSegments(context.Background(), "https://hub.example", seed, MirrorReplaceOptions{}); err != nil {
		t.Fatal(err)
	}

	// Hold an active write transaction on the serialized writer connection (simulating a long mirror sync).
	tx, err := st.db.BeginTx(context.Background(), nil)
	if err != nil {
		t.Fatal(err)
	}
	defer tx.Rollback()
	if _, err := tx.ExecContext(context.Background(), `DELETE FROM segment`); err != nil {
		t.Fatal(err)
	}

	// Concurrent reads must still succeed immediately via readDB and see the pre-commit snapshot.
	readCtx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	got, err := st.SegmentsByFingerprint(readCtx, fp, false)
	if err != nil {
		t.Fatalf("concurrent read failed during active write tx: %v", err)
	}
	if len(got) != 1 || got[0].ID != seed[0].ID {
		t.Fatalf("expected pre-commit snapshot row during active write tx, got %+v", got)
	}
	if err := st.Ping(readCtx); err != nil {
		t.Fatalf("concurrent Ping failed during active write tx: %v", err)
	}
	if meta, err := st.MirrorInfo(readCtx); err != nil || meta.SegmentCount != 1 {
		t.Fatalf("concurrent MirrorInfo failed during active write tx: %+v, err=%v", meta, err)
	}
}
