package store

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"regexp"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/signing"
)

// ReleaseTitle is a moderated claim that a portable release belongs to a movie.
type ReleaseTitle struct {
	ID          string `json:"id"`
	Fingerprint string `json:"fingerprint"`
	Scheme      string `json:"scheme"`
	ExternalID  string `json:"externalId"`
	DurationMs  int64  `json:"durationMs"`
	SubmitterID string `json:"submitterId"`
	Status      string `json:"status"`
	CreatedAt   int64  `json:"createdAt"`
}

type CatalogExternalID struct {
	Scheme string `json:"scheme"`
	ID     string `json:"id"`
}

// CatalogRelease contains only the metadata needed to match a movie locally.
type CatalogRelease struct {
	Fingerprint  string              `json:"fingerprint"`
	DurationMs   int64               `json:"durationMs"`
	SegmentCount int                 `json:"segmentCount"`
	Categories   map[string]int      `json:"categories"`
	ExternalIDs  []CatalogExternalID `json:"externalIds"`
}

const releaseTitleSchema = `
CREATE TABLE IF NOT EXISTS release_title (
  id           TEXT PRIMARY KEY,
  fingerprint  TEXT NOT NULL,
  scheme       TEXT NOT NULL,
  external_id  TEXT NOT NULL,
  duration_ms  INTEGER NOT NULL,
  submitter_id TEXT NOT NULL,
  status       TEXT NOT NULL DEFAULT 'pending',
  created_at   INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_release_title_fp ON release_title(fingerprint);
CREATE INDEX IF NOT EXISTS idx_release_title_ext ON release_title(scheme, external_id);
CREATE INDEX IF NOT EXISTS idx_pending_release_title ON release_title(submitter_id, fingerprint) WHERE status='pending';
CREATE INDEX IF NOT EXISTS idx_release_title_natural_key ON release_title(fingerprint, scheme, external_id, duration_ms, submitter_id);
`

const releaseTitleColumns = `id,fingerprint,scheme,external_id,duration_ms,submitter_id,status,created_at`
const insertReleaseTitle = `INSERT INTO release_title (` + releaseTitleColumns + `) VALUES (?,?,?,?,?,?,?,?)`

var ErrInvalidReleaseTitle = errors.New("store: invalid release title")

var externalIDPatterns = map[string]*regexp.Regexp{
	"tmdb_movie": regexp.MustCompile(`^[1-9][0-9]{0,9}$`),
	"imdb":       regexp.MustCompile(`^tt[0-9]{7,10}$`),
	"wikidata":   regexp.MustCompile(`^Q[1-9][0-9]{0,11}$`),
}

func ValidateReleaseTitle(rt ReleaseTitle) error {
	// Jellyfin item IDs identify items on one server only.
	if !strings.HasPrefix(rt.Fingerprint, "osh:") || !ValidFingerprint(rt.Fingerprint) {
		return fmt.Errorf("%w: fingerprint must be osh:<16 lowercase hex>", ErrInvalidReleaseTitle)
	}
	pattern, ok := externalIDPatterns[rt.Scheme]
	if !ok {
		return fmt.Errorf("%w: scheme must be tmdb_movie, imdb or wikidata", ErrInvalidReleaseTitle)
	}
	if !pattern.MatchString(rt.ExternalID) {
		return fmt.Errorf("%w: invalid externalId for %s", ErrInvalidReleaseTitle, rt.Scheme)
	}
	if rt.DurationMs <= 0 || rt.DurationMs > MaxDurationMs {
		return fmt.Errorf("%w: durationMs must be in (0, %d]", ErrInvalidReleaseTitle, MaxDurationMs)
	}
	if rt.SubmitterID != "" && !signing.ValidKeyID(rt.SubmitterID) {
		return fmt.Errorf("%w: invalid submitterId", ErrInvalidReleaseTitle)
	}
	if rt.Status != "" && !ValidStatus(rt.Status) {
		return fmt.Errorf("%w: invalid status", ErrInvalidReleaseTitle)
	}
	return nil
}

func scanReleaseTitle(row interface{ Scan(...any) error }) (ReleaseTitle, error) {
	var rt ReleaseTitle
	err := row.Scan(&rt.ID, &rt.Fingerprint, &rt.Scheme, &rt.ExternalID, &rt.DurationMs, &rt.SubmitterID, &rt.Status, &rt.CreatedAt)
	return rt, err
}

