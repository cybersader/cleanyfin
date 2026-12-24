package store

import (
	"errors"
	"reflect"
	"testing"
)

func testTitle() ReleaseTitle {
	return ReleaseTitle{Fingerprint: "osh:0123456789abcdef", Scheme: "tmdb_movie", ExternalID: "12", DurationMs: MaxDurationMs, SubmitterID: keyID(1)}
}

func TestValidateReleaseTitle(t *testing.T) {
	for _, tc := range []struct {
		scheme, id string
		valid      bool
	}{
		{"tmdb_movie", "1", true}, {"tmdb_movie", "9999999999", true},
		{"tmdb_movie", "0", false}, {"tmdb_movie", "012", false}, {"tmdb_movie", "10000000000", false},
		{"imdb", "tt0000001", true}, {"imdb", "tt1234567890", true},
		{"imdb", "tt123456", false}, {"imdb", "tt12345678901", false}, {"imdb", "TT1234567", false},
		{"wikidata", "Q1", true}, {"wikidata", "Q123456789012", true},
		{"wikidata", "Q0", false}, {"wikidata", "Q01", false}, {"wikidata", "Q1234567890123", false},
		{"wikidata", "q10", false}, {"wikidata", "Q12\n", false}, {"tmdb", "1", false}, {"", "", false},
	} {
		rt := testTitle()
		rt.Scheme, rt.ExternalID = tc.scheme, tc.id
		if err := ValidateReleaseTitle(rt); (err == nil) != tc.valid {
			t.Errorf("scheme=%q id=%q: %v, want valid=%v", tc.scheme, tc.id, err, tc.valid)
		}
	}
	for _, mutate := range []func(*ReleaseTitle){
		func(rt *ReleaseTitle) { rt.Fingerprint = "jf:0123456789abcdef0123456789abcdef" },
		func(rt *ReleaseTitle) { rt.Fingerprint = "osh:0123456789abcdeF" },
		func(rt *ReleaseTitle) { rt.Fingerprint = "osh:0123456789abcde" },
		func(rt *ReleaseTitle) { rt.DurationMs = 0 },
		func(rt *ReleaseTitle) { rt.DurationMs++ },
		func(rt *ReleaseTitle) { rt.SubmitterID = "invalid" },
		func(rt *ReleaseTitle) { rt.Status = "published" },
	} {
		rt := testTitle()
		mutate(&rt)
		if err := ValidateReleaseTitle(rt); !errors.Is(err, ErrInvalidReleaseTitle) {
			t.Errorf("accepted invalid link %+v: %v", rt, err)
		}
	}
}

func TestReleaseTitlePolicyAndPendingRows(t *testing.T) {
	s := openTest(t, Options{})
	rt := testTitle()
	if _, _, err := s.SubmitReleaseTitle(ctx, rt, true); !errors.Is(err, ErrSubmissionForbidden) {
		t.Fatalf("unverified submission: %v", err)
	}
	// Fill all but one of the shared pending slots with segments.
	segs := make([]Segment, 599)
	for i := range segs {
		segs[i] = Segment{Fingerprint: rt.Fingerprint, DurationMs: 100000, StartMs: int64(i), EndMs: int64(i + 1), Category: "violence", Action: "skip"}
	}
	if _, err := s.SubmitSegments(ctx, rt.SubmitterID, segs, false); err != nil {
		t.Fatal(err)
	}
	rt.Status = StatusApproved
	saved, created, err := s.SubmitReleaseTitle(ctx, rt, false)
	if err != nil || !created || saved.Status != StatusPending || !ValidSegmentID(saved.ID) {
		t.Fatalf("last slot: %+v, created=%v, err=%v", saved, created, err)
	}
	if retry, created, err := s.SubmitReleaseTitle(ctx, rt, false); err != nil || created || retry != saved {
		t.Fatalf("retry at quota: %+v, created=%v, err=%v", retry, created, err)
	}
	other := rt
	other.DurationMs--
	if _, _, err := s.SubmitReleaseTitle(ctx, other, false); !errors.Is(err, ErrPendingQuota) {
		t.Fatalf("601st pending row: %v", err)
	}
	if _, err := s.SetTrust(ctx, keyID(2), rt.SubmitterID, TrustVerified, ""); err != nil {
		t.Fatal(err)
	}
	if _, created, err := s.SubmitReleaseTitle(ctx, other, true); err != nil || !created {
		t.Fatalf("verified key, distinct duration: created=%v, err=%v", created, err)
	}
	if _, err := s.SetTrust(ctx, keyID(2), rt.SubmitterID, TrustBanned, ""); err != nil {
		t.Fatal(err)
	}
	if _, _, err := s.SubmitReleaseTitle(ctx, rt, false); !errors.Is(err, ErrSubmissionForbidden) {
		t.Fatalf("banned retry: %v", err)
	}
	if _, _, err := openTest(t, Options{MaxBytes: 1}).SubmitReleaseTitle(ctx, rt, false); !errors.Is(err, ErrStorageFull) {
		t.Fatalf("storage limit: %v", err)
	}
}

