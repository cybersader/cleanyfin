package main

import (
	"context"
	"errors"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"sync/atomic"
	"testing"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/api"
	"github.com/cybersader/cleanyfin/server/internal/mirror"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

func TestLoadConfigMirrorOptions(t *testing.T) {
	c, err := loadConfig(envMap(map[string]string{
		"CLEANYFIN_READ_ONLY":       "true",
		"CLEANYFIN_MIRROR_SOURCE":   "https://hub.example.org/",
		"CLEANYFIN_MIRROR_INTERVAL": "5m",
	}))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if c.MirrorSource != "https://hub.example.org" || c.MirrorInterval != 5*time.Minute {
		t.Fatalf("mirror config = source %q interval %v", c.MirrorSource, c.MirrorInterval)
	}

	// Default mirror interval is 15m.
	cDef, err := loadConfig(envMap(nil))
	if err != nil || cDef.MirrorInterval != 15*time.Minute || cDef.MirrorSource != "" {
		t.Fatalf("default mirror config = source %q interval %v err=%v", cDef.MirrorSource, cDef.MirrorInterval, err)
	}

	badCases := []map[string]string{
		{"CLEANYFIN_MIRROR_SOURCE": "https://hub.example.org"}, // requires CLEANYFIN_READ_ONLY=true
		{"CLEANYFIN_READ_ONLY": "false", "CLEANYFIN_MIRROR_SOURCE": "https://hub.example.org"},
		{"CLEANYFIN_READ_ONLY": "true", "CLEANYFIN_MIRROR_SOURCE": "ftp://hub.example.org"},
		{"CLEANYFIN_READ_ONLY": "true", "CLEANYFIN_MIRROR_SOURCE": "https://hub.example.org", "CLEANYFIN_MIRROR_INTERVAL": "30s"},
		{"CLEANYFIN_READ_ONLY": "true", "CLEANYFIN_MIRROR_SOURCE": "https://hub.example.org", "CLEANYFIN_MIRROR_INTERVAL": "not-a-duration"},
	}
	for i, env := range badCases {
		if _, err := loadConfig(envMap(env)); err == nil {
			t.Errorf("case %d (%v): expected error, got nil", i, env)
		}
	}
}

func TestMirrorSyncStartupResiliencePeriodicRefreshAndCleanShutdown(t *testing.T) {
	upStore, err := store.Open(filepath.Join(t.TempDir(), "up.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer upStore.Close()

	fp := "osh:1234567890abcdef"
	subKey := "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
	seg1, err := upStore.InsertSegment(context.Background(), store.Segment{
		Fingerprint: fp, DurationMs: 600_000, StartMs: 10_000, EndMs: 15_000,
		Category: "profanity", Severity: 2, Action: "mute", SubmitterID: subKey,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := upStore.SetStatus(context.Background(), seg1.ID, "mod", store.StatusApproved, "ok", 0); err != nil {
		t.Fatal(err)
	}

	var upstreamDown atomic.Bool
	apiHandler := api.New(upStore, slog.New(slog.NewTextHandler(io.Discard, nil)), api.DefaultOptions())
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if upstreamDown.Load() {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		apiHandler.ServeHTTP(w, r)
	}))
	defer srv.Close()

	mirrorStore, err := store.Open(filepath.Join(t.TempDir(), "mirror.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer mirrorStore.Close()

	// Seed mirror DB with initial data so it is an established mirror.
	if _, err := mirror.Sync(context.Background(), mirrorStore, mirror.Options{SourceURL: srv.URL}); err != nil {
		t.Fatal(err)
	}

	// Simulate transient upstream outage on startup: must be non-fatal and preserve existing mirror data.
	upstreamDown.Store(true)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	logger := slog.New(slog.NewTextHandler(io.Discard, nil))
	done, err := startMirrorSyncWithRunner(ctx, mirrorStore, logger, srv.URL, 25*time.Millisecond, func(c context.Context) (mirror.Result, error) {
		return mirror.Sync(c, mirrorStore, mirror.Options{SourceURL: srv.URL})
	})
	if err != nil {
		t.Fatalf("startup outage with existing local mirror data should be non-fatal, got: %v", err)
	}

	segs, err := mirrorStore.SegmentsByFingerprint(context.Background(), fp, false)
	if err != nil || len(segs) != 1 {
		t.Fatalf("expected existing local segment during outage, got %+v (err=%v)", segs, err)
	}

	// Add a second approved segment upstream and bring upstream back online.
	seg2, err := upStore.InsertSegment(context.Background(), store.Segment{
		Fingerprint: fp, DurationMs: 600_000, StartMs: 30_000, EndMs: 40_000,
		Category: "violence", Severity: 2, Action: "skip", SubmitterID: subKey,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := upStore.SetStatus(context.Background(), seg2.ID, "mod", store.StatusApproved, "ok", 0); err != nil {
		t.Fatal(err)
	}
	upstreamDown.Store(false)

	deadline := time.Now().Add(3 * time.Second)
	for time.Now().Before(deadline) {
		got, err := mirrorStore.SegmentsByFingerprint(context.Background(), fp, false)
		if err == nil && len(got) == 2 {
			break
		}
		time.Sleep(20 * time.Millisecond)
	}
	got, err := mirrorStore.SegmentsByFingerprint(context.Background(), fp, false)
	if err != nil || len(got) != 2 {
		t.Fatalf("expected periodic sync to pick up 2nd segment, got %d (err=%v)", len(got), err)
	}

	// Cancel context (SIGTERM/SIGINT) and verify clean shutdown of background goroutine.
	cancel()
	select {
	case <-done:
	case <-time.After(2 * time.Second):
		t.Fatal("mirror sync goroutine did not exit promptly on context cancellation")
	}
}

func TestMirrorSyncRefusesNonMirrorLiveHubDB(t *testing.T) {
	liveStore, err := store.Open(filepath.Join(t.TempDir(), "live.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer liveStore.Close()

	if _, err := liveStore.InsertSegment(context.Background(), store.Segment{
		Fingerprint: "osh:1234567890abcdef", DurationMs: 600_000, StartMs: 10_000, EndMs: 15_000,
		Category: "profanity", Severity: 1, Action: "mute",
		SubmitterID: "ed25519:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
	}); err != nil {
		t.Fatal(err)
	}

	logger := slog.New(slog.NewTextHandler(io.Discard, nil))
	called := false
	_, err = startMirrorSyncWithRunner(context.Background(), liveStore, logger, "https://hub.example.org", time.Minute, func(context.Context) (mirror.Result, error) {
		called = true
		return mirror.Result{}, nil
	})
	if !errors.Is(err, store.ErrNotAMirrorDB) {
		t.Fatalf("expected ErrNotAMirrorDB, got %v", err)
	}
	if called {
		t.Fatal("sync runner must not be invoked when CheckMirrorTarget rejects a live hub DB")
	}
}

func TestMirrorSyncDoesNotBlockServerStartupWhenUpstreamHangs(t *testing.T) {
	mirrorStore, err := store.Open(filepath.Join(t.TempDir(), "mirror.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer mirrorStore.Close()

	started := make(chan struct{})
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	logger := slog.New(slog.NewTextHandler(io.Discard, nil))
	t0 := time.Now()
	done, err := startMirrorSyncWithRunner(ctx, mirrorStore, logger, "https://hub.example.org", time.Minute, func(syncCtx context.Context) (mirror.Result, error) {
		close(started)
		<-syncCtx.Done()
		return mirror.Result{}, syncCtx.Err()
	})
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if elapsed := time.Since(t0); elapsed > 500*time.Millisecond {
		t.Fatalf("startMirrorSyncWithRunner blocked for %v while upstream hung", elapsed)
	}

	select {
	case <-started:
	case <-time.After(2 * time.Second):
		t.Fatal("background initial sync did not start promptly")
	}

	cancel()
	select {
	case <-done:
	case <-time.After(2 * time.Second):
		t.Fatal("mirror sync goroutine did not exit promptly after cancel")
	}
}
