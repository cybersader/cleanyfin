package main

import (
	"context"
	"errors"
	"log/slog"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/mirror"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

const (
	defaultMirrorInterval = 15 * time.Minute
	minMirrorInterval     = time.Minute
)

// startMirrorSync performs an initial mirror sync and starts a periodic
// background ticker that runs until ctx is cancelled. The returned channel
// closes once the background goroutine has exited cleanly.
//
// Transient upstream outages on startup are non-fatal: if the local mirror DB
// already has data (or is freshly initialized), startup logs a warning and
// continues serving while the background ticker retries on schedule. Refusing
// to overwrite a live non-mirror hub database (store.ErrNotAMirrorDB) is fatal.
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
	if res, err := syncOnce(ctx); err != nil {
		if errors.Is(err, store.ErrNotAMirrorDB) {
			return nil, err
		}
		if ctx.Err() != nil {
			return nil, ctx.Err()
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

	done := make(chan struct{})
	go func() {
		defer close(done)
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
