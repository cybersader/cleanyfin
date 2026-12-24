// Package api wires the cleanyfin HTTP endpoints over the store.
//
// Routing uses Go 1.22+ net/http method+wildcard patterns — no third-party
// router needed (tech-stack: keep the dependency tree tiny).
//
// Reads except the moderator audit log are public. Every write is signed (package signing): the caller's
// identity is its Ed25519 key, never a string in the body. Writes are rate
// limited per client address and per key, and bounded by the store's size
// guard. Lookups serve approved segments only unless ?includePending=true; the
// dump serves every segment with its status.
package api

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"math"
	"net/http"
	"net/netip"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode/utf8"

	"github.com/cybersader/cleanyfin/server/internal/ratelimit"
	"github.com/cybersader/cleanyfin/server/internal/signing"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

// Submission and request bounds (C-2, C-5). Shared segment bounds live in store.
const (
	MaxSpanMs         = store.MaxSpanMs
	MaxSpanPercent    = store.MaxSpanPercent
	MaxDurationMs     = store.MaxDurationMs
	MaxSubmitterIDLen = 64
	MaxReasonLen      = 280 // moderator note, in characters

	maxSubmitBody   = 4 << 10 // a valid submission is well under 400 bytes
	maxVoteBody     = 1 << 10
	maxModerateBody = 2 << 10
	maxCursorLen    = 128
)

// Options configure the API. Start from DefaultOptions; a zero rate or quorum
// means "off", not "default".
type Options struct {
	// SubmissionPolicy is "open" (default) or "verified" for invite-only submissions.
	SubmissionPolicy string
	// CORSOrigin is sent as Access-Control-Allow-Origin. "" means "*".
	CORSOrigin string
	// IPWritesPerMinute and KeyWritesPerMinute bound signed writes per client
	// address and per signing key (token buckets with an equal burst). 0
	// disables that limit. Moderator writes consume neither budget (though they
	// are refused while other clients have exhausted their address's budget).
	IPWritesPerMinute  int
	KeyWritesPerMinute int
	// NewKeyRowsPerMinute bounds total segment rows accepted per minute per
	// client address (and 2x per IPv6 /48 allocation) from TrustNew keys,
	// preventing batch endpoints from bypassing address-level volume limits
	// via throwaway keys. Defaults to 200 when IPWritesPerMinute > 0.
	NewKeyRowsPerMinute int
	// HideQuorum is how many distinct verified keys must be downvoting an
	// approved segment before a moderator may take it down. 0 waives it.
	HideQuorum int
	// TrustedProxies are reverse proxies whose X-Forwarded-For is believed.
	TrustedProxies []netip.Prefix
	// SignatureMaxSkew is the accepted clock difference. 0 means 5 minutes.
	SignatureMaxSkew time.Duration
	// MaxTrackedClients bounds each limiter and the replay cache. 0 means 100000.
	MaxTrackedClients int
	// ReadOnly refuses every write endpoint (POST) with 405 so the binary can
	// serve a public read-only mirror populated by `hubctl sync-mirror`.
	ReadOnly bool
	// Now overrides the clock (tests). nil means time.Now.
	Now func() time.Time
}

// DefaultOptions are the production defaults.
func DefaultOptions() Options {
	return Options{
		SubmissionPolicy:    "open",
		CORSOrigin:          "*",
		IPWritesPerMinute:   30,
		KeyWritesPerMinute:  30,
		NewKeyRowsPerMinute: 200,
		HideQuorum:          3,
		SignatureMaxSkew:    signing.DefaultMaxSkew,
		MaxTrackedClients:   100_000,
	}
}

type catalogCacheEntry struct {
	gen   uint64
	valid bool
	count int
	etag  string
	raw   []byte
}

// API holds the handler state.
type API struct {
	st                  *store.Store
	log                 *slog.Logger
	opts                Options
	ipLimit             *ratelimit.Limiter
	allocationLimit     *ratelimit.Limiter
	keyLimit            *ratelimit.Limiter
	newKeyIPRowLimit    *ratelimit.Limiter
	newKeyAllocRowLimit *ratelimit.Limiter
	replay              *signing.ReplayCache
	catalogMu           sync.RWMutex
	catalogCache        catalogCacheEntry
}

