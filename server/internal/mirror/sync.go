// Package mirror implements HTTP snapshot synchronization from an upstream
// cleanyfin hub into a local read-only SQLite mirror store.
//
// It is shared by `hubctl sync-mirror` (one-shot CLI sync) and `cleanyfin-api`
// (built-in periodic background sync when CLEANYFIN_READ_ONLY=true and
// CLEANYFIN_MIRROR_SOURCE are set).
package mirror

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"strings"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

const (
	// DefaultPageLimit is the default dump page size per upstream HTTP request.
	DefaultPageLimit = store.MaxDumpPageSize
	// DefaultMaxPages bounds pagination per dump endpoint before aborting.
	DefaultMaxPages = 5000
	// DefaultTimeout is the default per-request HTTP timeout.
	DefaultTimeout = 30 * time.Second
	// MaxPageBytes caps any single upstream dump page response body.
	MaxPageBytes = 16 << 20
	// MaxItems caps total items collected from any single dump endpoint.
	MaxItems = 2_000_000
)

// Options configures a single mirror synchronization run.
type Options struct {
	SourceURL  string
	PageLimit  int
	MaxPages   int
	Timeout    time.Duration
	Force      bool
	AllowEmpty bool
	// HTTPClient optionally overrides the default redirect-hardened client (tests).
	HTTPClient *http.Client
}

// Result summarizes a completed atomic mirror sync.
type Result struct {
	SourceURL      string
	Segments       int
	Calibrations   int
	CalibrationsV2 int
	ReleaseTitles  int
	Curators       int
	Endorsements   int
	Pages          int
}

type dumpPage struct {
	TakedownsApplied bool             `json:"takedownsApplied"`
	EmptyConfirmed   bool             `json:"emptyConfirmed"`
	Count            *int             `json:"count"`
	Limit            *int             `json:"limit"`
	Segments         *[]store.Segment `json:"segments"`
	NextCursor       string           `json:"nextCursor"`
}

type calibrationDumpPage struct {
	Count        *int                 `json:"count"`
	Limit        *int                 `json:"limit"`
	Calibrations *[]store.Calibration `json:"calibrations"`
	NextCursor   string               `json:"nextCursor"`
}

type curatorProfileDumpPage struct {
	Count      *int                    `json:"count"`
	Limit      *int                    `json:"limit"`
	Curators   *[]store.CuratorProfile `json:"curators"`
	NextCursor string                  `json:"nextCursor"`
}

type curatorEndorsementDumpPage struct {
	Count        *int                        `json:"count"`
	Limit        *int                        `json:"limit"`
	Endorsements *[]store.CuratorEndorsement `json:"endorsements"`
	NextCursor   string                      `json:"nextCursor"`
}

// ParseSourceURL validates and normalizes an upstream hub base URL.
// Only http and https schemes with a non-empty host and without embedded
// credentials, query parameters, or fragments are accepted.
func ParseSourceURL(raw string) (string, *url.URL, error) {
	trimmed := strings.TrimRight(strings.TrimSpace(raw), "/")
	if trimmed == "" {
		return "", nil, errors.New("source URL is required")
	}
	parsed, err := url.Parse(trimmed)
	if err != nil || (parsed.Scheme != "http" && parsed.Scheme != "https") || parsed.Host == "" {
		return "", nil, fmt.Errorf("%q must be an http(s) URL", raw)
	}
	if parsed.User != nil || parsed.RawQuery != "" || parsed.Fragment != "" {
		return "", nil, fmt.Errorf("%q must not contain credentials, query parameters, or fragments", raw)
	}
	return trimmed, parsed, nil
}

// NewHTTPClient returns an HTTP client configured for mirror dumps that blocks
// excessive redirects, https->http downgrades, and cross-host redirects.
func NewHTTPClient(timeout time.Duration, origin *url.URL) *http.Client {
	if timeout <= 0 {
		timeout = DefaultTimeout
	}
	return &http.Client{
		Timeout: timeout,
		CheckRedirect: func(req *http.Request, via []*http.Request) error {
			if len(via) >= 10 {
				return fmt.Errorf("too many redirects")
			}
			if origin != nil {
				if origin.Scheme == "https" && req.URL.Scheme != "https" {
					return fmt.Errorf("refusing redirect downgrade from https to %s", req.URL.Scheme)
				}
				if !strings.EqualFold(req.URL.Host, origin.Host) {
					return fmt.Errorf("refusing cross-host redirect to %s", req.URL.Host)
				}
			}
			return nil
		},
	}
}

