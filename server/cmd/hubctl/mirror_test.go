package main

import (
	"bytes"
	"context"
	"encoding/json"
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
	"github.com/cybersader/cleanyfin/server/internal/mirror"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

func TestSyncMirrorEndToEndMultiPage(t *testing.T) {
	upstreamDB := filepath.Join(t.TempDir(), "upstream.db")
	upStore, err := store.Open(upstreamDB)
	if err != nil {
		t.Fatal(err)
	}
	defer upStore.Close()

	fp := "osh:fedcba9876543210"
	altFP := "osh:1111222233334444"
	curatorKey := "ed25519:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
	var firstSegID string
	for i := 0; i < 6; i++ { // Four approved, one hidden and one pending (excluded from sync).
		seg, err := upStore.InsertSegment(context.Background(), store.Segment{
			Fingerprint: fp, DurationMs: 600_000,
			StartMs: int64(10_000 + i*5_000), EndMs: int64(12_000 + i*5_000),
			Category: "profanity", Severity: 2, Action: "mute",
			SubmitterID: curatorKey,
		})
		if err != nil {
			t.Fatal(err)
		}
		if i == 0 {
			firstSegID = seg.ID
		}
		if i < 5 {
			status := store.StatusApproved
			if i == 4 {
				status = store.StatusHidden
			}
			if _, err := upStore.SetStatus(context.Background(), seg.ID, "mod", status, "ok", 0); err != nil {
				t.Fatal(err)
			}
		}
	}
	if _, err := upStore.SetTrust(context.Background(), "mod", curatorKey, store.TrustVerified, "verified"); err != nil {
		t.Fatal(err)
	}
	if _, err := upStore.UpsertCuratorProfile(context.Background(), store.CuratorProfile{
		CuratorID:   curatorKey,
		Handle:      "family-cur",
		DisplayName: "Family Curator",
		Description: "Mirror test curator",
	}); err != nil {
		t.Fatal(err)
	}
	if _, _, err := upStore.SetCuratorEndorsement(context.Background(), curatorKey, curatorKey, firstSegID, true, true); err != nil {
		t.Fatal(err)
	}
	cal, _, err := upStore.InsertCalibrationIdempotent(context.Background(), store.Calibration{
		SourceFingerprint: altFP, TargetFingerprint: fp, OffsetMs: 1_000,
		SourceDurationMs: 601_000, TargetDurationMs: 600_000, AnchorCount: 3,
		SubmitterID: curatorKey,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := upStore.SetCalibrationStatus(context.Background(), cal.ID, "mod", store.StatusApproved, "verified"); err != nil {
		t.Fatal(err)
	}

	upstreamSrv := httptest.NewServer(api.New(upStore, slog.New(slog.NewTextHandler(io.Discard, nil)), api.DefaultOptions()))
	defer upstreamSrv.Close()

	mirrorDB := filepath.Join(t.TempDir(), "mirror.db")
	var out, errBuf bytes.Buffer
	code := run([]string{"sync-mirror", "-source", upstreamSrv.URL, "-db", mirrorDB, "-limit", "2"},
		strings.NewReader(""), &out, &errBuf, func(string) string { return "" })
	if code != 0 {
		t.Fatalf("sync-mirror exit=%d stderr=%s", code, errBuf.String())
	}
	if !strings.Contains(out.String(), "synced 5 segments, 1 calibrations, 1 curators (1 endorsements)") || !strings.Contains(out.String(), "(3 pages)") {
		t.Fatalf("unexpected stdout: %q", out.String())
	}

	// Serve the mirrored DB in read-only mode and verify stats, EDL export, and write refusal.
	mirrorStore, err := store.Open(mirrorDB)
	if err != nil {
		t.Fatal(err)
	}
	defer mirrorStore.Close()

	opts := api.DefaultOptions()
	opts.ReadOnly = true
	mirrorHandler := api.New(mirrorStore, slog.New(slog.NewTextHandler(io.Discard, nil)), opts)

	rec := httptest.NewRecorder()
	mirrorHandler.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "/api/v1/stats", nil))
	if rec.Code != http.StatusOK {
		t.Fatalf("mirror stats status = %d", rec.Code)
	}
	var stats map[string]any
	if err := json.Unmarshal(rec.Body.Bytes(), &stats); err != nil {
		t.Fatalf("decode stats: %v", err)
	}
	if _, ok := stats["mirror"]; !ok {
		t.Fatalf("expected mirror metadata in /api/v1/stats, got %s", rec.Body.String())
	}

	rec = httptest.NewRecorder()
	mirrorHandler.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "/api/v1/segments/export?fp="+fp+"&format=edl", nil))
	if rec.Code != http.StatusOK {
		t.Fatalf("mirror export status = %d", rec.Code)
	}
	lines := strings.Split(strings.TrimSpace(rec.Body.String()), "\n")
	if len(lines) != 4 {
		t.Fatalf("expected 4 approved EDL lines on mirror, got %d:\n%s", len(lines), rec.Body.String())
	}

	// Verify mirrored calibration applies cleanly on the read-only mirror.
	rec = httptest.NewRecorder()
	mirrorHandler.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "/api/v1/segments?fp="+altFP+"&applyCalibration=true", nil))
	if rec.Code != http.StatusOK {
		t.Fatalf("mirror calibrated lookup status = %d", rec.Code)
	}
	var calResp struct {
		Segments    []store.Segment    `json:"segments"`
		Calibration *store.Calibration `json:"calibration"`
	}
	if err := json.Unmarshal(rec.Body.Bytes(), &calResp); err != nil {
		t.Fatalf("decode mirror calibrated lookup: %v", err)
	}
	if len(calResp.Segments) != 4 || calResp.Calibration == nil || calResp.Segments[0].StartMs != 11_000 {
		t.Fatalf("unexpected mirrored calibrated response: %+v", calResp)
	}

	// Verify mirrored curator profile (preserving trust=verified) and locked endorsement serve on the read-only mirror.
	rec = httptest.NewRecorder()
	mirrorHandler.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "/api/v1/curators", nil))
	if rec.Code != http.StatusOK || !strings.Contains(rec.Body.String(), `"handle":"family-cur"`) || !strings.Contains(rec.Body.String(), `"trust":"verified"`) {
		t.Fatalf("unexpected mirror /api/v1/curators: status=%d body=%s", rec.Code, rec.Body.String())
	}
	rec = httptest.NewRecorder()
	mirrorHandler.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "/api/v1/segments?fp="+fp+"&curators=family-cur&curatorsOnly=true", nil))
	if rec.Code != http.StatusOK {
		t.Fatalf("mirror curator-filtered lookup status = %d", rec.Code)
	}
	var curSegResp struct {
		Segments []store.Segment `json:"segments"`
	}
	if err := json.Unmarshal(rec.Body.Bytes(), &curSegResp); err != nil {
		t.Fatal(err)
	}
	if len(curSegResp.Segments) != 1 || curSegResp.Segments[0].ID != firstSegID || !curSegResp.Segments[0].CuratorLocked {
		t.Fatalf("unexpected mirrored curator-filtered segments: %+v", curSegResp.Segments)
	}

	rec = httptest.NewRecorder()
	mirrorHandler.ServeHTTP(rec, httptest.NewRequest(http.MethodPost, "/api/v1/segments", strings.NewReader("{}")))
	if rec.Code != http.StatusMethodNotAllowed {
		t.Fatalf("expected 405 on read-only mirror write, got %d", rec.Code)
	}
}

