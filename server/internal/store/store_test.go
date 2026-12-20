package store

import (
	"context"
	"crypto/rand"
	"database/sql"
	"encoding/hex"
	"errors"
	"fmt"
	"path/filepath"
	"regexp"
	"sort"
	"strings"
	"testing"
)

var ctx = context.Background()

func openTest(t *testing.T, opts Options) *Store {
	t.Helper()
	s, err := OpenWithOptions(filepath.Join(t.TempDir(), "test.db"), opts)
	if err != nil {
		t.Fatalf("open: %v", err)
	}
	t.Cleanup(func() { _ = s.Close() })
	return s
}

// keyID returns a well-formed, distinct fake key id.
func keyID(i int) string { return fmt.Sprintf("ed25519:%032x", i) }

func randomFingerprint() string {
	b := make([]byte, 8)
	_, _ = rand.Read(b)
	return "osh:" + hex.EncodeToString(b)
}

func insert(t *testing.T, s *Store, fp string) Segment {
	t.Helper()
	seg, err := s.InsertSegment(ctx, Segment{Fingerprint: fp, DurationMs: 1_000_000, StartMs: 10, EndMs: 20,
		Category: "profanity", Severity: 1, Action: "mute", SubmitterID: keyID(0)})
	if err != nil {
		t.Fatalf("insert: %v", err)
	}
	return seg
}

func setStatus(t *testing.T, s *Store, id, status string) {
	t.Helper()
	if _, err := s.SetStatus(ctx, id, keyID(999), status, "", 0); err != nil {
		t.Fatalf("set status %s: %v", status, err)
	}
}

func get(t *testing.T, s *Store, id string) Segment {
	t.Helper()
	rows, err := s.db.QueryContext(ctx, `SELECT `+segmentColumns+` FROM segment WHERE id = ?`, id)
	if err != nil {
		t.Fatal(err)
	}
	segs, err := scanSegments(rows)
	if err != nil || len(segs) != 1 {
		t.Fatalf("get %s: %v (%d rows)", id, err, len(segs))
	}
	return segs[0]
}

func queryPlan(t *testing.T, s *Store, query string, args ...any) string {
	t.Helper()
	rows, err := s.db.QueryContext(ctx, "EXPLAIN QUERY PLAN "+query, args...)
	if err != nil {
		t.Fatalf("explain: %v", err)
	}
	defer rows.Close()
	var lines []string
	for rows.Next() {
		var id, parent, notused int64
		var detail string
		if err := rows.Scan(&id, &parent, &notused, &detail); err != nil {
			t.Fatalf("scan plan: %v", err)
		}
		lines = append(lines, detail)
	}
	return strings.Join(lines, "\n")
}

var fullScan = regexp.MustCompile(`(?m)^SCAN segment\b`)

// TestHashPrefixQueryUsesIndex is the C-6 regression test: the k-anonymity
// lookup must be an index range search on idx_segment_fp_hash, never a scan of
// the segment table, with and without planner statistics.
func TestHashPrefixQueryUsesIndex(t *testing.T) {
	s := openTest(t, Options{})
	prefix := "abcd"
	check := func(stage string) {
		for _, pending := range []bool{false, true} {
			plan := queryPlan(t, s, hashPrefixQuery(pending), prefix, prefixUpperBound(prefix))
			t.Logf("%s, includePending=%v:\n%s", stage, pending, plan)
			if !strings.Contains(plan, "SEARCH segment USING INDEX idx_segment_fp_hash (fingerprint_hash>? AND fingerprint_hash<?)") {
				t.Fatalf("%s, includePending=%v: plan does not range-search idx_segment_fp_hash:\n%s", stage, pending, plan)
			}
			if fullScan.MatchString(plan) {
				t.Fatalf("%s, includePending=%v: plan scans the table:\n%s", stage, pending, plan)
			}
		}
	}
	check("empty database, no statistics")

	// The detector is not vacuous: the old LIKE form scans.
	old := `SELECT id FROM segment WHERE fingerprint_hash LIKE ? AND status = 'approved' ORDER BY fingerprint, start_ms`
	if plan := queryPlan(t, s, old, prefix+"%"); !fullScan.MatchString(plan) {
		t.Fatalf("expected the legacy LIKE query to scan, got:\n%s", plan)
	}

	for i := 0; i < 300; i++ {
		seg := insert(t, s, randomFingerprint())
		if i%3 == 0 {
			setStatus(t, s, seg.ID, StatusApproved)
		}
	}
	if _, err := s.db.ExecContext(ctx, `ANALYZE`); err != nil {
		t.Fatal(err)
	}
	check("300 rows after ANALYZE")
}