// New returns the HTTP handler for the cleanyfin API.
func New(st *store.Store, log *slog.Logger, opts Options) http.Handler {
	if opts.CORSOrigin == "" {
		opts.CORSOrigin = "*"
	}
	if opts.SignatureMaxSkew <= 0 {
		opts.SignatureMaxSkew = signing.DefaultMaxSkew
	}
	if opts.MaxTrackedClients <= 0 {
		opts.MaxTrackedClients = 100_000
	}
	if opts.Now == nil {
		opts.Now = time.Now
	}
	rowLimit := opts.NewKeyRowsPerMinute
	if opts.IPWritesPerMinute <= 0 {
		rowLimit = 0
	} else if rowLimit <= 0 {
		rowLimit = 200
	}
	a := &API{
		st:                  st,
		log:                 log,
		opts:                opts,
		allocationLimit:     ratelimit.New(4*opts.IPWritesPerMinute, opts.MaxTrackedClients, opts.Now),
		ipLimit:             ratelimit.New(opts.IPWritesPerMinute, opts.MaxTrackedClients, opts.Now),
		keyLimit:            ratelimit.New(opts.KeyWritesPerMinute, opts.MaxTrackedClients, opts.Now),
		newKeyIPRowLimit:    ratelimit.New(rowLimit, opts.MaxTrackedClients, opts.Now),
		newKeyAllocRowLimit: ratelimit.New(2*rowLimit, opts.MaxTrackedClients, opts.Now),
		replay:              signing.NewReplayCache(opts.MaxTrackedClients),
	}
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", a.health)                                  // liveness
	mux.HandleFunc("GET /readyz", a.ready)                                    // readiness (DB reachable)
	mux.HandleFunc("GET /api/v1/stats", a.stats)                              //
	mux.HandleFunc("GET /api/v1/segments", a.getSegments)                     // ?fp=<fingerprint>[&includePending=true][&applyCalibration=true]
	mux.HandleFunc("GET /api/v1/segments/export", a.exportSegments)           // ?fp=<fingerprint>&format=mcf|edl
	mux.HandleFunc("GET /api/v1/segments/hash/{prefix}", a.getSegmentsByHash) // k-anonymity (R08)
	mux.HandleFunc("GET /api/v1/calibrations", a.getCalibrations)             // ?fp=<sourceFingerprint>[&includePending=true] (R04)
	mux.HandleFunc("GET /api/v1/calibrations/hash/{prefix}", a.getCalibrationsByHash)
	mux.HandleFunc("GET /api/v1/calibrations/dump", a.dumpCalibrations)
	mux.HandleFunc("GET /api/v1/calibrations/v2", a.getCalibrationsV2)
	mux.HandleFunc("GET /api/v1/calibrations/v2/hash/{prefix}", a.getCalibrationsV2ByHash)
	mux.HandleFunc("GET /api/v1/calibrations/v2/dump", a.dumpCalibrationsV2)
	mux.HandleFunc("POST /api/v1/calibrations/v2", a.writeGuard(a.postCalibrationV2))
	mux.HandleFunc("POST /api/v1/calibrations/v2/{id}/status", a.writeGuard(a.postCalibrationV2Status))
	mux.HandleFunc("GET /api/v1/curators", a.listCurators)
	mux.HandleFunc("GET /api/v1/curators/dump", a.dumpCurators)
	mux.HandleFunc("GET /api/v1/curators/endorsements/dump", a.dumpCuratorEndorsements)
	mux.HandleFunc("GET /api/v1/curators/{ref}", a.getCurator)
	mux.HandleFunc("POST /api/v1/segments/batch", a.writeGuard(a.postBatch))
	mux.HandleFunc("GET /api/v1/catalog", a.getCatalog)
	mux.HandleFunc("GET /api/v1/releases/title/dump", a.dumpReleaseTitles)
	mux.HandleFunc("POST /api/v1/releases/title", a.writeGuard(a.postReleaseTitle))
	mux.HandleFunc("POST /api/v1/releases/title/{id}/status", a.writeGuard(a.postReleaseTitleStatus))
	mux.HandleFunc("POST /api/v1/releases/{fingerprint}/status", a.writeGuard(a.postReleaseStatus))
	mux.HandleFunc("POST /api/v1/takedowns", a.writeGuard(a.postTakedown))
	mux.HandleFunc("GET /api/v1/moderation/log", a.getModerationLog)
	mux.HandleFunc("POST /api/v1/segments", a.writeGuard(a.postSegment))            // signed: submit (lands pending; idempotent)
	mux.HandleFunc("POST /api/v1/segments/{id}/vote", a.writeGuard(a.postVote))     // signed: up/down vote
	mux.HandleFunc("POST /api/v1/segments/{id}/status", a.writeGuard(a.postStatus)) // signed, moderator: pending|approved|hidden
	mux.HandleFunc("POST /api/v1/calibrations", a.writeGuard(a.postCalibration))    // signed: release offset link (R04)
	mux.HandleFunc("POST /api/v1/calibrations/{id}/status", a.writeGuard(a.postCalibrationStatus))
	mux.HandleFunc("POST /api/v1/curators/profile", a.writeGuard(a.postCuratorProfile))
	mux.HandleFunc("POST /api/v1/curators/endorsements", a.writeGuard(a.postCuratorEndorsement))
	mux.HandleFunc("POST /api/v1/submitters/{id}/trust", a.writeGuard(a.postTrust)) // signed, moderator: new|verified|banned
	mux.HandleFunc("GET /api/v1/dump", a.dump)                                      // paged public dump for mirrors (R03)
	registerWebUI(mux)
	return a.corsMiddleware(a.logMiddleware(mux))
}

