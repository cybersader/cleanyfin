package main

import (
	"context"
	"flag"
	"fmt"
	"io"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/mirror"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

func syncMirror(args []string, stdout, stderr io.Writer, getenv func(string) string) int {
	fs := flag.NewFlagSet("sync-mirror", flag.ContinueOnError)
	fs.SetOutput(stderr)
	defaultSource := getenv("CLEANYFIN_HUB")
	source := fs.String("source", defaultSource, "upstream hub base URL (required, e.g. https://hub.example.com)")
	dbPath := fs.String("db", "", "local mirror SQLite database path (required)")
	pageLimit := fs.Int("limit", mirror.DefaultPageLimit, "segments per dump page (1-1000)")
	maxPages := fs.Int("max-pages", mirror.DefaultMaxPages, "maximum dump pages before aborting")
	timeout := fs.Duration("timeout", mirror.DefaultTimeout, "per-request HTTP timeout")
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
	baseURL, _, err := mirror.ParseSourceURL(*source)
	if err != nil {
		fmt.Fprintf(stderr, "sync-mirror: -source %v\n", err)
		return 2
	}

	st, err := store.Open(*dbPath)
	if err != nil {
		fmt.Fprintln(stderr, "sync-mirror: open db:", err)
		return 1
	}
	defer st.Close()

	res, err := mirror.Sync(context.Background(), st, mirror.Options{
		SourceURL:  baseURL,
		PageLimit:  *pageLimit,
		MaxPages:   *maxPages,
		Timeout:    *timeout,
		Force:      *force,
		AllowEmpty: *allowEmpty,
	})
	if err != nil {
		fmt.Fprintln(stderr, "sync-mirror:", err)
		return 1
	}
	fmt.Fprintf(stdout, "synced %d segments, %d calibrations, %d curators (%d endorsements) from %s into %s (%d pages)\n",
		res.Segments, res.Calibrations, res.Curators, res.Endorsements, res.SourceURL, *dbPath, res.Pages)
	return 0
}
