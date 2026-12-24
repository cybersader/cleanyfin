package api

import (
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

const titlePath = "/api/v1/releases/title"
const catalogPath = "/api/v1/catalog"

func titleBody(fp, id string) string {
	return fmt.Sprintf(`{"fingerprint":%q,"scheme":"tmdb_movie","externalId":%q,"durationMs":7200000}`, fp, id)
}

func (e *env) submitTitle(k key, fp, id string) store.ReleaseTitle {
	e.t.Helper()
	rr := e.signed(k, "POST", titlePath, titleBody(fp, id))
	expect(e.t, rr, 201, "submit title")
	return decode[store.ReleaseTitle](e.t, rr)
}

func (e *env) setTitle(id, status string) {
	e.t.Helper()
	body := `{"status":"` + status + `","reason":"reviewed"}`
	rr := e.signed(e.mod, "POST", titlePath+"/"+id+"/status", body)
	expect(e.t, rr, 200, "moderate title")
	if got := decode[store.ReleaseTitle](e.t, rr); got.ID != id || got.Status != status {
		e.t.Fatalf("unexpected title: %+v", got)
	}
}

func TestReleaseTitleSubmissionAndModeration(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.SubmissionPolicy = "verified" }})
	k, fp := newKey(t), randomFP(t)
	body := titleBody(fp, "10")
	expect(t, e.do("POST", titlePath, body), 401, "unsigned")
	expect(t, e.signed(k, "POST", titlePath, body), 403, "unverified")
	e.trust(k, store.TrustVerified)
	for _, bad := range []string{
		body + `{}`, body[:len(body)-1] + `,"status":"approved"}`,
		body[:len(body)-1] + `,"submitterId":"` + e.mod.id + `"}`,
		titleBody("jf:0123456789abcdef0123456789abcdef", "10"), titleBody(fp, "01"),
	} {
		expect(t, e.signed(k, "POST", titlePath, bad), 400, "bad title body")
	}
	rt := e.submitTitle(k, fp, "10")
	if rt.Status != store.StatusPending || rt.SubmitterID != k.id || !store.ValidSegmentID(rt.ID) || rt.CreatedAt != t0.Unix() {
		t.Fatalf("unexpected submitted link: %+v", rt)
	}
	path := titlePath + "/" + rt.ID + "/status"
	approve := `{"status":"approved"}`
	expect(t, e.signed(k, "POST", path, approve), 403, "non-moderator")
	expect(t, e.signed(e.mod, "POST", titlePath+"/bad/status", approve), 404, "malformed id")
	expect(t, e.signed(e.mod, "POST", titlePath+"/"+strings.Repeat("0", 32)+"/status", approve), 404, "unknown id")
	for _, bad := range []string{`{"status":"invalid"}`, `{"status":"hidden","title":"extra"}`, `{"status":"approved","reason":"` + strings.Repeat("a", MaxReasonLen+1) + `"}`} {
		expect(t, e.signed(e.mod, "POST", path, bad), 400, "invalid moderation")
	}
	e.setTitle(rt.ID, "approved")
	e.setTitle(rt.ID, "approved")
	retry := e.signed(k, "POST", titlePath, body[:len(body)-1]+`,"submitterId":"`+k.id+`"}`)
	expect(t, retry, 200, "retry")
	if got := decode[store.ReleaseTitle](t, retry); got.ID != rt.ID || got.Status != "approved" || retry.Header().Get("X-Cleanyfin-Deduplicated") != "true" {
		t.Fatalf("unexpected retry: %+v, %v", got, retry.Header())
	}
	e.setTitle(rt.ID, "hidden")
	log, err := e.st.ModerationLog(t.Context(), rt.ID)
	if err != nil || len(log) != 2 || log[0].TargetKind != "release_title" || log[0].ActorID != e.mod.id || log[0].From != "pending" ||
		log[0].To != "approved" || log[0].Reason != "reviewed" || log[1].From != "approved" || log[1].To != "hidden" {
		t.Fatalf("moderation log: %+v, %v", log, err)
	}
	e.trust(k, store.TrustBanned)
	expect(t, e.signed(k, "POST", titlePath, body), 403, "banned")
	ro := newEnv(t, envConfig{opts: func(o *Options) { o.ReadOnly = true }})
	expect(t, ro.do("POST", titlePath, body), 405, "mirror submit")
	expect(t, ro.do("POST", path, approve), 405, "mirror moderation")
}

