package store

import (
	"context"
	"crypto/sha256"
	"database/sql"
	"errors"
	"fmt"
	"strings"
)

const takedownSchema = `
CREATE TABLE IF NOT EXISTS takedown (
    id TEXT PRIMARY KEY,
    target_kind TEXT NOT NULL,
    target_id TEXT NOT NULL UNIQUE,
    natural_key_hash TEXT NOT NULL,
    fingerprint TEXT NOT NULL,
    case_ref TEXT NOT NULL,
    reason TEXT NOT NULL,
    actor_id TEXT NOT NULL,
    created_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_takedown_hash ON takedown(natural_key_hash);
CREATE INDEX IF NOT EXISTS idx_release_segment_id ON segment(fingerprint, id);
`

var ErrTakenDown = errors.New("this release span was permanently removed")

// A removal follows the actual release and interval. Changing the signing
// key, runtime, severity, category or action must not resurrect that span.
func spanHash(seg Segment) string {
	return fmt.Sprintf("%x", sha256.Sum256([]byte(fmt.Sprintf("%s:%d:%d", seg.Fingerprint, seg.StartMs, seg.EndMs))))
}

func titleHash(fp, scheme, externalID string) string {
	return fmt.Sprintf("%x", sha256.Sum256([]byte(fmt.Sprintf("title:%s:%s:%s", fp, scheme, externalID))))
}

func releaseTitleBlockHash(fp string) string {
	return fmt.Sprintf("%x", sha256.Sum256([]byte("release:"+fp)))
}

// Walk an immutable ID order in bounded pages, closing each cursor before
// mutating its rows. The enclosing transaction covers every page.
func visitTargets(ctx context.Context, tx *sql.Tx, fp string, ids []string, visit func(Segment) error) error {
	where := "fingerprint = ?"
	args := []any{fp}
	if len(ids) > 0 {
		where = "id IN (" + strings.Repeat("?,", len(ids)-1) + "?)"
		args = make([]any, len(ids))
		for i, id := range ids {
			args[i] = id
		}
	}
	cursor := ""
	for {
		rows, err := tx.QueryContext(ctx, `SELECT `+segmentColumns+` FROM segment WHERE `+where+` AND id > ? ORDER BY id LIMIT 256`, append(args, cursor)...)
		if err != nil {
			return err
		}
		page, err := scanSegments(rows)
		if err != nil {
			return err
		}
		for _, seg := range page {
			if err := visit(seg); err != nil {
				return err
			}
			cursor = seg.ID
		}
		if len(page) < 256 {
			return nil
		}
	}
}

// SetReleaseStatus applies the same per-segment quorum as SetStatus. Any
// failed check rolls back all changes, including the moderation log entries.
func (s *Store) SetReleaseStatus(ctx context.Context, fp, actor, from, status, reason string, quorum int) (int, error) {
	if (status != StatusApproved && status != StatusHidden) || (from != "" && !ValidStatus(from)) {
		return 0, ErrInvalidStatus
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return 0, err
	}
	defer tx.Rollback()
	updated := 0
	err = visitTargets(ctx, tx, fp, nil, func(seg Segment) error {
		if seg.Status == status || (from != "" && seg.Status != from) {
			return nil
		}
		if err := s.changeStatus(ctx, tx, seg.ID, actor, seg.Status, status, reason, quorum); err != nil {
			return err
		}
		updated++
		return nil
	})
	if err != nil {
		return 0, err
	}
	if err := tx.Commit(); err != nil {
		return 0, err
	}
	if updated > 0 {
		s.bumpCatalog()
	}
	return updated, nil
}

