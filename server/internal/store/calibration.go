package store

import (
	"context"
	"database/sql"
	"errors"
	"fmt"

	"github.com/cybersader/cleanyfin/server/internal/signing"
)

// Release calibration bounds (R04). Larger shifts or duration deltas indicate a
// different cut (e.g., theatrical vs. extended) rather than a fixed lead-in
// offset and must be authored as their own release instead of extrapolated.
const (
	MaxCalibrationOffsetMs        = 5 * 60 * 1000 // +/- 5 minutes
	MaxCalibrationDurationDeltaMs = 5 * 60 * 1000 // +/- 5 minutes between source and target runtimes
	MinCalibrationAnchors         = 2             // R04: distributed matching anchors, never a single point
	MaxCalibrationAnchors         = 1000
)

// ErrInvalidCalibration signals that a calibration record violates structural or R04 bounds.
var ErrInvalidCalibration = errors.New("store: invalid calibration")

// Calibration links a local release fingerprint (SourceFingerprint) to a
// canonical release fingerprint (TargetFingerprint) via a fixed millisecond
// offset verified by at least MinCalibrationAnchors distributed anchors (R04).
// Metadata-only (R01): no free-text notes.
type Calibration struct {
	ID                string `json:"id"`
	SourceFingerprint string `json:"sourceFingerprint"`
	TargetFingerprint string `json:"targetFingerprint"`
	OffsetMs          int64  `json:"offsetMs"`
	SourceDurationMs  int64  `json:"sourceDurationMs"`
	TargetDurationMs  int64  `json:"targetDurationMs"`
	AnchorCount       int    `json:"anchorCount"`
	SubmitterID       string `json:"submitterId"`
	Status            string `json:"status"` // pending | approved | hidden
	CreatedAt         int64  `json:"createdAt"`
}

const calibrationSchema = `
CREATE TABLE IF NOT EXISTS calibration (
  id                      TEXT    PRIMARY KEY,
  source_fingerprint      TEXT    NOT NULL,
  source_fingerprint_hash TEXT    NOT NULL,
  target_fingerprint      TEXT    NOT NULL,
  offset_ms               INTEGER NOT NULL,
  source_duration_ms      INTEGER NOT NULL,
  target_duration_ms      INTEGER NOT NULL,
  anchor_count            INTEGER NOT NULL,
  submitter_id            TEXT    NOT NULL,
  status                  TEXT    NOT NULL DEFAULT 'pending',
  created_at              INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_pending_calibration ON calibration(submitter_id, source_fingerprint) WHERE status='pending';
CREATE INDEX IF NOT EXISTS idx_calibration_source ON calibration(source_fingerprint);
CREATE INDEX IF NOT EXISTS idx_calibration_source_hash ON calibration(source_fingerprint_hash);
CREATE INDEX IF NOT EXISTS idx_calibration_natural_key_v2
  ON calibration(source_fingerprint, target_fingerprint, offset_ms, source_duration_ms, target_duration_ms, submitter_id);
`

const calibrationColumns = `id,source_fingerprint,target_fingerprint,offset_ms,source_duration_ms,target_duration_ms,anchor_count,submitter_id,status,created_at`

func (s *Store) migrateCalibrations(ctx context.Context) error {
	if _, err := s.db.ExecContext(ctx, calibrationSchema); err != nil {
		return fmt.Errorf("migrate calibrations: %w", err)
	}
	return nil
}

// ValidateCalibration enforces the R04 bounds on a release calibration link.
func ValidateCalibration(c Calibration) error {
	if !ValidFingerprint(c.SourceFingerprint) {
		return fmt.Errorf("%w: sourceFingerprint must be osh:<16 lowercase hex> or jf:<32 lowercase hex>", ErrInvalidCalibration)
	}
	if !ValidFingerprint(c.TargetFingerprint) {
		return fmt.Errorf("%w: targetFingerprint must be osh:<16 lowercase hex> or jf:<32 lowercase hex>", ErrInvalidCalibration)
	}
	if c.SourceFingerprint == c.TargetFingerprint {
		return fmt.Errorf("%w: sourceFingerprint and targetFingerprint must differ", ErrInvalidCalibration)
	}
	if c.SourceDurationMs <= 0 || c.SourceDurationMs > MaxDurationMs {
		return fmt.Errorf("%w: sourceDurationMs must be in (0, %d]", ErrInvalidCalibration, MaxDurationMs)
	}
	if c.TargetDurationMs <= 0 || c.TargetDurationMs > MaxDurationMs {
		return fmt.Errorf("%w: targetDurationMs must be in (0, %d]", ErrInvalidCalibration, MaxDurationMs)
	}
	delta := c.SourceDurationMs - c.TargetDurationMs
	if delta < -MaxCalibrationDurationDeltaMs || delta > MaxCalibrationDurationDeltaMs {
		return fmt.Errorf("%w: duration difference exceeds +/-300000 ms (likely a different cut)", ErrInvalidCalibration)
	}
	if c.OffsetMs < -MaxCalibrationOffsetMs || c.OffsetMs > MaxCalibrationOffsetMs {
		return fmt.Errorf("%w: offsetMs must be within +/-300000 ms (5 minutes)", ErrInvalidCalibration)
	}
	if c.AnchorCount < MinCalibrationAnchors || c.AnchorCount > MaxCalibrationAnchors {
		return fmt.Errorf("%w: anchorCount must be between %d and %d", ErrInvalidCalibration, MinCalibrationAnchors, MaxCalibrationAnchors)
	}
	if c.SubmitterID != "" && !signing.ValidKeyID(c.SubmitterID) {
		return fmt.Errorf("%w: submitterId must be ed25519:<32 lowercase hex>", ErrInvalidCalibration)
	}
	if c.Status != "" && !ValidStatus(c.Status) {
		return fmt.Errorf("%w: invalid status %q", ErrInvalidCalibration, c.Status)
	}
	return nil
}

