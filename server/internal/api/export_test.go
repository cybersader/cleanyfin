package api

import (
	"context"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"regexp"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

// upstreamMCFHeaderRE matches the container preamble required by delight-im/MovieContentFilter Mcf.php.
var upstreamMCFHeaderRE = regexp.MustCompile(`^WEBVTT Movie ?Content ?Filter 1\.1\.0\n\nNOTE\nSTART 00:00:00\.000\nEND \d{2}:\d{2}:\d{2}\.\d{3}\n\n`)

func TestExportMCFAndEDLAndReadOnlyMirror(t *testing.T) {
	st, err := store.Open(filepath.Join(t.TempDir(), "hub.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()

	fp := "osh:0123456789abcdef"
	s1, err := st.InsertSegment(context.Background(), store.Segment{
		Fingerprint: fp, DurationMs: 600_000, StartMs: 12_345, EndMs: 15_678,
		Category: "profanity", Severity: 3, Action: "mute", SubmitterID: "ed25519:11111111111111111111111111111111",
	})
	if err != nil {
		t.Fatal(err)
	}
	s2, err := st.InsertSegment(context.Background(), store.Segment{
		Fingerprint: fp, DurationMs: 600_000, StartMs: 60_000, EndMs: 75_000,
		Category: "violence", Severity: 2, Action: "skip", SubmitterID: "ed25519:11111111111111111111111111111111",
	})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := st.InsertSegment(context.Background(), store.Segment{
		Fingerprint: fp, DurationMs: 600_000, StartMs: 90_000, EndMs: 95_000,
		Category: "substance_use", Severity: 1, Action: "mark", SubmitterID: "ed25519:11111111111111111111111111111111",
	}); err != nil {
		t.Fatal(err)
	}
	// Approve s1 and s2; leave s3 pending.
	for _, id := range []string{s1.ID, s2.ID} {
		if _, err := st.SetStatus(context.Background(), id, "mod", store.StatusApproved, "ok", 0); err != nil {
			t.Fatal(err)
		}
	}

	opts := DefaultOptions()
	opts.ReadOnly = true
	h := New(st, slog.New(slog.NewTextHandler(io.Discard, nil)), opts)

	// 1. Default MCF export emits upstream MovieContentFilter 1.1.0 with approved segments only.
	rec := httptest.NewRecorder()
	h.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "/api/v1/segments/export?fp="+fp+"&format=mcf", nil))
	if rec.Code != http.StatusOK {
		t.Fatalf("mcf status = %d, body = %s", rec.Code, rec.Body.String())
	}
	if ct := rec.Header().Get("Content-Type"); !strings.HasPrefix(ct, "text/vtt") {
		t.Fatalf("mcf content-type = %q", ct)
	}
	if cd := rec.Header().Get("Content-Disposition"); !strings.Contains(cd, `osh_0123456789abcdef.mcf`) {
		t.Fatalf("mcf content-disposition = %q", cd)
	}
	body := rec.Body.String()
	if !upstreamMCFHeaderRE.MatchString(body) {
		t.Fatalf("mcf missing upstream 1.1.0 header:\n%s", body)
	}
	if !strings.Contains(body, "END 00:10:00.000\n\n") ||
		!strings.Contains(body, "00:00:12.345 --> 00:00:15.678\nlanguage=high=audio\n\n") ||
		!strings.Contains(body, "00:01:00.000 --> 00:01:15.000\nviolence=medium=both\n\n") {
		t.Fatalf("unexpected mcf cues:\n%s", body)
	}
	if strings.Contains(body, "drugs") {
		t.Fatalf("pending/mark segment leaked into MCF export:\n%s", body)
	}

	// Informational "mark" segments are omitted from MCF even when includePending=true.
	rec = httptest.NewRecorder()
	h.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "/api/v1/segments/export?fp="+fp+"&format=mcf&includePending=true", nil))
	if rec.Code != http.StatusOK || strings.Contains(rec.Body.String(), "drugs") {
		t.Fatalf("mark segment should be omitted from MCF: code=%d body=%s", rec.Code, rec.Body.String())
	}

	// 2. EDL export with includePending=true includes all 3 in strict 3-column Kodi/MPlayer format.
	rec = httptest.NewRecorder()
	h.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "/api/v1/segments/export?fp="+fp+"&format=edl&includePending=true", nil))
	if rec.Code != http.StatusOK {
		t.Fatalf("edl status = %d", rec.Code)
	}
	wantEDL := "12.345\t15.678\t1\n60.000\t75.000\t0\n90.000\t95.000\t2\n"
	if rec.Body.String() != wantEDL {
		t.Fatalf("edl =\n%q\nwant:\n%q", rec.Body.String(), wantEDL)
	}

	// 3. Invalid params rejected cleanly with 400.
	for _, bad := range []string{
		"/api/v1/segments/export",
		"/api/v1/segments/export?fp=bad",
		"/api/v1/segments/export?fp=" + fp + "&format=xml",
		"/api/v1/segments/export?fp=" + fp + "&includePending=maybe",
	} {
		rec = httptest.NewRecorder()
		h.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, bad, nil))
		if rec.Code != http.StatusBadRequest {
			t.Fatalf("%s -> %d, want 400", bad, rec.Code)
		}
	}

	// 4. ReadOnly CORS preflight advertises GET, OPTIONS only (no POST).
	rec = httptest.NewRecorder()
	h.ServeHTTP(rec, httptest.NewRequest(http.MethodOptions, "/api/v1/segments", nil))
	if rec.Code != http.StatusNoContent || rec.Header().Get("Access-Control-Allow-Methods") != "GET, OPTIONS" {
		t.Fatalf("read-only CORS preflight code=%d allow=%q", rec.Code, rec.Header().Get("Access-Control-Allow-Methods"))
	}

	// 5. ReadOnly mirror refuses every POST write route with 405 Method Not Allowed.
	for _, path := range []string{
		"/api/v1/segments",
		"/api/v1/segments/" + s1.ID + "/vote",
		"/api/v1/segments/" + s1.ID + "/status",
		"/api/v1/submitters/ed25519:11111111111111111111111111111111/trust",
	} {
		rec = httptest.NewRecorder()
		h.ServeHTTP(rec, httptest.NewRequest(http.MethodPost, path, strings.NewReader("{}")))
		if rec.Code != http.StatusMethodNotAllowed {
			t.Fatalf("POST %s on read-only mirror -> %d, want 405", path, rec.Code)
		}
	}
}
