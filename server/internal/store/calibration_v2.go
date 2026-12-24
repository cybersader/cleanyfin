package store

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"

	"github.com/cybersader/cleanyfin/server/internal/signing"
)

const (
	ScaleUnityPpm        = 1_000_000
	MinScalePpm          = 900_000
	MaxScalePpm          = 1_100_000
	MaxV2Intervals       = 16
	MaxV2OffsetMs        = 30 * 60 * 1000
	MaxV2DurationDeltaMs = 30 * 60 * 1000
	MaxV2ResidualMs      = 500
	MinV2IntervalAnchors = 2
	MaxV2IntervalAnchors = 1000
	MaxV2TotalAnchors    = 5000

	// Fail at compile time if the worst-case rounded numerator or result
	// would overflow int64 after a future change to the validation bounds.
	maxV2Numerator int64 = MaxDurationMs*MaxScalePpm + (ScaleUnityPpm - 1)
	_              int64 = maxV2Numerator/ScaleUnityPpm + MaxV2OffsetMs
)

// CalibrationInterval maps one half-open range of the reference (target)
// timeline to the local (source) timeline. Gaps carry no timing information.
type CalibrationInterval struct {
	RefStartMs    int64 `json:"refStartMs"`
	RefEndMs      int64 `json:"refEndMs"`
	ScalePpm      int   `json:"scalePpm"`
	OffsetMs      int64 `json:"offsetMs"`
	AnchorCount   int   `json:"anchorCount"`
	MaxResidualMs int64 `json:"maxResidualMs"`
}

type CalibrationV2 struct {
	ID                string                `json:"id"`
	SourceFingerprint string                `json:"sourceFingerprint"`
	TargetFingerprint string                `json:"targetFingerprint"`
	SourceDurationMs  int64                 `json:"sourceDurationMs"`
	TargetDurationMs  int64                 `json:"targetDurationMs"`
	Method            string                `json:"method"`
	Intervals         []CalibrationInterval `json:"intervals"`
	SubmitterID       string                `json:"submitterId"`
	Status            string                `json:"status"`
	CreatedAt         int64                 `json:"createdAt"`
}

// FloorMapV2 and CeilMapV2 round outwards before adding the signed offset.
// Callers must bound the nonnegative reference time, scale and offset first.
func FloorMapV2(refMs int64, scalePpm int, offsetMs int64) int64 {
	return refMs*int64(scalePpm)/ScaleUnityPpm + offsetMs
}

func CeilMapV2(refMs int64, scalePpm int, offsetMs int64) int64 {
	return (refMs*int64(scalePpm)+(ScaleUnityPpm-1))/ScaleUnityPpm + offsetMs
}

// MapSegmentV2 never stitches two intervals together, even if they touch.
func MapSegmentV2(intervals []CalibrationInterval, segStartMs, segEndMs, sourceDurationMs int64) (int64, int64, bool) {
	if segStartMs < 0 || segEndMs <= segStartMs || segEndMs > MaxDurationMs {
		return 0, 0, false
	}
	for _, iv := range intervals {
		if segStartMs < iv.RefStartMs || segEndMs > iv.RefEndMs {
			continue
		}
		if iv.ScalePpm < MinScalePpm || iv.ScalePpm > MaxScalePpm || iv.OffsetMs < -MaxV2OffsetMs || iv.OffsetMs > MaxV2OffsetMs {
			return 0, 0, false
		}
		start := FloorMapV2(segStartMs, iv.ScalePpm, iv.OffsetMs)
		end := CeilMapV2(segEndMs, iv.ScalePpm, iv.OffsetMs)
		if start >= 0 && start < end && end <= sourceDurationMs {
			return start, end, true
		}
		return 0, 0, false
	}
	return 0, 0, false
}

