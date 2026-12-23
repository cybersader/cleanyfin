package main

import (
	"context"
	"log/slog"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/mirror"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

const (
	defaultMirrorInterval = 15 * time.Minute
	minMirrorInterval     = time.Minute
)

// startMirrorSync validates the local DB target synchronously and starts a
// background goroutine that runs an initial sync immediately followed by a
// periodic ticker until ctx is cancelled. The returned channel closes once the
// background goroutine has exited cleanly.
//
// Refusing to overwrite a live non-mirror hub database (store.ErrNotAMirrorDB)
// fails synchronously before the HTTP server binds. Network sync itself runs
// asynchronously so /healthz and cached mirror reads stay available immediately
// even if upstream is slow or temporarily unreachable on startup.
func startMirrorSync(ctx context.Context, st *store.Store, logger *slog.Logger, sourceURL string, interval time.Duration) (<-chan struct{}, error) {
	syncOnce := func(syncCtx context.Context) (mirror.Result, error) {
		return mirror.Sync(syncCtx, st, mirror.Options{SourceURL: sourceURL})
	}
	return startMirrorSyncWithRunner(ctx, st, logger, sourceURL, interval, syncOnce)
}

func startMirrorSyncWithRunner(
	ctx context.Context,
	st *store.Store,
	logger *slog.Logger,
	sourceURL string,
	interval time.Duration,
	syncOnce func(context.Context) (mirror.Result, error),
) (<-chan struct{}, error) {
	if err := st.CheckMirrorTarget(ctx); err != nil {
		return nil, err
	}

	done := make(chan struct{})
	go func() {
		defer close(done)

		if res, err := syncOnce(ctx); err != nil {
			if ctx.Err() != nil {
				return
			}
			if meta, infoErr := st.MirrorInfo(ctx); infoErr == nil {
				logger.Warn("initial mirror sync failed; continuing with existing local mirror data",
					"source", sourceURL,
					"lastSyncedAtUnix", meta.SyncedAtUnix,
					"cachedSegments", meta.SegmentCount,
					"err", err)
			} else {
				logger.Warn("initial mirror sync failed; serving empty mirror until next scheduled sync",
					"source", sourceURL,
					"err", err)
			}
		} else {
			logger.Info("initial mirror sync completed",
				"source", res.SourceURL,
				"segments", res.Segments,
				"calibrations", res.Calibrations,
				"curators", res.Curators,
				"endorsements", res.Endorsements,
				"pages", res.Pages)
		}

		ticker := time.NewTicker(interval)
		defer ticker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-ticker.C:
				res, err := syncOnce(ctx)
				if err != nil {
					if ctx.Err() != nil {
						return
					}
					logger.Warn("periodic mirror sync failed; keeping existing mirror data",
						"source", sourceURL,
						"err", err)
					continue
				}
				logger.Info("periodic mirror sync completed",
					"source", res.SourceURL,
					"segments", res.Segments,
					"calibrations", res.Calibrations,
					"curators", res.Curators,
					"endorsements", res.Endorsements,
					"pages", res.Pages)
			}
		}
	}()
	return done, nil
}