func (a *API) writeGuard(next http.HandlerFunc) http.HandlerFunc {
	if !a.opts.ReadOnly {
		return next
	}
	return func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Allow", "GET, OPTIONS")
		writeErr(w, http.StatusMethodNotAllowed, "read-only mirror: submit writes to the upstream hub")
	}
}

// corsMiddleware allows the marking PWA (a separate origin) to call the API.
// Preflight OPTIONS requests are answered here before routing.
func (a *API) corsMiddleware(next http.Handler) http.Handler {
	allowMethods := "GET, POST, OPTIONS"
	if a.opts.ReadOnly {
		allowMethods = "GET, OPTIONS"
	}
	allowHeaders := strings.Join([]string{"Content-Type", "If-None-Match",
		signing.HeaderKey, signing.HeaderTimestamp, signing.HeaderNonce, signing.HeaderSignature}, ", ")
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Access-Control-Allow-Origin", a.opts.CORSOrigin)
		w.Header().Set("Vary", "Origin")
		w.Header().Set("Access-Control-Allow-Methods", allowMethods)
		w.Header().Set("Access-Control-Allow-Headers", allowHeaders)
		w.Header().Set("Access-Control-Expose-Headers", "Retry-After, ETag")
		if r.Method == http.MethodOptions {
			w.WriteHeader(http.StatusNoContent)
			return
		}
		next.ServeHTTP(w, r)
	})
}

func (a *API) logMiddleware(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		start := time.Now()
		next.ServeHTTP(w, r)
		a.log.Info("request", "method", r.Method, "path", r.URL.Path, "dur", time.Since(start).String())
	})
}

func writeJSON(w http.ResponseWriter, code int, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(code)
	_ = json.NewEncoder(w).Encode(v)
}

func writeErr(w http.ResponseWriter, code int, msg string) {
	writeJSON(w, code, map[string]string{"error": msg})
}

func (a *API) health(w http.ResponseWriter, _ *http.Request) {
	w.Header().Set("Content-Type", "text/plain")
	w.WriteHeader(http.StatusOK)
	_, _ = w.Write([]byte("ok"))
}