func TestPrefixUpperBound(t *testing.T) {
	for _, c := range []struct{ in, want string }{
		{"abcd", "abce"},
		{"abcf", "abd"},
		{"abff", "ac"},
		{"09", "0a"},
		{"a9", "aa"},
		{"9f", "a"},
		{"0000", "0001"},
		{"ffff", "g"},
		{"f", "g"},
		{"e", "f"},
	} {
		if got := prefixUpperBound(c.in); got != c.want {
			t.Errorf("prefixUpperBound(%q) = %q, want %q", c.in, got, c.want)
		}
	}
}

// TestSegmentsByHashPrefixMatchesExactlyThePrefix checks the range query
// against brute force, including the carry and all-'f' edge cases.
func TestSegmentsByHashPrefixMatchesExactlyThePrefix(t *testing.T) {
	s := openTest(t, Options{})
	type row struct{ id, hash, status string }
	var all []row
	add := func(fp string, i int) {
		seg := insert(t, s, fp)
		st := StatusPending
		if i%2 == 0 {
			setStatus(t, s, seg.ID, StatusApproved)
			st = StatusApproved
		}
		all = append(all, row{seg.ID, HashFingerprint(fp), st})
	}
	for i := 0; i < 250; i++ {
		add(randomFingerprint(), i)
	}
	// Make sure the all-'f' and carry cases have real matches.
	for _, want := range []string{"ff", "9f", "0f"} {
		for n := 0; n < 3; {
			fp := randomFingerprint()
			if strings.HasPrefix(HashFingerprint(fp), want) {
				add(fp, n)
				n++
			}
		}
	}
	prefixes := []string{"f", "ff", "9", "9f", "0f", "a", all[0].hash[:4], all[1].hash[:6], all[2].hash}
	for _, p := range prefixes {
		for _, pending := range []bool{false, true} {
			segs, err := s.SegmentsByHashPrefix(ctx, p, pending)
			if err != nil {
				t.Fatal(err)
			}
			var got, want []string
			for _, g := range segs {
				got = append(got, g.ID)
			}
			for _, r := range all {
				if strings.HasPrefix(r.hash, p) && (r.status == StatusApproved || pending) {
					want = append(want, r.id)
				}
			}
			sort.Strings(got)
			sort.Strings(want)
			if strings.Join(got, ",") != strings.Join(want, ",") {
				t.Fatalf("prefix %q includePending=%v: got %d ids, want %d", p, pending, len(got), len(want))
			}
		}
	}
}

func TestLookupsServeApprovedOnlyByDefault(t *testing.T) {
	s := openTest(t, Options{})
	fp := randomFingerprint()
	pending, err := s.InsertSegment(ctx, Segment{Fingerprint: fp, DurationMs: 1_000_000, StartMs: 10, EndMs: 20,
		Category: "profanity", Severity: 1, Action: "mute", SubmitterID: keyID(0)})
	if err != nil {
		t.Fatal(err)
	}
	approved, err := s.InsertSegment(ctx, Segment{Fingerprint: fp, DurationMs: 1_000_000, StartMs: 30, EndMs: 40,
		Category: "profanity", Severity: 1, Action: "mute", SubmitterID: keyID(0)})
	if err != nil {
		t.Fatal(err)
	}
	hidden, err := s.InsertSegment(ctx, Segment{Fingerprint: fp, DurationMs: 1_000_000, StartMs: 50, EndMs: 60,
		Category: "profanity", Severity: 1, Action: "mute", SubmitterID: keyID(0)})
	if err != nil {
		t.Fatal(err)
	}
	setStatus(t, s, approved.ID, StatusApproved)
	setStatus(t, s, hidden.ID, StatusHidden)

	ids := func(segs []Segment) string {
		var out []string
		for _, g := range segs {
			out = append(out, g.ID)
		}
		sort.Strings(out)
		return strings.Join(out, ",")
	}
	byFP, _ := s.SegmentsByFingerprint(ctx, fp, false)
	if ids(byFP) != approved.ID {
		t.Fatalf("default lookup served %q, want only the approved segment", ids(byFP))
	}
	byFP, _ = s.SegmentsByFingerprint(ctx, fp, true)
	want := []string{approved.ID, pending.ID}
	sort.Strings(want)
	if ids(byFP) != strings.Join(want, ",") {
		t.Fatalf("includePending lookup served %q, want approved+pending", ids(byFP))
	}
	byHash, _ := s.SegmentsByHashPrefix(ctx, HashFingerprint(fp)[:5], true)
	for _, g := range byHash {
		if g.ID == hidden.ID {
			t.Fatal("hash lookup served a hidden segment")
		}
	}
}