func TestSyncMirrorRejectsLoopingCursorAndBogusJSON(t *testing.T) {
	looping := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"count":0,"limit":1000,"segments":[],"nextCursor":"stuck-cursor"}`))
	}))
	defer looping.Close()

	var out, errBuf bytes.Buffer
	code := run([]string{"sync-mirror", "-source", looping.URL, "-db", filepath.Join(t.TempDir(), "m.db")},
		strings.NewReader(""), &out, &errBuf, func(string) string { return "" })
	if code == 0 || !strings.Contains(errBuf.String(), "cursor looped") {
		t.Fatalf("expected cursor-loop failure, got code=%d stderr=%q", code, errBuf.String())
	}

	// A 200 OK returning `{}` (not a cleanyfin dump page) must fail instead of wiping a mirror.
	bogus := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{}`))
	}))
	defer bogus.Close()

	out.Reset()
	errBuf.Reset()
	code = run([]string{"sync-mirror", "-source", bogus.URL, "-db", filepath.Join(t.TempDir(), "b.db")},
		strings.NewReader(""), &out, &errBuf, func(string) string { return "" })
	if code == 0 || !strings.Contains(errBuf.String(), "not a cleanyfin dump page") {
		t.Fatalf("expected bogus-JSON failure, got code=%d stderr=%q", code, errBuf.String())
	}
}

func TestSyncMirrorBlocksUnsafeRedirects(t *testing.T) {
	origin, _ := url.Parse("https://hub.example.com")
	client := mirror.NewHTTPClient(5*time.Second, origin)

	downgrade, _ := http.NewRequest(http.MethodGet, "http://hub.example.com/api/v1/dump", nil)
	if err := client.CheckRedirect(downgrade, []*http.Request{}); err == nil || !strings.Contains(err.Error(), "downgrade") {
		t.Fatalf("expected https->http downgrade refusal, got %v", err)
	}

	crossHost, _ := http.NewRequest(http.MethodGet, "https://other.example.net/api/v1/dump", nil)
	if err := client.CheckRedirect(crossHost, []*http.Request{}); err == nil || !strings.Contains(err.Error(), "cross-host") {
		t.Fatalf("expected cross-host redirect refusal, got %v", err)
	}
}