func scanCalibrations(rows *sql.Rows) ([]Calibration, error) {
	defer rows.Close()
	out := make([]Calibration, 0)
	for rows.Next() {
		var c Calibration
		if err := rows.Scan(
			&c.ID, &c.SourceFingerprint, &c.TargetFingerprint, &c.OffsetMs,
			&c.SourceDurationMs, &c.TargetDurationMs, &c.AnchorCount,
			&c.SubmitterID, &c.Status, &c.CreatedAt,
		); err != nil {
			return nil, err
		}
		out = append(out, c)
	}
	return out, rows.Err()
}

// InsertCalibrationIdempotent stores a new pending release calibration or
// returns the existing record when the same submitter already submitted the
// same (sourceFingerprint, targetFingerprint, offsetMs).
func (s *Store) InsertCalibrationIdempotent(ctx context.Context, c Calibration) (Calibration, bool, error) {
	return s.SubmitCalibration(ctx, c, false)
}

func (s *Store) SubmitCalibration(ctx context.Context, c Calibration, verifiedOnly bool) (Calibration, bool, error) {
	if err := ValidateCalibration(c); err != nil {
		return Calibration{}, false, err
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return Calibration{}, false, err
	}
	defer tx.Rollback()

	quota, err := loadQuota(ctx, tx, c.SubmitterID, verifiedOnly)
	if err != nil {
		return Calibration{}, false, err
	}
	var existing Calibration
	err = tx.QueryRowContext(ctx,
		`SELECT `+calibrationColumns+` FROM calibration
		 WHERE source_fingerprint = ? AND target_fingerprint = ? AND offset_ms = ?
		   AND source_duration_ms = ? AND target_duration_ms = ? AND submitter_id = ?
		 ORDER BY created_at ASC LIMIT 1`,
		c.SourceFingerprint, c.TargetFingerprint, c.OffsetMs,
		c.SourceDurationMs, c.TargetDurationMs, c.SubmitterID).Scan(
		&existing.ID, &existing.SourceFingerprint, &existing.TargetFingerprint, &existing.OffsetMs,
		&existing.SourceDurationMs, &existing.TargetDurationMs, &existing.AnchorCount,
		&existing.SubmitterID, &existing.Status, &existing.CreatedAt,
	)
	if err == nil {
		return existing, false, nil
	}
	if !errors.Is(err, sql.ErrNoRows) {
		return Calibration{}, false, err
	}

	if err := quota.check(c.SourceFingerprint); err != nil {
		return Calibration{}, false, err
	}
	if err := s.checkSize(ctx, tx); err != nil {
		return Calibration{}, false, err
	}

	c.ID = newID()
	c.Status = StatusPending
	c.CreatedAt = s.now().Unix()
	if _, err := tx.ExecContext(ctx,
		`INSERT INTO calibration
			(id, source_fingerprint, source_fingerprint_hash, target_fingerprint,
			 offset_ms, source_duration_ms, target_duration_ms, anchor_count, submitter_id, status, created_at)
		 VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
		c.ID, c.SourceFingerprint, HashFingerprint(c.SourceFingerprint), c.TargetFingerprint,
		c.OffsetMs, c.SourceDurationMs, c.TargetDurationMs, c.AnchorCount, c.SubmitterID, c.Status, c.CreatedAt,
	); err != nil {
		return Calibration{}, false, err
	}
	if err := tx.Commit(); err != nil {
		return Calibration{}, false, err
	}
	return c, true, nil
}

// SetCalibrationStatus transitions a calibration's status (moderator action)
// and appends an entry to moderation_log.
func (s *Store) SetCalibrationStatus(ctx context.Context, id, actorID, status, reason string) (Calibration, error) {
	if !ValidStatus(status) {
		return Calibration{}, ErrInvalidStatus
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return Calibration{}, err
	}
	defer tx.Rollback()

	var cur Calibration
	err = tx.QueryRowContext(ctx, `SELECT `+calibrationColumns+` FROM calibration WHERE id = ?`, id).Scan(
		&cur.ID, &cur.SourceFingerprint, &cur.TargetFingerprint, &cur.OffsetMs,
		&cur.SourceDurationMs, &cur.TargetDurationMs, &cur.AnchorCount,
		&cur.SubmitterID, &cur.Status, &cur.CreatedAt,
	)
	if errors.Is(err, sql.ErrNoRows) {
		return Calibration{}, ErrNotFound
	}
	if err != nil {
		return Calibration{}, err
	}
	if cur.Status == status {
		return cur, nil
	}
	if _, err := tx.ExecContext(ctx, `UPDATE calibration SET status = ? WHERE id = ?`, status, id); err != nil {
		return Calibration{}, err
	}
	if _, err := tx.ExecContext(ctx,
		`INSERT INTO moderation_log (target_kind, target_id, actor_id, from_value, to_value, reason, created_at)
		 VALUES ('calibration', ?, ?, ?, ?, ?, ?)`,
		id, actorID, cur.Status, status, reason, s.now().Unix()); err != nil {
		return Calibration{}, err
	}
	if err := tx.Commit(); err != nil {
		return Calibration{}, err
	}
	cur.Status = status
	return cur, nil
}

// CalibrationsBySource returns approved (or opt-in pending) calibration links
// for one source fingerprint. Hidden links are never served.
func (s *Store) CalibrationsBySource(ctx context.Context, sourceFP string, includePending bool) ([]Calibration, error) {
	rows, err := s.readDB.QueryContext(ctx,
		`SELECT `+calibrationColumns+` FROM calibration WHERE source_fingerprint = ? AND `+servedFilter(includePending)+` ORDER BY created_at ASC`,
		sourceFP)
	if err != nil {
		return nil, err
	}
	return scanCalibrations(rows)
}

// CalibrationsByHashPrefix serves the k-anonymity prefix query (R08) over
// SHA-256(source_fingerprint) using the indexed half-open range scan.
func (s *Store) CalibrationsByHashPrefix(ctx context.Context, prefix string, includePending bool) ([]Calibration, error) {
	rows, err := s.readDB.QueryContext(ctx,
		`SELECT `+calibrationColumns+` FROM calibration
		 WHERE source_fingerprint_hash >= ? AND source_fingerprint_hash < ? AND `+servedFilter(includePending)+`
		 ORDER BY source_fingerprint, created_at ASC`,
		prefix, prefixUpperBound(prefix))
	if err != nil {
		return nil, err
	}
	return scanCalibrations(rows)
}

// DumpCalibrationsPage serves calibrations of every status in primary-key order
// for mirrors and auditors.
func (s *Store) DumpCalibrationsPage(ctx context.Context, cursor string, limit int) ([]Calibration, string, error) {
	if limit < 1 || limit > MaxDumpPageSize {
		limit = MaxDumpPageSize
	}
	rows, err := s.readDB.QueryContext(ctx,
		`SELECT `+calibrationColumns+` FROM calibration WHERE id > ? ORDER BY id ASC LIMIT ?`,
		cursor, limit+1)
	if err != nil {
		return nil, "", err
	}
	all, err := scanCalibrations(rows)
	if err != nil {
		return nil, "", err
	}
	var next string
	if len(all) > limit {
		all = all[:limit]
		next = all[len(all)-1].ID
	}
	return all, next, nil
}

// ResolveUniqueCalibration collapses approved calibration links by distinct
// (TargetFingerprint, OffsetMs). Multiple submitters agreeing on the exact same
// target and offset are treated as consensus (not a conflict); more than one
// distinct pair reports conflict=true so callers fail safe.
func ResolveUniqueCalibration(cals []Calibration) (chosen Calibration, ok bool, conflict bool) {
	if len(cals) == 0 {
		return Calibration{}, false, false
	}
	chosen = cals[0]
	for _, c := range cals[1:] {
		if c.TargetFingerprint != chosen.TargetFingerprint || c.OffsetMs != chosen.OffsetMs {
			return Calibration{}, false, true
		}
	}
	return chosen, true, false
}

// ApplyCalibrationOffset shifts target-release segments into the source
// release's timeline by +cal.OffsetMs. Segments that would underflow 0,
// exceed cal.SourceDurationMs, or exceed the hub's span caps (<= 10m and
// <= 20% of SourceDurationMs) are dropped rather than extrapolated (R04).
func ApplyCalibrationOffset(segs []Segment, cal Calibration) []Segment {
	out := make([]Segment, 0, len(segs))
	for _, seg := range segs {
		start := seg.StartMs + cal.OffsetMs
		end := seg.EndMs + cal.OffsetMs
		span := end - start
		if start < 0 || span <= 0 || span > MaxSpanMs {
			continue
		}
		if cal.SourceDurationMs > 0 && (end > cal.SourceDurationMs || span*100 > cal.SourceDurationMs*MaxSpanPercent) {
			continue
		}
		shifted := seg
		shifted.Fingerprint = cal.SourceFingerprint
		if cal.SourceDurationMs > 0 {
			shifted.DurationMs = cal.SourceDurationMs
		}
		shifted.StartMs = start
		shifted.EndMs = end
		out = append(out, shifted)
	}
	return out
}
