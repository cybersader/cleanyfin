package mirror

import (
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"reflect"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/api"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

func catalogStore(t *testing.T) *store.Store {
	t.Helper()
	st, err := store.Open(filepath.Join(t.TempDir(), "catalog.db"))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { st.Close() })
	return st
}

func catalogServer(t *testing.T, st *store.Store, readOnly bool) string {
	t.Helper()
	opts := api.DefaultOptions()
	opts.ReadOnly = readOnly
	srv := httptest.NewServer(api.New(st, slog.New(slog.NewTextHandler(io.Discard, nil)), opts))
	t.Cleanup(srv.Close)
	return srv.URL
}

func TestSyncTitleWithdrawalsAcrossMirrors(t *testing.T) {
	ctx := t.Context()
	up, middle, downstream := catalogStore(t), catalogStore(t), catalogStore(t)
	origin, relay := catalogServer(t, up, false), catalogServer(t, middle, true)
	fp, key := "osh:0123456789abcdef", "ed25519:"+strings.Repeat("a", 32)
	seg, err := up.InsertSegment(ctx, store.Segment{
		Fingerprint: fp, DurationMs: 100000, StartMs: 10, EndMs: 20,
		Category: "profanity", Severity: 1, Action: "mute", SubmitterID: key,
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := up.SetStatus(ctx, seg.ID, "mod", store.StatusApproved, "", 0); err != nil {
		t.Fatal(err)
	}
	setTitle := func(id, status string) {
		t.Helper()
		if _, err := up.SetReleaseTitleStatus(ctx, id, "mod", status, ""); err != nil {
			t.Fatal(err)
		}
	}
	var ids []string
	for _, id := range []string{"1", "2", "3"} {
		rt, _, err := up.SubmitReleaseTitle(ctx, store.ReleaseTitle{
			Fingerprint: fp, Scheme: "tmdb_movie", ExternalID: id, DurationMs: 100000, SubmitterID: key,
		}, false)
		if err != nil {
			t.Fatal(err)
		}
		ids = append(ids, rt.ID)
		if id != "3" {
			setTitle(rt.ID, store.StatusApproved)
		}
	}
	syncChain := func(wantTitles int) {
		t.Helper()
		want, err := up.Catalog(ctx)
		if err != nil || (wantTitles == 0) != (len(want) == 0) {
			t.Fatalf("upstream catalog: %+v, %v", want, err)
		}
		for _, hop := range []struct {
			source string
			target *store.Store
		}{{origin, middle}, {relay, downstream}} {
			res, err := Sync(ctx, hop.target, Options{SourceURL: hop.source, PageLimit: 1})
			if err != nil || res.ReleaseTitles != wantTitles || res.Segments != 1 {
				t.Fatalf("sync: %+v, %v", res, err)
			}
			links, _, err := hop.target.DumpReleaseTitlesPage(ctx, "", 10, false)
			if err != nil || len(links) != wantTitles {
				t.Fatalf("mirrored links: %+v, %v", links, err)
			}
			if got, err := hop.target.Catalog(ctx); err != nil || !reflect.DeepEqual(got, want) {
				t.Fatalf("mirror catalog: %+v, %v; want %+v", got, err, want)
			}
		}
	}
	syncChain(2)
	setTitle(ids[0], store.StatusHidden)
	syncChain(1)
	setTitle(ids[1], store.StatusPending)
	syncChain(0)
	setTitle(ids[1], store.StatusApproved)
	syncChain(1)
	setTitle(ids[1], store.StatusHidden)
	syncChain(0)
}

func TestTitleDumpFallbackAndSnapshotGuards(t *testing.T) {
	ctx := t.Context()
	st := catalogStore(t)
	rt := store.ReleaseTitle{
		ID: strings.Repeat("1", 32), Fingerprint: "osh:0123456789abcdef", DurationMs: 100000,
		Scheme: "imdb", ExternalID: "tt1234567", Status: store.StatusApproved, SubmitterID: "ed25519:" + strings.Repeat("a", 32),
	}
	for _, mode := range []string{"legacy", "empty", "local-id", "pending", "missing-key", "partial", "malformed"} {
		t.Run(mode, func(t *testing.T) {
			srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				switch r.URL.Path {
				case "/api/v1/dump":
					io.WriteString(w, `{"segments":[],"count":0,"limit":1,"emptyConfirmed":true}`)
				case "/api/v1/releases/title/dump":
					if r.URL.Query().Get("publishedOnly") != "true" {
						t.Error("sync requested unpublished titles")
					}
					link := rt
					page := map[string]any{"count": 1, "limit": 1}
					switch mode {
					case "legacy":
						http.NotFound(w, r)
						return
					case "empty":
						io.WriteString(w, `{"releaseTitles":[],"count":0,"limit":1}`)
						return
					case "local-id":
						link.Fingerprint = "jf:" + strings.Repeat("1", 32)
					case "pending":
						link.Status = store.StatusPending
					case "missing-key":
						link.SubmitterID = ""
					case "partial":
						if r.URL.Query().Get("cursor") != "" {
							http.NotFound(w, r)
							return
						}
						page["nextCursor"] = link.ID
					case "malformed":
						io.WriteString(w, `{"count":0,"limit":1,"emptyConfirmed":true}`)
						return
					}
					page["releaseTitles"] = []store.ReleaseTitle{link}
					json.NewEncoder(w).Encode(page)
				default:
					http.NotFound(w, r)
				}
			}))
			defer srv.Close()
			opts := Options{SourceURL: srv.URL}
			if mode == "legacy" {
				if res, err := Sync(ctx, st, opts); err != nil || res.ReleaseTitles != 0 {
					t.Fatalf("first sync from legacy hub: %+v, %v", res, err)
				}
				if confirmed, err := st.EmptyReleaseTitlesConfirmed(ctx); err != nil || confirmed {
					t.Fatalf("404 confirmed a deletion: %v, %v", confirmed, err)
				}
				seg := store.Segment{
					ID: strings.Repeat("2", 32), Fingerprint: rt.Fingerprint, DurationMs: 100000,
					StartMs: 10, EndMs: 20, Category: "profanity", Severity: 1, Action: "mute",
					Status: store.StatusApproved, SubmitterID: rt.SubmitterID,
				}
				if err := st.ReplaceMirrorData(ctx, srv.URL, store.MirrorData{
					Segments: []store.Segment{seg}, ReleaseTitles: []store.ReleaseTitle{rt},
				}, store.MirrorReplaceOptions{}); err != nil {
					t.Fatal(err)
				}
				// Rolling upstream back (404 on title dump) must preserve existing titles while still syncing segment takedowns.
				res, err := Sync(ctx, st, opts)
				if err != nil || res.Segments != 0 {
					t.Fatalf("legacy rollback sync should still apply segment removal: %+v, %v", res, err)
				}
				links, _, err := st.DumpReleaseTitlesPage(ctx, "", 10, true)
				if err != nil || len(links) != 1 || links[0] != rt {
					t.Fatalf("legacy rollback should preserve existing titles: %+v, %v", links, err)
				}
				return
			}
			if err := st.ReplaceMirrorData(ctx, srv.URL, store.MirrorData{ReleaseTitles: []store.ReleaseTitle{rt}}, store.MirrorReplaceOptions{}); err != nil {
				t.Fatal(err)
			}
			_, err := Sync(ctx, st, opts)
			if err == nil {
				t.Fatal("unexpectedly accepted incomplete or invalid snapshot")
			}
			if mode == "empty" && !errors.Is(err, store.ErrEmptyMirrorSync) {
				t.Fatalf("missing empty snapshot guard: %v", err)
			}
			if mode == "local-id" && !errors.Is(err, store.ErrInvalidReleaseTitle) {
				t.Fatalf("expected title validation error: %v", err)
			}
			links, _, err := st.DumpReleaseTitlesPage(ctx, "", 10, true)
			if err != nil || len(links) != 1 || links[0] != rt {
				t.Fatalf("failed sync changed previous snapshot: %+v, %v", links, err)
			}
		})
	}
	if err := st.ReplaceMirrorData(ctx, "https://other.example", store.MirrorData{}, store.MirrorReplaceOptions{TitlesEmptyConfirmed: true}); !errors.Is(err, store.ErrEmptyMirrorSync) {
		t.Fatalf("different source cleared last title: %v", err)
	}
}
