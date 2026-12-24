package store

import (
	"context"
	"database/sql"
	"errors"
)

var (
	ErrSubmissionForbidden = errors.New("this key is not allowed to submit")
	ErrPendingQuota        = errors.New("new keys may have at most 3 pending releases and 600 pending rows; wait for moderation")
)

// All submission types share the same pending budget. A calibration belongs
// to its source release. A nil quota represents a trusted contributor.
type pendingQuota struct {
	releases map[string]bool
	rows     int
}

func (q *pendingQuota) add(fp string) {
	q.rows++
	q.releases[fp] = true
}

func (q *pendingQuota) check(fp string) error {
	if q != nil && (q.rows >= 600 || (!q.releases[fp] && len(q.releases) >= 3)) {
		return ErrPendingQuota
	}
	return nil
}

// Recheck trust and count pending rows inside the write transaction so a
// concurrent submission or trust change cannot race the admission decision.
func loadQuota(ctx context.Context, tx *sql.Tx, key string, verifiedOnly bool) (*pendingQuota, error) {
	trust, err := trustOf(ctx, tx, key)
	if err != nil {
		return nil, err
	}
	if trust == TrustModerator || trust == TrustVerified {
		return nil, nil
	}
	if trust != TrustNew || verifiedOnly {
		return nil, ErrSubmissionForbidden
	}
	rows, err := tx.QueryContext(ctx, `SELECT fingerprint FROM segment WHERE submitter_id=? AND status='pending'
        UNION ALL SELECT source_fingerprint FROM calibration WHERE submitter_id=? AND status='pending'
        UNION ALL SELECT source_fingerprint FROM calibration_v2 WHERE submitter_id=? AND status='pending'
        UNION ALL SELECT fingerprint FROM release_title WHERE submitter_id=? AND status='pending' LIMIT 600`, key, key, key, key)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	q := &pendingQuota{releases: make(map[string]bool)}
	for rows.Next() {
		var fp string
		if err := rows.Scan(&fp); err != nil {
			return nil, err
		}
		q.add(fp)
	}
	return q, rows.Err()
}

type SubmissionResult struct {
	Segment Segment
	Created bool
	Err     error
}

// SubmitSegments stores validated items in order, including retries in the
// same batch. A database failure rolls back the whole request. A policy
// rejection affects only that item and does not spend pending quota.
func (s *Store) SubmitSegments(ctx context.Context, key string, segments []Segment, verifiedOnly bool) ([]SubmissionResult, error) {
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return nil, err
	}
	defer tx.Rollback()
	quota, err := loadQuota(ctx, tx, key, verifiedOnly)
	if err != nil {
		return nil, err
	}
	results := make([]SubmissionResult, len(segments))
	for i, seg := range segments {
		seg.SubmitterID = key
		r := &results[i]
		r.Segment, r.Created, r.Err = s.insertSegment(ctx, tx, seg, quota)
		switch r.Err {
		case nil, ErrPendingQuota, ErrTakenDown, ErrStorageFull:
		default:
			return nil, r.Err
		}
	}
	return results, tx.Commit()
}
