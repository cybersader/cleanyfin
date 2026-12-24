package mirror

import (
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"reflect"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

func publishedV2() store.CalibrationV2 {
	return store.CalibrationV2{
		ID: strings.Repeat("1", 32), SubmitterID: "ed25519:" + strings.Repeat("a", 32), Status: store.StatusApproved,
		SourceFingerprint: "osh:0123456789abcdef", TargetFingerprint: "osh:fedcba9876543210",
		SourceDurationMs: 100000, TargetDurationMs: 100000, Method: "subtitle_text",
		Intervals: []store.CalibrationInterval{{RefEndMs: 100000, ScalePpm: 959041, AnchorCount: 5, MaxResidualMs: 12}},
	}
}

func TestSyncCalibrationV2WithdrawalAcrossMirrors(t *testing.T) {
	ctx := t.Context()
	up, middle, downstream := catalogStore(t), catalogStore(t), catalogStore(t)
	origin, relay := catalogServer(t, up, false), catalogServer(t, middle, true)
	cal := publishedV2()
	seg, err := up.InsertSegment(ctx, store.Segment{
		Fingerprint: cal.TargetFingerprint, DurationMs: 100000, StartMs: 10, EndMs: 20,
		Category: "profanity", Severity: 1, Action: "mute", SubmitterID: cal.SubmitterID,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := up.SetStatus(ctx, seg.ID, "mod", store.StatusApproved, "", 0); err != nil {
		t.Fatal(err)
	}
	var ids []string
	for _, method := range []string{"subtitle_text", "audio_chroma", "profanity_timestamps"} {
		cal.Method = method
		saved, created, err := up.SubmitCalibrationV2(ctx, cal, false)
		if err != nil || !created || saved.Status != store.StatusPending {
			t.Fatalf("submit: %+v, %v", saved, err)
		}
		ids = append(ids, saved.ID)
	}
	set := func(index int, status string) {
		t.Helper()
		if _, err := up.SetCalibrationV2Status(ctx, ids[index], "mod", status, ""); err != nil {
			t.Fatal(err)
		}
	}
	syncChain := func(n, segments int, confirmed bool) {
		t.Helper()
		want, _, err := up.DumpCalibrationsV2Page(ctx, "", 10, true)
		if err != nil || len(want) != n {
			t.Fatalf("upstream: %+v, %v", want, err)
		}
		for _, hop := range []struct {
			source string
			target *store.Store
		}{{origin, middle}, {relay, downstream}} {
			res, err := Sync(ctx, hop.target, Options{SourceURL: hop.source, PageLimit: 1})
			if err != nil || res.CalibrationsV2 != n || res.Segments != segments {
				t.Fatalf("sync: %+v, %v", res, err)
			}
			got, _, err := hop.target.DumpCalibrationsV2Page(ctx, "", 10, false)
			if err != nil || !reflect.DeepEqual(got, want) {
				t.Fatalf("mirrored maps: %+v, %v; want %+v", got, err, want)
			}
			if ok, err := hop.target.EmptyCalibrationsV2Confirmed(ctx); err != nil || ok != confirmed {
				t.Fatalf("empty confirmation: %v, %v", ok, err)
			}
			if rows, err := hop.target.CalibrationsV2ByHashPrefix(ctx, store.HashFingerprint(cal.SourceFingerprint)[:8], false); err != nil || len(rows) != n {
				t.Fatalf("mirrored hash: %+v, %v", rows, err)
			}
		}
	}
	syncChain(0, 1, false)
	set(0, store.StatusApproved)
	set(1, store.StatusApproved)
	syncChain(2, 1, false)
	set(0, store.StatusHidden)
	syncChain(1, 1, false)
	set(1, store.StatusPending)
	syncChain(0, 1, true)
	set(1, store.StatusApproved)
	syncChain(1, 1, false)
	if _, err := up.Takedown(ctx, cal.TargetFingerprint, nil, "mod", "CASE-1", "removed"); err != nil {
		t.Fatal(err)
	}
	syncChain(0, 0, true)
}

func TestSyncCalibrationV2RollbackAndSnapshotGuards(t *testing.T) {
	ctx := t.Context()
	for _, mode := range []string{"legacy", "unconfirmed", "missing-array", "partial", "bad-id", "missing-key", "pending", "invalid-map", "duplicate"} {
		t.Run(mode, func(t *testing.T) {
			st := catalogStore(t)
			cal := publishedV2()
			srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				switch r.URL.Path {
				case "/api/v1/dump":
					io.WriteString(w, `{"segments":[],"count":0,"limit":1,"emptyConfirmed":true}`)
				case "/api/v1/releases/title/dump":
					io.WriteString(w, `{"releaseTitles":[],"count":0,"limit":1,"emptyConfirmed":true}`)
				case "/api/v1/calibrations/v2/dump":
					if r.URL.Query().Get("publishedOnly") != "true" {
						t.Error("mirror requested unpublished maps")
					}
					row := publishedV2()
					page := map[string]any{"count": 1, "limit": 1}
					switch mode {
					case "legacy":
						http.NotFound(w, r)
						return
					case "unconfirmed":
						io.WriteString(w, `{"calibrations":[],"count":0,"limit":1}`)
						return
					case "missing-array":
						io.WriteString(w, `{"count":0,"limit":1,"emptyConfirmed":true}`)
						return
					case "partial", "duplicate":
						if mode == "partial" && r.URL.Query().Get("cursor") != "" {
							http.NotFound(w, r)
							return
						}
						page["nextCursor"] = row.ID
					case "bad-id":
						row.ID = strings.Repeat("F", 32)
					case "missing-key":
						row.SubmitterID = ""
					case "pending":
						row.Status = store.StatusPending
					case "invalid-map":
						row.Intervals[0].MaxResidualMs = 501
					}
					page["calibrations"] = []store.CalibrationV2{row}
					json.NewEncoder(w).Encode(page)
				default:
					http.NotFound(w, r)
				}
			}))
			defer srv.Close()
			opts := Options{SourceURL: srv.URL, MaxPages: 3}
			if mode == "legacy" {
				if _, err := Sync(ctx, st, opts); err != nil {
					t.Fatalf("fresh legacy mirror: %v", err)
				}
				if confirmed, err := st.EmptyCalibrationsV2Confirmed(ctx); err != nil || confirmed {
					t.Fatalf("404 confirmed a deletion: %v, %v", confirmed, err)
				}
			}
			seg := store.Segment{
				ID: strings.Repeat("2", 32), Fingerprint: cal.SourceFingerprint, DurationMs: 100000,
				StartMs: 10, EndMs: 20, Category: "profanity", Severity: 1, Action: "mute",
				Status: store.StatusApproved, SubmitterID: cal.SubmitterID,
			}
			snapshot := store.MirrorData{Segments: []store.Segment{seg}, CalibrationsV2: []store.CalibrationV2{cal}}
			if err := st.ReplaceMirrorData(ctx, srv.URL, snapshot, store.MirrorReplaceOptions{}); err != nil {
				t.Fatal(err)
			}
			_, err := Sync(ctx, st, opts)
			wantSegments := 1
			if mode == "legacy" {
				if err != nil {
					t.Fatalf("rollback blocked segment takedown: %v", err)
				}
				wantSegments = 0
			} else if err == nil {
				t.Fatal("accepted invalid snapshot")
			}
			if mode == "unconfirmed" && !errors.Is(err, store.ErrEmptyMirrorSync) {
				t.Fatalf("wrong empty error: %v", err)
			}
			got, _, err := st.DumpCalibrationsV2Page(ctx, "", 10, true)
			if err != nil || !reflect.DeepEqual(got, snapshot.CalibrationsV2) {
				t.Fatalf("lost previous maps: %+v, %v", got, err)
			}
			segs, err := st.SegmentsByFingerprint(ctx, seg.Fingerprint, false)
			if err != nil || len(segs) != wantSegments {
				t.Fatalf("segment count: %d, want %d: %v", len(segs), wantSegments, err)
			}
			if err := st.ReplaceMirrorData(ctx, "https://other.example", store.MirrorData{Segments: segs}, store.MirrorReplaceOptions{CalibrationsV2EmptyConfirmed: true}); !errors.Is(err, store.ErrEmptyMirrorSync) {
				t.Fatalf("another source cleared maps: %v", err)
			}
			// Switching to a DIFFERENT older hub (404) must NOT preserve the first hub's v2 maps.
			if err := st.ReplaceMirrorData(ctx, "https://other-legacy.example", store.MirrorData{Segments: segs}, store.MirrorReplaceOptions{PreserveCalibrationsV2: true}); !errors.Is(err, store.ErrEmptyMirrorSync) {
				t.Fatalf("switching to different legacy source must not silently preserve old hub maps: %v", err)
			}
			if err := st.ReplaceMirrorData(ctx, "https://other-legacy.example", store.MirrorData{Segments: segs}, store.MirrorReplaceOptions{PreserveCalibrationsV2: true, AllowEmpty: true}); err != nil {
				t.Fatalf("explicit allow-empty switch to different legacy source failed: %v", err)
			}
			if afterSwitch, _, err := st.DumpCalibrationsV2Page(ctx, "", 10, true); err != nil || len(afterSwitch) != 0 {
				t.Fatalf("switching to different legacy hub kept first hub's v2 maps: %+v, %v", afterSwitch, err)
			}
		})
	}
}