func ValidateCalibrationV2(c CalibrationV2) error {
	if !ValidFingerprint(c.SourceFingerprint) || !ValidFingerprint(c.TargetFingerprint) || c.SourceFingerprint == c.TargetFingerprint {
		return fmt.Errorf("%w: sourceFingerprint and targetFingerprint must be distinct valid fingerprints", ErrInvalidCalibration)
	}
	if c.SourceDurationMs <= 0 || c.SourceDurationMs > MaxDurationMs || c.TargetDurationMs <= 0 || c.TargetDurationMs > MaxDurationMs {
		return fmt.Errorf("%w: sourceDurationMs and targetDurationMs must be in (0, %d]", ErrInvalidCalibration, MaxDurationMs)
	}
	if delta := c.SourceDurationMs - c.TargetDurationMs; delta < -MaxV2DurationDeltaMs || delta > MaxV2DurationDeltaMs {
		return fmt.Errorf("%w: durations differ by more than %d ms", ErrInvalidCalibration, MaxV2DurationDeltaMs)
	}
	switch c.Method {
	case "subtitle_text", "profanity_timestamps", "audio_chroma":
	default:
		return fmt.Errorf("%w: invalid method", ErrInvalidCalibration)
	}
	if len(c.Intervals) < 1 || len(c.Intervals) > MaxV2Intervals {
		return fmt.Errorf("%w: expected 1 to %d intervals", ErrInvalidCalibration, MaxV2Intervals)
	}
	var totalAnchors int
	var previousEnd int64
	for i, iv := range c.Intervals {
		if iv.RefStartMs < 0 || iv.RefStartMs >= iv.RefEndMs || iv.RefEndMs > c.TargetDurationMs {
			return fmt.Errorf("%w: intervals[%d] has an invalid reference range", ErrInvalidCalibration, i)
		}
		if iv.ScalePpm < MinScalePpm || iv.ScalePpm > MaxScalePpm {
			return fmt.Errorf("%w: intervals[%d].scalePpm out of range", ErrInvalidCalibration, i)
		}
		if iv.OffsetMs < -MaxV2OffsetMs || iv.OffsetMs > MaxV2OffsetMs {
			return fmt.Errorf("%w: intervals[%d].offsetMs out of range", ErrInvalidCalibration, i)
		}
		if iv.AnchorCount < MinV2IntervalAnchors || iv.AnchorCount > MaxV2IntervalAnchors {
			return fmt.Errorf("%w: intervals[%d].anchorCount out of range", ErrInvalidCalibration, i)
		}
		totalAnchors += iv.AnchorCount
		if totalAnchors > MaxV2TotalAnchors {
			return fmt.Errorf("%w: more than %d anchors", ErrInvalidCalibration, MaxV2TotalAnchors)
		}
		if iv.MaxResidualMs < 0 || iv.MaxResidualMs > MaxV2ResidualMs {
			return fmt.Errorf("%w: intervals[%d].maxResidualMs out of range", ErrInvalidCalibration, i)
		}
		start := FloorMapV2(iv.RefStartMs, iv.ScalePpm, iv.OffsetMs)
		end := CeilMapV2(iv.RefEndMs, iv.ScalePpm, iv.OffsetMs)
		if start < 0 || start >= end || end > c.SourceDurationMs {
			return fmt.Errorf("%w: intervals[%d] maps outside the source", ErrInvalidCalibration, i)
		}
		if i > 0 && (iv.RefStartMs < c.Intervals[i-1].RefEndMs || start < previousEnd) {
			return fmt.Errorf("%w: intervals[%d] overlaps or reorders scenes", ErrInvalidCalibration, i)
		}
		previousEnd = end
	}
	if c.SubmitterID != "" && !signing.ValidKeyID(c.SubmitterID) {
		return fmt.Errorf("%w: invalid submitterId", ErrInvalidCalibration)
	}
	if c.Status != "" && !ValidStatus(c.Status) {
		return fmt.Errorf("%w: invalid status", ErrInvalidCalibration)
	}
	return nil
}