func (a *API) ready(w http.ResponseWriter, r *http.Request) {
	if err := a.st.Ping(r.Context()); err != nil {
		writeErr(w, http.StatusServiceUnavailable, "database unavailable")
		return
	}
	writeJSON(w, http.StatusOK, map[string]string{"status": "ready"})
}

func (a *API) stats(w http.ResponseWriter, r *http.Request) {
	s, err := a.st.Stats(r.Context())
	if err != nil {
		a.log.Error("stats", "err", err)
		writeErr(w, http.StatusInternalServerError, "stats failed")
		return
	}
	if meta, err := a.st.MirrorInfo(r.Context()); err == nil {
		out := make(map[string]any, len(s)+1)
		for k, v := range s {
			out[k] = v
		}
		out["mirror"] = meta
		writeJSON(w, http.StatusOK, out)
		return
	}
	writeJSON(w, http.StatusOK, s)
}

// includePending reads the opt-in that adds pending (unvetted) segments to a
// lookup, for review and testing. Hidden segments are never served.
func includePending(r *http.Request) (bool, error) {
	v := r.URL.Query().Get("includePending")
	if v == "" {
		return false, nil
	}
	return strconv.ParseBool(v)
}

func (a *API) getSegments(w http.ResponseWriter, r *http.Request) {
	fp := r.URL.Query().Get("fp")
	if fp == "" {
		writeErr(w, http.StatusBadRequest, "missing required query param 'fp' (release fingerprint)")
		return
	}
	if !store.ValidFingerprint(fp) {
		writeErr(w, http.StatusBadRequest, "fp must be osh:<16 hex> or jf:<32 hex>")
		return
	}
	pending, err := includePending(r)
	if err != nil {
		writeErr(w, http.StatusBadRequest, "includePending must be true or false")
		return
	}
	applyCal := false
	if v := r.URL.Query().Get("applyCalibration"); v != "" {
		applyCal, err = strconv.ParseBool(v)
		if err != nil {
			writeErr(w, http.StatusBadRequest, "applyCalibration must be true or false")
			return
		}
	}
	curators, curatorsOnly, curStatus, curErr := a.parseCuratorQuery(r)
	if curStatus != 0 {
		writeErr(w, curStatus, curErr)
		return
	}
	segs, err := a.st.SegmentsByFingerprint(r.Context(), fp, pending)
	if err != nil {
		a.log.Error("query segments", "err", err)
		writeErr(w, http.StatusInternalServerError, "query failed")
		return
	}
	if len(segs) == 0 && applyCal {
		// Fail-safe single-hop R04 calibration: apply only when approved links
		// agree on one unique (target, offset); never guess on conflicts.
		cals, err := a.st.CalibrationsBySource(r.Context(), fp, false)
		if err != nil {
			a.log.Error("query calibrations", "err", err)
			writeErr(w, http.StatusInternalServerError, "query failed")
			return
		}
		chosen, ok, conflict := store.ResolveUniqueCalibration(cals)
		if conflict {
			writeJSON(w, http.StatusOK, map[string]any{
				"fingerprint":         fp,
				"segments":            segs,
				"calibrationConflict": true,
			})
			return
		}
		if ok {
			targetSegs, err := a.st.SegmentsByFingerprint(r.Context(), chosen.TargetFingerprint, pending)
			if err != nil {
				a.log.Error("query calibrated target segments", "err", err)
				writeErr(w, http.StatusInternalServerError, "query failed")
				return
			}
			if len(curators) > 0 {
				targetSegs, err = a.st.AnnotateSegmentsWithCurators(r.Context(), targetSegs, curators, curatorsOnly)
				if err != nil {
					a.log.Error("annotate calibrated segments with curators", "err", err)
					writeErr(w, http.StatusInternalServerError, "query failed")
					return
				}
			}
			shifted := store.ApplyCalibrationOffset(targetSegs, chosen)
			writeJSON(w, http.StatusOK, map[string]any{
				"fingerprint": fp,
				"segments":    shifted,
				"calibration": chosen,
			})
			return
		}
	}
	if len(curators) > 0 {
		segs, err = a.st.AnnotateSegmentsWithCurators(r.Context(), segs, curators, curatorsOnly)
		if err != nil {
			a.log.Error("annotate segments with curators", "err", err)
			writeErr(w, http.StatusInternalServerError, "query failed")
			return
		}
	}
	writeJSON(w, http.StatusOK, map[string]any{"fingerprint": fp, "segments": segs})
}

