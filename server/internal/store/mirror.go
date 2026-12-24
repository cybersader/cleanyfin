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
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/signing"
)

// Shared submission and mirror validation rules (single source of truth for api and store).
const (
	MaxSpanMs      = 10 * 60 * 1000      // a segment covers at most 10 minutes
	MaxSpanPercent = 20                  // ...and at most 20% of the runtime
	MaxDurationMs  = 48 * 60 * 60 * 1000 // runtimes above 48 h are rejected
)

var (
	segmentIDRE   = regexp.MustCompile(`^[0-9a-f]{32}$`)
	fingerprintRE = regexp.MustCompile(`^(osh:[0-9a-f]{16}|jf:[0-9a-f]{32})$`)
	validCats     = map[string]bool{
		"profanity": true, "sexual_dialogue": true, "sex_scene": true, "nudity": true,
		"violence": true, "gore": true, "disturbing": true, "substance_use": true, "crude": true,
	}
	validActions = map[string]bool{"mute": true, "skip": true, "mark": true}
)

// ValidSegmentID reports whether s is a 32-char lowercase hex segment id.
func ValidSegmentID(s string) bool { return segmentIDRE.MatchString(s) }

// ValidFingerprint reports whether s matches osh:<16 hex> or jf:<32 hex>.
func ValidFingerprint(s string) bool { return fingerprintRE.MatchString(s) }

// ValidCategory reports whether s is in the closed v1 taxonomy (R05).
func ValidCategory(s string) bool { return validCats[s] }

// ValidAction reports whether s is mute, skip, or mark.
func ValidAction(s string) bool { return validActions[s] }

// Sentinel errors for mirror replacement safety checks.
var (
	ErrInvalidMirrorSegment = errors.New("store: invalid mirror segment")
	ErrNotAMirrorDB         = errors.New("store: target database has existing hub data and no mirror_meta (pass -force to overwrite)")
	ErrEmptyMirrorSync      = errors.New("store: refusing to replace a non-empty mirror with 0 segments (pass -allow-empty to clear)")
)

// MirrorMeta records the last completed atomic mirror sync.
type MirrorMeta struct {
	SourceURL                    string `json:"sourceUrl"`
	SyncedAtUnix                 int64  `json:"syncedAtUnix"`
	SegmentCount                 int    `json:"segmentCount"`
	EmptyConfirmed               bool   `json:"emptyConfirmed,omitempty"`
	titlesEmptyConfirmed         bool
	calibrationsV2EmptyConfirmed bool
}

// MirrorReplaceOptions control safety guards on ReplaceMirrorSegments.
type MirrorReplaceOptions struct {
	TakedownsApplied             bool // the upstream explicitly reports removals on an empty published dump
	EmptyConfirmed               bool // the upstream explicitly confirms an empty published dump (takedown, hide, or unapprove)
	TitlesEmptyConfirmed         bool // confirmation applies only to the published title dump
	PreserveTitles               bool // upstream omitted /api/v1/releases/title/dump (404); keep existing titles while syncing other tables
	CalibrationsV2EmptyConfirmed bool // applies only to the published v2 calibration dump
	PreserveCalibrationsV2       bool // an older upstream returned 404 on page one
	Force                        bool // allow overwriting an existing non-mirror database
	AllowEmpty                   bool // allow replacing a non-empty mirror with 0 segments
}