// TestDumpPageKeysetPagination: pages chain through nextCursor, cover every row
// exactly once in id order, keep hidden rows with their status, and stay
// stable when rows are inserted mid-walk.
func TestDumpPageKeysetPagination(t *testing.T) {
	s := openTest(t, Options{})
	status := map[string]string{}
	for i := 0; i < 25; i++ {
		seg := insert(t, s, randomFingerprint())
		status[seg.ID] = StatusPending
		switch i % 3 {
		case 1:
			setStatus(t, s, seg.ID, StatusApproved)
			status[seg.ID] = StatusApproved
		case 2:
			setStatus(t, s, seg.ID, StatusHidden)
			status[seg.ID] = StatusHidden
		}
	}
	original := len(status)

	seen := map[string]int{}
	var order []string
	cursor, pages := "", 0
	for {
		segs, next, err := s.DumpPage(ctx, cursor, 7)
		if err != nil {
			t.Fatal(err)
		}
		if len(segs) > 7 {
			t.Fatalf("page of %d rows exceeds limit 7", len(segs))
		}
		for _, g := range segs {
			seen[g.ID]++
			order = append(order, g.ID)
			if want, ok := status[g.ID]; ok && g.Status != want {
				t.Fatalf("segment %s dumped with status %q, want %q", g.ID, g.Status, want)
			}
		}
		pages++
		if pages == 2 {
			// Concurrent writers must not disturb the walk.
			for i := 0; i < 5; i++ {
				insert(t, s, randomFingerprint())
			}
		}
		if next == "" {
			break
		}
		if next != segs[len(segs)-1].ID {
			t.Fatalf("nextCursor %q is not the last id of the page", next)
		}
		cursor = next
	}
	for id := range status {
		if seen[id] != 1 {
			t.Fatalf("segment %s seen %d times in the walk, want exactly once", id, seen[id])
		}
	}
	for id, n := range seen {
		if n != 1 {
			t.Fatalf("segment %s repeated %d times", id, n)
		}
	}
	if !sort.StringsAreSorted(order) {
		t.Fatal("dump is not in id order")
	}
	hiddenSeen := 0
	for id, st := range status {
		if st == StatusHidden && seen[id] == 1 {
			hiddenSeen++
		}
	}
	if original != 25 || hiddenSeen != 8 { // i%3 == 2 for 8 of the 25 rows
		t.Fatalf("hidden rows in the dump = %d of 8", hiddenSeen)
	}
}