// getSegmentsByHash serves the k-anonymity query (R08): the client sends the
// first 4-16 hex chars of SHA-256(fingerprint); the server returns segments for
// ALL fingerprints sharing that prefix, grouped by fingerprint, and the client
// filters to its exact one locally — so the server never learns the title.
func (a *API) getSegmentsByHash(w http.ResponseWriter, r *http.Request) {
	prefix := strings.ToLower(strings.TrimSpace(r.PathValue("prefix")))
	if !isHexPrefix(prefix) {
		writeErr(w, http.StatusBadRequest, "prefix must be 4-16 lowercase hex chars")
		return
	}
	pending, err := includePending(r)
	if err != nil {
		writeErr(w, http.StatusBadRequest, "includePending must be true or false")
		return
	}
	curators, curatorsOnly, curStatus, curErr := a.parseCuratorQuery(r)
	if curStatus != 0 {
		writeErr(w, curStatus, curErr)
		return
	}
	segs, err := a.st.SegmentsByHashPrefix(r.Context(), prefix, pending)
	if err != nil {
		a.log.Error("hash-prefix query", "err", err)
		writeErr(w, http.StatusInternalServerError, "query failed")
		return
	}
	if len(curators) > 0 {
		segs, err = a.st.AnnotateSegmentsWithCurators(r.Context(), segs, curators, curatorsOnly)
		if err != nil {
			a.log.Error("annotate hash segments with curators", "err", err)
			writeErr(w, http.StatusInternalServerError, "query failed")
			return
		}
	}
	byFingerprint := make(map[string][]store.Segment)
	for _, s := range segs {
		byFingerprint[s.Fingerprint] = append(byFingerprint[s.Fingerprint], s)
	}
	writeJSON(w, http.StatusOK, map[string]any{"prefix": prefix, "byFingerprint": byFingerprint})
}

func isHexPrefix(p string) bool {
	if len(p) < 4 || len(p) > 16 {
		return false
	}
	for _, c := range p {
		if !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')) {
			return false
		}
	}
	return true
}

// dump serves the corpus to mirrors and federated instances (decision R03, the
// SponsorBlock public-dump model) one page at a time: ?cursor=<nextCursor from
// the previous page>&limit=<1-1000>. Every status is included, hidden too, each
// with its status, so mirrors and curators apply their own policy.
func (a *API) dump(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	cursor := q.Get("cursor")
	if len(cursor) > maxCursorLen {
		writeErr(w, http.StatusBadRequest, "cursor must be a nextCursor value from a previous page")
		return
	}
	limit := store.MaxDumpPageSize
	if v := q.Get("limit"); v != "" {
		n, err := strconv.Atoi(v)
		if err != nil || n < 1 {
			writeErr(w, http.StatusBadRequest, "limit must be a positive integer")
			return
		}
		limit = min(n, store.MaxDumpPageSize)
	}
	publishedOnly := false
	if v := q.Get("publishedOnly"); v != "" {
		var err error
		publishedOnly, err = strconv.ParseBool(v)
		if err != nil {
			writeErr(w, http.StatusBadRequest, "publishedOnly must be true or false")
			return
		}
	}
	segs, next, err := a.st.DumpSegments(r.Context(), cursor, limit, publishedOnly)
	if err != nil {
		a.log.Error("dump", "err", err)
		writeErr(w, http.StatusInternalServerError, "dump failed")
		return
	}
	page := map[string]any{
		"generatedAtUnix": a.opts.Now().Unix(),
		"count":           len(segs),
		"limit":           limit,
		"nextCursor":      next, // "" on the last page
		"segments":        segs,
	}
	if publishedOnly && cursor == "" && len(segs) == 0 {
		confirmed, err := a.st.EmptyDumpConfirmed(r.Context())
		if err != nil {
			a.writeStoreErr(w, "check empty dump", err)
			return
		}
		page["emptyConfirmed"] = confirmed
		page["takedownsApplied"] = confirmed
	}
	writeJSON(w, http.StatusOK, page)
}