// Takedown removes the selected records rather than marking them hidden.
// Only an opaque reference and a short internal reason belong in the case log.
func (s *Store) Takedown(ctx context.Context, fp string, ids []string, actor, caseRef, reason string) (int, error) {
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return 0, err
	}
	defer tx.Rollback()
	removed := 0
	touchedFPs := map[string]bool{}
	err = visitTargets(ctx, tx, fp, ids, func(seg Segment) error {
		if _, err := tx.ExecContext(ctx, `INSERT INTO takedown
            (id,target_kind,target_id,natural_key_hash,fingerprint,case_ref,reason,actor_id,created_at)
            VALUES (?,'segment',?,?,?,?,?,?,?)`, newID(), seg.ID, spanHash(seg), seg.Fingerprint, caseRef, reason, actor, s.now().Unix()); err != nil {
			return err
		}
		for _, query := range []string{
			`DELETE FROM curator_endorsement WHERE segment_id=?`,
			`DELETE FROM vote WHERE segment_id=?`,
			`DELETE FROM segment WHERE id=?`,
		} {
			if _, err := tx.ExecContext(ctx, query, seg.ID); err != nil {
				return err
			}
		}
		if err := s.logChange(ctx, tx, "segment", seg.ID, actor, seg.Status, "removed", reason); err != nil {
			return err
		}
		touchedFPs[seg.Fingerprint] = true
		removed++
		return nil
	})
	if err != nil {
		return 0, err
	}
	if removed == 0 || (len(ids) > 0 && removed != len(ids)) {
		return 0, ErrNotFound
	}
	now := s.now().Unix()
	for tfp := range touchedFPs {
		var remaining bool
		if err := tx.QueryRowContext(ctx, `SELECT EXISTS(SELECT 1 FROM segment WHERE fingerprint=?)`, tfp).Scan(&remaining); err != nil {
			return 0, err
		}
		if remaining {
			continue
		}
		// A mapping becomes unusable when either release disappears. Log the
		// old status before deletion so mirrors can confirm a final withdrawal.
		const affected = ` WHERE source_fingerprint=? OR target_fingerprint=?`
		if _, err := tx.ExecContext(ctx, `INSERT INTO moderation_log
			(target_kind,target_id,actor_id,from_value,to_value,reason,created_at)
			SELECT 'calibration_v2',id,?,status,'removed',?,? FROM calibration_v2`+affected,
			actor, reason, now, tfp, tfp); err != nil {
			return 0, err
		}
		if _, err := tx.ExecContext(ctx, `DELETE FROM calibration_v2`+affected, tfp, tfp); err != nil {
			return 0, err
		}
		rows, err := tx.QueryContext(ctx, `SELECT `+releaseTitleColumns+` FROM release_title WHERE fingerprint=? ORDER BY id`, tfp)
		if err != nil {
			return 0, err
		}
		var links []ReleaseTitle
		for rows.Next() {
			rt, scanErr := scanReleaseTitle(rows)
			if scanErr != nil {
				rows.Close()
				return 0, scanErr
			}
			links = append(links, rt)
		}
		rowsErr := rows.Err()
		rows.Close()
		if rowsErr != nil {
			return 0, rowsErr
		}
		if len(links) > 0 {
			if _, err := tx.ExecContext(ctx, `DELETE FROM release_title WHERE fingerprint=?`, tfp); err != nil {
				return 0, err
			}
			for _, rt := range links {
				if _, err := tx.ExecContext(ctx, `INSERT OR IGNORE INTO takedown
					(id,target_kind,target_id,natural_key_hash,fingerprint,case_ref,reason,actor_id,created_at)
					VALUES (?,'release_title',?,?,?,?,?,?,?)`,
					newID(), rt.ID, titleHash(rt.Fingerprint, rt.Scheme, rt.ExternalID), rt.Fingerprint, caseRef, reason, actor, now); err != nil {
					return 0, err
				}
				if err := s.logChange(ctx, tx, "release_title", rt.ID, actor, rt.Status, "removed", reason); err != nil {
					return 0, err
				}
			}
		}
		if fp != "" {
			if _, err := tx.ExecContext(ctx, `INSERT OR IGNORE INTO takedown
				(id,target_kind,target_id,natural_key_hash,fingerprint,case_ref,reason,actor_id,created_at)
				VALUES (?,'release',?,?,?,?,?,?,?)`,
				newID(), "release:"+tfp, releaseTitleBlockHash(tfp), tfp, caseRef, reason, actor, now); err != nil {
				return 0, err
			}
		}
	}
	if err := tx.Commit(); err != nil {
		return 0, err
	}
	s.bumpCatalog()
	return removed, nil
}

// HasTakedowns lets the upstream distinguish an empty published dump after
// removals from an unexpectedly empty database without exporting case data.
func (s *Store) HasTakedowns(ctx context.Context) (bool, error) {
	var found bool
	err := s.readDB.QueryRowContext(ctx, `SELECT EXISTS(SELECT 1 FROM takedown)`).Scan(&found)
	return found, err
}
