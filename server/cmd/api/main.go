// Command cleanyfin-api is the crowdsourced content-segment API server.
//
// It is the source-of-truth hub (decision R02): the Jellyfin plugin and the
// marking PWA are thin clients of this API. It ships ONLY timestamps + category
// metadata (R01) — never audio/video. SQLite-backed, single static binary,
// configured entirely by environment variables (tech-stack decision).
package main

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"net/http"
	"os"
	"os/signal"
	"strconv"
	"strings"
	"syscall"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/api"
	"github.com/cybersader/cleanyfin/server/internal/mirror"
	"github.com/cybersader/cleanyfin/server/internal/signing"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

// serverTimeouts bound how long one connection may hold the server, so slow
// readers and writers cannot pin connections open indefinitely (C-12).
type serverTimeouts struct {
	ReadHeader time.Duration // request line and headers
	Read       time.Duration // whole request, including the (small, capped) body
	Write      time.Duration // from end of headers to end of response
	Idle       time.Duration // keep-alive wait for the next request
}

var defaultTimeouts = serverTimeouts{
	ReadHeader: 10 * time.Second,
	Read:       30 * time.Second,
	Write:      60 * time.Second,
	Idle:       120 * time.Second,
}

// maxHeaderBytes is far above what a signed request needs (about 300 bytes of
// signature headers) and far below net/http's 1 MiB default.
const maxHeaderBytes = 64 << 10

func newHTTPServer(addr string, h http.Handler, t serverTimeouts) *http.Server {
	return &http.Server{
		Addr:              addr,
		Handler:           h,
		ReadHeaderTimeout: t.ReadHeader,
		ReadTimeout:       t.Read,
		WriteTimeout:      t.Write,
		IdleTimeout:       t.Idle,
		MaxHeaderBytes:    maxHeaderBytes,
	}
}

// config is everything read from the environment.
type config struct {
	Addr           string
	DBPath         string
	MaxDBBytes     int64
	ModeratorIDs   []string // key ids derived from CLEANYFIN_MODERATOR_KEYS
	MirrorSource   string
	MirrorInterval time.Duration
	API            api.Options
}

const defaultMaxDBBytes = 1 << 30 // 1 GiB, roughly three million segments

// loadConfig reads and validates the CLEANYFIN_* environment. Unset or empty
// variables take their defaults; malformed values are errors, never silently
// replaced, so a typo cannot quietly switch a protection off.
func loadConfig(getenv func(string) string) (config, error) {
	c := config{
		Addr:           ":8080",
		DBPath:         "./cleanyfin.db",
		MaxDBBytes:     defaultMaxDBBytes,
		MirrorInterval: defaultMirrorInterval,
		API:            api.DefaultOptions(),
	}
	if v := getenv("CLEANYFIN_ADDR"); v != "" {
		c.Addr = v
	}
	if v := getenv("CLEANYFIN_DB"); v != "" {
		c.DBPath = v
	}
	if v := strings.TrimSpace(getenv("CLEANYFIN_CORS_ORIGIN")); v != "" {
		c.API.CORSOrigin = v
	}
	if v := strings.TrimSpace(getenv("CLEANYFIN_SUBMISSION_POLICY")); v != "" {
		if v != "open" && v != "verified" {
			return config{}, fmt.Errorf("CLEANYFIN_SUBMISSION_POLICY: %q must be open or verified", v)
		}
		c.API.SubmissionPolicy = v
	}
	if v := strings.TrimSpace(getenv("CLEANYFIN_READ_ONLY")); v != "" {
		ro, err := strconv.ParseBool(v)
		if err != nil {
			return config{}, fmt.Errorf("CLEANYFIN_READ_ONLY: %q must be true or false", v)
		}
		c.API.ReadOnly = ro
	}
	if v := strings.TrimSpace(getenv("CLEANYFIN_MIRROR_SOURCE")); v != "" {
		baseURL, _, err := mirror.ParseSourceURL(v)
		if err != nil {
			return config{}, fmt.Errorf("CLEANYFIN_MIRROR_SOURCE: %w", err)
		}
		if !c.API.ReadOnly {
			return config{}, errors.New("CLEANYFIN_MIRROR_SOURCE requires CLEANYFIN_READ_ONLY=true")
		}
		c.MirrorSource = baseURL
	}
	if v := strings.TrimSpace(getenv("CLEANYFIN_MIRROR_INTERVAL")); v != "" {
		d, err := time.ParseDuration(v)
		if err != nil || d < minMirrorInterval {
			return config{}, fmt.Errorf("CLEANYFIN_MIRROR_INTERVAL: %q must be a valid Go duration >= %s", v, minMirrorInterval)
		}
		c.MirrorInterval = d
	}
	var err error
	if c.MaxDBBytes, err = nonNegative(getenv, "CLEANYFIN_MAX_DB_BYTES", c.MaxDBBytes); err != nil {
		return config{}, err
	}
	ints := []struct {
		name string
		dst  *int
	}{
		{"CLEANYFIN_WRITE_RATE_PER_IP", &c.API.IPWritesPerMinute},
		{"CLEANYFIN_WRITE_RATE_PER_KEY", &c.API.KeyWritesPerMinute},
		{"CLEANYFIN_HIDE_QUORUM", &c.API.HideQuorum},
	}
	for _, f := range ints {
		n, err := nonNegative(getenv, f.name, int64(*f.dst))
		if err != nil {
			return config{}, err
		}
		if n > 1_000_000 {
			return config{}, fmt.Errorf("%s: %d is out of range (max 1000000)", f.name, n)
		}
		*f.dst = int(n)
	}
	if c.API.TrustedProxies, err = api.ParseTrustedProxies(getenv("CLEANYFIN_TRUSTED_PROXIES")); err != nil {
		return config{}, fmt.Errorf("CLEANYFIN_TRUSTED_PROXIES: %w", err)
	}
	seen := map[string]bool{}
	for _, k := range strings.FieldsFunc(getenv("CLEANYFIN_MODERATOR_KEYS"), func(r rune) bool {
		return r == ',' || r == ' ' || r == '\t' || r == '\n'
	}) {
		pub, err := signing.ParsePublicKey(k)
		if err != nil {
			return config{}, fmt.Errorf("CLEANYFIN_MODERATOR_KEYS: %q is not a base64 Ed25519 public key (32 bytes)", k)
		}
		if id := signing.KeyID(pub); !seen[id] {
			seen[id] = true
			c.ModeratorIDs = append(c.ModeratorIDs, id)
		}
	}
	return c, nil
}