// caller is an authenticated writer.
type caller struct {
	id         string // signing.KeyID of the request key
	trust      string
	client     string
	allocation string
	body       []byte
}

// authorizeWrite is the gate in front of every write. In order: per-address
// rate limit, bounded body read, signature and timestamp check (401), nonce
// replay check (401), trust lookup, ban (403), per-key rate limit (429).
// A moderator's request gets its address token back and skips the per-key
// limit. It writes the error response itself and returns ok=false when the
// request must stop.
func (a *API) authorizeWrite(w http.ResponseWriter, r *http.Request, maxBody int64) (caller, bool) {
	client, allocation := clientKeys(r, a.opts.TrustedProxies)
	if ok, wait := a.ipLimit.Allow(client); !ok {
		tooMany(w, wait, "too many write requests from this address")
		return caller{}, false
	}
	if allocation != "" {
		if ok, wait := a.allocationLimit.Allow(allocation); !ok {
			a.ipLimit.Refund(client)
			tooMany(w, wait, "too many write requests from this IPv6 /48 allocation")
			return caller{}, false
		}
	}
	body, err := io.ReadAll(http.MaxBytesReader(w, r.Body, maxBody))
	if err != nil {
		var tooBig *http.MaxBytesError
		if errors.As(err, &tooBig) {
			writeErr(w, http.StatusRequestEntityTooLarge, "request body too large")
		} else {
			writeErr(w, http.StatusBadRequest, "unreadable request body")
		}
		return caller{}, false
	}
	now := a.opts.Now()
	v, err := signing.Verify(r.Header, r.Method, r.URL.Path, body, now, a.opts.SignatureMaxSkew)
	if err != nil {
		unauthorized(w, err.Error())
		return caller{}, false
	}
	switch a.replay.Remember(v.KeyID, v.Nonce, v.Timestamp+int64(a.opts.SignatureMaxSkew/time.Second), now.Unix()) {
	case signing.Replayed:
		unauthorized(w, "nonce already used; sign every request with a fresh nonce")
		return caller{}, false
	case signing.Full:
		w.Header().Set("Retry-After", "1")
		writeErr(w, http.StatusServiceUnavailable, "server busy; retry shortly")
		return caller{}, false
	}
	trust, err := a.st.Trust(r.Context(), v.KeyID)
	if err != nil {
		a.log.Error("trust lookup", "err", err)
		writeErr(w, http.StatusInternalServerError, "trust lookup failed")
		return caller{}, false
	}
	if trust == store.TrustBanned {
		writeErr(w, http.StatusForbidden, "this key is banned from writing to the hub")
		return caller{}, false
	}
	if trust == store.TrustModerator {
		a.ipLimit.Refund(client)
		if allocation != "" {
			a.allocationLimit.Refund(allocation)
		}
	} else if ok, wait := a.keyLimit.Allow(v.KeyID); !ok {
		tooMany(w, wait, "too many write requests from this key")
		return caller{}, false
	}
	return caller{id: v.KeyID, trust: trust, client: client, allocation: allocation, body: body}, true
}

func unauthorized(w http.ResponseWriter, msg string) {
	w.Header().Set("WWW-Authenticate", `Cleanyfin-Ed25519 realm="cleanyfin", version="`+signing.Scheme+`"`)
	writeErr(w, http.StatusUnauthorized, msg)
}

func tooMany(w http.ResponseWriter, wait time.Duration, msg string) {
	secs := int(math.Ceil(wait.Seconds()))
	if secs < 1 {
		secs = 1
	}
	w.Header().Set("Retry-After", strconv.Itoa(secs))
	writeErr(w, http.StatusTooManyRequests, msg)
}

