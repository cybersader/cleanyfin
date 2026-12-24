// Package store is the SQLite persistence layer for cleanyfin segments.
//
// SQLite in WAL mode is the zero-ops default (use hubctl backup). A single
// open connection serializes writes (SQLite is single-writer); this is ample at
// v1 scale — graduate to Postgres only at SponsorBlock scale (tech-stack).
//
// Moderation model: every segment is 'pending' until a moderator approves it.
// Votes are recorded per signing key and tallied, but no vote ever changes a
// segment's status; only a moderator can change status, and normally taking
// an approved segment down also needs a quorum of verified voters.
package store

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"database/sql"
	"encoding/hex"
	"errors"
	"fmt"
	"strings"
	"sync/atomic"
	"time"

	_ "modernc.org/sqlite"
)

// Segment statuses.
const (
	StatusPending  = "pending"  // submitted, not served by default
	StatusApproved = "approved" // vetted by a moderator, served by default
	StatusHidden   = "hidden"   // taken down by a moderator, never served (still in the dump)
)

// Trust levels of a signing key. A key with no submitter row is TrustNew.
const (
	TrustBanned    = "banned"    // may not submit or vote
	TrustNew       = "new"       // default; votes are recorded but never count toward quorum
	TrustVerified  = "verified"  // assigned by a moderator; votes count toward quorum
	TrustModerator = "moderator" // from CLEANYFIN_MODERATOR_KEYS only; may change status and trust
)

// ConfigActor is the actor recorded in the moderation log for changes made
// from configuration (CLEANYFIN_MODERATOR_KEYS) at startup.
const ConfigActor = "config"

// MaxDumpPageSize caps a dump page whatever the caller asks for, so a dump
// request never materializes more than this many rows.
const MaxDumpPageSize = 1000

// Sentinel errors.
var (
	ErrNotFound         = errors.New("store: not found")
	ErrStorageFull      = errors.New("store: database size limit reached")
	ErrQuorumNotMet     = errors.New("store: verified-voter quorum not reached")
	ErrInvalidStatus    = errors.New("store: invalid status")
	ErrInvalidTrust     = errors.New("store: invalid trust level")
	ErrModeratorManaged = errors.New("store: moderator trust is managed by configuration")
)

// QuorumError reports why a moderator could not take an approved segment down.
// errors.Is(err, ErrQuorumNotMet) is true for it.
type QuorumError struct {
	Required          int
	VerifiedDownvotes int
	VerifiedUpvotes   int
}

func (e *QuorumError) Error() string {
	return fmt.Sprintf("store: verified-voter quorum not reached: need at least %d verified downvotes and more downvotes than upvotes, have %d down / %d up",
		e.Required, e.VerifiedDownvotes, e.VerifiedUpvotes)
}

func (e *QuorumError) Unwrap() error { return ErrQuorumNotMet }

// Options tune a Store.
type Options struct {
	// MaxBytes makes InsertSegment and Vote fail with ErrStorageFull once the
	// database holds this many bytes (page_count * page_size). 0 disables the
	// guard. Moderator actions are exempt so a full hub can still be cleaned.
	MaxBytes int64
	// Now overrides the clock (tests). nil means time.Now.
	Now func() time.Time
}

// Store wraps the database handle. Writes are serialized through db (max 1
// open connection); reads run concurrently against readDB in WAL mode so
// read endpoints never stall behind a long-running write transaction such as
// a periodic mirror sync.
type Store struct {
	db         *sql.DB
	readDB     *sql.DB
	maxBytes   int64
	now        func() time.Time
	catalogGen atomic.Uint64
}

// CatalogGeneration monotonically increases whenever an approved segment or
// release title set may have changed, allowing HTTP catalog caches to
// revalidate without hitting SQLite.
func (s *Store) CatalogGeneration() uint64 { return s.catalogGen.Load() }

func (s *Store) bumpCatalog() { s.catalogGen.Add(1) }

