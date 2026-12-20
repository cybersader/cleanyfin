package store

import (
	"errors"
	"strings"
	"testing"
)

func promoteVerified(t *testing.T, s *Store, id string) {
	t.Helper()
	if _, err := s.SetTrust(ctx, keyID(999), id, TrustVerified, "verified for test"); err != nil {
		t.Fatalf("promote %s: %v", id, err)
	}
}

func TestCuratorProfileValidationImmutabilityAndUniqueness(t *testing.T) {
	s := openTest(t, Options{})

	k1, k2 := keyID(1), keyID(2)
	promoteVerified(t, s, k1)
	promoteVerified(t, s, k2)

	p1, err := s.UpsertCuratorProfile(ctx, CuratorProfile{
		CuratorID:   k1,
		Handle:      "family-clean",
		DisplayName: "Family Clean",
		Description: "PG-friendly edits for living room viewing",
	})
	if err != nil {
		t.Fatalf("upsert p1: %v", err)
	}
	if p1.Handle != "family-clean" || p1.UpdatedAt == 0 {
		t.Fatalf("unexpected profile: %+v", p1)
	}

	// Same key can update its displayName and description while keeping its handle.
	p1Updated, err := s.UpsertCuratorProfile(ctx, CuratorProfile{
		CuratorID:   k1,
		Handle:      "family-clean",
		DisplayName: "Family Clean TV",
		Description: "Updated description",
	})
	if err != nil {
		t.Fatalf("update p1: %v", err)
	}
	if p1Updated.DisplayName != "Family Clean TV" {
		t.Fatalf("expected updated displayName, got %q", p1Updated.DisplayName)
	}

	// Same key cannot rename its handle (prevents handle release + takeover).
	if _, err := s.UpsertCuratorProfile(ctx, CuratorProfile{
		CuratorID:   k1,
		Handle:      "family-clean-2",
		DisplayName: "Renamed",
	}); !errors.Is(err, ErrCuratorHandleImmutable) {
		t.Fatalf("expected ErrCuratorHandleImmutable, got %v", err)
	}

	// Another key cannot claim the same handle.
	_, err = s.UpsertCuratorProfile(ctx, CuratorProfile{
		CuratorID:   k2,
		Handle:      "family-clean",
		DisplayName: "Copycat",
	})
	if !errors.Is(err, ErrCuratorHandleTaken) {
		t.Fatalf("expected ErrCuratorHandleTaken, got %v", err)
	}

	// Validation rejects bad handles, control/bidi chars, and oversized text.
	badCases := []CuratorProfile{
		{CuratorID: "not-a-key", Handle: "ok-name", DisplayName: "Ok"},
		{CuratorID: k2, Handle: "A", DisplayName: "Too short + uppercase"},
		{CuratorID: k2, Handle: "-bad", DisplayName: "Leading dash"},
		{CuratorID: k2, Handle: "BadUpper", DisplayName: "Uppercase"},
		{CuratorID: k2, Handle: "ok_handle", DisplayName: "   "},
		{CuratorID: k2, Handle: "ok_handle", DisplayName: "Line1\nLine2"},
		{CuratorID: k2, Handle: "ok_handle", DisplayName: "Tab\there"},
		{CuratorID: k2, Handle: "ok_handle", DisplayName: "ESC\x1b[31mred"},
		{CuratorID: k2, Handle: "ok_handle", DisplayName: "Bidi\u202eOverride"},
		{CuratorID: k2, Handle: "ok_handle", DisplayName: strings.Repeat("x", MaxCuratorDisplayNameLen+1)},
		{CuratorID: k2, Handle: "ok_handle", DisplayName: "Ok", Description: "a\nb"},
		{CuratorID: k2, Handle: "ok_handle", DisplayName: "Ok", Description: "Zero\u200fWidth"},
		{CuratorID: k2, Handle: "ok_handle", DisplayName: "Ok", Description: strings.Repeat("d", MaxCuratorDescriptionLen+1)},
	}
	for i, tc := range badCases {
		if _, err := s.UpsertCuratorProfile(ctx, tc); !errors.Is(err, ErrInvalidCurator) {
			t.Fatalf("case %d: expected ErrInvalidCurator, got %v", i, err)
		}
	}
}