// decodeStrict parses exactly one JSON object with no unknown fields and no
// trailing data.
func decodeStrict(body []byte, v any) error {
	dec := json.NewDecoder(bytes.NewReader(body))
	dec.DisallowUnknownFields()
	if err := dec.Decode(v); err != nil {
		return err
	}
	if _, err := dec.Token(); err != io.EOF {
		return errors.New("unexpected data after the JSON object")
	}
	return nil
}

// checkClaimedSubmitter validates the optional body submitterId: identity comes
// from the signing key, so a claimed id must be bounded and must match it.
func checkClaimedSubmitter(claimed, keyID string) string {
	switch {
	case claimed == "":
		return ""
	case len(claimed) > MaxSubmitterIDLen:
		return "submitterId must be at most 64 characters"
	case claimed != keyID:
		return "submitterId must match the signing key (" + keyID + ")"
	}
	return ""
}

func checkReason(reason string) string {
	if !utf8.ValidString(reason) || utf8.RuneCountInString(reason) > MaxReasonLen {
		return "reason must be valid UTF-8 of at most 280 characters"
	}
	return ""
}

type submitRequest struct {
	Fingerprint string `json:"fingerprint"`
	DurationMs  int64  `json:"durationMs"`
	StartMs     int64  `json:"startMs"`
	EndMs       int64  `json:"endMs"`
	Category    string `json:"category"`
	Severity    int    `json:"severity"`
	Action      string `json:"action"`
	// SubmitterID is optional; if sent it must equal the signing key's id.
	SubmitterID string `json:"submitterId"`
}

// validateSubmission returns the first bound a submission breaks, or "".
// Spans must lie inside the runtime and be short enough that one submission
// cannot skip or mute a whole title (C-2).
func validateSubmission(req submitRequest, keyID string) string {
	span := req.EndMs - req.StartMs
	switch {
	case !store.ValidFingerprint(req.Fingerprint):
		return "fingerprint must be osh:<16 lowercase hex> or jf:<32 lowercase hex>"
	case req.DurationMs <= 0:
		return "durationMs must be greater than 0"
	case req.DurationMs > MaxDurationMs:
		return "durationMs must be at most 172800000 (48 hours)"
	case req.StartMs < 0:
		return "startMs must be >= 0"
	case req.EndMs <= req.StartMs:
		return "endMs must be greater than startMs"
	case req.EndMs > req.DurationMs:
		return "endMs must not exceed durationMs"
	case span > MaxSpanMs:
		return "segment span must be at most 600000 ms (10 minutes)"
	case span*100 > req.DurationMs*MaxSpanPercent:
		return "segment span must be at most 20% of durationMs"
	case !store.ValidCategory(req.Category):
		return "invalid category"
	case !store.ValidAction(req.Action):
		return "invalid action (mute|skip|mark)"
	case req.Severity < 0 || req.Severity > 3:
		return "severity must be 0-3"
	}
	return checkClaimedSubmitter(req.SubmitterID, keyID)
}

type voteRequest struct {
	Value int `json:"value"` // +1 or -1
	// SubmitterID is optional; if sent it must equal the signing key's id.
	SubmitterID string `json:"submitterId"`
}

func (a *API) postVote(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	c, ok := a.authorizeWrite(w, r, maxVoteBody)
	if !ok {
		return
	}
	var req voteRequest
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	if msg := checkClaimedSubmitter(req.SubmitterID, c.id); msg != "" {
		writeErr(w, http.StatusBadRequest, msg)
		return
	}
	if req.Value != 1 && req.Value != -1 {
		writeErr(w, http.StatusBadRequest, "value must be 1 or -1")
		return
	}
	if !store.ValidSegmentID(id) {
		writeErr(w, http.StatusNotFound, "segment not found")
		return
	}
	t, err := a.st.Vote(r.Context(), id, c.id, req.Value)
	if err != nil {
		a.writeStoreErr(w, "vote", err)
		return
	}
	writeJSON(w, http.StatusOK, t)
}

type statusRequest struct {
	Status string `json:"status"`
	Reason string `json:"reason"`
}