// Segment is one crowdsourced tagged span. Times are integer milliseconds,
// release-relative (decision R04); the rich taxonomy lives here, not in
// Jellyfin's coarse enum (R14 correction).
type Segment struct {
	ID          string `json:"id"`
	Fingerprint string `json:"fingerprint"` // release fingerprint (moviehash or item key, R04)
	DurationMs  int64  `json:"durationMs"`
	StartMs     int64  `json:"startMs"`
	EndMs       int64  `json:"endMs"`
	Category    string `json:"category"` // fixed taxonomy (R05)
	Severity    int    `json:"severity"` // 0-3 (R05)
	Action      string `json:"action"`   // mute|skip|mark (R05/R06)
	SubmitterID string `json:"submitterId"`
	// Votes is the net score from every non-banned key. Informational only:
	// keys are free to create, so it never drives status.
	Votes int `json:"votes"`
	// VerifiedUpvotes and VerifiedDownvotes count distinct verified or moderator
	// keys, evaluated against their current trust.
	VerifiedUpvotes   int    `json:"verifiedUpvotes"`
	VerifiedDownvotes int    `json:"verifiedDownvotes"`
	Status            string `json:"status"` // pending | approved | hidden
	CreatedAt         int64  `json:"createdAt"`
	// EndorsedBy, EndorsedByIDs, and CuratorLocked are populated only when a lookup specifies ?curators=... (R09).
	EndorsedBy    []string `json:"endorsedBy,omitempty"`
	EndorsedByIDs []string `json:"endorsedByIds,omitempty"`
	CuratorLocked bool     `json:"curatorLocked,omitempty"`
}

// Tally is the vote state of one segment after a vote.
type Tally struct {
	SegmentID         string `json:"segmentId"`
	Votes             int    `json:"votes"`
	VerifiedUpvotes   int    `json:"verifiedUpvotes"`
	VerifiedDownvotes int    `json:"verifiedDownvotes"`
	Status            string `json:"status"`
}

const schema = `
CREATE TABLE IF NOT EXISTS segment (
  id           TEXT    PRIMARY KEY,
  fingerprint  TEXT    NOT NULL,
  duration_ms  INTEGER NOT NULL,
  start_ms     INTEGER NOT NULL,
  end_ms       INTEGER NOT NULL,
  category     TEXT    NOT NULL,
  severity     INTEGER NOT NULL,
  action       TEXT    NOT NULL,
  submitter_id TEXT    NOT NULL,
  votes        INTEGER NOT NULL DEFAULT 0,
  status       TEXT    NOT NULL DEFAULT 'pending',
  created_at   INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_segment_fingerprint ON segment(fingerprint);
CREATE INDEX IF NOT EXISTS idx_pending_segment ON segment(submitter_id, fingerprint) WHERE status = 'pending';
CREATE INDEX IF NOT EXISTS idx_published_segment ON segment(id) WHERE status <> 'pending';

CREATE TABLE IF NOT EXISTS vote (
  segment_id   TEXT    NOT NULL,
  submitter_id TEXT    NOT NULL,
  value        INTEGER NOT NULL,
  created_at   INTEGER NOT NULL,
  PRIMARY KEY (segment_id, submitter_id)
);
CREATE INDEX IF NOT EXISTS idx_vote_submitter ON vote(submitter_id);

-- Trust assigned to a signing key ("ed25519:<32 hex>"). No row means 'new'.
-- 'moderator' rows are written only from CLEANYFIN_MODERATOR_KEYS at startup.
CREATE TABLE IF NOT EXISTS submitter (
  id         TEXT    PRIMARY KEY,
  trust      TEXT    NOT NULL CHECK (trust IN ('banned','new','verified','moderator')),
  updated_at INTEGER NOT NULL
);

-- Append-only record of every status and trust change.
CREATE TABLE IF NOT EXISTS moderation_log (
  seq         INTEGER PRIMARY KEY AUTOINCREMENT,
  target_kind TEXT    NOT NULL,
  target_id   TEXT    NOT NULL,
  actor_id    TEXT    NOT NULL,
  from_value  TEXT    NOT NULL,
  to_value    TEXT    NOT NULL,
  reason      TEXT    NOT NULL DEFAULT '',
  created_at  INTEGER NOT NULL
);
`

// Open opens (creating if needed) the SQLite database in WAL mode and applies
// the schema. modernc.org/sqlite is pure Go, so no CGo/libc is required.
func Open(path string) (*Store, error) { return OpenWithOptions(path, Options{}) }

