package main

import (
	"context"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"strings"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

const (
	maxMirrorPageBytes = 16 << 20
	maxMirrorSegments  = 2_000_000
)

type dumpPage struct {
	Count      *int             `json:"count"`
	Limit      *int             `json:"limit"`
	Segments   *[]store.Segment `json:"segments"`
	NextCursor string           `json:"nextCursor"`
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

func syncMirror(args []string, stdout, stderr io.Writer, getenv func(string) string) int {
	fs := flag.NewFlagSet("sync-mirror", flag.ContinueOnError)
	fs.SetOutput(stderr)
	defaultSource := getenv("CLEANYFIN_HUB")
	source := fs.String("source", defaultSource, "upstream hub base URL (required, e.g. https://hub.example.com)")
	dbPath := fs.String("db", "", "local mirror SQLite database path (required)")
	pageLimit := fs.Int("limit", store.MaxDumpPageSize, "segments per dump page (1-1000)")
	maxPages := fs.Int("max-pages", 5000, "maximum dump pages before aborting")
	timeout := fs.Duration("timeout", 30*time.Second, "per-request HTTP timeout")
	force := fs.Bool("force", false, "allow overwriting an existing non-mirror hub database")
	allowEmpty := fs.Bool("allow-empty", false, "allow replacing a non-empty mirror with 0 segments")
	if err := fs.Parse(args); err != nil {
		return 2
	}
	if strings.TrimSpace(*source) == "" || strings.TrimSpace(*dbPath) == "" || fs.NArg() != 0 {
		fmt.Fprintln(stderr, "sync-mirror: -source URL and -db FILE are required")
		return 2
	}
	if *pageLimit < 1 || *pageLimit > store.MaxDumpPageSize {
		fmt.Fprintf(stderr, "sync-mirror: -limit must be between 1 and %d\n", store.MaxDumpPageSize)
		return 2
	}
	if *maxPages < 1 {
		fmt.Fprintln(stderr, "sync-mirror: -max-pages must be positive")
		return 2
	}

	baseURL := strings.TrimRight(strings.TrimSpace(*source), "/")
	parsedBase, err := url.Parse(baseURL)
	if err != nil || (parsedBase.Scheme != "http" && parsedBase.Scheme != "https") || parsedBase.Host == "" {
		fmt.Fprintf(stderr, "sync-mirror: -source %q must be an http(s) URL\n", *source)
		return 2
	}

	client := newMirrorHTTPClient(*timeout, parsedBase)
	all, pages, err := fetchAllDumpPages(context.Background(), client, baseURL, *pageLimit, *maxPages)
	if err != nil {
		fmt.Fprintln(stderr, "sync-mirror:", err)
		return 1
	}
	cals, err := fetchAllCalibrationDumpPages(context.Background(), client, baseURL, *pageLimit, *maxPages)
	if err != nil {
		fmt.Fprintln(stderr, "sync-mirror: calibrations:", err)
		return 1
	}
	curators, err := fetchAllCuratorProfileDumpPages(context.Background(), client, baseURL, *pageLimit, *maxPages)
	if err != nil {
		fmt.Fprintln(stderr, "sync-mirror: curators:", err)
		return 1
	}
	endorsements, err := fetchAllCuratorEndorsementDumpPages(context.Background(), client, baseURL, *pageLimit, *maxPages)
	if err != nil {
		fmt.Fprintln(stderr, "sync-mirror: curator endorsements:", err)
		return 1
	}

	st, err := store.Open(*dbPath)
	if err != nil {
		fmt.Fprintln(stderr, "sync-mirror: open db:", err)
		return 1
	}
	defer st.Close()

	opts := store.MirrorReplaceOptions{Force: *force, AllowEmpty: *allowEmpty}
	if err := st.ReplaceMirrorFull(context.Background(), baseURL, all, cals, curators, endorsements, opts); err != nil {
		fmt.Fprintln(stderr, "sync-mirror: commit:", err)
		return 1
	}
	fmt.Fprintf(stdout, "synced %d segments, %d calibrations, %d curators (%d endorsements) from %s into %s (%d pages)\n",
		len(all), len(cals), len(curators), len(endorsements), baseURL, *dbPath, pages)
	return 0
}

func newMirrorHTTPClient(timeout time.Duration, origin *url.URL) *http.Client {
	return &http.Client{
		Timeout: timeout,
		CheckRedirect: func(req *http.Request, via []*http.Request) error {
			if len(via) >= 10 {
				return fmt.Errorf("too many redirects")
			}
			if origin.Scheme == "https" && req.URL.Scheme != "https" {
				return fmt.Errorf("refusing redirect downgrade from https to %s", req.URL.Scheme)
			}
			if !strings.EqualFold(req.URL.Host, origin.Host) {
				return fmt.Errorf("refusing cross-host redirect to %s", req.URL.Host)
			}
			return nil
		},
	}
}

func fetchAllDumpPages(ctx context.Context, client *http.Client, baseURL string, limit, maxPages int) ([]store.Segment, int, error) {
	var all []store.Segment
	seenCursors := map[string]bool{}
	seenIDs := map[string]bool{}
	cursor := ""
	pages := 0

	for {
		pages++
		if pages > maxPages {
			return nil, pages - 1, fmt.Errorf("exceeded max-pages (%d)", maxPages)
		}
		q := url.Values{}
		q.Set("limit", fmt.Sprintf("%d", limit))
		if cursor != "" {
			q.Set("cursor", cursor)
		}
		req, err := http.NewRequestWithContext(ctx, http.MethodGet, baseURL+"/api/v1/dump?"+q.Encode(), nil)
		if err != nil {
			return nil, pages, err
		}
		resp, err := client.Do(req)
		if err != nil {
			return nil, pages, fmt.Errorf("page %d: %w", pages, err)
		}
		body, readErr := io.ReadAll(io.LimitReader(resp.Body, maxMirrorPageBytes+1))
		resp.Body.Close()
		if readErr != nil {
			return nil, pages, fmt.Errorf("page %d read: %w", pages, readErr)
		}
		if len(body) > maxMirrorPageBytes {
			return nil, pages, fmt.Errorf("page %d exceeded %d byte limit", pages, maxMirrorPageBytes)
		}
		if resp.StatusCode != http.StatusOK {
			return nil, pages, fmt.Errorf("page %d: upstream returned HTTP %d", pages, resp.StatusCode)
		}

		var page dumpPage
		if err := json.Unmarshal(body, &page); err != nil {
			return nil, pages, fmt.Errorf("page %d decode: %w", pages, err)
		}
		if page.Count == nil || page.Limit == nil || page.Segments == nil {
			return nil, pages, fmt.Errorf("page %d: response is not a cleanyfin dump page (missing count/limit/segments)", pages)
		}
		segs := *page.Segments
		if *page.Count != len(segs) || *page.Count < 0 || *page.Limit < 1 || *page.Count > *page.Limit || len(segs) > limit {
			return nil, pages, fmt.Errorf("page %d: inconsistent page bounds (count=%d len=%d limit=%d requested=%d)",
				pages, *page.Count, len(segs), *page.Limit, limit)
		}
		if len(all)+len(segs) > maxMirrorSegments {
			return nil, pages, fmt.Errorf("page %d: exceeded maximum mirror segment count (%d)", pages, maxMirrorSegments)
		}
		for _, seg := range segs {
			if seenIDs[seg.ID] {
				return nil, pages, fmt.Errorf("page %d: duplicate segment id %q", pages, seg.ID)
			}
			seenIDs[seg.ID] = true
			all = append(all, seg)
		}
		if page.NextCursor == "" {
			return all, pages, nil
		}
		if page.NextCursor == cursor || seenCursors[page.NextCursor] {
			return nil, pages, fmt.Errorf("page %d: upstream cursor looped at %q", pages, page.NextCursor)
		}
		seenCursors[page.NextCursor] = true
		cursor = page.NextCursor
	}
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
		body, readErr := io.ReadAll(io.LimitReader(resp.Body, maxMirrorPageBytes+1))
		resp.Body.Close()
		if readErr != nil {
			return nil, fmt.Errorf("page %d read: %w", pages, readErr)
		}
		if len(body) > maxMirrorPageBytes {
			return nil, fmt.Errorf("page %d exceeded %d byte limit", pages, maxMirrorPageBytes)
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
		if len(all)+len(cals) > maxMirrorSegments {
			return nil, fmt.Errorf("page %d: exceeded maximum mirror calibration count (%d)", pages, maxMirrorSegments)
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
		body, readErr := io.ReadAll(io.LimitReader(resp.Body, maxMirrorPageBytes+1))
		resp.Body.Close()
		if readErr != nil {
			return nil, fmt.Errorf("page %d read: %w", pages, readErr)
		}
		if len(body) > maxMirrorPageBytes {
			return nil, fmt.Errorf("page %d exceeded %d byte limit", pages, maxMirrorPageBytes)
		}
		// Older upstream hubs that predate R09 curators return 404 on page 1; Guard 2
		// still prevents wiping an already-populated curator mirror without -allow-empty.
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
		if len(all)+len(rows) > maxMirrorSegments {
			return nil, fmt.Errorf("page %d: exceeded maximum mirror curator count (%d)", pages, maxMirrorSegments)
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
		body, readErr := io.ReadAll(io.LimitReader(resp.Body, maxMirrorPageBytes+1))
		resp.Body.Close()
		if readErr != nil {
			return nil, fmt.Errorf("page %d read: %w", pages, readErr)
		}
		if len(body) > maxMirrorPageBytes {
			return nil, fmt.Errorf("page %d exceeded %d byte limit", pages, maxMirrorPageBytes)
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
		if len(all)+len(rows) > maxMirrorSegments {
			return nil, fmt.Errorf("page %d: exceeded maximum mirror endorsement count (%d)", pages, maxMirrorSegments)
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
