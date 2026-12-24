package api

import (
	"fmt"
	"reflect"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

const calibrationV2Path = "/api/v1/calibrations/v2"

func calibrationV2Body(source, target string) string {
	return fmt.Sprintf(`{"sourceFingerprint":%q,"targetFingerprint":%q,"sourceDurationMs":7190000,"targetDurationMs":7200000,
		"method":"subtitle_text","intervals":[
		{"refStartMs":0,"refEndMs":100000,"scalePpm":1000000,"offsetMs":0,"anchorCount":3,"maxResidualMs":100},
		{"refStartMs":110000,"refEndMs":7200000,"scalePpm":1000000,"offsetMs":-10000,"anchorCount":4,"maxResidualMs":50}]}`, source, target)
}

func (e *env) submitV2(k key, body string) store.CalibrationV2 {
	e.t.Helper()
	rr := e.signed(k, "POST", calibrationV2Path, body)
	expect(e.t, rr, 201, "submit v2 calibration")
	return decode[store.CalibrationV2](e.t, rr)
}

func (e *env) setV2(id, status string) {
	e.t.Helper()
	rr := e.signed(e.mod, "POST", calibrationV2Path+"/"+id+"/status", `{"status":"`+status+`","reason":"reviewed"}`)
	expect(e.t, rr, 200, "moderate v2 calibration")
	if got := decode[store.CalibrationV2](e.t, rr); got.ID != id || got.Status != status {
		e.t.Fatalf("moderated calibration: %+v", got)
	}
}

type v2Dump struct {
	GeneratedAtUnix int64                 `json:"generatedAtUnix"`
	Count           int                   `json:"count"`
	Limit           int                   `json:"limit"`
	NextCursor      string                `json:"nextCursor"`
	Calibrations    []store.CalibrationV2 `json:"calibrations"`
	EmptyConfirmed  bool                  `json:"emptyConfirmed"`
}

func (e *env) dumpV2(query string) v2Dump {
	e.t.Helper()
	rr := e.do("GET", calibrationV2Path+"/dump?"+query, "")
	expect(e.t, rr, 200, "dump v2 calibrations")
	page := decode[v2Dump](e.t, rr)
	if page.GeneratedAtUnix != t0.Unix() || page.Calibrations == nil || page.Count != len(page.Calibrations) || page.Limit < page.Count {
		e.t.Fatalf("invalid dump page: %s", rr.Body.String())
	}
	return page
}

func TestCalibrationV2SignedLifecycle(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.SubmissionPolicy = "verified" }})
	k, fp, target := newKey(t), randomFP(t), randomFP(t)
	body := calibrationV2Body(fp, target)
	expect(t, e.do("POST", calibrationV2Path, body), 401, "unsigned")
	expect(t, e.signed(k, "POST", calibrationV2Path, body), 403, "unverified")
	e.trust(k, store.TrustVerified)
	for _, bad := range []string{
		body + `{}`, body[:len(body)-1] + `,"status":"approved"}`, body[:len(body)-1] + `,"submitterId":"` + e.mod.id + `"}`,
		strings.Replace(body, `"anchorCount":3`, `"text":"extra","anchorCount":3`, 1),
		strings.Replace(body, `"scalePpm":1000000`, `"scalePpm":1000000.5`, 1),
		strings.Replace(body, "subtitle_text", "manual", 1),
	} {
		expect(t, e.signed(k, "POST", calibrationV2Path, bad), 400, "invalid body")
	}
	cal := e.submitV2(k, body)
	if !store.ValidSegmentID(cal.ID) || cal.SubmitterID != k.id || cal.Status != store.StatusPending || cal.CreatedAt != t0.Unix() ||
		cal.SourceFingerprint != fp || cal.TargetFingerprint != target || len(cal.Intervals) != 2 || cal.Intervals[1].OffsetMs != -10000 {
		t.Fatalf("submitted map: %+v", cal)
	}
	prefix := store.HashFingerprint(fp)[:8]
	checkReads := func(includePending bool, want int) {
		t.Helper()
		direct, hash := calibrationV2Path+"?fp="+fp, calibrationV2Path+"/hash/"+prefix
		if includePending {
			direct += "&includePending=true"
			hash += "?includePending=true"
		}
		rr := e.do("GET", direct, "")
		expect(t, rr, 200, "lookup by fingerprint")
		got := decode[struct {
			Fingerprint  string
			Calibrations []store.CalibrationV2
		}](t, rr)
		if got.Fingerprint != fp || got.Calibrations == nil || len(got.Calibrations) != want || (want == 1 && !reflect.DeepEqual(got.Calibrations[0], cal)) {
			t.Fatalf("fingerprint lookup: %s", rr.Body.String())
		}
		rr = e.do("GET", hash, "")
		expect(t, rr, 200, "lookup by hash")
		byHash := decode[struct {
			Prefix        string
			ByFingerprint map[string][]store.CalibrationV2
		}](t, rr)
		if byHash.Prefix != prefix || byHash.ByFingerprint == nil || len(byHash.ByFingerprint) != want || (want == 1 && !reflect.DeepEqual(byHash.ByFingerprint[fp], got.Calibrations)) {
			t.Fatalf("hash lookup: %s", rr.Body.String())
		}
	}
	checkReads(false, 0)
	checkReads(true, 1)
	if page := e.dumpV2("publishedOnly=true"); page.Count != 0 || page.EmptyConfirmed {
		t.Fatalf("pending page: %+v", page)
	}
	path := calibrationV2Path + "/" + cal.ID + "/status"
	const approve = `{"status":"approved"}`
	expect(t, e.signed(k, "POST", path, approve), 403, "not a moderator")
	expect(t, e.signed(e.mod, "POST", path, `{"status":"invalid"}`), 400, "invalid status")
	expect(t, e.signed(e.mod, "POST", path, `{"status":"hidden","reason":"`+strings.Repeat("a", MaxReasonLen+1)+`"}`), 400, "long reason")
	expect(t, e.signed(e.mod, "POST", calibrationV2Path+"/bad/status", approve), 404, "invalid ID")
	e.setV2(cal.ID, "approved")
	e.setV2(cal.ID, "approved")
	cal.Status = store.StatusApproved
	checkReads(false, 1)
	if page := e.dumpV2("publishedOnly=true"); page.Count != 1 || !reflect.DeepEqual(page.Calibrations[0], cal) {
		t.Fatalf("published: %+v", page)
	}
	v1 := e.do("GET", "/api/v1/calibrations?fp="+fp+"&includePending=true", "")
	expect(t, v1, 200, "v1 lookup")
	if !strings.Contains(v1.Body.String(), `"calibrations":[]`) {
		t.Fatalf("v2 leaked into v1: %s", v1.Body.String())
	}
	// Reordering JSON keys and adding the matching submitter must not create another row.
	reordered := strings.Replace(body, `"refStartMs":0,"refEndMs":100000`, `"refEndMs":100000, "refStartMs":0`, 1)
	retry := e.signed(k, "POST", calibrationV2Path, reordered[:len(reordered)-1]+`,"submitterId":"`+k.id+`"}`)
	expect(t, retry, 200, "retry")
	if retry.Header().Get("X-Cleanyfin-Deduplicated") != "true" || !reflect.DeepEqual(decode[store.CalibrationV2](t, retry), cal) {
		t.Fatalf("retry: %s", retry.Body.String())
	}
	e.setV2(cal.ID, "hidden")
	checkReads(true, 0)
	log, err := e.st.ModerationLog(t.Context(), cal.ID)
	if err != nil || len(log) != 2 || log[0].TargetKind != "calibration_v2" || log[0].ActorID != e.mod.id || log[0].Reason != "reviewed" || log[0].From != "pending" || log[1].From != "approved" || log[1].To != "hidden" {
		t.Fatalf("moderation log: %+v, %v", log, err)
	}
	ro := newEnv(t, envConfig{opts: func(o *Options) { o.ReadOnly = true }})
	expect(t, ro.do("POST", calibrationV2Path, body), 405, "mirror submission")
	expect(t, ro.do("POST", path, approve), 405, "mirror moderation")
}

