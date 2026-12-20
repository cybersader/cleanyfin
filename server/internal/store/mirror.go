package store

import (
	"context"
	"crypto/sha256"
	"database/sql"
	"encoding/hex"
	"errors"
	"fmt"
	"regexp"
	"strconv"
)

// ErrInvalidMirrorSegment reports that an upstream dump row failed strict validation.
var ErrInvalidMirrorSegment = errors.New("store: invalid mirror segment")

var (
	mirrorSegIDRE = regexp.MustCompile(`^[0-9a-f]{32}$`)
	mirrorFPRe    = regexp.MustCompile(`^(osh:[0-9a-f]{16}|jf:[0-9a-f]{32})$`)
	mirrorCats    = map[string]bool{
		"profanity": true, "sexual_dialogue": true, "sex_scene": true, "nudity": true,
		"violence": true, "gore": true, "disturbing": true, "substance_use": true, "crude": true,
	}
	mirrorActions  = map[string]bool{"mute": true, "skip": true, "mark": true}
	mirrorStatuses = map[string]bool{StatusPending: true, StatusApproved: true, StatusHidden: true}
)

const mirrorMaxDurationMs = 48 * 60 * 60 * 1000

// MirrorMeta records the last completed atomic mirror sync.
type MirrorMeta struct {
	SourceURL    string
	SyncedAtUnix int64
	SegmentCount int
}

func validateMirrorSegment(seg Segment) error {
	if !mirrorSegIDRE.MatchString(seg.ID) {
		return fmt.Errorf("%w: bad id %q", ErrInvalidMirrorSegment, seg.ID)
	}
	if !mirrorFPRe.MatchString(seg.Fingerprint) {
		return fmt.Errorf("%w: bad fingerprint %q", ErrInvalidMirrorSegment, seg.Fingerprint)
	}
	if seg.DurationMs <= 0 || seg.DurationMs > mirrorMaxDurationMs {
		return fmt.Errorf("%w: durationMs %d out of range", ErrInvalidMirrorSegment, seg.DurationMs)
	}
	if seg.StartMs < 0 || seg.EndMs <= seg.StartMs || seg.EndMs > seg.DurationMs {
		return fmt.Errorf("%w: interval [%d,%d) invalid for duration %d", ErrInvalidMirrorSegment, seg.StartMs, seg.EndMs, seg.DurationMs)
	}
	if !mirrorCats[seg.Category] {
		return fmt.Errorf("%w: unknown category %q", ErrInvalidMirrorSegment, seg.Category)
	}
	if seg.Severity < 0 || seg.Severity > 3 {
		return fmt.Errorf("%w: severity %d out of range", ErrInvalidMirrorSegment, seg.Severity)
	}
	if !mirrorActions[seg.Action] {
		return fmt.Errorf("%w: unknown action %q", ErrInvalidMirrorSegment, seg.Action)
	}
	if !mirrorStatuses[seg.Status] {
		return fmt.Errorf("%w: unknown status %q", ErrInvalidMirrorSegment, seg.Status)
	}
	if seg.SubmitterID == "" || len(seg.SubmitterID) > 64 {
		return fmt.Errorf("%w: invalid submitterId", ErrInvalidMirrorSegment)
	}
	return nil
}

// ReplaceMirrorSegments validates every segment from an upstream dump and
// atomically swaps the mirror's segment table inside a single SQLite
// transaction. If any row is invalid, the live mirror database is untouched.
func (s *Store) ReplaceMirrorSegments(ctx context.Context, sourceURL string, segs []Segment) error {
	seen := make(map[string]struct{}, len(segs))
	for _, seg := range segs {
		if err := validateMirrorSegment(seg); err != nil {
			return err
		}
		if _, dup := seen[seg.ID]; dup {
			return fmt.Errorf("%w: duplicate segment id %q", ErrInvalidMirrorSegment, seg.ID)
		}
		seen[seg.ID] = struct{}{}
	}

	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return err
	}
	defer func() { _ = tx.Rollback() }()

	if _, err := tx.ExecContext(ctx, `
		CREATE TABLE IF NOT EXISTS mirror_meta (
			key   TEXT PRIMARY KEY,
			value TEXT NOT NULL
		)`); err != nil {
		return err
	}
	if _, err := tx.ExecContext(ctx, `DELETE FROM segment`); err != nil {
		return err
	}

	stmt, err := tx.PrepareContext(ctx, `
		INSERT INTO segment
			(id, fingerprint, fingerprint_hash, duration_ms, start_ms, end_ms,
			 category, severity, action, submitter_id, votes, verified_up, verified_down, status, created_at)
		VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`)
	if err != nil {
		return err
	}
	defer stmt.Close()

	for _, seg := range segs {
		sum := sha256.Sum256([]byte(seg.Fingerprint))
		fpHash := hex.EncodeToString(sum[:])
		if _, err := stmt.ExecContext(ctx,
			seg.ID, seg.Fingerprint, fpHash, seg.DurationMs, seg.StartMs, seg.EndMs,
			seg.Category, seg.Severity, seg.Action, seg.SubmitterID,
			seg.Votes, seg.VerifiedUpvotes, seg.VerifiedDownvotes, seg.Status, seg.CreatedAt,
		); err != nil {
			return err
		}
	}

	now := s.now().Unix()
	meta := [][2]string{
		{"source_url", sourceURL},
		{"synced_at_unix", strconv.FormatInt(now, 10)},
		{"segment_count", strconv.Itoa(len(segs))},
	}
	for _, kv := range meta {
		if _, err := tx.ExecContext(ctx,
			`INSERT INTO mirror_meta (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value`,
			kv[0], kv[1]); err != nil {
			return err
		}
	}
	return tx.Commit()
}

// MirrorInfo returns metadata from the last ReplaceMirrorSegments run, or ErrNotFound.
func (s *Store) MirrorInfo(ctx context.Context) (MirrorMeta, error) {
	rows, err := s.db.QueryContext(ctx, `SELECT key, value FROM mirror_meta`)
	if err != nil {
		if isNoSuchTable(err) {
			return MirrorMeta{}, ErrNotFound
		}
		return MirrorMeta{}, err
	}
	defer rows.Close()
	vals := map[string]string{}
	for rows.Next() {
		var k, v string
		if err := rows.Scan(&k, &v); err != nil {
			return MirrorMeta{}, err
		}
		vals[k] = v
	}
	if err := rows.Err(); err != nil {
		return MirrorMeta{}, err
	}
	if len(vals) == 0 {
		return MirrorMeta{}, ErrNotFound
	}
	synced, _ := strconv.ParseInt(vals["synced_at_unix"], 10, 64)
	count, _ := strconv.Atoi(vals["segment_count"])
	return MirrorMeta{SourceURL: vals["source_url"], SyncedAtUnix: synced, SegmentCount: count}, nil
}

func isNoSuchTable(err error) bool {
	if err == nil || errors.Is(err, sql.ErrNoRows) {
		return false
	}
	msg := err.Error()
	return len(msg) >= 13 && (contains(msg, "no such table"))
}

func contains(s, sub string) bool {
	for i := 0; i+len(sub) <= len(s); i++ {
		if s[i:i+len(sub)] == sub {
			return true
		}
	}
	return false
}
