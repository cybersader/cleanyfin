package store

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"regexp"
	"sort"
	"strings"
	"unicode"
	"unicode/utf8"

	"github.com/cybersader/cleanyfin/server/internal/signing"
)

// Curator profile bounds (R09).
const (
	MaxCuratorDisplayNameLen = 64
	MaxCuratorDescriptionLen = 200
	MaxSubscribedCurators    = 10
)

var curatorHandleRE = regexp.MustCompile(`^[a-z0-9][a-z0-9_-]{1,31}$`)

// Sentinel errors for R09 curator operations.
var (
	ErrInvalidCurator         = errors.New("store: invalid curator profile")
	ErrCuratorHandleTaken     = errors.New("store: curator handle already taken by another key")
	ErrCuratorHandleImmutable = errors.New("store: curator handle is immutable once registered")
	ErrCuratorNotRegistered   = errors.New("store: curator profile not registered")
	ErrSegmentNotApproved     = errors.New("store: only approved segments can be endorsed by a curator")
	ErrInvalidCursor          = errors.New("store: invalid pagination cursor")
)

// CuratorProfile is a verified/moderator signing key's public R09 namespace.
type CuratorProfile struct {
	CuratorID        string `json:"curatorId"`
	Handle           string `json:"handle"`
	DisplayName      string `json:"displayName"`
	Description      string `json:"description"`
	Trust            string `json:"trust,omitempty"`
	EndorsementCount int    `json:"endorsementCount,omitempty"`
	UpdatedAt        int64  `json:"updatedAt"`
}

// CuratorEndorsement links a curator's namespace to an approved segment,
// optionally with a curator lock (R09 precedence: locked > endorsed > community).
type CuratorEndorsement struct {
	CuratorID string `json:"curatorId"`
	SegmentID string `json:"segmentId"`
	Locked    bool   `json:"locked"`
	CreatedAt int64  `json:"createdAt"`
}

const curatorSchema = `
CREATE TABLE IF NOT EXISTS curator_profile (
  curator_id   TEXT    PRIMARY KEY,
  handle       TEXT    NOT NULL UNIQUE,
  display_name TEXT    NOT NULL,
  description  TEXT    NOT NULL DEFAULT '',
  trust        TEXT    NOT NULL DEFAULT '',
  updated_at   INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS curator_endorsement (
  curator_id TEXT    NOT NULL,
  segment_id TEXT    NOT NULL,
  locked     INTEGER NOT NULL DEFAULT 0,
  created_at INTEGER NOT NULL,
  PRIMARY KEY (curator_id, segment_id)
);
CREATE INDEX IF NOT EXISTS idx_curator_endorsement_segment ON curator_endorsement(segment_id);
`

// effectiveCuratorTrustSQL resolves a curator's trust level on both upstream
// hubs (from the live submitter table) and synced mirrors (from the mirrored
// curator_profile.trust column, because mirrors do not carry submitter rows).
const effectiveCuratorTrustSQL = `CASE
  WHEN EXISTS (SELECT 1 FROM sqlite_master WHERE type='table' AND name='mirror_meta')
  THEN cp.trust
  ELSE COALESCE(sub.trust, 'new')
END`

func (s *Store) migrateCurators(ctx context.Context) error {
	if _, err := s.db.ExecContext(ctx, curatorSchema); err != nil {
		return fmt.Errorf("migrate curators: %w", err)
	}
	// Backfill trust column on existing pre-trust curator_profile tables.
	rows, err := s.db.QueryContext(ctx, `PRAGMA table_info(curator_profile)`)
	if err != nil {
		return fmt.Errorf("inspect curator_profile: %w", err)
	}
	hasTrust := false
	for rows.Next() {
		var cid int
		var name, ctype string
		var notnull, pk int
		var dflt sql.NullString
		if err := rows.Scan(&cid, &name, &ctype, &notnull, &dflt, &pk); err != nil {
			rows.Close()
			return fmt.Errorf("scan curator_profile columns: %w", err)
		}
		if name == "trust" {
			hasTrust = true
		}
	}
	if err := rows.Err(); err != nil {
		rows.Close()
		return err
	}
	rows.Close()
	if !hasTrust {
		if _, err := s.db.ExecContext(ctx, `ALTER TABLE curator_profile ADD COLUMN trust TEXT NOT NULL DEFAULT ''`); err != nil {
			return fmt.Errorf("add curator_profile.trust: %w", err)
		}
	}
	return nil
}

