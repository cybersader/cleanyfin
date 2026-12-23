package api

import (
	"fmt"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

func TestReleaseStatusIsAtomicAndFiltered(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.HideQuorum = 1 }})
	fp := randomFP(t)
	path := "/api/v1/releases/" + fp + "/status"
	a, b, c := e.submit(newKey(t), fp), e.submit(newKey(t), fp), e.submit(newKey(t), fp)
	other := e.submit(newKey(t), randomFP(t))
	expect(t, e.setStatus(c.ID, "hidden"), 200, "hide pending")
	approve := `{"status":"approved","fromStatus":"pending","reason":"reviewed"}`
	expect(t, e.signed(newKey(t), "POST", path, approve), 403, "not a moderator")
	for _, invalid := range []string{`{"status":"pending"}`, `{"status":"approved","fromStatus":"all"}`, `{"status":"approved","extra":true}`} {
		expect(t, e.signed(e.mod, "POST", path, invalid), 400, "invalid release action")
	}
	for _, n := range []int{2, 0} {
		rr := e.signed(e.mod, "POST", path, approve)
		expect(t, rr, 200, "approve release")
		if !strings.Contains(rr.Body.String(), fmt.Sprintf(`"updated":%d`, n)) {
			t.Fatal(rr.Body.String())
		}
	}
	if a.ID > b.ID {
		a, b = b, a
	}
	expect(t, e.vote(e.mod, a.ID, -1), 200, "first quorum")
	hide := `{"status":"hidden"}`
	expect(t, e.signed(e.mod, "POST", path, hide), 409, "second segment lacks quorum")
	log, err := e.st.ModerationLog(t.Context(), a.ID)
	if err != nil || len(log) != 1 || log[0].Reason != "reviewed" || len(e.lookup(fp, false)) != 2 {
		t.Fatalf("partial release change: %+v %v", log, err)
	}
	expect(t, e.vote(e.mod, b.ID, -1), 200, "second quorum")
	expect(t, e.signed(e.mod, "POST", path, hide), 200, "hide release")
	if len(e.lookup(fp, true)) != 0 || e.dumpAll()[other.ID].Status != store.StatusPending {
		t.Fatal("wrong release changed")
	}
	rr := e.do("GET", "/api/v1/dump?publishedOnly=true&limit=2", "")
	page := decode[dumpPage](t, rr)
	if len(page.Segments) != 2 || page.NextCursor == "" {
		t.Fatalf("filtered page: %+v", page)
	}
	next := decode[dumpPage](t, e.do("GET", "/api/v1/dump?publishedOnly=true&limit=2&cursor="+page.NextCursor, ""))
	if len(next.Segments) != 1 || next.Segments[0].Status != store.StatusHidden || next.NextCursor != "" {
		t.Fatalf("last page: %+v", next)
	}
	expect(t, e.do("GET", "/api/v1/dump?publishedOnly=unknown", ""), 400, "invalid dump flag")
}

func TestTakedownAndPrivateLog(t *testing.T) {
	e := newEnv(t, envConfig{})
	k, fp := newKey(t), randomFP(t)
	seg := e.submit(k, fp)
	e.approve(seg.ID)
	expect(t, e.vote(k, seg.ID, 1), 200, "vote")
	const remove = "/api/v1/takedowns"
	const logPath = "/api/v1/moderation/log"
	body := fmt.Sprintf(`{"segmentIds":[%q],"caseRef":"CASE-21","reason":"section 512"}`, seg.ID)
	expect(t, e.signed(k, "POST", remove, body), 403, "takedown requires moderator")
	for _, invalid := range []string{`{}`, `{"fingerprint":"bad","caseRef":"C","reason":"test"}`, fmt.Sprintf(`{"fingerprint":%q}`, fp), strings.Replace(body, "CASE-21", "a@example.org", 1), strings.Replace(body, "section 512", " ", 1), strings.Replace(body, "{", `{"fingerprint":"`+fp+`",`, 1), strings.Replace(body, "{", `{"complainant":"private",`, 1)} {
		expect(t, e.signed(e.mod, "POST", remove, invalid), 400, "invalid takedown")
	}
	missing := strings.Replace(body, "]", `,"00000000000000000000000000000000"]`, 1)
	expect(t, e.signed(e.mod, "POST", remove, missing), 404, "missing ID")
	if len(e.lookup(fp, false)) != 1 {
		t.Fatal("partially applied invalid removal")
	}
	expect(t, e.signed(e.mod, "POST", remove, body), 200, "takedown without quorum")
	if len(e.lookup(fp, true)) != 0 || len(e.dumpAll()) != 0 {
		t.Fatal("removed segment still served")
	}
	expect(t, e.vote(k, seg.ID, 1), 404, "vote after removal")
	expect(t, e.signed(k, "POST", "/api/v1/segments", submission(fp, nil)), 451, "blocked natural key")
	rr := e.signed(newKey(t), "POST", batchPath, batchBody(submission(fp, func(m map[string]any) { m["severity"] = 3 }), numberedSubmission(fp, 2)))
	expect(t, rr, 201, "mixed blocked and fresh spans")
	if out := decode[batchResponse](t, rr); out.Rejected != 1 || out.Results[0].Status != 451 || out.Submitted != 1 {
		t.Fatalf("blocked span: %+v", out)
	}
	expect(t, e.signed(e.mod, "POST", remove, fmt.Sprintf(`{"fingerprint":%q,"caseRef":"CASE-22","reason":"withdrawn"}`, fp)), 200, "remove by release")
	if len(e.dumpAll()) != 0 {
		t.Fatal("release still in dump")
	}
	expect(t, e.do("GET", logPath, ""), 401, "unsigned log")
	expect(t, e.signed(k, "GET", logPath, ""), 403, "private log")
	expect(t, e.signed(e.mod, "GET", logPath, "{}"), 413, "GET body rejected")
	expect(t, e.signed(e.mod, "GET", logPath+"?afterSeq=-1", ""), 400, "invalid sequence")
	rr = e.signed(e.mod, "GET", logPath+"?limit=1&afterSeq=2", "")
	expect(t, rr, 200, "signed GET")
	var page = decode[struct {
		Entries []store.LogEntry `json:"entries"`
		Next    int64            `json:"nextAfterSeq"`
	}](t, rr)
	if !strings.Contains(rr.Header().Get("Cache-Control"), "no-store") || len(page.Entries) != 1 || page.Next != 3 {
		t.Fatal(rr.Body.String())
	}
	entry := page.Entries[0]
	if entry.TargetID != seg.ID || entry.ActorID != e.mod.id || entry.To != "removed" || entry.CaseRef != "CASE-21" || entry.Reason != "section 512" {
		t.Fatalf("audit entry: %+v", entry)
	}
}

func TestNewRoutesRespectMirrorMode(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.ReadOnly = true }})
	for _, path := range []string{batchPath, "/api/v1/releases/" + randomFP(t) + "/status", "/api/v1/takedowns"} {
		expect(t, e.signed(e.mod, "POST", path, "{}"), 405, "mirror write")
	}
	expect(t, e.signed(e.mod, "GET", "/api/v1/moderation/log", ""), 403, "mirror private log")
}