// OpenWithOptions is Open with tuning options.
func OpenWithOptions(path string, opts Options) (*Store, error) {
	dsn := fmt.Sprintf("file:%s?_pragma=journal_mode(WAL)&_pragma=busy_timeout(5000)&_pragma=foreign_keys(on)", path)
	db, err := sql.Open("sqlite", dsn)
	if err != nil {
		return nil, err
	}
	db.SetMaxOpenConns(1) // serialize writes; SQLite is single-writer
	if _, err := db.Exec(schema + takedownSchema); err != nil {
		db.Close()
		return nil, err
	}
	now := opts.Now
	if now == nil {
		now = time.Now
	}
	s := &Store{db: db, readDB: db, maxBytes: opts.MaxBytes, now: now}
	if err := s.migrate(context.Background()); err != nil {
		db.Close()
		return nil, err
	}
	if path != ":memory:" && !strings.HasPrefix(path, "file::memory:") {
		readDSN := fmt.Sprintf("file:%s?_pragma=busy_timeout(5000)&_pragma=query_only(on)", path)
		readDB, err := sql.Open("sqlite", readDSN)
		if err != nil {
			db.Close()
			return nil, err
		}
		readDB.SetMaxOpenConns(4)
		readDB.SetMaxIdleConns(4)
		if err := readDB.PingContext(context.Background()); err != nil {
			readDB.Close()
			db.Close()
			return nil, err
		}
		s.readDB = readDB
	}
	return s, nil
}

func (s *Store) Close() error {
	var readErr error
	if s.readDB != nil && s.readDB != s.db {
		readErr = s.readDB.Close()
	}
	return errors.Join(readErr, s.db.Close())
}

func (s *Store) Ping(ctx context.Context) error { return s.readDB.PingContext(ctx) }

// migrate brings databases created by older versions up to the current schema.
// Runs on every Open; idempotent.
//   - fingerprint_hash (SHA-256 of the fingerprint) backs the k-anonymity
//     hash-prefix query (R08); existing rows are backfilled.
//   - verified_up / verified_down cache the verified-voter tallies.
//
// Existing segments keep their stored status, which for every pre-moderation
// row is 'pending': nothing becomes served until a moderator approves it.
func (s *Store) migrate(ctx context.Context) error {
	for _, c := range []struct{ name, ddl string }{
		{"fingerprint_hash", `ALTER TABLE segment ADD COLUMN fingerprint_hash TEXT NOT NULL DEFAULT ''`},
		{"verified_up", `ALTER TABLE segment ADD COLUMN verified_up INTEGER NOT NULL DEFAULT 0`},
		{"verified_down", `ALTER TABLE segment ADD COLUMN verified_down INTEGER NOT NULL DEFAULT 0`},
	} {
		has, err := s.hasColumn(ctx, "segment", c.name)
		if err != nil {
			return err
		}
		if !has {
			if _, err := s.db.ExecContext(ctx, c.ddl); err != nil {
				return fmt.Errorf("migrate %s: %w", c.name, err)
			}
		}
	}
	if _, err := s.db.ExecContext(ctx, `CREATE INDEX IF NOT EXISTS idx_segment_fp_hash ON segment(fingerprint_hash)`); err != nil {
		return err
	}
	if _, err := s.db.ExecContext(ctx,
		`CREATE INDEX IF NOT EXISTS idx_segment_natural_key_v2 ON segment(fingerprint, duration_ms, start_ms, end_ms, category, severity, action, submitter_id)`); err != nil {
		return err
	}
	if _, err := s.db.ExecContext(ctx, releaseTitleSchema); err != nil {
		return fmt.Errorf("migrate release titles: %w", err)
	}
	if err := s.migrateCalibrations(ctx); err != nil {
		return err
	}
	if _, err := s.db.ExecContext(ctx, calibrationV2Schema); err != nil {
		return fmt.Errorf("migrate v2 calibrations: %w", err)
	}
	if err := s.migrateCurators(ctx); err != nil {
		return err
	}
	rows, err := s.db.QueryContext(ctx, `SELECT id, fingerprint FROM segment WHERE fingerprint_hash = ''`)
	if err != nil {
		return err
	}
	type row struct{ id, fp string }
	var todo []row
	for rows.Next() {
		var r row
		if err := rows.Scan(&r.id, &r.fp); err != nil {
			rows.Close()
			return err
		}
		todo = append(todo, r)
	}
	rows.Close()
	if err := rows.Err(); err != nil {
		return err
	}
	for _, r := range todo {
		if _, err := s.db.ExecContext(ctx, `UPDATE segment SET fingerprint_hash = ? WHERE id = ?`, HashFingerprint(r.fp), r.id); err != nil {
			return err
		}
	}
	return nil
}

func (s *Store) hasColumn(ctx context.Context, table, column string) (bool, error) {
	var n int
	err := s.db.QueryRowContext(ctx, `SELECT COUNT(*) FROM pragma_table_info(?) WHERE name = ?`, table, column).Scan(&n)
	return n > 0, err
}

func newID() string {
	b := make([]byte, 16)
	_, _ = rand.Read(b)
	return hex.EncodeToString(b)
}