// ValidCuratorHandle reports whether h matches ^[a-z0-9][a-z0-9_-]{1,31}$.
func ValidCuratorHandle(h string) bool { return curatorHandleRE.MatchString(h) }

func singleLineUTF8(s string, minRunes, maxRunes int) bool {
	if !utf8.ValidString(s) {
		return false
	}
	count := 0
	for _, r := range s {
		if unicode.IsControl(r) || unicode.Is(unicode.Cf, r) {
			return false
		}
		count++
	}
	return count >= minRunes && count <= maxRunes
}

// ValidateCuratorProfile enforces structural and length bounds on a curator profile.
func ValidateCuratorProfile(p CuratorProfile) error {
	if !signing.ValidKeyID(p.CuratorID) {
		return fmt.Errorf("%w: curatorId must be ed25519:<32 lowercase hex>", ErrInvalidCurator)
	}
	if !ValidCuratorHandle(p.Handle) {
		return fmt.Errorf("%w: handle must be 2-32 lowercase letters, digits, '-' or '_'", ErrInvalidCurator)
	}
	if !singleLineUTF8(strings.TrimSpace(p.DisplayName), 1, MaxCuratorDisplayNameLen) {
		return fmt.Errorf("%w: displayName must be 1-%d single-line UTF-8 characters without control or formatting chars", ErrInvalidCurator, MaxCuratorDisplayNameLen)
	}
	if !singleLineUTF8(strings.TrimSpace(p.Description), 0, MaxCuratorDescriptionLen) {
		return fmt.Errorf("%w: description must be at most %d single-line UTF-8 characters without control or formatting chars", ErrInvalidCurator, MaxCuratorDescriptionLen)
	}
	return nil
}

// UpsertCuratorProfile creates or updates a curator profile for curatorID.
// Handles are immutable once registered so subscribers can never be hijacked
// via handle release and re-registration.
func (s *Store) UpsertCuratorProfile(ctx context.Context, p CuratorProfile) (CuratorProfile, error) {
	p.DisplayName = strings.TrimSpace(p.DisplayName)
	p.Description = strings.TrimSpace(p.Description)
	if err := ValidateCuratorProfile(p); err != nil {
		return CuratorProfile{}, err
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return CuratorProfile{}, err
	}
	defer tx.Rollback()

	var existingHandle string
	err = tx.QueryRowContext(ctx, `SELECT handle FROM curator_profile WHERE curator_id = ?`, p.CuratorID).Scan(&existingHandle)
	exists := false
	if err == nil {
		exists = true
		if existingHandle != p.Handle {
			return CuratorProfile{}, ErrCuratorHandleImmutable
		}
	} else if !errors.Is(err, sql.ErrNoRows) {
		return CuratorProfile{}, err
	}

	var owner string
	err = tx.QueryRowContext(ctx, `SELECT curator_id FROM curator_profile WHERE handle = ?`, p.Handle).Scan(&owner)
	if err == nil && owner != p.CuratorID {
		return CuratorProfile{}, ErrCuratorHandleTaken
	}
	if err != nil && !errors.Is(err, sql.ErrNoRows) {
		return CuratorProfile{}, err
	}

	if !exists {
		if err := s.checkSize(ctx, tx); err != nil {
			return CuratorProfile{}, err
		}
	}

	p.UpdatedAt = s.now().Unix()
	if _, err := tx.ExecContext(ctx, `
		INSERT INTO curator_profile (curator_id, handle, display_name, description, updated_at)
		VALUES (?, ?, ?, ?, ?)
		ON CONFLICT(curator_id) DO UPDATE SET
			display_name = excluded.display_name,
			description = excluded.description,
			updated_at = excluded.updated_at`,
		p.CuratorID, p.Handle, p.DisplayName, p.Description, p.UpdatedAt); err != nil {
		return CuratorProfile{}, err
	}
	if err := tx.Commit(); err != nil {
		return CuratorProfile{}, err
	}
	return p, nil
}