// TestDumpPageIsBounded: whatever limit a caller asks for, a page holds at most
// MaxDumpPageSize rows, so a dump never materializes the whole table.
func TestDumpPageIsBounded(t *testing.T) {
	s := openTest(t, Options{})
	tx, err := s.db.BeginTx(ctx, nil)
	if err != nil {
		t.Fatal(err)
	}
	for i := 0; i < MaxDumpPageSize+1; i++ {
		fp := randomFingerprint()
		if _, err := tx.ExecContext(ctx,
			`INSERT INTO segment (id,fingerprint,fingerprint_hash,duration_ms,start_ms,end_ms,category,severity,action,submitter_id,votes,status,created_at)
			 VALUES (?,?,?,1000000,10,20,'profanity',1,'mute','k',0,'pending',0)`, newID(), fp, HashFingerprint(fp)); err != nil {
			t.Fatal(err)
		}
	}
	if err := tx.Commit(); err != nil {
		t.Fatal(err)
	}
	for _, limit := range []int{0, -5, MaxDumpPageSize, 1_000_000} {
		segs, next, err := s.DumpPage(ctx, "", limit)
		if err != nil {
			t.Fatal(err)
		}
		if len(segs) != MaxDumpPageSize || next == "" {
			t.Fatalf("limit %d: page has %d rows (next %q), want %d and a cursor", limit, len(segs), next, MaxDumpPageSize)
		}
		rest, next2, err := s.DumpPage(ctx, next, limit)
		if err != nil || len(rest) != 1 || next2 != "" {
			t.Fatalf("limit %d: second page = %d rows, next %q, err %v; want 1 row and no cursor", limit, len(rest), next2, err)
		}
	}
	if plan := queryPlan(t, s, dumpQuery, "", 10); fullScan.MatchString(plan) || !strings.Contains(plan, "(id>?)") {
		t.Fatalf("dump page query does not range-search the primary key:\n%s", plan)
	}
}

// TestSizeGuard: writes stop with ErrStorageFull once the database reaches the
// configured size; moderator status changes still work so a full hub can be
// cleaned up.
func TestSizeGuard(t *testing.T) {
	path := filepath.Join(t.TempDir(), "guard.db")
	s, err := OpenWithOptions(path, Options{})
	if err != nil {
		t.Fatal(err)
	}
	seg := insert(t, s, randomFingerprint())
	size, err := s.SizeBytes(ctx)
	if err != nil || size <= 0 {
		t.Fatalf("SizeBytes = %d, %v", size, err)
	}
	s.Close()

	full, err := OpenWithOptions(path, Options{MaxBytes: size})
	if err != nil {
		t.Fatal(err)
	}
	defer full.Close()
	if _, err := full.InsertSegment(ctx, Segment{Fingerprint: randomFingerprint(), DurationMs: 1000, EndMs: 10}); !errors.Is(err, ErrStorageFull) {
		t.Fatalf("insert at the limit: err = %v, want ErrStorageFull", err)
	}
	if _, err := full.Vote(ctx, seg.ID, keyID(1), -1); !errors.Is(err, ErrStorageFull) {
		t.Fatalf("vote at the limit: err = %v, want ErrStorageFull", err)
	}
	if _, err := full.SetStatus(ctx, seg.ID, keyID(9), StatusHidden, "cleanup", 0); err != nil {
		t.Fatalf("moderation must still work when full: %v", err)
	}

	// With headroom the guard lets writes through until the limit is reached.
	grow, err := OpenWithOptions(filepath.Join(t.TempDir(), "grow.db"), Options{})
	if err != nil {
		t.Fatal(err)
	}
	defer grow.Close()
	base, _ := grow.SizeBytes(ctx)
	grow.maxBytes = base + 8*4096
	ok := 0
	for i := 0; i < 5000; i++ {
		_, err := grow.InsertSegment(ctx, Segment{Fingerprint: randomFingerprint(), DurationMs: 1000, EndMs: 10, SubmitterID: strings.Repeat("k", 64)})
		if errors.Is(err, ErrStorageFull) {
			break
		}
		if err != nil {
			t.Fatal(err)
		}
		ok++
	}
	if ok == 0 || ok == 5000 {
		t.Fatalf("inserted %d rows before the guard tripped; want some, then ErrStorageFull", ok)
	}
	// The check runs before each insert, so the last accepted row may split
	// pages in the table and in each of its three indexes (leaf and interior).
	if n, _ := grow.SizeBytes(ctx); n > grow.maxBytes+8*4096 {
		t.Fatalf("database grew to %d bytes, more than one row's worth past the %d limit", n, grow.maxBytes)
	}
}