// HashFingerprint returns the lowercase-hex SHA-256 of a fingerprint. Clients
// query by a short prefix of this so the server never learns the exact title.
func HashFingerprint(fp string) string {
	sum := sha256.Sum256([]byte(fp))
	return hex.EncodeToString(sum[:])
}

// SizeBytes returns the logical database size, page_count * page_size, which
// includes pages still in the WAL.
func (s *Store) SizeBytes(ctx context.Context) (int64, error) {
	return sizeBytes(ctx, s.db)
}

type queryer interface {
	QueryRowContext(ctx context.Context, query string, args ...any) *sql.Row
}

func sizeBytes(ctx context.Context, q queryer) (int64, error) {
	var pages, pageSize int64
	if err := q.QueryRowContext(ctx, `PRAGMA page_count`).Scan(&pages); err != nil {
		return 0, err
	}
	if err := q.QueryRowContext(ctx, `PRAGMA page_size`).Scan(&pageSize); err != nil {
		return 0, err
	}
	return pages * pageSize, nil
}

// checkSize enforces Options.MaxBytes inside a write transaction.
func (s *Store) checkSize(ctx context.Context, tx *sql.Tx) error {
	if s.maxBytes <= 0 {
		return nil
	}
	n, err := sizeBytes(ctx, tx)
	if err != nil {
		return err
	}
	if n >= s.maxBytes {
		return ErrStorageFull
	}
	return nil
}

// InsertSegment stores a new pending segment (or returns an existing segment
// matching the same natural key) and returns it with its assigned id.
// Fails with ErrStorageFull when the size guard is reached on a new insert.
func (s *Store) InsertSegment(ctx context.Context, seg Segment) (Segment, error) {
	out, _, err := s.InsertSegmentIdempotent(ctx, seg)
	return out, err
}

// InsertSegmentIdempotent stores a new pending segment or, if the same
// submitter already submitted the exact natural key
// (fingerprint, durationMs, startMs, endMs, category, severity, action, submitterId),
// returns the existing segment with created=false without growing the database.
func (s *Store) InsertSegmentIdempotent(ctx context.Context, seg Segment) (Segment, bool, error) {
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return Segment{}, false, err
	}
	defer tx.Rollback()

	saved, created, err := s.insertSegment(ctx, tx, seg, nil)
	if err != nil {
		return Segment{}, false, err
	}
	return saved, created, tx.Commit()
}

func (s *Store) insertSegment(ctx context.Context, tx *sql.Tx, seg Segment, quota *pendingQuota) (Segment, bool, error) {
	var blocked bool
	if err := tx.QueryRowContext(ctx, `SELECT EXISTS(SELECT 1 FROM takedown WHERE natural_key_hash = ?)`, spanHash(seg)).Scan(&blocked); err != nil {
		return Segment{}, false, err
	}
	if blocked {
		return Segment{}, false, ErrTakenDown
	}
	var existing Segment
	err := tx.QueryRowContext(ctx,
		`SELECT `+segmentColumns+` FROM segment
		 WHERE fingerprint = ? AND duration_ms = ? AND start_ms = ? AND end_ms = ? AND category = ? AND severity = ? AND action = ? AND submitter_id = ?
		 ORDER BY created_at ASC LIMIT 1`,
		seg.Fingerprint, seg.DurationMs, seg.StartMs, seg.EndMs, seg.Category, seg.Severity, seg.Action, seg.SubmitterID).Scan(
		&existing.ID, &existing.Fingerprint, &existing.DurationMs, &existing.StartMs, &existing.EndMs,
		&existing.Category, &existing.Severity, &existing.Action, &existing.SubmitterID, &existing.Votes,
		&existing.VerifiedUpvotes, &existing.VerifiedDownvotes, &existing.Status, &existing.CreatedAt,
	)
	if err == nil {
		return existing, false, nil
	}
	if !errors.Is(err, sql.ErrNoRows) {
		return Segment{}, false, err
	}

	if err := quota.check(seg.Fingerprint); err != nil {
		return Segment{}, false, err
	}
	if err := s.checkSize(ctx, tx); err != nil {
		return Segment{}, false, err
	}
	seg.ID = newID()
	seg.Votes, seg.VerifiedUpvotes, seg.VerifiedDownvotes = 0, 0, 0
	seg.Status = StatusPending
	seg.CreatedAt = s.now().Unix()
	if _, err := tx.ExecContext(ctx,
		`INSERT INTO segment (id,fingerprint,fingerprint_hash,duration_ms,start_ms,end_ms,category,severity,action,submitter_id,votes,status,created_at)
		 VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)`,
		seg.ID, seg.Fingerprint, HashFingerprint(seg.Fingerprint), seg.DurationMs, seg.StartMs, seg.EndMs,
		seg.Category, seg.Severity, seg.Action, seg.SubmitterID, seg.Votes, seg.Status, seg.CreatedAt); err != nil {
		return Segment{}, false, err
	}
	if quota != nil {
		quota.add(seg.Fingerprint)
	}
	return seg, true, nil
}