func TestReleaseTitleSharedQuotaAndRowLimits(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	e.submit(k, randomFP(t))
	link := e.submitTitle(k, randomFP(t), "1")
	e.submitTitle(k, randomFP(t), "2")
	fp := randomFP(t)
	rr := e.signed(k, "POST", titlePath, titleBody(fp, "3"))
	expect(t, rr, 429, "fourth pending release")
	if !strings.Contains(rr.Body.String(), "pending_quota_exceeded") || rr.Header().Get("Retry-After") != "" {
		t.Fatalf("quota response: %v %s", rr.Header(), rr.Body.String())
	}
	expect(t, e.signed(k, "POST", "/api/v1/segments", submission(fp, nil)), 429, "titles count toward segment quota")
	e.setTitle(link.ID, "approved")
	e.submitTitle(k, fp, "3")

	e = newEnv(t, envConfig{opts: func(o *Options) { o.NewKeyRowsPerMinute = 1 }})
	e.submitTitle(k, fp, "1")
	rr = e.signed(newKey(t), "POST", titlePath, titleBody(fp, "2"))
	expect(t, rr, 429, "new-key rows per address")
	if rr.Header().Get("Retry-After") == "" {
		t.Fatal("missing Retry-After for address rate limit")
	}
	e.submitTitle(e.mod, fp, "2")
	for i := 1; i <= 3; i++ {
		peer := from(fmt.Sprintf("[2001:db8:9:%d::1]:1000", i))
		rr := e.signed(newKey(t), "POST", titlePath, titleBody(fp, "3"), peer)
		if i < 3 {
			expect(t, rr, 201, "under /48 limit")
		} else {
			expect(t, rr, 429, "over /48 limit")
		}
	}
}

func TestCatalogETagAndVisibility(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.HideQuorum = 0 }})
	k := newKey(t)
	fetch := func(want int) (string, []store.CatalogRelease) {
		t.Helper()
		rr := e.do("GET", catalogPath, "")
		expect(t, rr, 200, "get catalog")
		out := decode[struct {
			GeneratedAt int64                  `json:"generatedAtUnix"`
			Count       int                    `json:"count"`
			Releases    []store.CatalogRelease `json:"releases"`
		}](t, rr)
		if out.GeneratedAt != e.clock.Now().Unix() || out.Count != want || out.Releases == nil || len(out.Releases) != want {
			t.Fatalf("unexpected catalog: %s", rr.Body.String())
		}
		if strings.Contains(rr.Body.String(), "submitterId") || strings.Contains(rr.Body.String(), "ed25519:") {
			t.Fatalf("catalog exposed a contributor: %s", rr.Body.String())
		}
		data, _ := json.Marshal(out.Releases)
		sum := sha256.Sum256(data)
		tag := rr.Header().Get("ETag")
		if tag != fmt.Sprintf(`"%x"`, sum[:16]) || rr.Header().Get("Cache-Control") != "public, max-age=300" {
			t.Fatalf("unexpected cache headers: %v", rr.Header())
		}
		return tag, out.Releases
	}
	expect(t, e.do("GET", catalogPath+"?tmdb_movie=1", ""), 400, "catalog takes no queries")
	preflight := e.do("OPTIONS", catalogPath, "")
	if !strings.Contains(preflight.Header().Get("Access-Control-Allow-Headers"), "If-None-Match") || !strings.Contains(preflight.Header().Get("Access-Control-Expose-Headers"), "ETag") {
		t.Fatalf("CORS: %v", preflight.Header())
	}
	empty, _ := fetch(0)
	first, last := "osh:0000000000000001", "osh:ffffffffffffffff"
	seg := e.submit(k, last)
	e.approve(seg.ID)
	link := e.submitTitle(k, last, "2")
	other := e.submitTitle(k, first, "1")
	e.setTitle(other.ID, "approved")
	if tag, _ := fetch(0); tag != empty {
		t.Fatal("a pending title or segmentless release changed the catalog")
	}
	e.setTitle(link.ID, "approved")
	one, _ := fetch(1)
	pending := e.submit(k, first)
	if tag, _ := fetch(1); one == empty || tag != one {
		t.Fatal("only approved segments should affect the catalog")
	}
	e.approve(pending.ID)
	two, releases := fetch(2)
	if two == one || releases[0].Fingerprint != first || releases[1].Fingerprint != last || releases[0].ExternalIDs[0].ID != "1" {
		t.Fatalf("catalog order or ETag: %s %+v", two, releases)
	}
	e.clock.Advance(10 * time.Minute)
	if later, _ := fetch(2); later != two {
		t.Fatal("clock changed ETag")
	}
	for _, match := range []string{two, "W/" + two, `"old,opaque", W/` + two + `, "older"`, "*"} {
		rr := e.do("GET", catalogPath, "", header("If-None-Match", match))
		expect(t, rr, 304, match)
		if rr.Body.Len() != 0 || rr.Header().Get("ETag") != two || rr.Header().Get("Cache-Control") != "public, max-age=300" {
			t.Fatalf("304 headers/body: %v %s", rr.Header(), rr.Body.String())
		}
	}
	expect(t, e.do("GET", catalogPath, "", header("If-None-Match", one), header("If-None-Match", two)), 304, "repeated headers")
	expect(t, e.do("GET", catalogPath, "", header("If-None-Match", one)), 200, "stale ETag")
	expect(t, e.setStatus(pending.ID, "hidden"), 200, "hide segment")
	if tag, _ := fetch(1); tag != one {
		t.Fatal("segment withdrawal did not restore previous ETag")
	}
	e.setTitle(link.ID, "hidden")
	if tag, _ := fetch(0); tag != empty {
		t.Fatal("title withdrawal did not restore empty ETag")
	}
}