// Sync fetches all published data from opts.SourceURL and commits it atomically.
func Sync(ctx context.Context, st *store.Store, opts Options) (Result, error) {
	if st == nil {
		return Result{}, errors.New("mirror: store is required")
	}
	baseURL, parsedBase, err := ParseSourceURL(opts.SourceURL)
	if err != nil {
		return Result{}, fmt.Errorf("source URL: %w", err)
	}
	limit := opts.PageLimit
	if limit == 0 {
		limit = DefaultPageLimit
	}
	if limit < 1 || limit > store.MaxDumpPageSize {
		return Result{}, fmt.Errorf("page limit %d must be between 1 and %d", limit, store.MaxDumpPageSize)
	}
	maxPages := opts.MaxPages
	if maxPages == 0 {
		maxPages = DefaultMaxPages
	}
	if maxPages < 1 {
		return Result{}, fmt.Errorf("max-pages %d must be positive", maxPages)
	}
	timeout := opts.Timeout
	if timeout <= 0 {
		timeout = DefaultTimeout
	}

	client := opts.HTTPClient
	if client == nil {
		client = NewHTTPClient(timeout, parsedBase)
	}

	all, pages, removed, err := fetchAllDumpPages(ctx, client, baseURL, limit, maxPages)
	if err != nil {
		return Result{}, err
	}
	cals, err := fetchAllCalibrationDumpPages(ctx, client, baseURL, limit, maxPages)
	if err != nil {
		return Result{}, fmt.Errorf("calibrations: %w", err)
	}
	curators, err := fetchAllCuratorProfileDumpPages(ctx, client, baseURL, limit, maxPages)
	if err != nil {
		return Result{}, fmt.Errorf("curators: %w", err)
	}
	endorsements, err := fetchAllCuratorEndorsementDumpPages(ctx, client, baseURL, limit, maxPages)
	if err != nil {
		return Result{}, fmt.Errorf("curator endorsements: %w", err)
	}

	titles, titlesEmpty, preserveTitles, err := fetchReleaseTitles(ctx, client, baseURL, limit, maxPages)
	if err != nil {
		return Result{}, fmt.Errorf("release titles: %w", err)
	}
	v2, v2Empty, preserveV2, err := fetchCalibrationsV2(ctx, client, baseURL, limit, maxPages)
	if err != nil {
		return Result{}, fmt.Errorf("v2 calibrations: %w", err)
	}
	data := store.MirrorData{
		CalibrationsV2: v2,
		Segments:       all, Calibrations: cals, Curators: curators, Endorsements: endorsements, ReleaseTitles: titles,
	}
	replaceOpts := store.MirrorReplaceOptions{
		Force: opts.Force, AllowEmpty: opts.AllowEmpty, TakedownsApplied: removed, EmptyConfirmed: removed,
		TitlesEmptyConfirmed: titlesEmpty, PreserveTitles: preserveTitles,
		CalibrationsV2EmptyConfirmed: v2Empty, PreserveCalibrationsV2: preserveV2,
	}
	if err := st.ReplaceMirrorData(ctx, baseURL, data, replaceOpts); err != nil {
		return Result{}, fmt.Errorf("commit: %w", err)
	}

	return Result{
		SourceURL:      baseURL,
		Segments:       len(all),
		Calibrations:   len(cals),
		CalibrationsV2: len(v2),
		ReleaseTitles:  len(titles),
		Curators:       len(curators),
		Endorsements:   len(endorsements),
		Pages:          pages,
	}, nil
}