const segmentColumns = `id,fingerprint,duration_ms,start_ms,end_ms,category,severity,action,submitter_id,votes,verified_up,verified_down,status,created_at`

// servedFilter is the status predicate for lookups: approved only by default,
// approved plus pending on explicit opt-in. Hidden segments are never served.
func servedFilter(includePending bool) string {
	if includePending {
		return `status IN ('approved','pending')`
	}
	return `status = 'approved'`
}

func scanSegments(rows *sql.Rows) ([]Segment, error) {
	defer rows.Close()
	out := make([]Segment, 0)
	for rows.Next() {
		var g Segment
		if err := rows.Scan(&g.ID, &g.Fingerprint, &g.DurationMs, &g.StartMs, &g.EndMs,
			&g.Category, &g.Severity, &g.Action, &g.SubmitterID, &g.Votes,
			&g.VerifiedUpvotes, &g.VerifiedDownvotes, &g.Status, &g.CreatedAt); err != nil {
			return nil, err
		}
		out = append(out, g)
	}
	return out, rows.Err()
}

// SegmentsByFingerprint returns served segments for an exact release
// fingerprint: approved ones, plus pending ones when includePending is set.
func (s *Store) SegmentsByFingerprint(ctx context.Context, fp string, includePending bool) ([]Segment, error) {
	rows, err := s.readDB.QueryContext(ctx,
		`SELECT `+segmentColumns+` FROM segment WHERE fingerprint = ? AND `+servedFilter(includePending)+` ORDER BY start_ms`, fp)
	if err != nil {
		return nil, err
	}
	return scanSegments(rows)
}

// hashPrefixQuery is a half-open range on fingerprint_hash rather than LIKE:
// LIKE is case-insensitive, so SQLite cannot use the BINARY-collated
// idx_segment_fp_hash for it and scans the whole table instead.
func hashPrefixQuery(includePending bool) string {
	return `SELECT ` + segmentColumns + ` FROM segment
	 WHERE fingerprint_hash >= ? AND fingerprint_hash < ? AND ` + servedFilter(includePending) + `
	 ORDER BY fingerprint, start_ms`
}

// prefixUpperBound returns the smallest string greater than every lowercase-hex
// string starting with prefix, so `h >= prefix AND h < bound` selects exactly
// the hex strings h with that prefix. It increments the last hex digit that is
// not 'f' and drops the rest ("abcf" -> "abd"); a prefix of only 'f's has no
// hex successor, and "g" sorts after every hex string.
func prefixUpperBound(prefix string) string {
	b := []byte(prefix)
	for i := len(b) - 1; i >= 0; i-- {
		switch b[i] {
		case 'f':
			continue
		case '9':
			b[i] = 'a'
		default:
			b[i]++
		}
		return string(b[:i+1])
	}
	return "g"
}

// SegmentsByHashPrefix returns served segments for every fingerprint whose
// SHA-256 hex starts with prefix (k-anonymity, R08). The caller filters to its
// exact fingerprint locally, so the server never learns the exact title.
// prefix must be lowercase hex (the API validates it).
func (s *Store) SegmentsByHashPrefix(ctx context.Context, prefix string, includePending bool) ([]Segment, error) {
	rows, err := s.readDB.QueryContext(ctx, hashPrefixQuery(includePending), prefix, prefixUpperBound(prefix))
	if err != nil {
		return nil, err
	}
	return scanSegments(rows)
}

const dumpQuery = `SELECT ` + segmentColumns + ` FROM segment WHERE id > ? ORDER BY id LIMIT ?`

// DumpPage returns up to limit segments of every status (hidden included, each
// with its status so mirrors and curators can apply their own policy), ordered
// by id, starting after cursor ("" for the first page). next is the cursor for
// the following page, or "" when this is the last one. limit is clamped to
// [1, MaxDumpPageSize]. Keyset pagination on the immutable primary key means
// a full walk sees every row that existed for the whole walk exactly once.
func (s *Store) DumpPage(ctx context.Context, cursor string, limit int) (segs []Segment, next string, err error) {
	return s.DumpSegments(ctx, cursor, limit, false)
}

