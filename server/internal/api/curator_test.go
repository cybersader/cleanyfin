package api

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"net/http"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

func TestCuratorAuthRegistrationAndEndorsements(t *testing.T) {
	e := newEnv(t, envConfig{})
	newUser := newKey(t)
	verified1 := newKey(t)
	verified2 := newKey(t)

	// Promote verified1 and verified2 via moderator.
	for _, k := range []key{verified1, verified2} {
		rr := e.signed(e.mod, "POST", "/api/v1/submitters/"+k.id+"/trust", `{"trust":"verified","reason":"trusted"}`)
		expect(t, rr, http.StatusOK, "promote verified")
	}

	// Untrusted ('new') key is refused curator registration and endorsement.
	rr := e.signed(newUser, "POST", "/api/v1/curators/profile", `{"handle":"newbie","displayName":"Newbie"}`)
	expect(t, rr, http.StatusForbidden, "new user register curator")

	fp := randomFP(t)
	seg1 := e.submit(verified1, fp)
	seg2 := func() store.Segment {
		body := submission(fp, func(m map[string]any) {
			m["startMs"] = 900_000
			m["endMs"] = 905_000
			m["category"] = "violence"
			m["action"] = "skip"
		})
		rr := e.signed(verified2, "POST", "/api/v1/segments", body)
		expect(t, rr, http.StatusCreated, "submit seg2")
		return decode[store.Segment](t, rr)
	}()

	// Unregistered verified user cannot endorse yet.
	rr = e.signed(verified1, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg1.ID+`"}`)
	expect(t, rr, http.StatusConflict, "unregistered curator endorse")

	// Register curator profiles.
	rr = e.signed(verified1, "POST", "/api/v1/curators/profile", `{"handle":"clean-couch","displayName":"Clean Couch","description":"Living room edits"}`)
	expect(t, rr, http.StatusOK, "register verified1 curator")

	// Handle is immutable once registered (prevents release + takeover).
	rr = e.signed(verified1, "POST", "/api/v1/curators/profile", `{"handle":"renamed-couch","displayName":"Clean Couch"}`)
	expect(t, rr, http.StatusConflict, "immutable curator handle")

	// Handle collision returns 409.
	rr = e.signed(verified2, "POST", "/api/v1/curators/profile", `{"handle":"clean-couch","displayName":"Taken"}`)
	expect(t, rr, http.StatusConflict, "duplicate curator handle")

	rr = e.signed(verified2, "POST", "/api/v1/curators/profile", `{"handle":"family-strict","displayName":"Family Strict"}`)
	expect(t, rr, http.StatusOK, "register verified2 curator")

	// Cannot endorse a pending segment.
	rr = e.signed(verified1, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg1.ID+`","locked":true}`)
	expect(t, rr, http.StatusConflict, "endorse pending segment")

	// Approve both segments.
	expect(t, e.signed(e.mod, "POST", "/api/v1/segments/"+seg1.ID+"/status", `{"status":"approved"}`), http.StatusOK, "approve seg1")
	expect(t, e.signed(e.mod, "POST", "/api/v1/segments/"+seg2.ID+"/status", `{"status":"approved"}`), http.StatusOK, "approve seg2")

	// Endorse seg1 (locked) -> 201 Created; updating lock -> 200 OK; endorse by verified2 -> 201.
	rr = e.signed(verified1, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg1.ID+`","locked":true}`)
	expect(t, rr, http.StatusCreated, "create locked endorsement")
	rr = e.signed(verified1, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg1.ID+`","locked":true}`)
	expect(t, rr, http.StatusOK, "idempotent endorsement update")
	rr = e.signed(verified2, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg1.ID+`"}`)
	expect(t, rr, http.StatusCreated, "second curator endorsement")

	// Non-moderator cannot remove another curator's endorsement.
	rr = e.signed(verified1, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg1.ID+`","curatorId":"`+verified2.id+`","action":"remove"}`)
	expect(t, rr, http.StatusForbidden, "non-mod remove other curator")

	// List & get curators by handle and by key ID.
	rr = e.do("GET", "/api/v1/curators", "")
	expect(t, rr, http.StatusOK, "list curators")
	var listResp struct {
		Curators []store.CuratorProfile `json:"curators"`
	}
	if err := json.Unmarshal(rr.Body.Bytes(), &listResp); err != nil {
		t.Fatal(err)
	}
	if len(listResp.Curators) != 2 || listResp.Curators[0].Handle != "clean-couch" || listResp.Curators[0].EndorsementCount != 1 {
		t.Fatalf("unexpected curators list: %+v", listResp.Curators)
	}

	rr = e.do("GET", "/api/v1/curators/clean-couch", "")
	expect(t, rr, http.StatusOK, "get curator by handle")
	rr = e.do("GET", "/api/v1/curators/"+verified1.id, "")
	expect(t, rr, http.StatusOK, "get curator by key id")
	rr = e.do("GET", "/api/v1/curators/does-not-exist", "")
	expect(t, rr, http.StatusNotFound, "missing curator")

	// Direct segment lookup with curator annotation & curatorsOnly filter.
	rr = e.do("GET", "/api/v1/segments?fp="+fp+"&curators=family-strict,clean-couch", "")
	expect(t, rr, http.StatusOK, "segments with curators")
	var segResp struct {
		Segments []store.Segment `json:"segments"`
	}
	if err := json.Unmarshal(rr.Body.Bytes(), &segResp); err != nil {
		t.Fatal(err)
	}
	if len(segResp.Segments) != 2 {
		t.Fatalf("expected 2 segments, got %d", len(segResp.Segments))
	}
	if strings.Join(segResp.Segments[0].EndorsedBy, ",") != "clean-couch,family-strict" || !segResp.Segments[0].CuratorLocked {
		t.Fatalf("unexpected seg0 provenance: %+v", segResp.Segments[0])
	}
	if len(segResp.Segments[1].EndorsedBy) != 0 {
		t.Fatalf("expected seg1 unendorsed, got %+v", segResp.Segments[1])
	}

	rr = e.do("GET", "/api/v1/segments?fp="+fp+"&curators=clean-couch&curatorsOnly=true", "")
	expect(t, rr, http.StatusOK, "segments curatorsOnly")
	segResp.Segments = nil
	if err := json.Unmarshal(rr.Body.Bytes(), &segResp); err != nil {
		t.Fatal(err)
	}
	if len(segResp.Segments) != 1 || segResp.Segments[0].ID != seg1.ID {
		t.Fatalf("expected only seg1 with curatorsOnly, got %+v", segResp.Segments)
	}

	// k-anonymity lookup preserves R08 while annotating/filtering by subscribed curators.
	sum := sha256.Sum256([]byte(fp))
	prefix := hex.EncodeToString(sum[:])[:6]
	rr = e.do("GET", "/api/v1/segments/hash/"+prefix+"?curators=clean-couch&curatorsOnly=true", "")
	expect(t, rr, http.StatusOK, "hash segments curatorsOnly")
	var hashResp struct {
		ByFingerprint map[string][]store.Segment `json:"byFingerprint"`
	}
	if err := json.Unmarshal(rr.Body.Bytes(), &hashResp); err != nil {
		t.Fatal(err)
	}
	if got := hashResp.ByFingerprint[fp]; len(got) != 1 || got[0].ID != seg1.ID || !got[0].CuratorLocked {
		t.Fatalf("unexpected hash curator response: %+v", got)
	}

	// Export respects curatorsOnly=true too.
	rr = e.do("GET", "/api/v1/segments/export?fp="+fp+"&format=edl&curators=clean-couch&curatorsOnly=true", "")
	expect(t, rr, http.StatusOK, "export curatorsOnly")
	if lines := strings.Split(strings.TrimSpace(rr.Body.String()), "\n"); len(lines) != 1 {
		t.Fatalf("expected 1 EDL line with curatorsOnly=true, got %d: %q", len(lines), rr.Body.String())
	}

	// Query validation errors.
	expect(t, e.do("GET", "/api/v1/segments?fp="+fp+"&curatorsOnly=true", ""), http.StatusBadRequest, "curatorsOnly without curators")
	expect(t, e.do("GET", "/api/v1/segments?fp="+fp+"&curators=unknown-handle", ""), http.StatusBadRequest, "unknown curator")
	expect(t, e.do("GET", "/api/v1/segments?fp="+fp+"&curators=a,b,c,d,e,f,g,h,i,j,k", ""), http.StatusBadRequest, "too many curators")

	// Demoting verified1 to 'new' deactivates them from reads, while still allowing self-removal!
	expect(t, e.signed(e.mod, "POST", "/api/v1/submitters/"+verified1.id+"/trust", `{"trust":"new","reason":"step down"}`), http.StatusOK, "demote verified1")
	expect(t, e.do("GET", "/api/v1/curators/clean-couch", ""), http.StatusNotFound, "demoted curator 404")
	expect(t, e.do("GET", "/api/v1/segments?fp="+fp+"&curators=clean-couch", ""), http.StatusBadRequest, "demoted curator rejected in query")
	// Demoted curator cannot endorse new segments, but CAN remove their own endorsement.
	expect(t, e.signed(verified1, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg2.ID+`"}`), http.StatusForbidden, "demoted curator endorse refused")
	expect(t, e.signed(verified1, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg1.ID+`","action":"remove"}`), http.StatusOK, "demoted curator self-remove allowed")

	// Moderator can remove verified2's endorsement directly without banning verified2.
	expect(t, e.signed(e.mod, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg1.ID+`","curatorId":"`+verified2.id+`","action":"remove"}`), http.StatusOK, "moderator remove curator endorsement")
	rr = e.do("GET", "/api/v1/segments?fp="+fp+"&curators=family-strict&curatorsOnly=true", "")
	expect(t, rr, http.StatusOK, "segments after moderator remove")
	segResp.Segments = nil
	if err := json.Unmarshal(rr.Body.Bytes(), &segResp); err != nil {
		t.Fatal(err)
	}
	if len(segResp.Segments) != 0 {
		t.Fatalf("expected 0 segments after moderator removal, got %+v", segResp.Segments)
	}

	// Banning verified2 hides them from /api/v1/curators and rejects ?curators=family-strict.
	expect(t, e.signed(e.mod, "POST", "/api/v1/submitters/"+verified2.id+"/trust", `{"trust":"banned","reason":"abuse"}`), http.StatusOK, "ban verified2")
	expect(t, e.do("GET", "/api/v1/curators/family-strict", ""), http.StatusNotFound, "banned curator 404")
	expect(t, e.do("GET", "/api/v1/segments?fp="+fp+"&curators=family-strict", ""), http.StatusBadRequest, "banned curator rejected in query")
}