// ListCurators returns all active (verified or moderator) curator profiles ordered by handle.
func (s *Store) ListCurators(ctx context.Context) ([]CuratorProfile, error) {
	query := fmt.Sprintf(`
		SELECT cp.curator_id, cp.handle, cp.display_name, cp.description, cp.updated_at,
		       %s AS trust,
		       (SELECT COUNT(*) FROM curator_endorsement ce
		         JOIN segment seg ON seg.id = ce.segment_id
		        WHERE ce.curator_id = cp.curator_id AND seg.status = 'approved') AS cnt
		FROM curator_profile cp
		LEFT JOIN submitter sub ON sub.id = cp.curator_id
		WHERE (%s) IN ('verified', 'moderator')
		ORDER BY cp.handle ASC`, effectiveCuratorTrustSQL, effectiveCuratorTrustSQL)
	rows, err := s.readDB.QueryContext(ctx, query)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := make([]CuratorProfile, 0)
	for rows.Next() {
		var p CuratorProfile
		if err := rows.Scan(&p.CuratorID, &p.Handle, &p.DisplayName, &p.Description, &p.UpdatedAt, &p.Trust, &p.EndorsementCount); err != nil {
			return nil, err
		}
		out = append(out, p)
	}
	return out, rows.Err()
}

// GetCurator looks up an active (verified or moderator) curator profile by handle or ed25519 key id.
func (s *Store) GetCurator(ctx context.Context, handleOrID string) (CuratorProfile, error) {
	query := fmt.Sprintf(`
		SELECT cp.curator_id, cp.handle, cp.display_name, cp.description, cp.updated_at,
		       %s AS trust,
		       (SELECT COUNT(*) FROM curator_endorsement ce
		         JOIN segment seg ON seg.id = ce.segment_id
		        WHERE ce.curator_id = cp.curator_id AND seg.status = 'approved') AS cnt
		FROM curator_profile cp
		LEFT JOIN submitter sub ON sub.id = cp.curator_id
		WHERE (cp.handle = ? OR cp.curator_id = ?) AND (%s) IN ('verified', 'moderator')
		LIMIT 1`, effectiveCuratorTrustSQL, effectiveCuratorTrustSQL)
	var p CuratorProfile
	err := s.readDB.QueryRowContext(ctx, query, handleOrID, handleOrID).Scan(
		&p.CuratorID, &p.Handle, &p.DisplayName, &p.Description, &p.UpdatedAt, &p.Trust, &p.EndorsementCount)
	if errors.Is(err, sql.ErrNoRows) {
		return CuratorProfile{}, ErrNotFound
	}
	return p, err
}

// ResolveCurators resolves handles or ed25519 key ids to active (verified or moderator)
// curator profiles. Returns ErrNotFound if any entry does not exist or is inactive.
func (s *Store) ResolveCurators(ctx context.Context, refs []string) ([]CuratorProfile, error) {
	out := make([]CuratorProfile, 0, len(refs))
	seen := make(map[string]struct{}, len(refs))
	for _, ref := range refs {
		p, err := s.GetCurator(ctx, ref)
		if err != nil {
			return nil, fmt.Errorf("%w: %s", err, ref)
		}
		if _, dup := seen[p.CuratorID]; dup {
			continue
		}
		seen[p.CuratorID] = struct{}{}
		out = append(out, p)
	}
	return out, nil
}