// DumpSegments optionally omits pending rows before pagination.
func (s *Store) DumpSegments(ctx context.Context, cursor string, limit int, publishedOnly bool) (segs []Segment, next string, err error) {
	if limit < 1 || limit > MaxDumpPageSize {
		limit = MaxDumpPageSize
	}
	query := dumpQuery
	if publishedOnly {
		query = `SELECT ` + segmentColumns + ` FROM segment WHERE id > ? AND status <> 'pending' ORDER BY id LIMIT ?`
	}
	rows, err := s.readDB.QueryContext(ctx, query, cursor, limit+1)
	if err != nil {
		return nil, "", err
	}
	segs, err = scanSegments(rows)
	if err != nil {
		return nil, "", err
	}
	if len(segs) > limit {
		segs = segs[:limit]
		next = segs[limit-1].ID
	}
	return segs, next, nil
}

// recountSQL refreshes the cached tallies from the vote table, judging each
// voter by its current trust: banned keys count nowhere, and only verified or
// moderator keys count toward the verified tallies.
const recountSQL = `UPDATE segment SET
  votes = (SELECT COALESCE(SUM(v.value), 0) FROM vote v LEFT JOIN submitter s ON s.id = v.submitter_id
           WHERE v.segment_id = segment.id AND COALESCE(s.trust, 'new') <> 'banned'),
  verified_up = (SELECT COUNT(*) FROM vote v JOIN submitter s ON s.id = v.submitter_id
           WHERE v.segment_id = segment.id AND v.value > 0 AND s.trust IN ('verified', 'moderator')),
  verified_down = (SELECT COUNT(*) FROM vote v JOIN submitter s ON s.id = v.submitter_id
           WHERE v.segment_id = segment.id AND v.value < 0 AND s.trust IN ('verified', 'moderator'))`

func recountSegment(ctx context.Context, tx *sql.Tx, segmentID string) error {
	_, err := tx.ExecContext(ctx, recountSQL+` WHERE id = ?`, segmentID)
	return err
}

func recountVoter(ctx context.Context, tx *sql.Tx, voterID string) error {
	_, err := tx.ExecContext(ctx, recountSQL+` WHERE id IN (SELECT segment_id FROM vote WHERE submitter_id = ?)`, voterID)
	return err
}

// Vote records one vote per (segment, voter key) — a later vote replaces the
// earlier one — and refreshes the segment's tallies. It never changes status.
// Returns ErrNotFound if the segment does not exist and ErrStorageFull when the
// size guard is reached.
func (s *Store) Vote(ctx context.Context, segmentID, voterID string, value int) (Tally, error) {
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return Tally{}, err
	}
	defer tx.Rollback()
	if err := s.checkSize(ctx, tx); err != nil {
		return Tally{}, err
	}
	var one int
	if err := tx.QueryRowContext(ctx, `SELECT 1 FROM segment WHERE id = ?`, segmentID).Scan(&one); err != nil {
		if errors.Is(err, sql.ErrNoRows) {
			return Tally{}, ErrNotFound
		}
		return Tally{}, err
	}
	if _, err := tx.ExecContext(ctx,
		`INSERT INTO vote (segment_id,submitter_id,value,created_at) VALUES (?,?,?,?)
		 ON CONFLICT(segment_id,submitter_id) DO UPDATE SET value=excluded.value, created_at=excluded.created_at`,
		segmentID, voterID, value, s.now().Unix()); err != nil {
		return Tally{}, err
	}
	if err := recountSegment(ctx, tx, segmentID); err != nil {
		return Tally{}, err
	}
	t := Tally{SegmentID: segmentID}
	if err := tx.QueryRowContext(ctx, `SELECT votes, verified_up, verified_down, status FROM segment WHERE id = ?`, segmentID).
		Scan(&t.Votes, &t.VerifiedUpvotes, &t.VerifiedDownvotes, &t.Status); err != nil {
		return Tally{}, err
	}
	if err := tx.Commit(); err != nil {
		return Tally{}, err
	}
	return t, nil
}

// ValidStatus reports whether st is a segment status.
func ValidStatus(st string) bool {
	return st == StatusPending || st == StatusApproved || st == StatusHidden
}