// ValidateMirrorSegment enforces the same structural, taxonomy, span-bound, and
// key-identity rules that the hub API enforces on write.
func ValidateMirrorSegment(seg Segment) error {
	if !ValidSegmentID(seg.ID) {
		return fmt.Errorf("%w: bad id %q", ErrInvalidMirrorSegment, seg.ID)
	}
	if !ValidFingerprint(seg.Fingerprint) {
		return fmt.Errorf("%w: bad fingerprint %q", ErrInvalidMirrorSegment, seg.Fingerprint)
	}
	if seg.DurationMs <= 0 || seg.DurationMs > MaxDurationMs {
		return fmt.Errorf("%w: durationMs %d out of range", ErrInvalidMirrorSegment, seg.DurationMs)
	}
	if seg.StartMs < 0 || seg.EndMs <= seg.StartMs || seg.EndMs > seg.DurationMs {
		return fmt.Errorf("%w: interval [%d,%d) invalid for duration %d", ErrInvalidMirrorSegment, seg.StartMs, seg.EndMs, seg.DurationMs)
	}
	span := seg.EndMs - seg.StartMs
	if span > MaxSpanMs || span*100 > seg.DurationMs*MaxSpanPercent {
		return fmt.Errorf("%w: span %d ms exceeds limit for duration %d ms", ErrInvalidMirrorSegment, span, seg.DurationMs)
	}
	if !ValidCategory(seg.Category) {
		return fmt.Errorf("%w: unknown category %q", ErrInvalidMirrorSegment, seg.Category)
	}
	if seg.Severity < 0 || seg.Severity > 3 {
		return fmt.Errorf("%w: severity %d out of range", ErrInvalidMirrorSegment, seg.Severity)
	}
	if !ValidAction(seg.Action) {
		return fmt.Errorf("%w: unknown action %q", ErrInvalidMirrorSegment, seg.Action)
	}
	if !ValidStatus(seg.Status) {
		return fmt.Errorf("%w: unknown status %q", ErrInvalidMirrorSegment, seg.Status)
	}
	if !signing.ValidKeyID(seg.SubmitterID) {
		return fmt.Errorf("%w: invalid submitterId %q", ErrInvalidMirrorSegment, seg.SubmitterID)
	}
	return nil
}

// ReplaceMirrorSegments validates every segment from an upstream dump and
// atomically swaps the mirror's segment table (and clears calibrations) inside
// a single SQLite transaction.
func (s *Store) ReplaceMirrorSegments(ctx context.Context, sourceURL string, segs []Segment, opts MirrorReplaceOptions) error {
	return s.ReplaceMirrorSnapshot(ctx, sourceURL, segs, nil, opts)
}

// ReplaceMirrorSnapshot validates every segment and release calibration from
// an upstream dump and atomically swaps them (clearing curators) inside a
// single SQLite transaction.
func (s *Store) ReplaceMirrorSnapshot(ctx context.Context, sourceURL string, segs []Segment, cals []Calibration, opts MirrorReplaceOptions) error {
	return s.ReplaceMirrorFull(ctx, sourceURL, segs, cals, nil, nil, opts)
}

// ReplaceMirrorFull accepts snapshots from before title links were supported.
func (s *Store) ReplaceMirrorFull(
	ctx context.Context,
	sourceURL string,
	segs []Segment,
	cals []Calibration,
	curators []CuratorProfile,
	endorsements []CuratorEndorsement,
	opts MirrorReplaceOptions,
) error {
	return s.ReplaceMirrorData(ctx, sourceURL, MirrorData{
		Segments: segs, Calibrations: cals, Curators: curators, Endorsements: endorsements,
	}, opts)
}

type MirrorData struct {
	Segments       []Segment
	Calibrations   []Calibration
	CalibrationsV2 []CalibrationV2
	Curators       []CuratorProfile
	Endorsements   []CuratorEndorsement
	ReleaseTitles  []ReleaseTitle
}