// SetCuratorEndorsement adds/updates (when endorse=true) or removes (endorse=false)
// a curator's endorsement on an approved segment, logging to moderation_log.
// actorID records who performed the action (either curatorID or a moderator removing it).
func (s *Store) SetCuratorEndorsement(ctx context.Context, actorID, curatorID, segmentID string, endorse, locked bool) (CuratorEndorsement, bool, error) {
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return CuratorEndorsement{}, false, err
	}
	defer tx.Rollback()

	var hasProfile int
	if err := tx.QueryRowContext(ctx, `SELECT COUNT(*) FROM curator_profile WHERE curator_id = ?`, curatorID).Scan(&hasProfile); err != nil {
		return CuratorEndorsement{}, false, err
	}
	if hasProfile == 0 {
		return CuratorEndorsement{}, false, ErrCuratorNotRegistered
	}

	var segStatus string
	err = tx.QueryRowContext(ctx, `SELECT status FROM segment WHERE id = ?`, segmentID).Scan(&segStatus)
	if errors.Is(err, sql.ErrNoRows) {
		return CuratorEndorsement{}, false, ErrNotFound
	}
	if err != nil {
		return CuratorEndorsement{}, false, err
	}
	if endorse && segStatus != StatusApproved {
		return CuratorEndorsement{}, false, ErrSegmentNotApproved
	}

	var prevLocked int
	hadPrev := true
	err = tx.QueryRowContext(ctx, `SELECT locked FROM curator_endorsement WHERE curator_id = ? AND segment_id = ?`, curatorID, segmentID).Scan(&prevLocked)
	if errors.Is(err, sql.ErrNoRows) {
		hadPrev = false
	} else if err != nil {
		return CuratorEndorsement{}, false, err
	}

	now := s.now().Unix()
	reason := ""
	if actorID != curatorID {
		reason = "curator:" + curatorID
	}
	if !endorse {
		if !hadPrev {
			return CuratorEndorsement{CuratorID: curatorID, SegmentID: segmentID}, false, nil
		}
		if _, err := tx.ExecContext(ctx, `DELETE FROM curator_endorsement WHERE curator_id = ? AND segment_id = ?`, curatorID, segmentID); err != nil {
			return CuratorEndorsement{}, false, err
		}
		fromVal := "endorsed"
		if prevLocked != 0 {
			fromVal = "locked"
		}
		if _, err := tx.ExecContext(ctx,
			`INSERT INTO moderation_log (target_kind, target_id, actor_id, from_value, to_value, reason, created_at)
			 VALUES ('curator_endorsement', ?, ?, ?, 'removed', ?, ?)`,
			segmentID, actorID, fromVal, reason, now); err != nil {
			return CuratorEndorsement{}, false, err
		}
		if err := tx.Commit(); err != nil {
			return CuratorEndorsement{}, false, err
		}
		return CuratorEndorsement{CuratorID: curatorID, SegmentID: segmentID}, true, nil
	}

	if !hadPrev {
		if err := s.checkSize(ctx, tx); err != nil {
			return CuratorEndorsement{}, false, err
		}
	}
	lockInt := 0
	toVal := "endorsed"
	if locked {
		lockInt = 1
		toVal = "locked"
	}
	fromVal := "none"
	if hadPrev {
		if prevLocked != 0 {
			fromVal = "locked"
		} else {
			fromVal = "endorsed"
		}
	}
	if _, err := tx.ExecContext(ctx, `
		INSERT INTO curator_endorsement (curator_id, segment_id, locked, created_at)
		VALUES (?, ?, ?, ?)
		ON CONFLICT(curator_id, segment_id) DO UPDATE SET locked = excluded.locked`,
		curatorID, segmentID, lockInt, now); err != nil {
		return CuratorEndorsement{}, false, err
	}
	if fromVal != toVal {
		if _, err := tx.ExecContext(ctx,
			`INSERT INTO moderation_log (target_kind, target_id, actor_id, from_value, to_value, reason, created_at)
			 VALUES ('curator_endorsement', ?, ?, ?, ?, ?, ?)`,
			segmentID, actorID, fromVal, toVal, reason, now); err != nil {
			return CuratorEndorsement{}, false, err
		}
	}
	if err := tx.Commit(); err != nil {
		return CuratorEndorsement{}, false, err
	}
	return CuratorEndorsement{CuratorID: curatorID, SegmentID: segmentID, Locked: locked, CreatedAt: now}, !hadPrev, nil
}