func TestCatalogAggregatesApprovedSegmentsAndDistinctLinks(t *testing.T) {
	s := openTest(t, Options{})
	fp := testTitle().Fingerprint
	for i, link := range []CatalogExternalID{{"wikidata", "Q12"}, {"imdb", "tt2222222"}, {"imdb", "tt1111111"}, {"wikidata", "Q12"}} {
		rt := testTitle()
		rt.Scheme, rt.ExternalID, rt.SubmitterID = link.Scheme, link.ID, keyID(i)
		saved, created, err := s.SubmitReleaseTitle(ctx, rt, false)
		if err != nil || !created {
			t.Fatalf("insert link %+v: %v", rt, err)
		}
		if _, err := s.SetReleaseTitleStatus(ctx, saved.ID, keyID(9), StatusApproved, ""); err != nil {
			t.Fatal(err)
		}
	}
	for i, duration := range []int64{3000, 2000, 3000, 2000, 1000} {
		seg, err := s.InsertSegment(ctx, Segment{Fingerprint: fp, DurationMs: duration, StartMs: int64(i), EndMs: int64(i + 1),
			Category: []string{"violence", "profanity"}[i%2], Action: "skip", SubmitterID: keyID(i)})
		if err != nil {
			t.Fatal(err)
		}
		if i == 4 {
			setStatus(t, s, seg.ID, StatusHidden)
		} else {
			setStatus(t, s, seg.ID, StatusApproved)
		}
		if i < 2 {
			continue
		}
		want := []CatalogRelease{{Fingerprint: fp, DurationMs: 2000, SegmentCount: 4,
			Categories:  map[string]int{"violence": 2, "profanity": 2},
			ExternalIDs: []CatalogExternalID{{"imdb", "tt1111111"}, {"imdb", "tt2222222"}, {"wikidata", "Q12"}},
		}}
		if i == 2 {
			want[0].DurationMs, want[0].SegmentCount, want[0].Categories["profanity"] = 3000, 3, 1
		}
		if got, err := s.Catalog(ctx); err != nil || !reflect.DeepEqual(got, want) {
			t.Fatalf("after segment %d: got %+v, %v; want %+v", i, got, err, want)
		}
	}
}

func TestTitleOnlyHubCannotBeOverwrittenByMirror(t *testing.T) {
	s := openTest(t, Options{})
	if _, _, err := s.SubmitReleaseTitle(ctx, testTitle(), false); err != nil {
		t.Fatal(err)
	}
	if err := s.CheckMirrorTarget(ctx); !errors.Is(err, ErrNotAMirrorDB) {
		t.Fatalf("check mirror target: %v", err)
	}
	if err := s.ReplaceMirrorData(ctx, "https://hub.example", MirrorData{}, MirrorReplaceOptions{AllowEmpty: true}); !errors.Is(err, ErrNotAMirrorDB) {
		t.Fatalf("replace title-only hub: %v", err)
	}
}
