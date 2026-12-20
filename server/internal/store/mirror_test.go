package store

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"path/filepath"
	"testing"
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

	if err := st.ReplaceMirrorSegments(context.Background(), "https://hub.example", good); err != nil {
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

	// An invalid batch must fail without touching the existing mirrored data.
	bad := []Segment{
		good[0],
		{
			ID: "00000000000000000000000000000003", Fingerprint: "not-a-fp",
			DurationMs: 600_000, StartMs: 1_000, EndMs: 2_000,
			Category: "profanity", Severity: 1, Action: "mute",
			SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Status: StatusApproved,
		},
	}
	if err := st.ReplaceMirrorSegments(context.Background(), "https://hub.example", bad); !errors.Is(err, ErrInvalidMirrorSegment) {
		t.Fatalf("expected ErrInvalidMirrorSegment, got %v", err)
	}
	stillThere, err := st.SegmentsByFingerprint(context.Background(), fp, false)
	if err != nil || len(stillThere) != 1 {
		t.Fatalf("mirror data lost after failed sync: %+v, err=%v", stillThere, err)
	}
}