// AnnotateSegmentsWithCurators attaches R09 provenance (EndorsedBy handles and
// CuratorLocked) from the subscribed curators onto approved segments. Non-approved
// segments (such as segments demoted back to pending) never carry curator
// endorsements or locks and are excluded when curatorsOnly is true.
func (s *Store) AnnotateSegmentsWithCurators(ctx context.Context, segs []Segment, curators []CuratorProfile, curatorsOnly bool) ([]Segment, error) {
	if len(segs) == 0 || len(curators) == 0 {
		if curatorsOnly {
			return make([]Segment, 0), nil
		}
		return segs, nil
	}

	handleByID := make(map[string]string, len(curators))
	curatorArgs := make([]any, 0, len(curators))
	cPlaceholders := make([]string, 0, len(curators))
	for _, c := range curators {
		handleByID[c.CuratorID] = c.Handle
		curatorArgs = append(curatorArgs, c.CuratorID)
		cPlaceholders = append(cPlaceholders, "?")
	}

	segIDs := make([]string, 0, len(segs))
	seenSeg := make(map[string]struct{}, len(segs))
	for _, seg := range segs {
		if seg.Status != StatusApproved {
			continue
		}
		if _, dup := seenSeg[seg.ID]; dup {
			continue
		}
		seenSeg[seg.ID] = struct{}{}
		segIDs = append(segIDs, seg.ID)
	}

	type prov struct {
		handles []string
		ids     []string
		locked  bool
	}
	bySeg := make(map[string]*prov)

	// Chunk segment IDs to stay well below SQLite's max bind variable limit.
	const segChunkSize = 500
	cClause := strings.Join(cPlaceholders, ",")
	for start := 0; start < len(segIDs); start += segChunkSize {
		end := start + segChunkSize
		if end > len(segIDs) {
			end = len(segIDs)
		}
		chunk := segIDs[start:end]
		sPlaceholders := make([]string, len(chunk))
		args := make([]any, 0, len(curatorArgs)+len(chunk))
		args = append(args, curatorArgs...)
		for i, id := range chunk {
			sPlaceholders[i] = "?"
			args = append(args, id)
		}
		query := fmt.Sprintf(
			`SELECT ce.segment_id, ce.curator_id, ce.locked
			 FROM curator_endorsement ce
			 JOIN segment seg ON seg.id = ce.segment_id AND seg.status = 'approved'
			 WHERE ce.curator_id IN (%s) AND ce.segment_id IN (%s)`,
			cClause,
			strings.Join(sPlaceholders, ","),
		)
		rows, err := s.readDB.QueryContext(ctx, query, args...)
		if err != nil {
			return nil, err
		}
		for rows.Next() {
			var segID, curID string
			var locked int
			if err := rows.Scan(&segID, &curID, &locked); err != nil {
				rows.Close()
				return nil, err
			}
			p := bySeg[segID]
			if p == nil {
				p = &prov{}
				bySeg[segID] = p
			}
			if h, ok := handleByID[curID]; ok {
				p.handles = append(p.handles, h)
				p.ids = append(p.ids, curID)
			}
			if locked != 0 {
				p.locked = true
			}
		}
		if err := rows.Err(); err != nil {
			rows.Close()
			return nil, err
		}
		rows.Close()
	}

	for _, p := range bySeg {
		sort.Strings(p.handles)
		sort.Strings(p.ids)
	}

	out := make([]Segment, 0, len(segs))
	for _, seg := range segs {
		if seg.Status != StatusApproved {
			if curatorsOnly {
				continue
			}
			out = append(out, seg)
			continue
		}
		p := bySeg[seg.ID]
		if p == nil {
			if curatorsOnly {
				continue
			}
			out = append(out, seg)
			continue
		}
		seg.EndorsedBy = p.handles
		seg.EndorsedByIDs = p.ids
		seg.CuratorLocked = p.locked
		out = append(out, seg)
	}
	return out, nil
}

