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

const maxMirrorPageBytes = 16 << 20

type dumpPage struct {
	Segments   []store.Segment `json:"segments"`
	NextCursor string          `json:"nextCursor"`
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

	client := &http.Client{Timeout: *timeout}
	all, pages, err := fetchAllDumpPages(context.Background(), client, baseURL, *pageLimit, *maxPages)
	if err != nil {
		fmt.Fprintln(stderr, "sync-mirror:", err)
		return 1
	}

	st, err := store.Open(*dbPath)
	if err != nil {
		fmt.Fprintln(stderr, "sync-mirror: open db:", err)
		return 1
	}
	defer st.Close()

	if err := st.ReplaceMirrorSegments(context.Background(), baseURL, all); err != nil {
		fmt.Fprintln(stderr, "sync-mirror: commit:", err)
		return 1
	}
	fmt.Fprintf(stdout, "synced %d segments from %s into %s (%d pages)\n", len(all), baseURL, *dbPath, pages)
	return 0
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
		for _, seg := range page.Segments {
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