func TestCuratorCalibrationCompositionAndReadOnlyMirror(t *testing.T) {
	e := newEnv(t, envConfig{})
	cur := newKey(t)
	expect(t, e.signed(e.mod, "POST", "/api/v1/submitters/"+cur.id+"/trust", `{"trust":"verified"}`), http.StatusOK, "promote cur")
	expect(t, e.signed(cur, "POST", "/api/v1/curators/profile", `{"handle":"cal-cur","displayName":"Cal Curator"}`), http.StatusOK, "register cur")

	targetFP := randomFP(t)
	sourceFP := randomFP(t)
	seg := e.submit(cur, targetFP)
	expect(t, e.signed(e.mod, "POST", "/api/v1/segments/"+seg.ID+"/status", `{"status":"approved"}`), http.StatusOK, "approve seg")
	expect(t, e.signed(cur, "POST", "/api/v1/curators/endorsements", `{"segmentId":"`+seg.ID+`","locked":true}`), http.StatusCreated, "endorse seg")

	calBody := `{"sourceFingerprint":"` + sourceFP + `","targetFingerprint":"` + targetFP + `","offsetMs":2000,"sourceDurationMs":7202000,"targetDurationMs":7200000,"anchorCount":3}`
	rr := e.signed(cur, "POST", "/api/v1/calibrations", calBody)
	expect(t, rr, http.StatusCreated, "submit calibration")
	cal := decode[store.Calibration](t, rr)
	expect(t, e.signed(e.mod, "POST", "/api/v1/calibrations/"+cal.ID+"/status", `{"status":"approved"}`), http.StatusOK, "approve calibration")

	// applyCalibration=true composes cleanly with ?curators=cal-cur&curatorsOnly=true.
	rr = e.do("GET", "/api/v1/segments?fp="+sourceFP+"&applyCalibration=true&curators=cal-cur&curatorsOnly=true", "")
	expect(t, rr, http.StatusOK, "calibrated + curator lookup")
	var calResp struct {
		Segments []store.Segment `json:"segments"`
	}
	if err := json.Unmarshal(rr.Body.Bytes(), &calResp); err != nil {
		t.Fatal(err)
	}
	if len(calResp.Segments) != 1 || calResp.Segments[0].StartMs != 725_000 || !calResp.Segments[0].CuratorLocked || strings.Join(calResp.Segments[0].EndorsedBy, ",") != "cal-cur" {
		t.Fatalf("unexpected calibrated curator response: %+v", calResp.Segments)
	}

	// Read-only mirror refuses curator writes with 405 and validates dump cursors.
	ro := newEnv(t, envConfig{opts: func(o *Options) { o.ReadOnly = true }})
	expect(t, ro.do("POST", "/api/v1/curators/profile", `{}`), http.StatusMethodNotAllowed, "ro curator profile")
	expect(t, ro.do("POST", "/api/v1/curators/endorsements", `{}`), http.StatusMethodNotAllowed, "ro curator endorsement")
	expect(t, ro.do("GET", "/api/v1/curators", ""), http.StatusOK, "ro list curators")
	expect(t, ro.do("GET", "/api/v1/curators/dump", ""), http.StatusOK, "ro dump curators")
	expect(t, ro.do("GET", "/api/v1/curators/endorsements/dump?cursor=badcursor", ""), http.StatusBadRequest, "bad endorsement dump cursor")
}
