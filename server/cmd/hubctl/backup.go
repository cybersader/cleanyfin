package main

import (
	"database/sql"
	"flag"
	"fmt"
	"io"
	"net/url"
	"os"
	"path/filepath"

	_ "modernc.org/sqlite"
)

func backup(args []string, stdout, stderr io.Writer) int {
	fs := flag.NewFlagSet("backup", flag.ContinueOnError)
	fs.SetOutput(stderr)
	src := fs.String("db", "", "running Hub SQLite database")
	out := fs.String("out", "", "new snapshot file")
	if err := fs.Parse(args); err != nil {
		return 2
	}
	if *src == "" || *out == "" || fs.NArg() != 0 {
		fmt.Fprintln(stderr, "usage: hubctl backup -db FILE -out FILE")
		return 2
	}
	if err := snapshot(*src, *out); err != nil {
		fmt.Fprintln(stderr, "backup:", err)
		return 1
	}
	fmt.Fprintln(stdout, "Verified SQLite backup:", *out)
	return 0
}

func readDatabase(path string) (*sql.DB, error) {
	abs, err := filepath.Abs(path)
	if err != nil {
		return nil, err
	}
	u := url.URL{Scheme: "file", Path: filepath.ToSlash(abs), RawQuery: "mode=ro&_pragma=busy_timeout(5000)"}
	return sql.Open("sqlite", u.String())
}

// Use a separate connection without running schema migrations or changing
// journal mode. SQLite reads a consistent snapshot including committed WAL pages.
func snapshot(src, out string) error {
	db, err := readDatabase(src)
	if err != nil {
		return err
	}
	defer db.Close()
	var exists int
	if err := db.QueryRow(`SELECT 1 FROM sqlite_schema WHERE type='table' AND name='segment'`).Scan(&exists); err != nil {
		return fmt.Errorf("cannot read Hub schema: %w", err)
	}
	// Publish only a verified snapshot and never replace a previous backup.
	tmp, err := os.CreateTemp(filepath.Dir(out), ".hub-backup-*")
	if err != nil {
		return err
	}
	path := tmp.Name()
	defer os.Remove(path)
	if err := tmp.Close(); err != nil {
		return err
	}
	if _, err := db.Exec(`VACUUM INTO ?`, path); err != nil {
		return err
	}
	check, err := readDatabase(path)
	if err != nil {
		return err
	}
	defer check.Close()
	var result string
	if err := check.QueryRow(`PRAGMA integrity_check`).Scan(&result); err != nil {
		return err
	}
	if result != "ok" {
		return fmt.Errorf("integrity_check: %s", result)
	}
	return os.Link(path, out)
}