// SetStatus applies a moderator's status decision and logs it. Taking an
// approved segment out of the served feed (to pending or hidden) also needs
// quorum: at least `quorum` distinct verified or moderator keys currently
// downvoting it, and more verified downvotes than upvotes; otherwise it fails
// with a *QuorumError. quorum <= 0 waives that check. Setting the current
// status again is a no-op. The size guard does not apply.
func (s *Store) SetStatus(ctx context.Context, segmentID, actorID, status, reason string, quorum int) (Segment, error) {
	if !ValidStatus(status) {
		return Segment{}, ErrInvalidStatus
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return Segment{}, err
	}
	defer tx.Rollback()
	var current string
	if err := tx.QueryRowContext(ctx, `SELECT status FROM segment WHERE id = ?`, segmentID).Scan(&current); err != nil {
		if errors.Is(err, sql.ErrNoRows) {
			return Segment{}, ErrNotFound
		}
		return Segment{}, err
	}
	if err := s.changeStatus(ctx, tx, segmentID, actorID, current, status, reason, quorum); err != nil {
		return Segment{}, err
	}
	rows, err := tx.QueryContext(ctx, `SELECT `+segmentColumns+` FROM segment WHERE id = ?`, segmentID)
	if err != nil {
		return Segment{}, err
	}
	segs, err := scanSegments(rows)
	if err != nil {
		return Segment{}, err
	}
	if err := tx.Commit(); err != nil {
		return Segment{}, err
	}
	s.bumpCatalog()
	return segs[0], nil
}

func (s *Store) changeStatus(ctx context.Context, tx *sql.Tx, segmentID, actorID, current, status, reason string, quorum int) error {
	if current != status {
		if err := recountSegment(ctx, tx, segmentID); err != nil {
			return err
		}
		if current == StatusApproved && quorum > 0 {
			var up, down int
			if err := tx.QueryRowContext(ctx, `SELECT verified_up, verified_down FROM segment WHERE id = ?`, segmentID).Scan(&up, &down); err != nil {
				return err
			}
			if down < quorum || down <= up {
				return &QuorumError{Required: quorum, VerifiedDownvotes: down, VerifiedUpvotes: up}
			}
		}
		if _, err := tx.ExecContext(ctx, `UPDATE segment SET status = ? WHERE id = ?`, status, segmentID); err != nil {
			return err
		}
		if err := s.logChange(ctx, tx, "segment", segmentID, actorID, current, status, reason); err != nil {
			return err
		}
	}
	return nil
}

func (s *Store) logChange(ctx context.Context, tx *sql.Tx, kind, target, actor, from, to, reason string) error {
	_, err := tx.ExecContext(ctx,
		`INSERT INTO moderation_log (target_kind,target_id,actor_id,from_value,to_value,reason,created_at) VALUES (?,?,?,?,?,?,?)`,
		kind, target, actor, from, to, reason, s.now().Unix())
	return err
}

// Trust returns the trust level of a key; TrustNew when it has none assigned.
func (s *Store) Trust(ctx context.Context, keyID string) (string, error) {
	return trustOf(ctx, s.db, keyID)
}

func trustOf(ctx context.Context, q queryer, keyID string) (string, error) {
	var t string
	err := q.QueryRowContext(ctx, `SELECT trust FROM submitter WHERE id = ?`, keyID).Scan(&t)
	if errors.Is(err, sql.ErrNoRows) {
		return TrustNew, nil
	}
	return t, err
}

// SetTrust lets a moderator mark a key new, verified or banned, refreshes the
// tallies of every segment that key voted on, and logs the change. Moderator
// trust cannot be granted or revoked here (ErrModeratorManaged): it comes only
// from configuration. Returns the previous trust level.
func (s *Store) SetTrust(ctx context.Context, actorID, keyID, trust, reason string) (string, error) {
	if trust != TrustNew && trust != TrustVerified && trust != TrustBanned {
		return "", ErrInvalidTrust
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return "", err
	}
	defer tx.Rollback()
	current, err := trustOf(ctx, tx, keyID)
	if err != nil {
		return "", err
	}
	if current == TrustModerator {
		return "", ErrModeratorManaged
	}
	if current == trust {
		return current, tx.Commit()
	}
	if err := s.setTrustTx(ctx, tx, actorID, keyID, current, trust, reason); err != nil {
		return "", err
	}
	return current, tx.Commit()
}

func (s *Store) setTrustTx(ctx context.Context, tx *sql.Tx, actorID, keyID, from, to, reason string) error {
	if _, err := tx.ExecContext(ctx,
		`INSERT INTO submitter (id,trust,updated_at) VALUES (?,?,?)
		 ON CONFLICT(id) DO UPDATE SET trust=excluded.trust, updated_at=excluded.updated_at`,
		keyID, to, s.now().Unix()); err != nil {
		return err
	}
	if err := recountVoter(ctx, tx, keyID); err != nil {
		return err
	}
	return s.logChange(ctx, tx, "submitter", keyID, actorID, from, to, reason)
}