func fetchAllDumpPages(ctx context.Context, client *http.Client, baseURL string, limit, maxPages int) ([]store.Segment, int, bool, error) {
	var all []store.Segment
	seenCursors := map[string]bool{}
	seenIDs := map[string]bool{}
	cursor := ""
	pages := 0

	for {
		pages++
		if pages > maxPages {
			return nil, pages - 1, false, fmt.Errorf("exceeded max-pages (%d)", maxPages)
		}
		q := url.Values{}
		q.Set("publishedOnly", "true")
		q.Set("limit", fmt.Sprintf("%d", limit))
		if cursor != "" {
			q.Set("cursor", cursor)
		}
		req, err := http.NewRequestWithContext(ctx, http.MethodGet, baseURL+"/api/v1/dump?"+q.Encode(), nil)
		if err != nil {
			return nil, pages, false, err
		}
		resp, err := client.Do(req)
		if err != nil {
			return nil, pages, false, fmt.Errorf("page %d: %w", pages, err)
		}
		body, readErr := io.ReadAll(io.LimitReader(resp.Body, MaxPageBytes+1))
		resp.Body.Close()
		if readErr != nil {
			return nil, pages, false, fmt.Errorf("page %d read: %w", pages, readErr)
		}
		if len(body) > MaxPageBytes {
			return nil, pages, false, fmt.Errorf("page %d exceeded %d byte limit", pages, MaxPageBytes)
		}
		if resp.StatusCode != http.StatusOK {
			return nil, pages, false, fmt.Errorf("page %d: upstream returned HTTP %d", pages, resp.StatusCode)
		}

		var page dumpPage
		if err := json.Unmarshal(body, &page); err != nil {
			return nil, pages, false, fmt.Errorf("page %d decode: %w", pages, err)
		}
		if page.Count == nil || page.Limit == nil || page.Segments == nil {
			return nil, pages, false, fmt.Errorf("page %d: response is not a cleanyfin dump page (missing count/limit/segments)", pages)
		}
		segs := *page.Segments
		if *page.Count != len(segs) || *page.Count < 0 || *page.Limit < 1 || *page.Count > *page.Limit || len(segs) > limit {
			return nil, pages, false, fmt.Errorf("page %d: inconsistent page bounds (count=%d len=%d limit=%d requested=%d)",
				pages, *page.Count, len(segs), *page.Limit, limit)
		}
		if len(all)+len(segs) > MaxItems {
			return nil, pages, false, fmt.Errorf("page %d: exceeded maximum mirror segment count (%d)", pages, MaxItems)
		}
		for _, seg := range segs {
			if seenIDs[seg.ID] {
				return nil, pages, false, fmt.Errorf("page %d: duplicate segment id %q", pages, seg.ID)
			}
			seenIDs[seg.ID] = true
			all = append(all, seg)
		}
		if page.NextCursor == "" {
			return all, pages, pages == 1 && len(all) == 0 && (page.EmptyConfirmed || page.TakedownsApplied), nil
		}
		if page.NextCursor == cursor || seenCursors[page.NextCursor] {
			return nil, pages, false, fmt.Errorf("page %d: upstream cursor looped at %q", pages, page.NextCursor)
		}
		seenCursors[page.NextCursor] = true
		cursor = page.NextCursor
	}
}

type publishedDumpPage struct {
	Count          *int   `json:"count"`
	Limit          int    `json:"limit"`
	NextCursor     string `json:"nextCursor"`
	EmptyConfirmed bool   `json:"emptyConfirmed"`
}

func fetchReleaseTitles(ctx context.Context, client *http.Client, baseURL string, limit, maxPages int) ([]store.ReleaseTitle, bool, bool, error) {
	decode := func(body []byte) (publishedDumpPage, []store.ReleaseTitle, error) {
		var page struct {
			publishedDumpPage
			Rows []store.ReleaseTitle `json:"releaseTitles"`
		}
		err := json.Unmarshal(body, &page)
		return page.publishedDumpPage, page.Rows, err
	}
	return fetchPublishedDump(ctx, client, baseURL+"/api/v1/releases/title/dump", limit, maxPages, decode,
		func(row store.ReleaseTitle) string { return row.ID })
}

func fetchCalibrationsV2(ctx context.Context, client *http.Client, baseURL string, limit, maxPages int) ([]store.CalibrationV2, bool, bool, error) {
	decode := func(body []byte) (publishedDumpPage, []store.CalibrationV2, error) {
		var page struct {
			publishedDumpPage
			Rows []store.CalibrationV2 `json:"calibrations"`
		}
		err := json.Unmarshal(body, &page)
		return page.publishedDumpPage, page.Rows, err
	}
	return fetchPublishedDump(ctx, client, baseURL+"/api/v1/calibrations/v2/dump", limit, maxPages, decode,
		func(row store.CalibrationV2) string { return row.ID })
}