// postStatus changes one segment. Moderators only.
func (a *API) postStatus(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	c, ok := a.authorizeWrite(w, r, maxModerateBody)
	if !ok {
		return
	}
	if c.trust != store.TrustModerator {
		writeErr(w, http.StatusForbidden, "only moderator keys can change segment status")
		return
	}
	var req statusRequest
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	if !store.ValidStatus(req.Status) {
		writeErr(w, http.StatusBadRequest, "status must be pending, approved or hidden")
		return
	}
	if msg := checkReason(req.Reason); msg != "" {
		writeErr(w, http.StatusBadRequest, msg)
		return
	}
	if !store.ValidSegmentID(id) {
		writeErr(w, http.StatusNotFound, "segment not found")
		return
	}
	seg, err := a.st.SetStatus(r.Context(), id, c.id, req.Status, req.Reason, a.opts.HideQuorum)
	if err != nil {
		a.writeStoreErr(w, "set status", err)
		return
	}
	a.log.Info("moderation", "segment", id, "status", seg.Status, "moderator", c.id)
	writeJSON(w, http.StatusOK, seg)
}

type trustRequest struct {
	Trust  string `json:"trust"`
	Reason string `json:"reason"`
}

// postTrust lets a moderator mark another key verified (its votes count toward
// quorum), new, or banned. Moderator status itself comes only from
// CLEANYFIN_MODERATOR_KEYS.
func (a *API) postTrust(w http.ResponseWriter, r *http.Request) {
	target := r.PathValue("id")
	c, ok := a.authorizeWrite(w, r, maxModerateBody)
	if !ok {
		return
	}
	if c.trust != store.TrustModerator {
		writeErr(w, http.StatusForbidden, "only moderator keys can change trust")
		return
	}
	var req trustRequest
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	switch {
	case !signing.ValidKeyID(target):
		writeErr(w, http.StatusBadRequest, "submitter id must be ed25519:<32 lowercase hex>")
		return
	case req.Trust == store.TrustModerator:
		writeErr(w, http.StatusBadRequest, "moderator trust comes only from CLEANYFIN_MODERATOR_KEYS")
		return
	case req.Trust != store.TrustNew && req.Trust != store.TrustVerified && req.Trust != store.TrustBanned:
		writeErr(w, http.StatusBadRequest, "trust must be new, verified or banned")
		return
	}
	if msg := checkReason(req.Reason); msg != "" {
		writeErr(w, http.StatusBadRequest, msg)
		return
	}
	prev, err := a.st.SetTrust(r.Context(), c.id, target, req.Trust, req.Reason)
	if err != nil {
		a.writeStoreErr(w, "set trust", err)
		return
	}
	a.log.Info("moderation", "submitter", target, "trust", req.Trust, "moderator", c.id)
	writeJSON(w, http.StatusOK, map[string]string{"submitterId": target, "trust": req.Trust, "previous": prev})
}

// writeStoreErr maps store errors to HTTP responses.
func (a *API) writeStoreErr(w http.ResponseWriter, op string, err error) {
	var qe *store.QuorumError
	if errors.As(err, &qe) {
		writeJSON(w, http.StatusConflict, map[string]any{
			"error":             "an approved segment can only be taken down after enough verified voters downvote it",
			"quorum":            qe.Required,
			"verifiedDownvotes": qe.VerifiedDownvotes,
			"verifiedUpvotes":   qe.VerifiedUpvotes,
		})
		return
	}
	if status, code, message := submissionErrorDetail(err); status != 0 {
		writeErrCode(w, status, code, message)
		return
	}
	switch {
	case errors.Is(err, store.ErrNotFound):
		writeErr(w, http.StatusNotFound, "segment not found")
	case errors.Is(err, store.ErrModeratorManaged):
		writeErr(w, http.StatusConflict, "moderator trust is managed by CLEANYFIN_MODERATOR_KEYS")
	default:
		a.log.Error(op, "err", err)
		writeErr(w, http.StatusInternalServerError, op+" failed")
	}
}