// TestMigratesLegacyDatabase opens a database created by the pre-moderation
// schema: columns are added, hashes backfilled, and legacy rows stay pending
// (not served by default) — anonymous history is never auto-approved.
func TestMigratesLegacyDatabase(t *testing.T) {
	path := filepath.Join(t.TempDir(), "legacy.db")
	db, err := sql.Open("sqlite", "file:"+path)
	if err != nil {
		t.Fatal(err)
	}
	legacy := `
CREATE TABLE segment (id TEXT PRIMARY KEY, fingerprint TEXT NOT NULL, duration_ms INTEGER NOT NULL,
  start_ms INTEGER NOT NULL, end_ms INTEGER NOT NULL, category TEXT NOT NULL, severity INTEGER NOT NULL,
  action TEXT NOT NULL, submitter_id TEXT NOT NULL, votes INTEGER NOT NULL DEFAULT 0,
  status TEXT NOT NULL DEFAULT 'pending', created_at INTEGER NOT NULL);
CREATE TABLE vote (segment_id TEXT NOT NULL, submitter_id TEXT NOT NULL, value INTEGER NOT NULL,
  created_at INTEGER NOT NULL, PRIMARY KEY (segment_id, submitter_id));
INSERT INTO segment VALUES ('00000000000000000000000000000001','osh:00000000000000aa',1000000,0,99999999,'nudity',3,'skip','alice',1,'pending',1);
INSERT INTO vote VALUES ('00000000000000000000000000000001','bob',1,1);`
	if _, err := db.Exec(legacy); err != nil {
		t.Fatal(err)
	}
	db.Close()

	for round := 0; round < 2; round++ { // the migration is idempotent
		s, err := Open(path)
		if err != nil {
			t.Fatalf("round %d: open legacy db: %v", round, err)
		}
		for _, col := range []string{"fingerprint_hash", "verified_up", "verified_down"} {
			if ok, err := s.hasColumn(ctx, "segment", col); err != nil || !ok {
				t.Fatalf("round %d: column %s missing after migration (%v)", round, col, err)
			}
		}
		g := get(t, s, "00000000000000000000000000000001")
		if g.Status != StatusPending {
			t.Fatalf("legacy row status = %q, want pending", g.Status)
		}
		if served, _ := s.SegmentsByFingerprint(ctx, "osh:00000000000000aa", false); len(served) != 0 {
			t.Fatal("an unvetted legacy segment is served by default")
		}
		if hits, _ := s.SegmentsByHashPrefix(ctx, HashFingerprint("osh:00000000000000aa")[:6], true); len(hits) != 1 {
			t.Fatalf("legacy row not found by its backfilled hash (got %d)", len(hits))
		}
		s.Close()
	}
}

// TestVotesNeverChangeStatus is the store half of C-1: any number of votes from
// new keys leaves an approved segment approved and served.
func TestVotesNeverChangeStatus(t *testing.T) {
	s := openTest(t, Options{})
	seg := insert(t, s, randomFingerprint())
	setStatus(t, s, seg.ID, StatusApproved)
	var tally Tally
	for i := 1; i <= 10; i++ {
		var err error
		if tally, err = s.Vote(ctx, seg.ID, keyID(i), -1); err != nil {
			t.Fatal(err)
		}
	}
	if tally.Status != StatusApproved || tally.Votes != -10 || tally.VerifiedDownvotes != 0 {
		t.Fatalf("after 10 new-key downvotes tally = %+v, want approved, -10, 0 verified", tally)
	}
	if served, _ := s.SegmentsByFingerprint(ctx, seg.Fingerprint, false); len(served) != 1 {
		t.Fatal("approved segment stopped being served after unverified downvotes")
	}
	// A repeated vote from the same key replaces, never accumulates.
	tally, _ = s.Vote(ctx, seg.ID, keyID(1), -1)
	if tally.Votes != -10 {
		t.Fatalf("repeat vote changed the score to %d", tally.Votes)
	}
	if _, err := s.Vote(ctx, "00000000000000000000000000000000", keyID(1), 1); !errors.Is(err, ErrNotFound) {
		t.Fatalf("vote on missing segment: %v, want ErrNotFound", err)
	}
}