// Optional published dumps share pagination and rollback rules. Only a 404 on
// page one preserves local rows. A missing later page invalidates the snapshot.
func fetchPublishedDump[T any](ctx context.Context, client *http.Client, endpoint string, limit, maxPages int,
	decode func([]byte) (publishedDumpPage, []T, error), rowID func(T) string,
) (all []T, emptyConfirmed, preserve bool, err error) {
	cursor := ""
	for n := 1; n <= maxPages; n++ {
		q := url.Values{"publishedOnly": {"true"}, "limit": {fmt.Sprint(limit)}}
		if cursor != "" {
			q.Set("cursor", cursor)
		}
		req, err := http.NewRequestWithContext(ctx, http.MethodGet, endpoint+"?"+q.Encode(), nil)
		if err != nil {
			return nil, false, false, err
		}
		resp, err := client.Do(req)
		if err != nil {
			return nil, false, false, fmt.Errorf("page %d: %w", n, err)
		}
		body, err := io.ReadAll(io.LimitReader(resp.Body, MaxPageBytes+1))
		resp.Body.Close()
		if err != nil {
			return nil, false, false, fmt.Errorf("page %d read: %w", n, err)
		}
		if len(body) > MaxPageBytes {
			return nil, false, false, fmt.Errorf("page %d exceeded %d byte limit", n, MaxPageBytes)
		}
		// An older or rolled-back hub can omit this endpoint; preserve existing local rows so segment sync never freezes.
		if n == 1 && resp.StatusCode == http.StatusNotFound {
			return nil, false, true, nil
		}
		if resp.StatusCode != http.StatusOK {
			return nil, false, false, fmt.Errorf("page %d: upstream returned HTTP %d", n, resp.StatusCode)
		}
		page, rows, err := decode(body)
		if err != nil {
			return nil, false, false, fmt.Errorf("page %d decode: %w", n, err)
		}
		if page.Count == nil || rows == nil || *page.Count != len(rows) || page.Limit < 1 || *page.Count > min(limit, page.Limit) {
			return nil, false, false, fmt.Errorf("page %d: invalid published dump page", n)
		}
		if len(all)+len(rows) > MaxItems {
			return nil, false, false, fmt.Errorf("page %d: exceeded maximum mirror row count (%d)", n, MaxItems)
		}
		for _, row := range rows {
			id := rowID(row)
			if id <= cursor {
				return nil, false, false, fmt.Errorf("page %d: row ids must increase", n)
			}
			cursor = id
			all = append(all, row)
		}
		if page.NextCursor == "" {
			return all, n == 1 && len(all) == 0 && page.EmptyConfirmed, false, nil
		}
		if len(rows) == 0 || page.NextCursor != cursor || !store.ValidSegmentID(cursor) {
			return nil, false, false, fmt.Errorf("page %d: invalid published dump cursor", n)
		}
	}
	return nil, false, false, fmt.Errorf("exceeded max-pages (%d)", maxPages)
}