func TestCalibrationV2PaginationAndNaturalKey(t *testing.T) {
	e := newEnv(t, envConfig{})
	k, fp := newKey(t), randomFP(t)
	body := calibrationV2Body(fp, randomFP(t))
	for _, path := range []string{"", "?fp=bad", "?fp=" + fp + "&includePending=no", "/hash/abc", "/hash/abcd?includePending=no", "/dump?limit=0", "/dump?publishedOnly=1", "/dump?publishedOnly=true&publishedOnly=false", "/dump?cursor=" + strings.Repeat("x", maxCursorLen+1)} {
		expect(t, e.do("GET", calibrationV2Path+path, ""), 400, path)
	}
	want := map[string]bool{}
	for _, raw := range []string{body, strings.Replace(body, "subtitle_text", "audio_chroma", 1), strings.Replace(body, `"anchorCount":3`, `"anchorCount":4`, 1), strings.Replace(body, "7190000", "7190001", 1)} {
		want[e.submitV2(k, raw).ID] = true
	}
	want[e.submitV2(newKey(t), body).ID] = true
	cursor := ""
	for len(want) > 0 {
		page := e.dumpV2("publishedOnly=false&limit=1&cursor=" + cursor)
		if page.Count != 1 || page.Limit != 1 {
			t.Fatalf("bad page: %+v", page)
		}
		id := page.Calibrations[0].ID
		if !want[id] || id <= cursor {
			t.Fatalf("unexpected ID %s after %s", id, cursor)
		}
		delete(want, id)
		cursor = page.NextCursor
		if (len(want) == 0 && cursor != "") || (len(want) != 0 && cursor != id) {
			t.Fatalf("bad next cursor: %s", cursor)
		}
	}
}