// SyncModerators makes exactly the given key ids moderators: listed keys are
// promoted, and moderators no longer listed are demoted to 'new'. Tallies are
// refreshed and every change is logged with actor ConfigActor.
func (s *Store) SyncModerators(ctx context.Context, keyIDs []string) error {
	want := make(map[string]bool, len(keyIDs))
	for _, id := range keyIDs {
		want[id] = true
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return err
	}
	defer tx.Rollback()
	rows, err := tx.QueryContext(ctx, `SELECT id FROM submitter WHERE trust = 'moderator' ORDER BY id`)
	if err != nil {
		return err
	}
	var stale []string
	for rows.Next() {
		var id string
		if err := rows.Scan(&id); err != nil {
			rows.Close()
			return err
		}
		if !want[id] {
			stale = append(stale, id)
		}
	}
	rows.Close()
	if err := rows.Err(); err != nil {
		return err
	}
	for _, id := range stale {
		if err := s.setTrustTx(ctx, tx, ConfigActor, id, TrustModerator, TrustNew, "removed from CLEANYFIN_MODERATOR_KEYS"); err != nil {
			return err
		}
	}
	for _, id := range keyIDs {
		current, err := trustOf(ctx, tx, id)
		if err != nil {
			return err
		}
		if current == TrustModerator {
			continue
		}
		if err := s.setTrustTx(ctx, tx, ConfigActor, id, current, TrustModerator, "listed in CLEANYFIN_MODERATOR_KEYS"); err != nil {
			return err
		}
	}
	return tx.Commit()
}

// LogEntry is one moderation_log row.
type LogEntry struct {
	Seq        int64  `json:"seq"`
	TargetKind string `json:"targetKind"`
	TargetID   string `json:"targetId"`
	ActorID    string `json:"actorId"`
	From       string `json:"from"`
	To         string `json:"to"`
	Reason     string `json:"reason"`
	CaseRef    string `json:"caseRef,omitempty"`
	CreatedAt  int64  `json:"createdAt"`
}

// ModerationLog returns the log entries for one target, oldest first.
func (s *Store) ModerationLog(ctx context.Context, targetID string) ([]LogEntry, error) {
	return s.logEntries(ctx, `WHERE m.target_id = ? ORDER BY m.seq`, targetID)
}

func (s *Store) ModerationPage(ctx context.Context, afterSeq int64, limit int) ([]LogEntry, error) {
	return s.logEntries(ctx, `WHERE m.seq > ? ORDER BY m.seq LIMIT ?`, afterSeq, limit)
}

func (s *Store) logEntries(ctx context.Context, filter string, args ...any) ([]LogEntry, error) {
	rows, err := s.readDB.QueryContext(ctx,
		`SELECT m.seq,m.target_kind,m.target_id,m.actor_id,m.from_value,m.to_value,m.reason,m.created_at,COALESCE(t.case_ref,'')
         FROM moderation_log m LEFT JOIN takedown t ON m.to_value='removed' AND t.target_id=m.target_id `+filter, args...)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := make([]LogEntry, 0)
	for rows.Next() {
		var e LogEntry
		if err := rows.Scan(&e.Seq, &e.TargetKind, &e.TargetID, &e.ActorID, &e.From, &e.To, &e.Reason, &e.CreatedAt, &e.CaseRef); err != nil {
			return nil, err
		}
		out = append(out, e)
	}
	return out, rows.Err()
}

// Stats returns basic counts, handy for health dashboards and smoke tests.
// "visible" is what default lookups serve: approved segments.
func (s *Store) Stats(ctx context.Context) (map[string]int, error) {
	out := map[string]int{"segments": 0, StatusPending: 0, StatusApproved: 0, StatusHidden: 0}
	rows, err := s.readDB.QueryContext(ctx, `SELECT status, COUNT(*) FROM segment GROUP BY status`)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	for rows.Next() {
		var st string
		var n int
		if err := rows.Scan(&st, &n); err != nil {
			return nil, err
		}
		out["segments"] += n
		if ValidStatus(st) {
			out[st] += n
		}
	}
	if err := rows.Err(); err != nil {
		return nil, err
	}
	out["visible"] = out[StatusApproved]
	return out, nil
}