func fetchAllCalibrationDumpPages(ctx context.Context, client *http.Client, baseURL string, limit, maxPages int) ([]store.Calibration, error) {
	var all []store.Calibration
	seenCursors := map[string]bool{}
	seenIDs := map[string]bool{}
	cursor := ""
	pages := 0

	for {
		pages++
		if pages > maxPages {
			return nil, fmt.Errorf("exceeded max-pages (%d)", maxPages)
		}
		q := url.Values{}
		q.Set("limit", fmt.Sprintf("%d", limit))
		if cursor != "" {
			q.Set("cursor", cursor)
		}
		req, err := http.NewRequestWithContext(ctx, http.MethodGet, baseURL+"/api/v1/calibrations/dump?"+q.Encode(), nil)
		if err != nil {
			return nil, err
		}
		resp, err := client.Do(req)
		if err != nil {
			return nil, fmt.Errorf("page %d: %w", pages, err)
		}
		body, readErr := io.ReadAll(io.LimitReader(resp.Body, MaxPageBytes+1))
		resp.Body.Close()
		if readErr != nil {
			return nil, fmt.Errorf("page %d read: %w", pages, readErr)
		}
		if len(body) > MaxPageBytes {
			return nil, fmt.Errorf("page %d exceeded %d byte limit", pages, MaxPageBytes)
		}
		// Older upstream hubs that predate R04 calibrations return 404 on page 1; treat as 0 calibrations.
		if pages == 1 && resp.StatusCode == http.StatusNotFound {
			return nil, nil
		}
		if resp.StatusCode != http.StatusOK {
			return nil, fmt.Errorf("page %d: upstream returned HTTP %d", pages, resp.StatusCode)
		}

		var page calibrationDumpPage
		if err := json.Unmarshal(body, &page); err != nil {
			return nil, fmt.Errorf("page %d decode: %w", pages, err)
		}
		if page.Count == nil || page.Limit == nil || page.Calibrations == nil {
			return nil, fmt.Errorf("page %d: response is not a cleanyfin calibration dump page", pages)
		}
		cals := *page.Calibrations
		if *page.Count != len(cals) || *page.Count < 0 || *page.Limit < 1 || *page.Count > *page.Limit || len(cals) > limit {
			return nil, fmt.Errorf("page %d: inconsistent calibration page bounds", pages)
		}
		if len(all)+len(cals) > MaxItems {
			return nil, fmt.Errorf("page %d: exceeded maximum mirror calibration count (%d)", pages, MaxItems)
		}
		for _, cal := range cals {
			if seenIDs[cal.ID] {
				return nil, fmt.Errorf("page %d: duplicate calibration id %q", pages, cal.ID)
			}
			seenIDs[cal.ID] = true
			all = append(all, cal)
		}
		if page.NextCursor == "" {
			return all, nil
		}
		if page.NextCursor == cursor || seenCursors[page.NextCursor] {
			return nil, fmt.Errorf("page %d: upstream cursor looped at %q", pages, page.NextCursor)
		}
		seenCursors[page.NextCursor] = true
		cursor = page.NextCursor
	}
}

func fetchAllCuratorProfileDumpPages(ctx context.Context, client *http.Client, baseURL string, limit, maxPages int) ([]store.CuratorProfile, error) {
	var all []store.CuratorProfile
	seenCursors := map[string]bool{}
	seenIDs := map[string]bool{}
	cursor := ""
	pages := 0

	for {
		pages++
		if pages > maxPages {
			return nil, fmt.Errorf("exceeded max-pages (%d)", maxPages)
		}
		q := url.Values{}
		q.Set("limit", fmt.Sprintf("%d", limit))
		if cursor != "" {
			q.Set("cursor", cursor)
		}
		req, err := http.NewRequestWithContext(ctx, http.MethodGet, baseURL+"/api/v1/curators/dump?"+q.Encode(), nil)
		if err != nil {
			return nil, err
		}
		resp, err := client.Do(req)
		if err != nil {
			return nil, fmt.Errorf("page %d: %w", pages, err)
		}
		body, readErr := io.ReadAll(io.LimitReader(resp.Body, MaxPageBytes+1))
		resp.Body.Close()
		if readErr != nil {
			return nil, fmt.Errorf("page %d read: %w", pages, readErr)
		}
		if len(body) > MaxPageBytes {
			return nil, fmt.Errorf("page %d exceeded %d byte limit", pages, MaxPageBytes)
		}
		// Older upstream hubs that predate R09 curators return 404 on page 1; Guard 2
		// still prevents wiping an already-populated curator mirror without AllowEmpty.
		if pages == 1 && resp.StatusCode == http.StatusNotFound {
			return nil, nil
		}
		if resp.StatusCode != http.StatusOK {
			return nil, fmt.Errorf("page %d: upstream returned HTTP %d", pages, resp.StatusCode)
		}

		var page curatorProfileDumpPage
		if err := json.Unmarshal(body, &page); err != nil {
			return nil, fmt.Errorf("page %d decode: %w", pages, err)
		}
		if page.Count == nil || page.Limit == nil || page.Curators == nil {
			return nil, fmt.Errorf("page %d: response is not a cleanyfin curator dump page", pages)
		}
		rows := *page.Curators
		if *page.Count != len(rows) || *page.Count < 0 || *page.Limit < 1 || *page.Count > *page.Limit || len(rows) > limit {
			return nil, fmt.Errorf("page %d: inconsistent curator page bounds", pages)
		}
		if len(all)+len(rows) > MaxItems {
			return nil, fmt.Errorf("page %d: exceeded maximum mirror curator count (%d)", pages, MaxItems)
		}
		for _, p := range rows {
			if seenIDs[p.CuratorID] {
				return nil, fmt.Errorf("page %d: duplicate curator id %q", pages, p.CuratorID)
			}
			seenIDs[p.CuratorID] = true
			all = append(all, p)
		}
		if page.NextCursor == "" {
			return all, nil
		}
		if page.NextCursor == cursor || seenCursors[page.NextCursor] {
			return nil, fmt.Errorf("page %d: upstream cursor looped at %q", pages, page.NextCursor)
		}
		seenCursors[page.NextCursor] = true
		cursor = page.NextCursor
	}
}

