package mirror

import (
	"context"
	"errors"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"net/url"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/api"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

func TestParseSourceURL(t *testing.T) {
	good := map[string]string{
		"https://hub.example.org":         "https://hub.example.org",
		"  https://hub.example.org///  ":  "https://hub.example.org",
		"http://127.0.0.1:8080/cleanyfin": "http://127.0.0.1:8080/cleanyfin",
	}
	for in, want := range good {
		got, parsed, err := ParseSourceURL(in)
		if err != nil || got != want || parsed == nil {
			t.Fatalf("ParseSourceURL(%q) = (%q, %v, %v); want %q", in, got, parsed, err, want)
		}
	}
	bad := []string{
		"",
		"   ",
		"ftp://hub.example.org",
		"file:///etc/passwd",
		"hub.example.org",
		"https://user:pass@hub.example.org",
		"https://hub.example.org?x=1",
		"https://hub.example.org#frag",
	}
	for _, in := range bad {
		if _, _, err := ParseSourceURL(in); err == nil {
			t.Errorf("ParseSourceURL(%q) unexpectedly succeeded", in)
		}
	}
}

func TestNewHTTPClientBlocksUnsafeRedirects(t *testing.T) {
	origin, _ := url.Parse("https://hub.example.org")
	client := NewHTTPClient(5*time.Second, origin)

	downgrade, _ := http.NewRequest(http.MethodGet, "http://hub.example.org/api/v1/dump", nil)
	if err := client.CheckRedirect(downgrade, nil); err == nil || !strings.Contains(err.Error(), "downgrade") {
		t.Fatalf("expected https->http downgrade refusal, got %v", err)
	}

	crossHost, _ := http.NewRequest(http.MethodGet, "https://evil.example.net/api/v1/dump", nil)
	if err := client.CheckRedirect(crossHost, nil); err == nil || !strings.Contains(err.Error(), "cross-host") {
		t.Fatalf("expected cross-host redirect refusal, got %v", err)
	}

	sameOrigin, _ := http.NewRequest(http.MethodGet, "https://HUB.EXAMPLE.ORG/api/v1/dump", nil)
	if err := client.CheckRedirect(sameOrigin, nil); err != nil {
		t.Fatalf("expected same-origin https redirect to succeed, got %v", err)
	}
}

func TestSyncEndToEndAndCancellation(t *testing.T) {
	upStore, err := store.Open(filepath.Join(t.TempDir(), "up.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer upStore.Close()

	fp := "osh:fedcba9876543210"
	curatorKey := "ed25519:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
	seg, err := upStore.InsertSegment(context.Background(), store.Segment{
		Fingerprint: fp, DurationMs: 600_000, StartMs: 10_000, EndMs: 15_000,
		Category: "profanity", Severity: 2, Action: "mute", SubmitterID: curatorKey,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := upStore.SetStatus(context.Background(), seg.ID, "mod", store.StatusApproved, "ok", 0); err != nil {
		t.Fatal(err)
	}
	if _, err := upStore.SetTrust(context.Background(), "mod", curatorKey, store.TrustVerified, "ok"); err != nil {
		t.Fatal(err)
	}
	if _, err := upStore.UpsertCuratorProfile(context.Background(), store.CuratorProfile{
		CuratorID: curatorKey, Handle: "mirror-cur", DisplayName: "Mirror Curator", Description: "Curated",
	}); err != nil {
		t.Fatal(err)
	}
	if _, _, err := upStore.SetCuratorEndorsement(context.Background(), curatorKey, curatorKey, seg.ID, true, true); err != nil {
		t.Fatal(err)
	}

	srv := httptest.NewServer(api.New(upStore, slog.New(slog.NewTextHandler(io.Discard, nil)), api.DefaultOptions()))
	defer srv.Close()

	mirrorStore, err := store.Open(filepath.Join(t.TempDir(), "mirror.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer mirrorStore.Close()

	res, err := Sync(context.Background(), mirrorStore, Options{SourceURL: srv.URL, PageLimit: 10})
	if err != nil {
		t.Fatalf("Sync failed: %v", err)
	}
	if res.Segments != 1 || res.Curators != 1 || res.Endorsements != 1 || res.Pages != 1 {
		t.Fatalf("unexpected sync result: %+v", res)
	}

	// The empty-sync guard must not keep a removed last segment alive.
	if _, err := upStore.Takedown(t.Context(), fp, nil, "mod", "CASE-1", "withdrawn"); err != nil {
		t.Fatal(err)
	}
	res, err = Sync(t.Context(), mirrorStore, Options{SourceURL: srv.URL})
	if err != nil || res.Segments != 0 || res.Endorsements != 0 {
		t.Fatalf("sync after takedown: %+v, %v", res, err)
	}
	rows, err := mirrorStore.SegmentsByFingerprint(t.Context(), fp, true)
	if err != nil || len(rows) != 0 {
		t.Fatalf("mirror retained removed rows: %v %v", rows, err)
	}

	// A second downstream mirror syncing from mirrorStore must also clear its last segment.
	mirrorOpts := api.DefaultOptions()
	mirrorOpts.ReadOnly = true
	mirrorSrv := httptest.NewServer(api.New(mirrorStore, slog.New(slog.NewTextHandler(io.Discard, nil)), mirrorOpts))
	defer mirrorSrv.Close()

	downstreamStore, err := store.Open(filepath.Join(t.TempDir(), "downstream.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer downstreamStore.Close()
	// Seed downstream with the segment from mirrorSrv before clearing via takedown propagation.
	if err := downstreamStore.ReplaceMirrorSegments(t.Context(), mirrorSrv.URL, []store.Segment{seg}, store.MirrorReplaceOptions{}); err != nil {
		t.Fatal(err)
	}
	res2, err := Sync(t.Context(), downstreamStore, Options{SourceURL: mirrorSrv.URL})
	if err != nil || res2.Segments != 0 {
		t.Fatalf("mirror-of-mirror sync after takedown failed: %+v, %v", res2, err)
	}

	// Moving the only published segment back to pending must also clear a mirror cleanly.
	seg2, err := upStore.InsertSegment(t.Context(), store.Segment{
		Fingerprint: "osh:2222222222222222", DurationMs: 600_000, StartMs: 5_000, EndMs: 8_000,
		Category: "profanity", Severity: 2, Action: "mute", SubmitterID: seg.SubmitterID,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := upStore.SetStatus(t.Context(), seg2.ID, "mod", store.StatusApproved, "ok", 0); err != nil {
		t.Fatal(err)
	}
	if res, err = Sync(t.Context(), mirrorStore, Options{SourceURL: srv.URL}); err != nil || res.Segments != 1 {
		t.Fatalf("resync with seg2: %+v, %v", res, err)
	}
	if _, err := upStore.SetStatus(t.Context(), seg2.ID, "mod", store.StatusPending, "recheck", 0); err != nil {
		t.Fatal(err)
	}
	if res, err = Sync(t.Context(), mirrorStore, Options{SourceURL: srv.URL}); err != nil || res.Segments != 0 {
		t.Fatalf("sync after moving only approved segment back to pending failed: %+v, %v", res, err)
	}

	// Cancelled context aborts cleanly.
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if _, err := Sync(ctx, mirrorStore, Options{SourceURL: srv.URL}); !errors.Is(err, context.Canceled) {
		t.Fatalf("expected context.Canceled, got %v", err)
	}
}
