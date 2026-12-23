package api

import (
	"fmt"
	"strings"
	"testing"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

const batchPath = "/api/v1/segments/batch"

func batchBody(items ...string) string {
	return `{"segments":[` + strings.Join(items, ",") + `]}`
}

func numberedSubmission(fp string, n int) string {
	return submission(fp, func(m map[string]any) { m["startMs"] = 1000 + n; m["endMs"] = 2000 + n })
}

func TestVerifiedSubmissionPolicy(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.SubmissionPolicy = "verified" }})
	k := newKey(t)
	fp := randomFP(t)
	cal := fmt.Sprintf(`{"sourceFingerprint":%q,"targetFingerprint":%q,"offsetMs":1000,"sourceDurationMs":7201000,"targetDurationMs":7200000,"anchorCount":3}`, randomFP(t), fp)
	paths := map[string]string{"/api/v1/segments": submission(fp, nil), batchPath: batchBody(numberedSubmission(fp, 1)), "/api/v1/calibrations": cal}
	seg := e.submit(e.mod, fp)
	expect(t, e.vote(k, seg.ID, 1), 200, "new keys can still vote")
	for _, trust := range []string{store.TrustNew, store.TrustVerified, store.TrustBanned} {
		e.trust(k, trust)
		code := 403
		if trust == store.TrustVerified {
			code = 201
		}
		for path, body := range paths {
			expect(t, e.signed(k, "POST", path, body), code, trust+" "+path)
		}
	}
}

func TestBatchStrictValidationAndRetry(t *testing.T) {
	e := newEnv(t, envConfig{})
	k, fp := newKey(t), randomFP(t)
	one := submission(fp, nil)
	body := batchBody(one, one, submission(fp, func(m map[string]any) { m["submitterId"] = e.mod.id }),
		submission(fp, func(m map[string]any) { m["extra"] = 1 }), submission(fp, func(m map[string]any) { m["endMs"] = 1 }), numberedSubmission(fp, 2))
	expect(t, e.do("POST", batchPath, body, e.signedBy(k, one)), 401, "signature must cover the entire batch")
	for _, invalid := range []string{`{"segments":[]}`, `{"segments":[{}],"other":0}`, `{"segments":[` + strings.Repeat(`{},`, 200) + `{}]}`, body + `{}`} {
		expect(t, e.signed(k, "POST", batchPath, invalid), 400, "invalid envelope")
	}
	expect(t, e.signed(k, "POST", batchPath, strings.Repeat("x", (256<<10)+1)), 413, "oversized batch")
	rr := e.signed(k, "POST", batchPath, body)
	expect(t, rr, 201, "batch")
	got := decode[batchResponse](t, rr)
	if got.Submitted != 2 || got.Duplicates != 1 || got.Rejected != 3 || len(got.Results) != 6 || got.Results[0].ID != got.Results[1].ID {
		t.Fatalf("batch: %+v", got)
	}
	for i, code := range []int{201, 200, 400, 400, 400, 201} {
		item := got.Results[i]
		if item.Index != i || item.Status != code || (code == 400 && item.Error == "") || (code < 400 && !store.ValidSegmentID(item.ID)) {
			t.Fatalf("item %d: %+v", i, item)
		}
	}
	rr = e.signed(k, "POST", batchPath, body)
	expect(t, rr, 200, "batch retry")
	if out := decode[batchResponse](t, rr); out.Duplicates != 3 || out.Submitted != 0 || len(e.lookup(fp, true)) != 2 {
		t.Fatalf("retry: %+v", out)
	}
}

func TestBatchPendingRowsAndOneRequestBudget(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.IPWritesPerMinute = 3; o.KeyWritesPerMinute = 3 }})
	k, fp := newKey(t), randomFP(t)
	for n := 0; n < 3; n++ {
		items := make([]string, 200)
		for i := range items {
			items[i] = numberedSubmission(fp, n*200+i)
		}
		rr := e.signed(k, "POST", batchPath, batchBody(items...))
		expect(t, rr, 201, "one request per batch")
		if out := decode[batchResponse](t, rr); out.Submitted != 200 {
			t.Fatalf("submitted %d", out.Submitted)
		}
	}
	next := numberedSubmission(fp, 600)
	rr := e.signed(k, "POST", batchPath, batchBody(next))
	expect(t, rr, 429, "address exhausted")
	if rr.Header().Get("Retry-After") == "" {
		t.Fatal("missing rate-limit retry")
	}
	e.clock.Advance(time.Minute)
	expect(t, e.signed(k, "POST", "/api/v1/segments", next), 429, "600 pending rows")
	rr = e.signed(k, "POST", batchPath, batchBody(numberedSubmission(fp, 0), next))
	expect(t, rr, 200, "retry allowed at quota")
	out := decode[batchResponse](t, rr)
	if out.Duplicates != 1 || out.Rejected != 1 || out.Results[1].Status != 429 {
		t.Fatalf("quota: %+v", out)
	}
	e.trust(k, store.TrustVerified)
	expect(t, e.signed(k, "POST", batchPath, batchBody(next)), 201, "verified keys exempt")
}

func TestBatchReleaseQuotaIncludesPendingCalibrations(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	first := e.submit(k, randomFP(t))
	cal := fmt.Sprintf(`{"sourceFingerprint":%q,"targetFingerprint":%q,"offsetMs":1000,"sourceDurationMs":7201000,"targetDurationMs":7200000,"anchorCount":3}`, randomFP(t), first.Fingerprint)
	expect(t, e.signed(k, "POST", "/api/v1/calibrations", cal), 201, "second pending release")
	fourth := submission(randomFP(t), nil)
	rr := e.signed(k, "POST", batchPath, batchBody(submission(randomFP(t), nil), fourth))
	expect(t, rr, 201, "partial batch at release limit")
	if out := decode[batchResponse](t, rr); out.Submitted != 1 || out.Results[1].Status != 429 {
		t.Fatalf("quota: %+v", out)
	}
	expect(t, e.signed(k, "POST", batchPath, batchBody(fourth)), 429, "fourth pending release")
	e.approve(first.ID)
	expect(t, e.signed(k, "POST", batchPath, batchBody(fourth)), 201, "released quota")
}

func TestIPv6AllocationAndSubnetLimits(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.IPWritesPerMinute = 1 }})
	for i := 1; i <= 4; i++ {
		peer := from(fmt.Sprintf("[2001:db8:1:%x::1]:1000", i))
		e.submit(e.mod, randomFP(t), peer)
		e.submit(newKey(t), randomFP(t), peer)
		expect(t, e.signed(newKey(t), "POST", batchPath, "{}", from(fmt.Sprintf("[2001:db8:1:%x::2]:1001", i))), 429, "same /64")
	}
	rr := e.signed(newKey(t), "POST", batchPath, "{}", from("[2001:db8:1:5::1]:1000"))
	expect(t, rr, 429, "same /48")
	if !strings.Contains(rr.Body.String(), "/48") {
		t.Fatal(rr.Body.String())
	}
	e.submit(newKey(t), randomFP(t), from("[2001:db8:2:1::1]:1000"))
}