// DumpCuratorsPage serves active (verified or moderator) curator profiles in
// curator_id order for mirrors and auditors.
func (s *Store) DumpCuratorsPage(ctx context.Context, cursor string, limit int) ([]CuratorProfile, string, error) {
	if limit < 1 || limit > MaxDumpPageSize {
		limit = MaxDumpPageSize
	}
	query := fmt.Sprintf(`
		SELECT cp.curator_id, cp.handle, cp.display_name, cp.description, %s AS trust, cp.updated_at
		FROM curator_profile cp
		LEFT JOIN submitter sub ON sub.id = cp.curator_id
		WHERE (%s) IN ('verified', 'moderator')
		  AND cp.curator_id > ?
		ORDER BY cp.curator_id ASC
		LIMIT ?`, effectiveCuratorTrustSQL, effectiveCuratorTrustSQL)
	rows, err := s.readDB.QueryContext(ctx, query, cursor, limit+1)
	if err != nil {
		return nil, "", err
	}
	defer rows.Close()
	all := make([]CuratorProfile, 0)
	for rows.Next() {
		var p CuratorProfile
		if err := rows.Scan(&p.CuratorID, &p.Handle, &p.DisplayName, &p.Description, &p.Trust, &p.UpdatedAt); err != nil {
			return nil, "", err
		}
		all = append(all, p)
	}
	if err := rows.Err(); err != nil {
		return nil, "", err
	}
	var next string
	if len(all) > limit {
		all = all[:limit]
		next = all[len(all)-1].CuratorID
	}
	return all, next, nil
}

// DumpCuratorEndorsementsPage serves active curator endorsements on approved
// segments in composite key order (cursor format: "<curatorId>|<segmentId>").
func (s *Store) DumpCuratorEndorsementsPage(ctx context.Context, cursor string, limit int) ([]CuratorEndorsement, string, error) {
	if limit < 1 || limit > MaxDumpPageSize {
		limit = MaxDumpPageSize
	}
	var curAfter, segAfter string
	if cursor != "" {
		parts := strings.SplitN(cursor, "|", 2)
		if len(parts) != 2 || parts[0] == "" || parts[1] == "" {
			return nil, "", ErrInvalidCursor
		}
		curAfter, segAfter = parts[0], parts[1]
	}
	query := fmt.Sprintf(`
		SELECT ce.curator_id, ce.segment_id, ce.locked, ce.created_at
		FROM curator_endorsement ce
		JOIN curator_profile cp ON cp.curator_id = ce.curator_id
		JOIN segment seg ON seg.id = ce.segment_id AND seg.status = 'approved'
		LEFT JOIN submitter sub ON sub.id = ce.curator_id
		WHERE (%s) IN ('verified', 'moderator')
		  AND (ce.curator_id > ? OR (ce.curator_id = ? AND ce.segment_id > ?))
		ORDER BY ce.curator_id ASC, ce.segment_id ASC
		LIMIT ?`, effectiveCuratorTrustSQL)
	rows, err := s.readDB.QueryContext(ctx, query, curAfter, curAfter, segAfter, limit+1)
	if err != nil {
		return nil, "", err
	}
	defer rows.Close()
	all := make([]CuratorEndorsement, 0)
	for rows.Next() {
		var e CuratorEndorsement
		var locked int
		if err := rows.Scan(&e.CuratorID, &e.SegmentID, &locked, &e.CreatedAt); err != nil {
			return nil, "", err
		}
		e.Locked = locked != 0
		all = append(all, e)
	}
	if err := rows.Err(); err != nil {
		return nil, "", err
	}
	var next string
	if len(all) > limit {
		all = all[:limit]
		last := all[len(all)-1]
		next = last.CuratorID + "|" + last.SegmentID
	}
	return all, next, nil
}