func TestCuratorEndorsementAnnotationDemotionAndBan(t *testing.T) {
	s := openTest(t, Options{})
	fp := randomFingerprint()

	seg1 := insert(t, s, fp)
	seg2, err := s.InsertSegment(ctx, Segment{
		Fingerprint: fp, DurationMs: 1_000_000, StartMs: 50_000, EndMs: 55_000,
		Category: "violence", Severity: 3, Action: "skip", SubmitterID: keyID(1),
	})
	if err != nil {
		t.Fatal(err)
	}
	segPending, err := s.InsertSegment(ctx, Segment{
		Fingerprint: fp, DurationMs: 1_000_000, StartMs: 90_000, EndMs: 95_000,
		Category: "profanity", Severity: 1, Action: "mute", SubmitterID: keyID(1),
	})
	if err != nil {
		t.Fatal(err)
	}
	setStatus(t, s, seg1.ID, StatusApproved)
	setStatus(t, s, seg2.ID, StatusApproved)

	c1, c2 := keyID(10), keyID(11)
	promoteVerified(t, s, c1)
	promoteVerified(t, s, c2)

	// Unregistered curator cannot endorse.
	if _, _, err := s.SetCuratorEndorsement(ctx, c1, c1, seg1.ID, true, false); !errors.Is(err, ErrCuratorNotRegistered) {
		t.Fatalf("expected ErrCuratorNotRegistered, got %v", err)
	}

	if _, err := s.UpsertCuratorProfile(ctx, CuratorProfile{CuratorID: c1, Handle: "z-curator", DisplayName: "Z Curator"}); err != nil {
		t.Fatal(err)
	}
	if _, err := s.UpsertCuratorProfile(ctx, CuratorProfile{CuratorID: c2, Handle: "a-curator", DisplayName: "A Curator"}); err != nil {
		t.Fatal(err)
	}

	// Pending segment cannot be endorsed.
	if _, _, err := s.SetCuratorEndorsement(ctx, c1, c1, segPending.ID, true, false); !errors.Is(err, ErrSegmentNotApproved) {
		t.Fatalf("expected ErrSegmentNotApproved, got %v", err)
	}

	// Endorse seg1 by both curators (c1 locked, c2 unlocked).
	if _, created, err := s.SetCuratorEndorsement(ctx, c1, c1, seg1.ID, true, true); err != nil || !created {
		t.Fatalf("endorse c1: created=%v err=%v", created, err)
	}
	if _, created, err := s.SetCuratorEndorsement(ctx, c2, c2, seg1.ID, true, false); err != nil || !created {
		t.Fatalf("endorse c2: created=%v err=%v", created, err)
	}

	// ListCurators returns both ordered by handle with trust & endorsement counts.
	list, err := s.ListCurators(ctx)
	if err != nil {
		t.Fatal(err)
	}
	if len(list) != 2 || list[0].Handle != "a-curator" || list[0].Trust != TrustVerified || list[0].EndorsementCount != 1 || list[1].Handle != "z-curator" {
		t.Fatalf("unexpected curator list: %+v", list)
	}

	// Annotate segments (curatorsOnly=false keeps seg2 unannotated; seg1 has sorted handles + lock).
	segs, err := s.SegmentsByFingerprint(ctx, fp, false)
	if err != nil {
		t.Fatal(err)
	}
	resolved, err := s.ResolveCurators(ctx, []string{"z-curator", c2})
	if err != nil {
		t.Fatal(err)
	}
	annotated, err := s.AnnotateSegmentsWithCurators(ctx, segs, resolved, false)
	if err != nil {
		t.Fatal(err)
	}
	if len(annotated) != 2 {
		t.Fatalf("expected 2 segments, got %d", len(annotated))
	}
	if strings.Join(annotated[0].EndorsedBy, ",") != "a-curator,z-curator" || !annotated[0].CuratorLocked {
		t.Fatalf("unexpected annotated[0]: %+v", annotated[0])
	}
	if strings.Join(annotated[0].EndorsedByIDs, ",") != c1+","+c2 {
		t.Fatalf("unexpected annotated[0] EndorsedByIDs: %+v", annotated[0].EndorsedByIDs)
	}
	if len(annotated[1].EndorsedBy) != 0 || annotated[1].CuratorLocked {
		t.Fatalf("unexpected annotated[1]: %+v", annotated[1])
	}

	// curatorsOnly=true drops seg2.
	only, err := s.AnnotateSegmentsWithCurators(ctx, segs, resolved, true)
	if err != nil {
		t.Fatal(err)
	}
	if len(only) != 1 || only[0].ID != seg1.ID {
		t.Fatalf("expected only seg1, got %+v", only)
	}

	// Demoting seg1 back to pending strips curator lock/endorsement even with includePending=true!
	setStatus(t, s, seg1.ID, StatusPending)
	pendingSegs, err := s.SegmentsByFingerprint(ctx, fp, true)
	if err != nil {
		t.Fatal(err)
	}
	demotedAnnotated, err := s.AnnotateSegmentsWithCurators(ctx, pendingSegs, resolved, false)
	if err != nil {
		t.Fatal(err)
	}
	for _, seg := range demotedAnnotated {
		if seg.ID == seg1.ID && (len(seg.EndorsedBy) != 0 || seg.CuratorLocked) {
			t.Fatalf("demoted segment must not retain curator lock/endorsement: %+v", seg)
		}
	}
	demotedOnly, err := s.AnnotateSegmentsWithCurators(ctx, pendingSegs, resolved, true)
	if err != nil {
		t.Fatal(err)
	}
	if len(demotedOnly) != 0 {
		t.Fatalf("demoted segment must be excluded by curatorsOnly=true, got %+v", demotedOnly)
	}
	// Restore seg1 to approved for remaining checks.
	setStatus(t, s, seg1.ID, StatusApproved)

	// Removing c1's endorsement leaves c2 (unlocked) and logs to moderation_log.
	if _, removed, err := s.SetCuratorEndorsement(ctx, c1, c1, seg1.ID, false, false); err != nil || !removed {
		t.Fatalf("remove endorsement: removed=%v err=%v", removed, err)
	}
	segs, err = s.SegmentsByFingerprint(ctx, fp, false)
	if err != nil {
		t.Fatal(err)
	}
	annotated2, err := s.AnnotateSegmentsWithCurators(ctx, segs, resolved, false)
	if err != nil {
		t.Fatal(err)
	}
	if strings.Join(annotated2[0].EndorsedBy, ",") != "a-curator" || annotated2[0].CuratorLocked {
		t.Fatalf("expected only a-curator unlocked after removal, got %+v", annotated2[0])
	}

	var logCount int
	if err := s.db.QueryRowContext(ctx, `SELECT COUNT(*) FROM moderation_log WHERE target_kind = 'curator_endorsement'`).Scan(&logCount); err != nil {
		t.Fatal(err)
	}
	if logCount != 3 { // c1 locked, c2 endorsed, c1 removed
		t.Fatalf("expected 3 curator_endorsement moderation_log entries, got %d", logCount)
	}

	// Demoting c2 to 'new' hides c2 from ListCurators, GetCurator, and DumpCuratorsPage.
	if _, err := s.SetTrust(ctx, keyID(999), c2, TrustNew, "demoted"); err != nil {
		t.Fatal(err)
	}
	if _, err := s.GetCurator(ctx, "a-curator"); !errors.Is(err, ErrNotFound) {
		t.Fatalf("expected ErrNotFound for demoted curator, got %v", err)
	}
	afterDemote, err := s.ListCurators(ctx)
	if err != nil || len(afterDemote) != 1 || afterDemote[0].Handle != "z-curator" {
		t.Fatalf("expected only z-curator after demotion, got %+v (err=%v)", afterDemote, err)
	}
	// Demoted c2 can still remove their own endorsement.
	if _, removed, err := s.SetCuratorEndorsement(ctx, c2, c2, seg1.ID, false, false); err != nil || !removed {
		t.Fatalf("demoted curator self-remove failed: removed=%v err=%v", removed, err)
	}

	// Banning c1 hides c1 too.
	if _, err := s.SetTrust(ctx, keyID(999), c1, TrustBanned, "spam"); err != nil {
		t.Fatal(err)
	}
	afterBan, err := s.ListCurators(ctx)
	if err != nil || len(afterBan) != 0 {
		t.Fatalf("expected 0 curators after banning c1, got %+v (err=%v)", afterBan, err)
	}
}