func TestReleaseTitleDumpPagination(t *testing.T) {
	e := newEnv(t, envConfig{})
	fp := randomFP(t)
	approved := e.submitTitle(e.mod, fp, "1")
	e.setTitle(approved.ID, "approved")
	pending := e.submitTitle(e.mod, fp, "2")
	hidden := e.submitTitle(e.mod, fp, "3")
	e.setTitle(hidden.ID, "hidden")
	get := func(q string) *httptest.ResponseRecorder { return e.do("GET", titlePath+"/dump?"+q, "") }
	for _, bad := range []string{"publishedOnly=yes", "publishedOnly=", "publishedOnly=1", "publishedOnly=false&publishedOnly=true", "limit=0", "limit=x", "cursor=" + strings.Repeat("a", maxCursorLen+1)} {
		expect(t, get(bad), 400, bad)
	}
	type page struct {
		GeneratedAt int64                `json:"generatedAtUnix"`
		Count       int                  `json:"count"`
		Limit       int                  `json:"limit"`
		Next        string               `json:"nextCursor"`
		Titles      []store.ReleaseTitle `json:"releaseTitles"`
	}
	published := decode[page](t, get("publishedOnly=true"))
	if published.GeneratedAt != t0.Unix() || published.Count != 1 || len(published.Titles) != 1 || published.Titles[0].ID != approved.ID || published.Next != "" {
		t.Fatalf("published: %+v", published)
	}
	a := decode[page](t, get("publishedOnly=false&limit=1"))
	b := decode[page](t, get("limit=1&cursor="+a.Next))
	if a.Limit != 1 || a.Count != 1 || b.Count != 1 || a.Next != a.Titles[0].ID || b.Next != "" || a.Next != min(approved.ID, pending.ID) || b.Titles[0].ID != max(approved.ID, pending.ID) {
		t.Fatalf("unexpected pages: %+v %+v", a, b)
	}
}

func TestTakedownRemovesReleaseTitlesAndBlocksRelisting(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	fp := "osh:abcdef0123456789"
	seg := e.submit(k, fp)
	e.approve(seg.ID)
	link := e.submitTitle(k, fp, "550")
	e.setTitle(link.ID, "approved")

	before := e.do("GET", catalogPath, "")
	expect(t, before, 200, "catalog before takedown")
	if !strings.Contains(before.Body.String(), fp) {
		t.Fatalf("expected %s in catalog before takedown: %s", fp, before.Body.String())
	}

	// Full-release takedown removes segments AND release_title rows, bumps catalog ETag, and blocks resubmission.
	td := e.signed(e.mod, "POST", "/api/v1/takedowns", fmt.Sprintf(`{"fingerprint":%q,"caseRef":"DMCA-1","reason":"removed"}`, fp))
	expect(t, td, 200, "takedown")

	after := e.do("GET", catalogPath, "", header("If-None-Match", before.Header().Get("ETag")))
	expect(t, after, 200, "catalog cache must invalidate after takedown")
	if strings.Contains(after.Body.String(), fp) {
		t.Fatalf("taken-down release remained in catalog: %s", after.Body.String())
	}

	dump := e.do("GET", titlePath+"/dump?publishedOnly=true", "")
	expect(t, dump, 200, "title dump after takedown")
	if strings.Contains(dump.Body.String(), fp) || !strings.Contains(dump.Body.String(), `"emptyConfirmed":true`) {
		t.Fatalf("expected scrubbed title dump with emptyConfirmed=true: %s", dump.Body.String())
	}

	// Resubmitting a title link for the taken-down release is blocked with 451.
	resub := e.signed(k, "POST", titlePath, fmt.Sprintf(`{"fingerprint":%q,"scheme":"tmdb_movie","externalId":"550","durationMs":100000}`, fp))
	expect(t, resub, 451, "blocked title resubmission after takedown")
}