const calibrationV2Schema = `
CREATE TABLE IF NOT EXISTS calibration_v2 (
  id TEXT PRIMARY KEY,
  source_fingerprint TEXT NOT NULL,
  source_fingerprint_hash TEXT NOT NULL,
  target_fingerprint TEXT NOT NULL,
  source_duration_ms INTEGER NOT NULL,
  target_duration_ms INTEGER NOT NULL,
  method TEXT NOT NULL,
  intervals_json TEXT NOT NULL,
  intervals_canonical TEXT NOT NULL,
  submitter_id TEXT NOT NULL,
  status TEXT NOT NULL DEFAULT 'pending',
  created_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_calibration_v2_source ON calibration_v2(source_fingerprint);
CREATE INDEX IF NOT EXISTS idx_calibration_v2_source_hash ON calibration_v2(source_fingerprint_hash);
CREATE INDEX IF NOT EXISTS idx_pending_calibration_v2 ON calibration_v2(submitter_id, source_fingerprint) WHERE status='pending';
CREATE INDEX IF NOT EXISTS idx_calibration_v2_natural_key ON calibration_v2(
  source_fingerprint, target_fingerprint, source_duration_ms, target_duration_ms, method, intervals_canonical, submitter_id
);
`

const calibrationV2Columns = `id,source_fingerprint,target_fingerprint,source_duration_ms,target_duration_ms,method,intervals_json,submitter_id,status,created_at`
const insertCalibrationV2 = `INSERT INTO calibration_v2 (` + calibrationV2Columns + `,source_fingerprint_hash,intervals_canonical)
	VALUES (?,?,?,?,?,?,?,?,?,?,?,?)`

// Marshaling the typed integer fields in declaration order makes equivalent
// wire encodings share one natural key. Store the same JSON for reads.
func (c CalibrationV2) canonicalIntervals() (string, error) {
	raw, err := json.Marshal(c.Intervals)
	return string(raw), err
}

func (c CalibrationV2) insertArgs(canonical string) []any {
	return []any{c.ID, c.SourceFingerprint, c.TargetFingerprint, c.SourceDurationMs, c.TargetDurationMs,
		c.Method, canonical, c.SubmitterID, c.Status, c.CreatedAt, HashFingerprint(c.SourceFingerprint), canonical}
}

func scanCalibrationV2(row interface{ Scan(...any) error }) (CalibrationV2, error) {
	var c CalibrationV2
	var raw []byte
	if err := row.Scan(&c.ID, &c.SourceFingerprint, &c.TargetFingerprint, &c.SourceDurationMs, &c.TargetDurationMs,
		&c.Method, &raw, &c.SubmitterID, &c.Status, &c.CreatedAt); err != nil {
		return CalibrationV2{}, err
	}
	if err := json.Unmarshal(raw, &c.Intervals); err != nil {
		return CalibrationV2{}, err
	}
	return c, nil
}

func (s *Store) SubmitCalibrationV2(ctx context.Context, c CalibrationV2, verifiedOnly bool) (CalibrationV2, bool, error) {
	if err := ValidateCalibrationV2(c); err != nil {
		return CalibrationV2{}, false, err
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return CalibrationV2{}, false, err
	}
	defer tx.Rollback()
	quota, err := loadQuota(ctx, tx, c.SubmitterID, verifiedOnly)
	if err != nil {
		return CalibrationV2{}, false, err
	}
	var blocked bool
	if err := tx.QueryRowContext(ctx, `SELECT EXISTS(SELECT 1 FROM takedown WHERE target_kind='release' AND natural_key_hash IN (?,?))`,
		releaseTitleBlockHash(c.SourceFingerprint), releaseTitleBlockHash(c.TargetFingerprint)).Scan(&blocked); err != nil {
		return CalibrationV2{}, false, err
	}
	if blocked {
		return CalibrationV2{}, false, ErrTakenDown
	}
	canonical, err := c.canonicalIntervals()
	if err != nil {
		return CalibrationV2{}, false, err
	}
	existing, err := scanCalibrationV2(tx.QueryRowContext(ctx, `SELECT `+calibrationV2Columns+` FROM calibration_v2
		WHERE source_fingerprint=? AND target_fingerprint=? AND source_duration_ms=? AND target_duration_ms=?
		AND method=? AND intervals_canonical=? AND submitter_id=? ORDER BY created_at,id LIMIT 1`,
		c.SourceFingerprint, c.TargetFingerprint, c.SourceDurationMs, c.TargetDurationMs, c.Method, canonical, c.SubmitterID))
	if err == nil {
		return existing, false, nil
	}
	if !errors.Is(err, sql.ErrNoRows) {
		return CalibrationV2{}, false, err
	}
	if err := quota.check(c.SourceFingerprint); err != nil {
		return CalibrationV2{}, false, err
	}
	if err := s.checkSize(ctx, tx); err != nil {
		return CalibrationV2{}, false, err
	}
	c.ID, c.Status, c.CreatedAt = newID(), StatusPending, s.now().Unix()
	if _, err := tx.ExecContext(ctx, insertCalibrationV2, c.insertArgs(canonical)...); err != nil {
		return CalibrationV2{}, false, err
	}
	if err := tx.Commit(); err != nil {
		return CalibrationV2{}, false, err
	}
	return c, true, nil
}