// ReplaceMirrorData validates the complete snapshot before swapping all tables
// and their empty-dump confirmations in one transaction.
func (s *Store) ReplaceMirrorData(ctx context.Context, sourceURL string, data MirrorData, opts MirrorReplaceOptions) error {
	segs, cals, titles := data.Segments, data.Calibrations, data.ReleaseTitles
	curators, endorsements := data.Curators, data.Endorsements
	seenV2 := make(map[string]struct{}, len(data.CalibrationsV2))
	for _, c := range data.CalibrationsV2 {
		if err := ValidateCalibrationV2(c); err != nil {
			return err
		}
		if !ValidSegmentID(c.ID) || c.SubmitterID == "" || c.Status != StatusApproved {
			return fmt.Errorf("%w: expected a published v2 calibration with id and submitterId", ErrInvalidCalibration)
		}
		if _, dup := seenV2[c.ID]; dup {
			return fmt.Errorf("%w: duplicate v2 calibration id %q", ErrInvalidCalibration, c.ID)
		}
		seenV2[c.ID] = struct{}{}
	}
	seenTitles := make(map[string]struct{}, len(titles))
	for _, rt := range titles {
		if err := ValidateReleaseTitle(rt); err != nil {
			return err
		}
		if !ValidSegmentID(rt.ID) || rt.SubmitterID == "" || rt.Status != StatusApproved {
			return fmt.Errorf("%w: expected a published title with id and submitterId", ErrInvalidReleaseTitle)
		}
		if _, dup := seenTitles[rt.ID]; dup {
			return fmt.Errorf("%w: duplicate title id %q", ErrInvalidReleaseTitle, rt.ID)
		}
		seenTitles[rt.ID] = struct{}{}
	}
	seen := make(map[string]struct{}, len(segs))
	for _, seg := range segs {
		if err := ValidateMirrorSegment(seg); err != nil {
			return err
		}
		if _, dup := seen[seg.ID]; dup {
			return fmt.Errorf("%w: duplicate segment id %q", ErrInvalidMirrorSegment, seg.ID)
		}
		seen[seg.ID] = struct{}{}
	}
	seenCal := make(map[string]struct{}, len(cals))
	for _, cal := range cals {
		if !ValidSegmentID(cal.ID) {
			return fmt.Errorf("%w: bad calibration id %q", ErrInvalidCalibration, cal.ID)
		}
		if cal.SubmitterID == "" || cal.Status == "" {
			return fmt.Errorf("%w: missing submitterId or status", ErrInvalidCalibration)
		}
		if err := ValidateCalibration(cal); err != nil {
			return err
		}
		if _, dup := seenCal[cal.ID]; dup {
			return fmt.Errorf("%w: duplicate calibration id %q", ErrInvalidCalibration, cal.ID)
		}
		seenCal[cal.ID] = struct{}{}
	}
	seenCur := make(map[string]struct{}, len(curators))
	seenHandles := make(map[string]struct{}, len(curators))
	for _, cur := range curators {
		if err := ValidateCuratorProfile(cur); err != nil {
			return err
		}
		if cur.Trust != TrustVerified && cur.Trust != TrustModerator {
			return fmt.Errorf("%w: mirrored curator %q must have trust verified or moderator", ErrInvalidCurator, cur.CuratorID)
		}
		if _, dup := seenCur[cur.CuratorID]; dup {
			return fmt.Errorf("%w: duplicate curator id %q", ErrInvalidCurator, cur.CuratorID)
		}
		if _, dup := seenHandles[cur.Handle]; dup {
			return fmt.Errorf("%w: duplicate curator handle %q", ErrInvalidCurator, cur.Handle)
		}
		seenCur[cur.CuratorID] = struct{}{}
		seenHandles[cur.Handle] = struct{}{}
	}
	seenEndorse := make(map[string]struct{}, len(endorsements))
	for _, e := range endorsements {
		if !signing.ValidKeyID(e.CuratorID) || !ValidSegmentID(e.SegmentID) {
			return fmt.Errorf("%w: invalid endorsement (%q, %q)", ErrInvalidCurator, e.CuratorID, e.SegmentID)
		}
		k := e.CuratorID + "|" + e.SegmentID
		if _, dup := seenEndorse[k]; dup {
			return fmt.Errorf("%w: duplicate endorsement (%q, %q)", ErrInvalidCurator, e.CuratorID, e.SegmentID)
		}
		seenEndorse[k] = struct{}{}
	}

	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return err
	}
	defer func() { _ = tx.Rollback() }()

	// Guard 1: never silently wipe a live hub database that was never marked as a mirror.
	var hasMirrorMeta int
	if err := tx.QueryRowContext(ctx,
		`SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='mirror_meta'`).Scan(&hasMirrorMeta); err != nil {
		return err
	}
	var existingSegs, existingVotes, existingSubmitters, existingCals, existingCurs int
	if err := tx.QueryRowContext(ctx, `SELECT COUNT(*) FROM segment`).Scan(&existingSegs); err != nil {
		return err
	}
	if err := tx.QueryRowContext(ctx, `SELECT COUNT(*) FROM calibration`).Scan(&existingCals); err != nil {
		return err
	}
	if err := tx.QueryRowContext(ctx, `SELECT COUNT(*) FROM curator_profile`).Scan(&existingCurs); err != nil {
		return err
	}
	var existingTitles, existingV2 bool
	if err := tx.QueryRowContext(ctx, `SELECT EXISTS(SELECT 1 FROM release_title), EXISTS(SELECT 1 FROM calibration_v2)`).Scan(&existingTitles, &existingV2); err != nil {
		return err
	}
	if hasMirrorMeta == 0 && !opts.Force {
		if err := tx.QueryRowContext(ctx, `SELECT COUNT(*) FROM vote`).Scan(&existingVotes); err != nil {
			return err
		}
		if err := tx.QueryRowContext(ctx, `SELECT COUNT(*) FROM submitter`).Scan(&existingSubmitters); err != nil {
			return err
		}
		if existingSegs > 0 || existingVotes > 0 || existingSubmitters > 0 || existingCals > 0 || existingCurs > 0 || existingTitles || existingV2 {
			return ErrNotAMirrorDB
		}
	}

	// Guard 2: only the same upstream may confirm removal of the last row or
	// preserve optional tables during a temporary 404 rollback, and a
	// confirmation for one dump must never clear another.
	sameSource := false
	if hasMirrorMeta != 0 {
		var previous string
		if err := tx.QueryRowContext(ctx, `SELECT value FROM mirror_meta WHERE key='source_url'`).Scan(&previous); err != nil {
			return err
		}
		sameSource = previous == sourceURL
	}
	preserveTitles := opts.PreserveTitles && sameSource
	preserveV2 := opts.PreserveCalibrationsV2 && sameSource
	emptySegments := len(segs) == 0 && existingSegs > 0
	emptyTitles := !preserveTitles && len(titles) == 0 && existingTitles
	emptyV2 := !preserveV2 && len(data.CalibrationsV2) == 0 && existingV2
	upstreamEmpty := opts.TakedownsApplied || opts.EmptyConfirmed
	if sameSource {
		emptySegments = emptySegments && !upstreamEmpty
		emptyTitles = emptyTitles && !opts.TitlesEmptyConfirmed
		emptyV2 = emptyV2 && !opts.CalibrationsV2EmptyConfirmed
	}
	if !opts.AllowEmpty && (emptySegments || emptyTitles || emptyV2 || (len(cals) == 0 && existingCals > 0) || (len(curators) == 0 && existingCurs > 0)) {
		return ErrEmptyMirrorSync
	}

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
	if !preserveTitles {
		if _, err := tx.ExecContext(ctx, `DELETE FROM release_title`); err != nil {
			return err
		}
		if len(titles) > 0 {
			tstmt, err := tx.PrepareContext(ctx, insertReleaseTitle)
			if err != nil {
				return err
			}
			defer tstmt.Close()
			for _, rt := range titles {
				if _, err := tstmt.ExecContext(ctx, rt.ID, rt.Fingerprint, rt.Scheme, rt.ExternalID,
					rt.DurationMs, rt.SubmitterID, rt.Status, rt.CreatedAt); err != nil {
					return err
				}
			}
		}
	}
	if !preserveV2 {
		if _, err := tx.ExecContext(ctx, `DELETE FROM calibration_v2`); err != nil {
			return err
		}
		if len(data.CalibrationsV2) > 0 {
			stmt, err := tx.PrepareContext(ctx, insertCalibrationV2)
			if err != nil {
				return err
			}
			defer stmt.Close()
			for _, c := range data.CalibrationsV2 {
				canonical, err := c.canonicalIntervals()
				if err != nil {
					return err
				}
				if _, err := stmt.ExecContext(ctx, c.insertArgs(canonical)...); err != nil {
					return err
				}
			}
		}
	}
	if _, err := tx.ExecContext(ctx, `DELETE FROM calibration`); err != nil {
		return err
	}
	if _, err := tx.ExecContext(ctx, `DELETE FROM curator_endorsement`); err != nil {
		return err
	}
	if _, err := tx.ExecContext(ctx, `DELETE FROM curator_profile`); err != nil {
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

	if len(cals) > 0 {
		cstmt, err := tx.PrepareContext(ctx, `
			INSERT INTO calibration
				(id, source_fingerprint, source_fingerprint_hash, target_fingerprint,
				 offset_ms, source_duration_ms, target_duration_ms, anchor_count, submitter_id, status, created_at)
			VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`)
		if err != nil {
			return err
		}
		defer cstmt.Close()
		for _, cal := range cals {
			if _, err := cstmt.ExecContext(ctx,
				cal.ID, cal.SourceFingerprint, HashFingerprint(cal.SourceFingerprint), cal.TargetFingerprint,
				cal.OffsetMs, cal.SourceDurationMs, cal.TargetDurationMs, cal.AnchorCount,
				cal.SubmitterID, cal.Status, cal.CreatedAt,
			); err != nil {
				return err
			}
		}
	}

	if len(curators) > 0 {
		pstmt, err := tx.PrepareContext(ctx, `
			INSERT INTO curator_profile (curator_id, handle, display_name, description, trust, updated_at)
			VALUES (?, ?, ?, ?, ?, ?)`)
		if err != nil {
			return err
		}
		defer pstmt.Close()
		for _, cur := range curators {
			if _, err := pstmt.ExecContext(ctx, cur.CuratorID, cur.Handle, cur.DisplayName, cur.Description, cur.Trust, cur.UpdatedAt); err != nil {
				return err
			}
		}
	}
	if len(endorsements) > 0 {
		estmt, err := tx.PrepareContext(ctx, `
			INSERT INTO curator_endorsement (curator_id, segment_id, locked, created_at)
			VALUES (?, ?, ?, ?)`)
		if err != nil {
			return err
		}
		defer estmt.Close()
		for _, e := range endorsements {
			lockInt := 0
			if e.Locked {
				lockInt = 1
			}
			if _, err := estmt.ExecContext(ctx, e.CuratorID, e.SegmentID, lockInt, e.CreatedAt); err != nil {
				return err
			}
		}
	}

	now := s.now().Unix()
	emptyFlag := "0"
	if len(segs) == 0 && (opts.AllowEmpty || upstreamEmpty) {
		emptyFlag = "1"
	}
	titlesEmptyFlag := "0"
	if !opts.PreserveTitles && len(titles) == 0 && (opts.AllowEmpty || opts.TitlesEmptyConfirmed) {
		titlesEmptyFlag = "1"
	}
	v2EmptyFlag := "0"
	if !opts.PreserveCalibrationsV2 && len(data.CalibrationsV2) == 0 && (opts.AllowEmpty || opts.CalibrationsV2EmptyConfirmed) {
		v2EmptyFlag = "1"
	}
	meta := [][2]string{
		{"calibrations_v2_empty_confirmed", v2EmptyFlag},
		{"titles_empty_confirmed", titlesEmptyFlag},
		{"source_url", sourceURL},
		{"synced_at_unix", strconv.FormatInt(now, 10)},
		{"segment_count", strconv.Itoa(len(segs))},
		{"empty_confirmed", emptyFlag},
	}
	for _, kv := range meta {
		if _, err := tx.ExecContext(ctx,
			`INSERT INTO mirror_meta (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value`,
			kv[0], kv[1]); err != nil {
			return err
		}
	}
	if err := tx.Commit(); err != nil {
		return err
	}
	s.bumpCatalog()
	return nil
}

