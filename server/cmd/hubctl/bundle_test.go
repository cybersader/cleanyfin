package main

import (
	"bytes"
	"context"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

func TestHubctlExportAndVerifyBundleRoundTrip(t *testing.T) {
	dir := t.TempDir()
	curKeyPath := filepath.Join(dir, "curator.pem")
	otherKeyPath := filepath.Join(dir, "other.pem")
	_, curID := mustKeygen(t, curKeyPath)
	_, _ = mustKeygen(t, otherKeyPath)

	dbPath := filepath.Join(dir, "hub.db")
	st, err := store.Open(dbPath)
	if err != nil {
		t.Fatal(err)
	}
	ctx := context.Background()
	if _, err := st.SetTrust(ctx, "mod", curID, store.TrustVerified, "ok"); err != nil {
		t.Fatal(err)
	}
	if _, err := st.UpsertCuratorProfile(ctx, store.CuratorProfile{
		CuratorID: curID, Handle: "git-curator", DisplayName: "Git Curator", Description: "Public Git bundle",
	}); err != nil {
		t.Fatal(err)
	}
	seg, err := st.InsertSegment(ctx, store.Segment{
		Fingerprint: "osh:0123456789abcdef", DurationMs: 600_000, StartMs: 12_000, EndMs: 22_000,
		Category: "nudity", Severity: 2, Action: "skip", SubmitterID: curID,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := st.SetStatus(ctx, seg.ID, "mod", store.StatusApproved, "ok", 0); err != nil {
		t.Fatal(err)
	}
	if _, _, err := st.SetCuratorEndorsement(ctx, curID, curID, seg.ID, true, true); err != nil {
		t.Fatal(err)
	}
	if err := st.Close(); err != nil {
		t.Fatal(err)
	}

	outPath := filepath.Join(dir, "git-curator.bundle.json")

	// Wrong key must fail.
	if r := hubctl(t, "", "export-bundle", "-db", dbPath, "-curator", "git-curator", "-key", otherKeyPath, "-out", outPath); r.code == 0 {
		t.Fatalf("expected export-bundle to fail with mismatched key, stdout=%q", r.stdout)
	}

	// Valid export succeeds.
	r := hubctl(t, "", "export-bundle", "-db", dbPath, "-curator", "git-curator", "-key", curKeyPath, "-out", outPath)
	if r.code != 0 || !strings.Contains(r.stdout, "exported cleanyfin-curator-bundle-v1 for @git-curator") {
		t.Fatalf("export-bundle failed: code=%d stdout=%q stderr=%q", r.code, r.stdout, r.stderr)
	}

	// Verify succeeds on exported file.
	vr := hubctl(t, "", "verify-bundle", "-in", outPath)
	if vr.code != 0 || !strings.Contains(vr.stdout, "verified cleanyfin-curator-bundle-v1: @git-curator") || !strings.Contains(vr.stdout, "1 segments") {
		t.Fatalf("verify-bundle failed: code=%d stdout=%q stderr=%q", vr.code, vr.stdout, vr.stderr)
	}

	// Tamper with exported file and confirm verify-bundle fails closed.
	raw, err := os.ReadFile(outPath)
	if err != nil {
		t.Fatal(err)
	}
	tamperedPath := filepath.Join(dir, "tampered.bundle.json")
	tampered := bytes.Replace(raw, []byte(`"endMs": 22000`), []byte(`"endMs": 23000`), 1)
	if err := os.WriteFile(tamperedPath, tampered, 0o644); err != nil {
		t.Fatal(err)
	}
	tr := hubctl(t, "", "verify-bundle", "-in", tamperedPath)
	if tr.code != 1 {
		t.Fatalf("expected tampered bundle verify to fail with code 1, got %d stdout=%q stderr=%q", tr.code, tr.stdout, tr.stderr)
	}

	// Bad CLI usage exits 2.
	if br := hubctl(t, "", "export-bundle", "-db", dbPath); br.code != 2 {
		t.Fatalf("expected exit 2 on missing export-bundle flags, got %d", br.code)
	}
	if br := hubctl(t, "", "verify-bundle"); br.code != 2 {
		t.Fatalf("expected exit 2 on missing verify-bundle flags, got %d", br.code)
	}
}
