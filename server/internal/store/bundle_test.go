package store

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"encoding/json"
	"errors"
	"path/filepath"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/signing"
)

func newTestKey(t *testing.T) (ed25519.PublicKey, ed25519.PrivateKey, string) {
	t.Helper()
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	return pub, priv, signing.KeyID(pub)
}

func TestExportAndVerifyCuratorBundleDeterministic(t *testing.T) {
	st, err := Open(filepath.Join(t.TempDir(), "hub.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()

	_, curPriv, curID := newTestKey(t)
	_, otherPriv, otherID := newTestKey(t)
	ctx := context.Background()

	if _, err := st.SetTrust(ctx, "mod", curID, TrustVerified, "verified"); err != nil {
		t.Fatal(err)
	}
	if _, err := st.UpsertCuratorProfile(ctx, CuratorProfile{
		CuratorID:   curID,
		Handle:      "family-safe",
		DisplayName: "Family Safe",
		Description: "Clean family movie skips",
	}); err != nil {
		t.Fatal(err)
	}

	fpA := "osh:1111111111111111"
	fpB := "osh:2222222222222222"
	fpAlt := "osh:3333333333333333"
	fpUnrelated := "osh:9999999999999999"

	// Insert out of sorted order to verify canonical sorting.
	segB, err := st.InsertSegment(ctx, Segment{
		Fingerprint: fpB, DurationMs: 7_200_000, StartMs: 50_000, EndMs: 60_000,
		Category: "violence", Severity: 2, Action: "skip", SubmitterID: otherID,
	})
	if err != nil {
		t.Fatal(err)
	}
	segA2, err := st.InsertSegment(ctx, Segment{
		Fingerprint: fpA, DurationMs: 6_000_000, StartMs: 90_000, EndMs: 95_000,
		Category: "profanity", Severity: 1, Action: "mute", SubmitterID: curID,
	})
	if err != nil {
		t.Fatal(err)
	}
	segA1, err := st.InsertSegment(ctx, Segment{
		Fingerprint: fpA, DurationMs: 6_000_000, StartMs: 10_000, EndMs: 25_000,
		Category: "nudity", Severity: 3, Action: "skip", SubmitterID: curID,
	})
	if err != nil {
		t.Fatal(err)
	}
	// Approved but NOT endorsed by curID -> must NOT appear in bundle.
	segUnendorsed, err := st.InsertSegment(ctx, Segment{
		Fingerprint: fpA, DurationMs: 6_000_000, StartMs: 120_000, EndMs: 130_000,
		Category: "gore", Severity: 2, Action: "skip", SubmitterID: otherID,
	})
	if err != nil {
		t.Fatal(err)
	}
	// Endorsed then demoted back to hidden -> must NOT appear in bundle.
	segHidden, err := st.InsertSegment(ctx, Segment{
		Fingerprint: fpA, DurationMs: 6_000_000, StartMs: 200_000, EndMs: 210_000,
		Category: "crude", Severity: 1, Action: "mark", SubmitterID: curID,
	})
	if err != nil {
		t.Fatal(err)
	}

	for _, id := range []string{segB.ID, segA2.ID, segA1.ID, segUnendorsed.ID, segHidden.ID} {
		if _, err := st.SetStatus(ctx, id, "mod", StatusApproved, "ok", 0); err != nil {
			t.Fatal(err)
		}
	}
	if _, _, err := st.SetCuratorEndorsement(ctx, curID, curID, segB.ID, true, false); err != nil {
		t.Fatal(err)
	}
	if _, _, err := st.SetCuratorEndorsement(ctx, curID, curID, segA2.ID, true, false); err != nil {
		t.Fatal(err)
	}
	if _, _, err := st.SetCuratorEndorsement(ctx, curID, curID, segA1.ID, true, true); err != nil {
		t.Fatal(err)
	}
	if _, _, err := st.SetCuratorEndorsement(ctx, curID, curID, segHidden.ID, true, true); err != nil {
		t.Fatal(err)
	}
	if _, err := st.SetStatus(ctx, segHidden.ID, "mod", StatusHidden, "removed", 0); err != nil {
		t.Fatal(err)
	}

	// Approved calibration targeting an endorsed fingerprint (submitted by another user) -> included.
	calApproved, _, err := st.InsertCalibrationIdempotent(ctx, Calibration{
		SourceFingerprint: fpAlt, TargetFingerprint: fpA, OffsetMs: 1_500,
		SourceDurationMs: 6_001_500, TargetDurationMs: 6_000_000, AnchorCount: 3, SubmitterID: otherID,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := st.SetCalibrationStatus(ctx, calApproved.ID, "mod", StatusApproved, "ok"); err != nil {
		t.Fatal(err)
	}
	// Pending calibration -> excluded.
	if _, _, err := st.InsertCalibrationIdempotent(ctx, Calibration{
		SourceFingerprint: fpUnrelated, TargetFingerprint: fpA, OffsetMs: 2_000,
		SourceDurationMs: 6_002_000, TargetDurationMs: 6_000_000, AnchorCount: 3, SubmitterID: curID,
	}); err != nil {
		t.Fatal(err)
	}

	// Wrong signing key must be rejected.
	if _, err := st.ExportCuratorBundle(ctx, "family-safe", otherPriv); !errors.Is(err, ErrBundleKeyMismatch) {
		t.Fatalf("expected ErrBundleKeyMismatch, got %v", err)
	}

	// Exporting by handle and by keyId produces byte-for-byte identical bundles.
	b1, err := st.ExportCuratorBundle(ctx, "family-safe", curPriv)
	if err != nil {
		t.Fatalf("export by handle: %v", err)
	}
	b2, err := st.ExportCuratorBundle(ctx, curID, curPriv)
	if err != nil {
		t.Fatalf("export by keyId: %v", err)
	}
	raw1, err := MarshalCuratorBundle(b1)
	if err != nil {
		t.Fatal(err)
	}
	raw2, err := MarshalCuratorBundle(b2)
	if err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(raw1, raw2) {
		t.Fatalf("exports were not deterministic:\n%s\n---\n%s", raw1, raw2)
	}

	verified, err := VerifyCuratorBundle(raw1)
	if err != nil {
		t.Fatalf("VerifyCuratorBundle failed: %v", err)
	}
	if verified.Scheme != CuratorBundleScheme || verified.Payload.Curator.Handle != "family-safe" || verified.Payload.Curator.Bio != "Clean family movie skips" {
		t.Fatalf("unexpected verified curator: %+v", verified.Payload.Curator)
	}
	if len(verified.Payload.Segments) != 3 {
		t.Fatalf("expected 3 approved endorsed segments, got %d", len(verified.Payload.Segments))
	}
	// Canonical sort: fpA@10s (locked), fpA@90s, fpB@50s.
	if verified.Payload.Segments[0].ID != segA1.ID || !verified.Payload.Segments[0].Locked ||
		verified.Payload.Segments[1].ID != segA2.ID || verified.Payload.Segments[1].Locked ||
		verified.Payload.Segments[2].ID != segB.ID {
		t.Fatalf("unexpected segment ordering/flags: %+v", verified.Payload.Segments)
	}
	if len(verified.Payload.Calibrations) != 1 || verified.Payload.Calibrations[0].ID != calApproved.ID {
		t.Fatalf("unexpected calibrations: %+v", verified.Payload.Calibrations)
	}
}

func TestVerifyCuratorBundleFailsClosedOnTamperingAndUnknownFields(t *testing.T) {
	st, err := Open(filepath.Join(t.TempDir(), "hub.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()

	_, curPriv, curID := newTestKey(t)
	otherPub, _, _ := newTestKey(t)
	ctx := context.Background()

	if _, err := st.SetTrust(ctx, "mod", curID, TrustVerified, "verified"); err != nil {
		t.Fatal(err)
	}
	if _, err := st.UpsertCuratorProfile(ctx, CuratorProfile{
		CuratorID: curID, Handle: "strict-cur", DisplayName: "Strict Curator", Description: "Bio",
	}); err != nil {
		t.Fatal(err)
	}
	seg, err := st.InsertSegment(ctx, Segment{
		Fingerprint: "osh:abcdef0123456789", DurationMs: 600_000, StartMs: 10_000, EndMs: 20_000,
		Category: "nudity", Severity: 2, Action: "skip", SubmitterID: curID,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := st.SetStatus(ctx, seg.ID, "mod", StatusApproved, "ok", 0); err != nil {
		t.Fatal(err)
	}
	if _, _, err := st.SetCuratorEndorsement(ctx, curID, curID, seg.ID, true, true); err != nil {
		t.Fatal(err)
	}

	bundle, err := st.ExportCuratorBundle(ctx, curID, curPriv)
	if err != nil {
		t.Fatal(err)
	}
	validRaw, err := MarshalCuratorBundle(bundle)
	if err != nil {
		t.Fatal(err)
	}

	// 1. Tamper with segment timestamp.
	tamperedTime := bytes.Replace(validRaw, []byte(`"startMs": 10000`), []byte(`"startMs": 10001`), 1)
	if _, err := VerifyCuratorBundle(tamperedTime); !errors.Is(err, ErrInvalidBundle) {
		t.Fatalf("expected failure on timestamp tamper, got %v", err)
	}

	// 2. Tamper with curator bio.
	tamperedBio := bytes.Replace(validRaw, []byte(`"bio": "Bio"`), []byte(`"bio": "Hacked"`), 1)
	if _, err := VerifyCuratorBundle(tamperedBio); !errors.Is(err, ErrInvalidBundle) {
		t.Fatalf("expected failure on bio tamper, got %v", err)
	}

	// 3. Unknown top-level field.
	unknownField := bytes.Replace(validRaw, []byte(`"scheme":`), []byte(`"extra": true, "scheme":`), 1)
	if _, err := VerifyCuratorBundle(unknownField); !errors.Is(err, ErrInvalidBundle) {
		t.Fatalf("expected failure on unknown field, got %v", err)
	}

	// 4. Duplicate JSON key smuggling (exact ASCII duplicate and Unicode case-folding duplicate "ſegments").
	dupKey := bytes.Replace(validRaw, []byte(`"scheme": "cleanyfin-curator-bundle-v1",`),
		[]byte(`"scheme": "cleanyfin-curator-bundle-v1", "scheme": "cleanyfin-curator-bundle-v1",`), 1)
	if _, err := VerifyCuratorBundle(dupKey); !errors.Is(err, ErrInvalidBundle) {
		t.Fatalf("expected failure on duplicate JSON key, got %v", err)
	}
	unicodeFoldDup := bytes.Replace(validRaw, []byte(`"segments": [`),
		[]byte(`"ſegments": [], "segments": [`), 1)
	if _, err := VerifyCuratorBundle(unicodeFoldDup); !errors.Is(err, ErrInvalidBundle) {
		t.Fatalf("expected failure on Unicode case-folded duplicate key, got %v", err)
	}

	// 5. Trailing garbage after valid JSON.
	trailing := append(append([]byte{}, validRaw...), []byte(`{"extra":1}`)...)
	if _, err := VerifyCuratorBundle(trailing); !errors.Is(err, ErrInvalidBundle) {
		t.Fatalf("expected failure on trailing JSON, got %v", err)
	}

	// 6. Mismatched publicKey vs keyId.
	var mismatch CuratorBundle
	if err := json.Unmarshal(validRaw, &mismatch); err != nil {
		t.Fatal(err)
	}
	mismatch.Payload.Curator.PublicKey = signing.EncodePublicKey(otherPub)
	mismatchRaw, _ := MarshalCuratorBundle(mismatch)
	if _, err := VerifyCuratorBundle(mismatchRaw); !errors.Is(err, ErrBundleKeyMismatch) {
		t.Fatalf("expected ErrBundleKeyMismatch, got %v", err)
	}

	// 7. Recomputed hash with wrong signature (forged payload without curator private key).
	var forged CuratorBundle
	if err := json.Unmarshal(validRaw, &forged); err != nil {
		t.Fatal(err)
	}
	forged.Payload.Segments[0].Locked = false
	forgedCanonical, _ := CanonicalPayloadBytes(forged.Payload)
	forged.PayloadSHA256 = HashFingerprint(string(forgedCanonical)) // SHA-256 hex helper
	forgedRaw, _ := MarshalCuratorBundle(forged)
	if _, err := VerifyCuratorBundle(forgedRaw); !errors.Is(err, ErrInvalidBundle) || !strings.Contains(err.Error(), "signature") {
		t.Fatalf("expected signature verification failure, got %v", err)
	}
}