func TestDumpCuratorsPaginationAndEmptyMirrorGuard(t *testing.T) {
	s := openTest(t, Options{})
	fp := randomFingerprint()

	c1, c2, c3 := keyID(20), keyID(21), keyID(22)
	for i, cid := range []string{c1, c2, c3} {
		promoteVerified(t, s, cid)
		if _, err := s.UpsertCuratorProfile(ctx, CuratorProfile{
			CuratorID:   cid,
			Handle:      "cur-" + string(rune('a'+i)),
			DisplayName: "Curator " + string(rune('A'+i)),
		}); err != nil {
			t.Fatal(err)
		}
	}
	var segs []Segment
	for i := 0; i < 3; i++ {
		seg, err := s.InsertSegment(ctx, Segment{
			Fingerprint: fp, DurationMs: 1_000_000,
			StartMs: int64(10_000 + i*10_000), EndMs: int64(12_000 + i*10_000),
			Category: "profanity", Severity: 1, Action: "mute", SubmitterID: c1,
		})
		if err != nil {
			t.Fatal(err)
		}
		setStatus(t, s, seg.ID, StatusApproved)
		if _, _, err := s.SetCuratorEndorsement(ctx, c1, c1, seg.ID, true, i == 0); err != nil {
			t.Fatal(err)
		}
		segs = append(segs, get(t, s, seg.ID))
	}

	// Paginate profiles with limit=2 -> 3 profiles across 2 pages, each preserving trust=verified.
	var allProfiles []CuratorProfile
	cursor := ""
	pPages := 0
	for {
		page, next, err := s.DumpCuratorsPage(ctx, cursor, 2)
		if err != nil {
			t.Fatal(err)
		}
		allProfiles = append(allProfiles, page...)
		pPages++
		if next == "" {
			break
		}
		cursor = next
	}
	if len(allProfiles) != 3 || pPages != 2 || allProfiles[0].Trust != TrustVerified {
		t.Fatalf("expected 3 verified profiles across 2 pages, got %d across %d (%+v)", len(allProfiles), pPages, allProfiles)
	}

	// Paginate endorsements with limit=2 -> 3 endorsements across 2 pages.
	var allEndorse []CuratorEndorsement
	cursor = ""
	ePages := 0
	for {
		page, next, err := s.DumpCuratorEndorsementsPage(ctx, cursor, 2)
		if err != nil {
			t.Fatal(err)
		}
		allEndorse = append(allEndorse, page...)
		ePages++
		if next == "" {
			break
		}
		cursor = next
	}
	if len(allEndorse) != 3 || ePages != 2 {
		t.Fatalf("expected 3 endorsements across 2 pages, got %d across %d", len(allEndorse), ePages)
	}

	if _, _, err := s.DumpCuratorEndorsementsPage(ctx, "not-a-valid-cursor", 10); !errors.Is(err, ErrInvalidCursor) {
		t.Fatalf("expected ErrInvalidCursor, got %v", err)
	}

	// Populated mirror refuses to silently wipe curators to 0 unless AllowEmpty is set.
	mirror := openTest(t, Options{})
	if err := mirror.ReplaceMirrorFull(ctx, "https://hub.example", segs, nil, allProfiles, allEndorse, MirrorReplaceOptions{}); err != nil {
		t.Fatalf("initial mirror sync: %v", err)
	}
	if err := mirror.ReplaceMirrorFull(ctx, "https://hub.example", segs, nil, nil, nil, MirrorReplaceOptions{}); !errors.Is(err, ErrEmptyMirrorSync) {
		t.Fatalf("expected ErrEmptyMirrorSync when wiping populated curators, got %v", err)
	}
	// Existing curators remain intact after refused wipe, and preserve trust=verified.
	gotCurators, err := mirror.ListCurators(ctx)
	if err != nil || len(gotCurators) != 3 || gotCurators[0].Trust != TrustVerified {
		t.Fatalf("expected 3 verified curators preserved on mirror, got %+v (err=%v)", gotCurators, err)
	}
}