// SubmitReleaseTitle checks trust before deduplication so a banned key cannot
// replay an old submission. A retry does not spend another pending slot.
func (s *Store) SubmitReleaseTitle(ctx context.Context, rt ReleaseTitle, verifiedOnly bool) (ReleaseTitle, bool, error) {
	if err := ValidateReleaseTitle(rt); err != nil {
		return ReleaseTitle{}, false, err
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return ReleaseTitle{}, false, err
	}
	defer tx.Rollback()
	quota, err := loadQuota(ctx, tx, rt.SubmitterID, verifiedOnly)
	if err != nil {
		return ReleaseTitle{}, false, err
	}
	var takenDown bool
	if err := tx.QueryRowContext(ctx,
		`SELECT EXISTS(SELECT 1 FROM takedown WHERE natural_key_hash IN (?, ?))`,
		titleHash(rt.Fingerprint, rt.Scheme, rt.ExternalID), releaseTitleBlockHash(rt.Fingerprint)).Scan(&takenDown); err != nil {
		return ReleaseTitle{}, false, err
	}
	if takenDown {
		return ReleaseTitle{}, false, ErrTakenDown
	}
	existing, err := scanReleaseTitle(tx.QueryRowContext(ctx, `SELECT `+releaseTitleColumns+` FROM release_title
		WHERE fingerprint=? AND scheme=? AND external_id=? AND duration_ms=? AND submitter_id=?
		ORDER BY created_at, id LIMIT 1`, rt.Fingerprint, rt.Scheme, rt.ExternalID, rt.DurationMs, rt.SubmitterID))
	if err == nil {
		return existing, false, nil
	}
	if !errors.Is(err, sql.ErrNoRows) {
		return ReleaseTitle{}, false, err
	}
	if err := quota.check(rt.Fingerprint); err != nil {
		return ReleaseTitle{}, false, err
	}
	if err := s.checkSize(ctx, tx); err != nil {
		return ReleaseTitle{}, false, err
	}
	rt.ID, rt.Status, rt.CreatedAt = newID(), StatusPending, s.now().Unix()
	if _, err := tx.ExecContext(ctx, insertReleaseTitle, rt.ID, rt.Fingerprint, rt.Scheme, rt.ExternalID,
		rt.DurationMs, rt.SubmitterID, rt.Status, rt.CreatedAt); err != nil {
		return ReleaseTitle{}, false, err
	}
	if err := tx.Commit(); err != nil {
		return ReleaseTitle{}, false, err
	}
	return rt, true, nil
}

func (s *Store) SetReleaseTitleStatus(ctx context.Context, id, actorID, status, reason string) (ReleaseTitle, error) {
	if !ValidStatus(status) {
		return ReleaseTitle{}, ErrInvalidStatus
	}
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		return ReleaseTitle{}, err
	}
	defer tx.Rollback()
	rt, err := scanReleaseTitle(tx.QueryRowContext(ctx, `SELECT `+releaseTitleColumns+` FROM release_title WHERE id=?`, id))
	if errors.Is(err, sql.ErrNoRows) {
		return ReleaseTitle{}, ErrNotFound
	}
	if err != nil || rt.Status == status {
		return rt, err
	}
	if _, err := tx.ExecContext(ctx, `UPDATE release_title SET status=? WHERE id=?`, status, id); err != nil {
		return ReleaseTitle{}, err
	}
	if err := s.logChange(ctx, tx, "release_title", id, actorID, rt.Status, status, reason); err != nil {
		return ReleaseTitle{}, err
	}
	if err := tx.Commit(); err != nil {
		return ReleaseTitle{}, err
	}
	s.bumpCatalog()
	rt.Status = status
	return rt, nil
}

// Catalog reads one snapshot. Aggregate each side before joining so multiple
// title claims cannot inflate segment counts or change the runtime vote.
func (s *Store) Catalog(ctx context.Context) ([]CatalogRelease, error) {
	rows, err := s.readDB.QueryContext(ctx, `
		WITH links AS (
			SELECT DISTINCT fingerprint, scheme, external_id FROM release_title
			WHERE status='approved' AND fingerprint GLOB 'osh:*'
		), titles AS (
			SELECT fingerprint, json_group_array(json_object('scheme',scheme,'id',external_id)
				ORDER BY scheme, external_id) AS ids FROM links GROUP BY fingerprint
		), published AS (
			SELECT fingerprint, duration_ms, category FROM segment JOIN titles USING(fingerprint)
			WHERE status='approved'
		), durations AS (
			SELECT fingerprint, duration_ms,
				row_number() OVER (PARTITION BY fingerprint ORDER BY count(*) DESC, duration_ms) AS rank
			FROM published GROUP BY fingerprint, duration_ms
		), categories AS (
			SELECT fingerprint, category, count(*) AS n FROM published GROUP BY fingerprint, category
		), counts AS (
			SELECT fingerprint, sum(n) AS total, json_group_object(category,n) AS cats
			FROM categories GROUP BY fingerprint
		)
		SELECT fingerprint, duration_ms, total, cats, ids FROM titles
		JOIN counts USING(fingerprint) JOIN durations USING(fingerprint)
		WHERE rank=1 ORDER BY fingerprint`)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := make([]CatalogRelease, 0)
	for rows.Next() {
		var release CatalogRelease
		var cats, ids []byte
		if err := rows.Scan(&release.Fingerprint, &release.DurationMs, &release.SegmentCount, &cats, &ids); err != nil {
			return nil, err
		}
		if err := json.Unmarshal(cats, &release.Categories); err != nil {
			return nil, err
		}
		if err := json.Unmarshal(ids, &release.ExternalIDs); err != nil {
			return nil, err
		}
		out = append(out, release)
	}
	return out, rows.Err()
}

func (s *Store) DumpReleaseTitlesPage(ctx context.Context, cursor string, limit int, publishedOnly bool) ([]ReleaseTitle, string, error) {
	if limit < 1 || limit > MaxDumpPageSize {
		limit = MaxDumpPageSize
	}
	rows, err := s.readDB.QueryContext(ctx, `SELECT `+releaseTitleColumns+` FROM release_title
		WHERE id > ? AND `+servedFilter(!publishedOnly)+` ORDER BY id LIMIT ?`, cursor, limit+1)
	if err != nil {
		return nil, "", err
	}
	defer rows.Close()
	out := make([]ReleaseTitle, 0)
	for rows.Next() {
		rt, err := scanReleaseTitle(rows)
		if err != nil {
			return nil, "", err
		}
		out = append(out, rt)
	}
	if err := rows.Err(); err != nil {
		return nil, "", err
	}
	if len(out) > limit {
		return out[:limit], out[limit-1].ID, nil
	}
	return out, "", nil
}