func TestCalibrationV2SharedAdmissionLimits(t *testing.T) {
	e := newEnv(t, envConfig{})
	k, target := newKey(t), randomFP(t)
	e.submit(k, randomFP(t))
	e.submitTitle(k, randomFP(t), "1")
	body := calibrationV2Body(randomFP(t), target)
	c := e.submitV2(k, body)
	fourth := randomFP(t)
	expect(t, e.signed(k, "POST", calibrationV2Path, body), 200, "retry at quota")
	expect(t, e.signed(k, "POST", calibrationV2Path, calibrationV2Body(fourth, target)), 429, "fourth pending release")
	expect(t, e.signed(k, "POST", "/api/v1/segments", submission(fourth, nil)), 429, "v2 counts toward segment quota")
	e.setV2(c.ID, "approved")
	e.submitV2(k, calibrationV2Body(fourth, target))
	e = newEnv(t, envConfig{opts: func(o *Options) { o.NewKeyRowsPerMinute = 1 }})
	e.submitV2(k, body)
	rr := e.signed(newKey(t), "POST", calibrationV2Path, body)
	expect(t, rr, 429, "new-key row budget")
	if rr.Header().Get("Retry-After") == "" {
		t.Fatal("missing Retry-After")
	}
	e = newEnv(t, envConfig{store: store.Options{MaxBytes: 1}})
	expect(t, e.signed(k, "POST", calibrationV2Path, body), 507, "storage cap")
}

func TestCalibrationV2TakedownBothDirections(t *testing.T) {
	e := newEnv(t, envConfig{})
	k, fp, other := newKey(t), randomFP(t), randomFP(t)
	seg := e.submit(k, fp)
	expect(t, e.signed(k, "POST", "/api/v1/segments", numberedSubmission(fp, 3)), 201, "second segment")
	forward, reverse := calibrationV2Body(fp, other), calibrationV2Body(other, fp)
	a, b := e.submitV2(k, forward), e.submitV2(k, reverse)
	e.setV2(a.ID, "approved")
	const remove = "/api/v1/takedowns"
	expect(t, e.signed(e.mod, "POST", remove, fmt.Sprintf(`{"segmentIds":[%q],"caseRef":"CASE-1","reason":"removed"}`, seg.ID)), 200, "partial removal")
	if page := e.dumpV2(""); page.Count != 2 {
		t.Fatalf("removed maps too early: %+v", page)
	}
	expect(t, e.signed(e.mod, "POST", remove, fmt.Sprintf(`{"fingerprint":%q,"caseRef":"CASE-2","reason":"removed"}`, fp)), 200, "release removal")
	if page := e.dumpV2(""); page.Count != 0 || page.EmptyConfirmed {
		t.Fatalf("unfiltered dump: %+v", page)
	}
	if page := e.dumpV2("publishedOnly=true"); page.Count != 0 || !page.EmptyConfirmed {
		t.Fatalf("published dump: %+v", page)
	}
	for id, from := range map[string]string{a.ID: "approved", b.ID: "pending"} {
		log, err := e.st.ModerationLog(t.Context(), id)
		if err != nil || len(log) == 0 {
			t.Fatalf("log for %s: %+v, %v", id, log, err)
		}
		last := log[len(log)-1]
		if last.TargetKind != "calibration_v2" || last.To != "removed" || last.From != from || last.ActorID != e.mod.id {
			t.Fatalf("missing removal: %+v", log)
		}
	}
	for _, body := range []string{forward, reverse} {
		expect(t, e.signed(newKey(t), "POST", calibrationV2Path, body), 451, "release-level block")
	}
}