func fetchAllCuratorEndorsementDumpPages(ctx context.Context, client *http.Client, baseURL string, limit, maxPages int) ([]store.CuratorEndorsement, error) {
	var all []store.CuratorEndorsement
	seenCursors := map[string]bool{}
	seenEndorse := map[string]bool{}
	cursor := ""
	pages := 0

	for {
		pages++
		if pages > maxPages {
			return nil, fmt.Errorf("exceeded max-pages (%d)", maxPages)
		}
		q := url.Values{}
		q.Set("limit", fmt.Sprintf("%d", limit))
		if cursor != "" {
			q.Set("cursor", cursor)
		}
		req, err := http.NewRequestWithContext(ctx, http.MethodGet, baseURL+"/api/v1/curators/endorsements/dump?"+q.Encode(), nil)
		if err != nil {
			return nil, err
		}
		resp, err := client.Do(req)
		if err != nil {
			return nil, fmt.Errorf("page %d: %w", pages, err)
		}
		body, readErr := io.ReadAll(io.LimitReader(resp.Body, MaxPageBytes+1))
		resp.Body.Close()
		if readErr != nil {
			return nil, fmt.Errorf("page %d read: %w", pages, readErr)
		}
		if len(body) > MaxPageBytes {
			return nil, fmt.Errorf("page %d exceeded %d byte limit", pages, MaxPageBytes)
		}
		if pages == 1 && resp.StatusCode == http.StatusNotFound {
			return nil, nil
		}
		if resp.StatusCode != http.StatusOK {
			return nil, fmt.Errorf("page %d: upstream returned HTTP %d", pages, resp.StatusCode)
		}

		var page curatorEndorsementDumpPage
		if err := json.Unmarshal(body, &page); err != nil {
			return nil, fmt.Errorf("page %d decode: %w", pages, err)
		}
		if page.Count == nil || page.Limit == nil || page.Endorsements == nil {
			return nil, fmt.Errorf("page %d: response is not a cleanyfin curator endorsement dump page", pages)
		}
		rows := *page.Endorsements
		if *page.Count != len(rows) || *page.Count < 0 || *page.Limit < 1 || *page.Count > *page.Limit || len(rows) > limit {
			return nil, fmt.Errorf("page %d: inconsistent curator endorsement page bounds", pages)
		}
		if len(all)+len(rows) > MaxItems {
			return nil, fmt.Errorf("page %d: exceeded maximum mirror endorsement count (%d)", pages, MaxItems)
		}
		for _, e := range rows {
			k := e.CuratorID + "|" + e.SegmentID
			if seenEndorse[k] {
				return nil, fmt.Errorf("page %d: duplicate endorsement (%q, %q)", pages, e.CuratorID, e.SegmentID)
			}
			seenEndorse[k] = true
			all = append(all, e)
		}
		if page.NextCursor == "" {
			return all, nil
		}
		if page.NextCursor == cursor || seenCursors[page.NextCursor] {
			return nil, fmt.Errorf("page %d: upstream cursor looped at %q", pages, page.NextCursor)
		}
		seenCursors[page.NextCursor] = true
		cursor = page.NextCursor
	}
}
