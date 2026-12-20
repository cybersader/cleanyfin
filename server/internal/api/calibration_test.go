package api

import (
	"fmt"
	"net/http"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

func TestPostSegmentNaturalKeyDeduplication(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	fp := "osh:1234567890abcdef"
	body := submission(fp, nil)

	first := e.signed(k, "POST", "/api/v1/segments", body)
	expect(t, first, http.StatusCreated, "first submit")
	seg1 := decode[store.Segment](t, first)

	// Re-submitting the identical segment with a fresh nonce returns 200 + existing segment.
	retry := e.signed(k, "POST", "/api/v1/segments", body)
	expect(t, retry, http.StatusOK, "duplicate submit returns 200")
	if retry.Header().Get("X-Cleanyfin-Deduplicated") != "true" {
		t.Fatalf("expected X-Cleanyfin-Deduplicated: true, got %q", retry.Header().Get("X-Cleanyfin-Deduplicated"))
	}
	seg2 := decode[store.Segment](t, retry)
	if seg2.ID != seg1.ID {
		t.Fatalf("deduplicated id = %s, want %s", seg2.ID, seg1.ID)
	}
	if stats := decode[map[string]int](t, e.do("GET", "/api/v1/stats", "")); stats["segments"] != 1 {
		t.Fatalf("segments count = %d, want 1", stats["segments"])
	}
}

func TestCalibrationEndpointsConsensusConflictPendingAndDirectOverride(t *testing.T) {
	e := newEnv(t, envConfig{})
	user := newKey(t)
	user2 := newKey(t)
	user3 := newKey(t)
	srcFP := "osh:aaaa111122223333"
	dstFP := "osh:bbbb444455556666"

	// Publish one approved segment and leave one pending segment on dstFP.
	seg := e.submit(user, dstFP)
	expect(t, e.setStatus(seg.ID, "approved"), http.StatusOK, "approve target segment")
	pendingSeg := e.submit(user2, dstFP)

	calBody := fmt.Sprintf(
		`{"sourceFingerprint":%q,"targetFingerprint":%q,"offsetMs":2500,"sourceDurationMs":7202500,"targetDurationMs":7200000,"anchorCount":3}`,
		srcFP, dstFP)

	// 1. Submit calibration -> 201 pending; retry -> 200 deduplicated.
	rr := e.signed(user, "POST", "/api/v1/calibrations", calBody)
	expect(t, rr, http.StatusCreated, "submit calibration")
	cal := decode[store.Calibration](t, rr)

	rrDup := e.signed(user, "POST", "/api/v1/calibrations", calBody)
	expect(t, rrDup, http.StatusOK, "duplicate calibration")
	if rrDup.Header().Get("X-Cleanyfin-Deduplicated") != "true" {
		t.Fatalf("missing deduplicated header on calibration retry")
	}

	// Non-moderator cannot approve.
	expect(t, e.signed(user, "POST", "/api/v1/calibrations/"+cal.ID+"/status", `{"status":"approved"}`),
		http.StatusForbidden, "non-moderator calibration approve")

	// Before approval, applyCalibration=true returns 0 segments.
	before := decode[struct {
		Segments []store.Segment `json:"segments"`
	}](t, e.do("GET", "/api/v1/segments?fp="+srcFP+"&applyCalibration=true", ""))
	if len(before.Segments) != 0 {
		t.Fatalf("pending calibration should not apply: %+v", before.Segments)
	}

	// 2. Moderator approves; a second user submits the SAME (target, offset) and moderator approves -> consensus, NOT conflict.
	expect(t, e.signed(e.mod, "POST", "/api/v1/calibrations/"+cal.ID+"/status", `{"status":"approved","reason":"verified"}`),
		http.StatusOK, "moderator approve calibration")
	calAgree := decode[store.Calibration](t, e.signed(user2, "POST", "/api/v1/calibrations", calBody))
	expect(t, e.signed(e.mod, "POST", "/api/v1/calibrations/"+calAgree.ID+"/status", `{"status":"approved","reason":"confirmed"}`),
		http.StatusOK, "approve agreeing calibration")

	// Without applyCalibration=true, exact lookup remains empty (strictly opt-in).
	noOptIn := decode[struct {
		Segments []store.Segment `json:"segments"`
	}](t, e.do("GET", "/api/v1/segments?fp="+srcFP, ""))
	if len(noOptIn.Segments) != 0 {
		t.Fatalf("calibration should be strictly opt-in: %+v", noOptIn.Segments)
	}

	// Consensus across two agreeing submitters returns the shifted approved segment cleanly.
	applied := decode[struct {
		Segments            []store.Segment    `json:"segments"`
		Calibration         *store.Calibration `json:"calibration"`
		CalibrationConflict bool               `json:"calibrationConflict"`
	}](t, e.do("GET", "/api/v1/segments?fp="+srcFP+"&applyCalibration=true", ""))
	if applied.CalibrationConflict || len(applied.Segments) != 1 || applied.Calibration == nil || applied.Calibration.ID != cal.ID {
		t.Fatalf("expected consensus calibration without conflict, got %+v", applied)
	}
	if applied.Segments[0].StartMs != seg.StartMs+2500 || applied.Segments[0].EndMs != seg.EndMs+2500 || applied.Segments[0].Fingerprint != srcFP {
		t.Fatalf("wrong shifted span: %+v vs orig %+v", applied.Segments[0], seg)
	}

	// applyCalibration=true + includePending=true includes the pending target segment too.
	withPending := decode[struct {
		Segments []store.Segment `json:"segments"`
	}](t, e.do("GET", "/api/v1/segments?fp="+srcFP+"&applyCalibration=true&includePending=true", ""))
	if len(withPending.Segments) != 2 || (withPending.Segments[0].ID != pendingSeg.ID && withPending.Segments[1].ID != pendingSeg.ID) {
		t.Fatalf("expected 2 shifted segments with includePending=true, got %+v", withPending.Segments)
	}

	// K-anonymity hash-prefix lookup and dump both serve the approved calibrations.
	prefix := store.HashFingerprint(srcFP)[:6]
	hashRes := decode[struct {
		ByFingerprint map[string][]store.Calibration `json:"byFingerprint"`
	}](t, e.do("GET", "/api/v1/calibrations/hash/"+prefix, ""))
	if len(hashRes.ByFingerprint[srcFP]) != 2 {
		t.Fatalf("hash prefix calibration lookup = %+v", hashRes)
	}

	dumpRes := decode[struct {
		Count        int                 `json:"count"`
		Calibrations []store.Calibration `json:"calibrations"`
	}](t, e.do("GET", "/api/v1/calibrations/dump?limit=10", ""))
	if dumpRes.Count != 2 || len(dumpRes.Calibrations) != 2 {
		t.Fatalf("calibrations dump = %+v", dumpRes)
	}

	// 3. Conflicting approved offset fails safe (empty segments + calibrationConflict: true).
	calBodyConflict := fmt.Sprintf(
		`{"sourceFingerprint":%q,"targetFingerprint":%q,"offsetMs":4000,"sourceDurationMs":7204000,"targetDurationMs":7200000,"anchorCount":3}`,
		srcFP, dstFP)
	calConflict := decode[store.Calibration](t, e.signed(user3, "POST", "/api/v1/calibrations", calBodyConflict))
	expect(t, e.signed(e.mod, "POST", "/api/v1/calibrations/"+calConflict.ID+"/status", `{"status":"approved","reason":"alt"}`),
		http.StatusOK, "approve conflicting calibration")

	conflict := decode[struct {
		Segments            []store.Segment `json:"segments"`
		CalibrationConflict bool            `json:"calibrationConflict"`
	}](t, e.do("GET", "/api/v1/segments?fp="+srcFP+"&applyCalibration=true", ""))
	if len(conflict.Segments) != 0 || !conflict.CalibrationConflict {
		t.Fatalf("expected fail-safe conflict with empty segments, got %+v", conflict)
	}

	// 4. Once srcFP has its own direct approved segment, calibration is skipped completely.
	direct := e.submit(user, srcFP)
	expect(t, e.setStatus(direct.ID, "approved"), http.StatusOK, "approve direct src segment")
	directRes := decode[struct {
		Segments            []store.Segment    `json:"segments"`
		Calibration         *store.Calibration `json:"calibration"`
		CalibrationConflict bool               `json:"calibrationConflict"`
	}](t, e.do("GET", "/api/v1/segments?fp="+srcFP+"&applyCalibration=true", ""))
	if len(directRes.Segments) != 1 || directRes.Segments[0].ID != direct.ID || directRes.Calibration != nil || directRes.CalibrationConflict {
		t.Fatalf("direct segments must bypass calibration: %+v", directRes)
	}
}

func TestReadOnlyMirrorCalibrationReadsAndWriteRefusals(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.ReadOnly = true }})
	expect(t, e.do("GET", "/api/v1/calibrations?fp=osh:aaaa111122223333", ""), http.StatusOK, "GET calibrations on read-only mirror")
	expect(t, e.do("GET", "/api/v1/calibrations/hash/abcdef", ""), http.StatusOK, "GET calibration hash on read-only mirror")
	expect(t, e.do("GET", "/api/v1/calibrations/dump", ""), http.StatusOK, "GET calibration dump on read-only mirror")
	expect(t, e.do("POST", "/api/v1/calibrations", "{}"), http.StatusMethodNotAllowed, "POST calibrations on read-only mirror")
	expect(t, e.do("POST", "/api/v1/calibrations/0123456789abcdef0123456789abcdef/status", "{}"),
		http.StatusMethodNotAllowed, "POST calibration status on read-only mirror")
}