// TestTakedownNeedsVerifiedQuorum: leaving 'approved' needs `quorum` distinct
// verified downvoters and more verified downvotes than upvotes, judged on
// current trust; other transitions need no quorum.
func TestTakedownNeedsVerifiedQuorum(t *testing.T) {
	s := openTest(t, Options{})
	mod := keyID(1000)
	if err := s.SyncModerators(ctx, []string{mod}); err != nil {
		t.Fatal(err)
	}
	seg := insert(t, s, randomFingerprint())
	if _, err := s.SetStatus(ctx, seg.ID, mod, StatusApproved, "looks right", 3); err != nil {
		t.Fatalf("pending -> approved needs no quorum: %v", err)
	}
	for _, target := range []string{StatusHidden, StatusPending} {
		_, err := s.SetStatus(ctx, seg.ID, mod, target, "", 3)
		var qe *QuorumError
		if !errors.As(err, &qe) || !errors.Is(err, ErrQuorumNotMet) || qe.Required != 3 || qe.VerifiedDownvotes != 0 {
			t.Fatalf("approved -> %s without votes: err = %v, want QuorumError{3,0,0}", target, err)
		}
	}
	// Three keys downvote while still 'new': nothing counts.
	for i := 1; i <= 3; i++ {
		s.Vote(ctx, seg.ID, keyID(i), -1)
	}
	if g := get(t, s, seg.ID); g.VerifiedDownvotes != 0 || g.Votes != -3 {
		t.Fatalf("new-key votes counted as verified: %+v", g)
	}
	// Verifying them later counts their existing votes.
	for i := 1; i <= 3; i++ {
		if _, err := s.SetTrust(ctx, mod, keyID(i), TrustVerified, ""); err != nil {
			t.Fatal(err)
		}
	}
	if g := get(t, s, seg.ID); g.VerifiedDownvotes != 3 || g.Status != StatusApproved {
		t.Fatalf("after verification: %+v, want 3 verified downvotes and still approved", g)
	}
	// Three verified upvotes tie it: still no quorum.
	for i := 4; i <= 6; i++ {
		s.SetTrust(ctx, mod, keyID(i), TrustVerified, "")
		s.Vote(ctx, seg.ID, keyID(i), 1)
	}
	if _, err := s.SetStatus(ctx, seg.ID, mod, StatusHidden, "", 3); !errors.Is(err, ErrQuorumNotMet) {
		t.Fatalf("tied verified vote: err = %v, want ErrQuorumNotMet", err)
	}
	// A moderator's own downvote counts as verified and breaks the tie.
	s.Vote(ctx, seg.ID, mod, -1)
	got, err := s.SetStatus(ctx, seg.ID, mod, StatusHidden, "confirmed wrong span", 3)
	if err != nil || got.Status != StatusHidden {
		t.Fatalf("takedown with quorum: %+v, %v", got, err)
	}
	// Hidden -> approved (restore) and pending -> hidden need no quorum.
	if _, err := s.SetStatus(ctx, seg.ID, mod, StatusApproved, "restored", 3); err != nil {
		t.Fatalf("restore: %v", err)
	}
	other := insert(t, s, randomFingerprint())
	if _, err := s.SetStatus(ctx, other.ID, mod, StatusHidden, "spam", 3); err != nil {
		t.Fatalf("pending -> hidden: %v", err)
	}
	// quorum <= 0 waives the check.
	waived := insert(t, s, randomFingerprint())
	s.SetStatus(ctx, waived.ID, mod, StatusApproved, "", 0)
	if _, err := s.SetStatus(ctx, waived.ID, mod, StatusHidden, "", 0); err != nil {
		t.Fatalf("quorum 0: %v", err)
	}

	log, err := s.ModerationLog(ctx, seg.ID)
	if err != nil {
		t.Fatal(err)
	}
	var trail []string
	for _, e := range log {
		trail = append(trail, e.From+">"+e.To)
	}
	if got := strings.Join(trail, " "); got != "pending>approved approved>hidden hidden>approved" {
		t.Fatalf("moderation log = %q", got)
	}
	if log[1].ActorID != mod || log[1].Reason != "confirmed wrong span" {
		t.Fatalf("log entry = %+v", log[1])
	}
}