func nonNegative(getenv func(string) string, name string, def int64) (int64, error) {
	v := strings.TrimSpace(getenv(name))
	if v == "" {
		return def, nil
	}
	n, err := strconv.ParseInt(v, 10, 64)
	if err != nil || n < 0 {
		return 0, fmt.Errorf("%s: %q must be a non-negative integer", name, v)
	}
	return n, nil
}

func main() {
	logger := slog.New(slog.NewJSONHandler(os.Stdout, nil))
	slog.SetDefault(logger)

	cfg, err := loadConfig(os.Getenv)
	if err != nil {
		logger.Error("invalid configuration", "err", err)
		os.Exit(2)
	}

	st, err := store.OpenWithOptions(cfg.DBPath, store.Options{MaxBytes: cfg.MaxDBBytes})
	if err != nil {
		logger.Error("failed to open store", "err", err, "db", cfg.DBPath)
		os.Exit(1)
	}
	defer st.Close()
	if !cfg.API.ReadOnly {
		if err := st.SyncModerators(context.Background(), cfg.ModeratorIDs); err != nil {
			logger.Error("failed to apply CLEANYFIN_MODERATOR_KEYS", "err", err)
			os.Exit(1)
		}
	}

	// Graceful shutdown on SIGINT/SIGTERM (resilience: clean SQLite close and
	// prompt cancellation of any in-flight mirror sync).
	ctx, stop := signal.NotifyContext(context.Background(), syscall.SIGINT, syscall.SIGTERM)
	defer stop()

	var mirrorDone <-chan struct{}
	if cfg.API.ReadOnly && cfg.MirrorSource != "" {
		var err error
		mirrorDone, err = startMirrorSync(ctx, st, logger, cfg.MirrorSource, cfg.MirrorInterval)
		if err != nil {
			if errors.Is(err, context.Canceled) {
				logger.Info("shutting down during initial mirror sync")
				return
			}
			logger.Error("mirror sync setup failed", "err", err, "source", cfg.MirrorSource)
			os.Exit(1)
		}
	}

	srv := newHTTPServer(cfg.Addr, api.New(st, logger, cfg.API), defaultTimeouts)

	proxies := make([]string, 0, len(cfg.API.TrustedProxies))
	for _, p := range cfg.API.TrustedProxies {
		proxies = append(proxies, p.String())
	}
	// Log the effective configuration so an operator can see what the container
	// actually received (C-7: a CORS origin set only in .env never arrived).
	logger.Info("cleanyfin-api config",
		"addr", cfg.Addr, "db", cfg.DBPath,
		"readOnly", cfg.API.ReadOnly,
		"mirrorSource", cfg.MirrorSource,
		"mirrorInterval", cfg.MirrorInterval.String(),
		"corsOrigin", cfg.API.CORSOrigin,
		"moderators", cfg.ModeratorIDs,
		"submissionPolicy", cfg.API.SubmissionPolicy,
		"hideQuorum", cfg.API.HideQuorum,
		"writeRatePerIP", cfg.API.IPWritesPerMinute,
		"writeRatePerKey", cfg.API.KeyWritesPerMinute,
		"maxDBBytes", cfg.MaxDBBytes,
		"trustedProxies", proxies,
		"readHeaderTimeout", srv.ReadHeaderTimeout.String(),
		"readTimeout", srv.ReadTimeout.String(),
		"writeTimeout", srv.WriteTimeout.String(),
		"idleTimeout", srv.IdleTimeout.String())
	if cfg.API.CORSOrigin == "*" {
		logger.Warn("CORS allows any origin; set CLEANYFIN_CORS_ORIGIN to the marking PWA origin in production")
	}
	if cfg.API.ReadOnly && len(cfg.ModeratorIDs) > 0 {
		logger.Warn("CLEANYFIN_MODERATOR_KEYS is ignored when CLEANYFIN_READ_ONLY=true")
	}
	if !cfg.API.ReadOnly && len(cfg.ModeratorIDs) == 0 {
		logger.Warn("no moderators configured (CLEANYFIN_MODERATOR_KEYS): submissions stay pending and default lookups serve nothing until a moderator approves them")
	}
	if !cfg.API.ReadOnly && (cfg.API.IPWritesPerMinute == 0 || cfg.API.KeyWritesPerMinute == 0) {
		logger.Warn("a write rate limit is disabled (0); do not expose this hub publicly like this")
	}

	go func() {
		logger.Info("cleanyfin-api listening", "addr", cfg.Addr)
		if err := srv.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
			logger.Error("server error", "err", err)
			os.Exit(1)
		}
	}()

	<-ctx.Done()
	logger.Info("shutting down")

	shutdownCtx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	if err := srv.Shutdown(shutdownCtx); err != nil {
		logger.Error("graceful shutdown failed", "err", err)
	}
	if mirrorDone != nil {
		<-mirrorDone
	}
}