// CheckMirrorTarget verifies that the database is safe to use as a mirror
// target (either already marked with mirror_meta or empty). It returns
// ErrNotAMirrorDB if the database contains live hub data without mirror_meta.
func (s *Store) CheckMirrorTarget(ctx context.Context) error {
	var hasMirrorMeta int
	if err := s.readDB.QueryRowContext(ctx,
		`SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='mirror_meta'`).Scan(&hasMirrorMeta); err != nil {
		return err
	}
	if hasMirrorMeta > 0 {
		return nil
	}
	for _, table := range []string{"segment", "vote", "submitter", "calibration", "calibration_v2", "curator_profile", "release_title"} {
		var n int
		if err := s.readDB.QueryRowContext(ctx, `SELECT COUNT(*) FROM `+table).Scan(&n); err != nil {
			return err
		}
		if n > 0 {
			return ErrNotAMirrorDB
		}
	}
	return nil
}

// MirrorInfo returns metadata from the last ReplaceMirrorSegments run, or ErrNotFound.
func (s *Store) MirrorInfo(ctx context.Context) (MirrorMeta, error) {
	rows, err := s.readDB.QueryContext(ctx, `SELECT key, value FROM mirror_meta`)
	if err != nil {
		if !errors.Is(err, sql.ErrNoRows) && strings.Contains(err.Error(), "no such table") {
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
	return MirrorMeta{
		SourceURL:                    vals["source_url"],
		SyncedAtUnix:                 synced,
		SegmentCount:                 count,
		EmptyConfirmed:               vals["empty_confirmed"] == "1",
		titlesEmptyConfirmed:         vals["titles_empty_confirmed"] == "1",
		calibrationsV2EmptyConfirmed: vals["calibrations_v2_empty_confirmed"] == "1",
	}, nil
}

// EmptyReleaseTitlesConfirmed distinguishes withdrawing the last published
// title from a fresh database or an upstream without a title endpoint.
func (s *Store) EmptyReleaseTitlesConfirmed(ctx context.Context) (bool, error) {
	if meta, err := s.MirrorInfo(ctx); err == nil {
		return meta.titlesEmptyConfirmed, nil
	} else if !errors.Is(err, ErrNotFound) {
		return false, err
	}
	var confirmed bool
	err := s.readDB.QueryRowContext(ctx, `SELECT EXISTS(SELECT 1 FROM moderation_log
		WHERE target_kind='release_title' AND from_value='approved')`).Scan(&confirmed)
	return confirmed, err
}

// EmptyCalibrationsV2Confirmed distinguishes a withdrawal of the last
// approved map from a new database or a missing upstream endpoint.
func (s *Store) EmptyCalibrationsV2Confirmed(ctx context.Context) (bool, error) {
	if meta, err := s.MirrorInfo(ctx); err == nil {
		return meta.calibrationsV2EmptyConfirmed, nil
	} else if !errors.Is(err, ErrNotFound) {
		return false, err
	}
	var confirmed bool
	err := s.readDB.QueryRowContext(ctx, `SELECT EXISTS(SELECT 1 FROM moderation_log
		WHERE target_kind='calibration_v2' AND from_value='approved')`).Scan(&confirmed)
	return confirmed, err
}

// EmptyDumpConfirmed reports whether a 0-row published dump is intentionally
// empty (due to takedowns, moderation transitions such as hiding or returning
// segments to pending, or an upstream mirror that already confirmed an empty
// published dataset).
func (s *Store) EmptyDumpConfirmed(ctx context.Context) (bool, error) {
	if meta, err := s.MirrorInfo(ctx); err == nil {
		return meta.EmptyConfirmed, nil
	} else if !errors.Is(err, ErrNotFound) {
		return false, err
	}
	var confirmed bool
	err := s.readDB.QueryRowContext(ctx, `SELECT EXISTS(SELECT 1 FROM takedown)
		OR EXISTS(SELECT 1 FROM moderation_log WHERE target_kind NOT IN ('release_title','calibration_v2'))
		OR EXISTS(SELECT 1 FROM segment)`).Scan(&confirmed)
	return confirmed, err
}