func (s *Store) SetCalibrationV2Status(ctx context.Context, id, actorID, status, reason string) (CalibrationV2, error) {
	if !ValidStatus(status) {
		return CalibrationV2{}, ErrInvalidStatus
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return CalibrationV2{}, err
	}
	defer tx.Rollback()
	c, err := scanCalibrationV2(tx.QueryRowContext(ctx, `SELECT `+calibrationV2Columns+` FROM calibration_v2 WHERE id=?`, id))
	if errors.Is(err, sql.ErrNoRows) {
		return CalibrationV2{}, ErrNotFound
	}
	if err != nil || c.Status == status {
		return c, err
	}
	if _, err := tx.ExecContext(ctx, `UPDATE calibration_v2 SET status=? WHERE id=?`, status, id); err != nil {
		return CalibrationV2{}, err
	}
	if err := s.logChange(ctx, tx, "calibration_v2", id, actorID, c.Status, status, reason); err != nil {
		return CalibrationV2{}, err
	}
	if err := tx.Commit(); err != nil {
		return CalibrationV2{}, err
	}
	c.Status = status
	return c, nil
}

func (s *Store) queryCalibrationsV2(ctx context.Context, where string, args ...any) ([]CalibrationV2, error) {
	rows, err := s.readDB.QueryContext(ctx, `SELECT `+calibrationV2Columns+` FROM calibration_v2 WHERE `+where, args...)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := make([]CalibrationV2, 0)
	for rows.Next() {
		c, err := scanCalibrationV2(rows)
		if err != nil {
			return nil, err
		}
		out = append(out, c)
	}
	return out, rows.Err()
}

func (s *Store) CalibrationsV2BySource(ctx context.Context, sourceFP string, includePending bool) ([]CalibrationV2, error) {
	return s.queryCalibrationsV2(ctx, `source_fingerprint=? AND `+servedFilter(includePending)+` ORDER BY created_at,id`, sourceFP)
}

func (s *Store) CalibrationsV2ByHashPrefix(ctx context.Context, prefix string, includePending bool) ([]CalibrationV2, error) {
	return s.queryCalibrationsV2(ctx, `source_fingerprint_hash>=? AND source_fingerprint_hash<? AND `+servedFilter(includePending)+
		` ORDER BY source_fingerprint,created_at,id`, prefix, prefixUpperBound(prefix))
}

func (s *Store) DumpCalibrationsV2Page(ctx context.Context, cursor string, limit int, publishedOnly bool) ([]CalibrationV2, string, error) {
	if limit < 1 || limit > MaxDumpPageSize {
		limit = MaxDumpPageSize
	}
	out, err := s.queryCalibrationsV2(ctx, `id>? AND `+servedFilter(!publishedOnly)+` ORDER BY id LIMIT ?`, cursor, limit+1)
	if err != nil {
		return nil, "", err
	}
	if len(out) > limit {
		return out[:limit], out[limit-1].ID, nil
	}
	return out, "", nil
}