func TestSetStatusValidation(t *testing.T) {
	s := openTest(t, Options{})
	seg := insert(t, s, randomFingerprint())
	if _, err := s.SetStatus(ctx, seg.ID, keyID(1), "deleted", "", 0); !errors.Is(err, ErrInvalidStatus) {
		t.Fatalf("invalid status: %v", err)
	}
	if _, err := s.SetStatus(ctx, "00000000000000000000000000000000", keyID(1), StatusApproved, "", 0); !errors.Is(err, ErrNotFound) {
		t.Fatalf("missing segment: %v", err)
	}
	if _, err := s.SetStatus(ctx, seg.ID, keyID(1), StatusPending, "", 0); err != nil {
		t.Fatalf("no-op transition: %v", err)
	}
	if log, _ := s.ModerationLog(ctx, seg.ID); len(log) != 0 {
		t.Fatalf("a no-op transition was logged: %+v", log)
	}
}

func TestTrustAndModeratorSync(t *testing.T) {
	s := openTest(t, Options{})
	m1, m2, v := keyID(1), keyID(2), keyID(3)
	if tr, err := s.Trust(ctx, v); err != nil || tr != TrustNew {
		t.Fatalf("unknown key trust = %q, %v; want new", tr, err)
	}
	if err := s.SyncModerators(ctx, []string{m1, m2, m1}); err != nil {
		t.Fatal(err)
	}
	for _, m := range []string{m1, m2} {
		if tr, _ := s.Trust(ctx, m); tr != TrustModerator {
			t.Fatalf("%s trust = %q, want moderator", m, tr)
		}
	}
	if _, err := s.SetTrust(ctx, m2, m1, TrustBanned, ""); !errors.Is(err, ErrModeratorManaged) {
		t.Fatalf("changing a moderator's trust: %v, want ErrModeratorManaged", err)
	}
	if _, err := s.SetTrust(ctx, m1, v, TrustModerator, ""); !errors.Is(err, ErrInvalidTrust) {
		t.Fatalf("granting moderator via SetTrust: %v, want ErrInvalidTrust", err)
	}
	prev, err := s.SetTrust(ctx, m1, v, TrustVerified, "good history")
	if err != nil || prev != TrustNew {
		t.Fatalf("SetTrust = %q, %v", prev, err)
	}

	// Moderator votes count as verified until the moderator is removed.
	seg := insert(t, s, randomFingerprint())
	s.Vote(ctx, seg.ID, m2, -1)
	if g := get(t, s, seg.ID); g.VerifiedDownvotes != 1 {
		t.Fatalf("moderator vote not verified: %+v", g)
	}
	if err := s.SyncModerators(ctx, []string{m1}); err != nil {
		t.Fatal(err)
	}
	if tr, _ := s.Trust(ctx, m2); tr != TrustNew {
		t.Fatalf("removed moderator trust = %q, want new", tr)
	}
	if g := get(t, s, seg.ID); g.VerifiedDownvotes != 0 || g.Votes != -1 {
		t.Fatalf("after demotion tally = %+v, want 0 verified, -1 raw", g)
	}
	log, _ := s.ModerationLog(ctx, m2)
	if len(log) != 2 || log[0].ActorID != ConfigActor || log[1].To != TrustNew {
		t.Fatalf("config moderator log = %+v", log)
	}

	// Banned keys count nowhere, not even in the raw score.
	s.SetTrust(ctx, m1, m2, TrustBanned, "vandalism")
	if g := get(t, s, seg.ID); g.Votes != 0 {
		t.Fatalf("banned key's vote still counted: %+v", g)
	}
}

func TestStats(t *testing.T) {
	s := openTest(t, Options{})
	a, b := insert(t, s, randomFingerprint()), insert(t, s, randomFingerprint())
	insert(t, s, randomFingerprint())
	setStatus(t, s, a.ID, StatusApproved)
	setStatus(t, s, b.ID, StatusHidden)
	st, err := s.Stats(ctx)
	if err != nil {
		t.Fatal(err)
	}
	want := map[string]int{"segments": 3, "pending": 1, "approved": 1, "hidden": 1, "visible": 1}
	for k, v := range want {
		if st[k] != v {
			t.Fatalf("stats[%s] = %d, want %d (all: %v)", k, st[k], v, st)
		}
	}
}
