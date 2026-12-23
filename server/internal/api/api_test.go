package api

import (
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"net/netip"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/signing"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

var t0 = time.Unix(1_766_000_000, 0)

type fakeClock struct {
	mu sync.Mutex
	t  time.Time
}

func (c *fakeClock) Now() time.Time { c.mu.Lock(); defer c.mu.Unlock(); return c.t }
func (c *fakeClock) Advance(d time.Duration) {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.t = c.t.Add(d)
}

type key struct {
	priv ed25519.PrivateKey
	id   string
}

func newKey(t *testing.T) key {
	t.Helper()
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	return key{priv: priv, id: signing.KeyID(pub)}
}

type env struct {
	t     *testing.T
	h     http.Handler
	st    *store.Store
	clock *fakeClock
	mod   key // listed in the moderator configuration
}

type envConfig struct {
	opts   func(*Options)
	store  store.Options
	dbPath string
}

func newEnv(t *testing.T, cfg envConfig) *env {
	t.Helper()
	clock := &fakeClock{t: t0}
	cfg.store.Now = clock.Now
	path := cfg.dbPath
	if path == "" {
		path = filepath.Join(t.TempDir(), "test.db")
	}
	st, err := store.OpenWithOptions(path, cfg.store)
	if err != nil {
		t.Fatalf("open store: %v", err)
	}
	t.Cleanup(func() { _ = st.Close() })
	mod := newKey(t)
	if err := st.SyncModerators(context.Background(), []string{mod.id}); err != nil {
		t.Fatal(err)
	}
	opts := DefaultOptions()
	opts.Now = clock.Now
	if cfg.opts != nil {
		cfg.opts(&opts)
	}
	h := New(st, slog.New(slog.NewTextHandler(io.Discard, nil)), opts)
	return &env{t: t, h: h, st: st, clock: clock, mod: mod}
}

type reqOpt func(*http.Request)

// from sets the TCP peer address of a request.
func from(addr string) reqOpt { return func(r *http.Request) { r.RemoteAddr = addr } }

func header(k, v string) reqOpt { return func(r *http.Request) { r.Header.Add(k, v) } }

func (e *env) do(method, path, body string, opts ...reqOpt) *httptest.ResponseRecorder {
	e.t.Helper()
	req := httptest.NewRequest(method, path, strings.NewReader(body))
	req.Header.Set("Content-Type", "application/json")
	req.RemoteAddr = "198.51.100.7:40000"
	for _, o := range opts {
		o(req)
	}
	rr := httptest.NewRecorder()
	e.h.ServeHTTP(rr, req)
	return rr
}

// signedBy returns a reqOpt signing the request as k for the given body, at the
// env clock, with a fresh nonce.
func (e *env) signedBy(k key, body string) reqOpt {
	return func(r *http.Request) {
		signing.Sign(r.Header, k.priv, r.Method, r.URL.Path, []byte(body), e.clock.Now(), signing.NewNonce())
	}
}

func (e *env) signed(k key, method, path, body string, opts ...reqOpt) *httptest.ResponseRecorder {
	e.t.Helper()
	return e.do(method, path, body, append([]reqOpt{e.signedBy(k, body)}, opts...)...)
}

func expect(t *testing.T, rr *httptest.ResponseRecorder, code int, what string) {
	t.Helper()
	if rr.Code != code {
		t.Fatalf("%s: status %d, want %d; body=%s", what, rr.Code, code, rr.Body.String())
	}
}

func decode[T any](t *testing.T, rr *httptest.ResponseRecorder) T {
	t.Helper()
	var v T
	if err := json.Unmarshal(rr.Body.Bytes(), &v); err != nil {
		t.Fatalf("decode %T from %q: %v", v, rr.Body.String(), err)
	}
	return v
}

func randomFP(t *testing.T) string {
	t.Helper()
	b := make([]byte, 8)
	if _, err := rand.Read(b); err != nil {
		t.Fatal(err)
	}
	return "osh:" + hex.EncodeToString(b)
}

func submission(fp string, mut func(map[string]any)) string {
	m := map[string]any{"fingerprint": fp, "durationMs": 7_200_000, "startMs": 723_000, "endMs": 729_000,
		"category": "profanity", "severity": 2, "action": "mute"}
	if mut != nil {
		mut(m)
	}
	b, _ := json.Marshal(m)
	return string(b)
}

func (e *env) submit(k key, fp string, opts ...reqOpt) store.Segment {
	e.t.Helper()
	rr := e.signed(k, "POST", "/api/v1/segments", submission(fp, nil), opts...)
	expect(e.t, rr, http.StatusCreated, "submit")
	return decode[store.Segment](e.t, rr)
}

func (e *env) setStatus(id, status string) *httptest.ResponseRecorder {
	e.t.Helper()
	return e.signed(e.mod, "POST", "/api/v1/segments/"+id+"/status", `{"status":"`+status+`"}`)
}

func (e *env) approve(id string) {
	e.t.Helper()
	expect(e.t, e.setStatus(id, "approved"), http.StatusOK, "approve")
}

func (e *env) trust(k key, trust string) {
	e.t.Helper()
	expect(e.t, e.signed(e.mod, "POST", "/api/v1/submitters/"+k.id+"/trust", `{"trust":"`+trust+`"}`), http.StatusOK, "set trust "+trust)
}

func (e *env) vote(k key, id string, value int, opts ...reqOpt) *httptest.ResponseRecorder {
	e.t.Helper()
	return e.signed(k, "POST", "/api/v1/segments/"+id+"/vote", fmt.Sprintf(`{"value":%d}`, value), opts...)
}

func (e *env) lookup(fp string, includePending bool) []store.Segment {
	e.t.Helper()
	path := "/api/v1/segments?fp=" + fp
	if includePending {
		path += "&includePending=true"
	}
	rr := e.do("GET", path, "")
	expect(e.t, rr, http.StatusOK, "lookup")
	return decode[struct {
		Segments []store.Segment `json:"segments"`
	}](e.t, rr).Segments
}

type dumpPage struct {
	Count      int             `json:"count"`
	Limit      int             `json:"limit"`
	NextCursor string          `json:"nextCursor"`
	Segments   []store.Segment `json:"segments"`
}

func (e *env) dumpAll() map[string]store.Segment {
	e.t.Helper()
	out := map[string]store.Segment{}
	cursor := ""
	for {
		rr := e.do("GET", "/api/v1/dump?cursor="+cursor, "")
		expect(e.t, rr, http.StatusOK, "dump")
		p := decode[dumpPage](e.t, rr)
		for _, s := range p.Segments {
			out[s.ID] = s
		}
		if p.NextCursor == "" {
			return out
		}
		cursor = p.NextCursor
	}
}

// --- C-1: signed submitters and votes -------------------------------------

// TestUnsignedAndInvalidWritesAre401: the anonymous requests of the audit's
// attack (client-chosen submitterId, no key) and every forged, stale, tampered
// or replayed variant are refused with 401 and change nothing.
func TestUnsignedAndInvalidWritesAre401(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	seg := e.submit(k, randomFP(t))
	other := e.submit(k, randomFP(t))

	unsigned := []struct{ path, body string }{
		{"/api/v1/segments", submission(randomFP(t), func(m map[string]any) { m["submitterId"] = "alice" })},
		{"/api/v1/segments/" + seg.ID + "/vote", `{"submitterId":"x1","value":-1}`},
		{"/api/v1/segments/" + seg.ID + "/status", `{"status":"hidden"}`},
		{"/api/v1/submitters/" + k.id + "/trust", `{"trust":"verified"}`},
	}
	for _, u := range unsigned {
		rr := e.do("POST", u.path, u.body)
		expect(t, rr, http.StatusUnauthorized, "unsigned POST "+u.path)
		if !strings.Contains(rr.Header().Get("WWW-Authenticate"), "Cleanyfin-Ed25519") {
			t.Fatalf("401 without a WWW-Authenticate challenge: %v", rr.Header())
		}
	}

	votePath := "/api/v1/segments/" + seg.ID + "/vote"
	signAs := func(k key, method, path, body string, at time.Time, nonce string) reqOpt {
		return func(r *http.Request) { signing.Sign(r.Header, k.priv, method, path, []byte(body), at, nonce) }
	}
	cases := []struct {
		name string
		path string
		body string
		sign reqOpt
	}{
		{"body tampered after signing", votePath, `{"value":-1}`, signAs(k, "POST", votePath, `{"value":1}`, t0, signing.NewNonce())},
		{"vote signature reused on another segment", "/api/v1/segments/" + other.ID + "/vote", `{"value":-1}`,
			signAs(k, "POST", votePath, `{"value":-1}`, t0, signing.NewNonce())},
		{"timestamp 6 minutes old", votePath, `{"value":-1}`, signAs(k, "POST", votePath, `{"value":-1}`, t0.Add(-6*time.Minute), signing.NewNonce())},
		{"timestamp 6 minutes ahead", votePath, `{"value":-1}`, signAs(k, "POST", votePath, `{"value":-1}`, t0.Add(6*time.Minute), signing.NewNonce())},
		{"garbage signature", votePath, `{"value":-1}`, func(r *http.Request) {
			signing.Sign(r.Header, k.priv, "POST", votePath, []byte(`{"value":-1}`), t0, signing.NewNonce())
			r.Header.Set(signing.HeaderSignature, strings.Repeat("A", 86)+"==")
		}},
	}
	for _, c := range cases {
		expect(t, e.do("POST", c.path, c.body, c.sign), http.StatusUnauthorized, c.name)
	}

	// An exact replay of a valid request is refused.
	var captured http.Header
	capture := func(r *http.Request) {
		signing.Sign(r.Header, k.priv, "POST", votePath, []byte(`{"value":1}`), t0, signing.NewNonce())
		captured = r.Header.Clone()
	}
	expect(t, e.do("POST", votePath, `{"value":1}`, capture), http.StatusOK, "original vote")
	replay := func(r *http.Request) { r.Header = captured.Clone() }
	rr := e.do("POST", votePath, `{"value":1}`, replay)
	expect(t, rr, http.StatusUnauthorized, "replayed vote")
	if !strings.Contains(rr.Body.String(), "nonce already used") {
		t.Fatalf("replay error = %s", rr.Body.String())
	}

	// Nothing the rejected requests carried was stored.
	all := e.dumpAll()
	if len(all) != 2 || all[seg.ID].Votes != 1 || all[seg.ID].Status != store.StatusPending {
		t.Fatalf("rejected writes changed state: %+v", all)
	}
}

func TestSubmitterIdentityIsTheKeyFingerprint(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	seg := e.submit(k, randomFP(t))
	if seg.SubmitterID != k.id || !signing.ValidKeyID(seg.SubmitterID) || len(seg.SubmitterID) > 64 {
		t.Fatalf("submitterId = %q, want the key fingerprint %q", seg.SubmitterID, k.id)
	}
	if seg.Status != store.StatusPending {
		t.Fatalf("new submission status = %q, want pending", seg.Status)
	}
	matching := submission(randomFP(t), func(m map[string]any) { m["submitterId"] = k.id })
	expect(t, e.signed(k, "POST", "/api/v1/segments", matching), http.StatusCreated, "submitterId equal to key id")

	spoof := submission(randomFP(t), func(m map[string]any) { m["submitterId"] = e.mod.id })
	expect(t, e.signed(k, "POST", "/api/v1/segments", spoof), http.StatusBadRequest, "claiming another key's id")
	long := submission(randomFP(t), func(m map[string]any) { m["submitterId"] = strings.Repeat("a", 65) })
	rr := e.signed(k, "POST", "/api/v1/segments", long)
	expect(t, rr, http.StatusBadRequest, "65-char submitterId")
	if !strings.Contains(rr.Body.String(), "at most 64") {
		t.Fatalf("error = %s", rr.Body.String())
	}
	expect(t, e.signed(k, "POST", "/api/v1/segments/"+seg.ID+"/vote", `{"value":1,"submitterId":"bob"}`), http.StatusBadRequest, "vote claiming another id")
}

// TestTwoSybilDownvotesDoNotHide replays the audit's C-1 attack with signed
// requests: fresh keys cost nothing, so their votes are recorded but can never
// hide a segment, at -2 or at -12.
func TestTwoSybilDownvotesDoNotHide(t *testing.T) {
	e := newEnv(t, envConfig{})
	fp := randomFP(t)
	seg := e.submit(newKey(t), fp)
	e.approve(seg.ID)

	for i := 0; i < 2; i++ {
		rr := e.vote(newKey(t), seg.ID, -1)
		expect(t, rr, http.StatusOK, "sybil downvote")
		if tally := decode[store.Tally](t, rr); tally.Status != store.StatusApproved {
			t.Fatalf("status after downvote %d = %q", i+1, tally.Status)
		}
	}
	if got := e.lookup(fp, false); len(got) != 1 || got[0].Votes != -2 {
		t.Fatalf("after two anonymous downvotes the lookup returned %+v, want the segment at votes -2", got)
	}
	for i := 0; i < 10; i++ {
		expect(t, e.vote(newKey(t), seg.ID, -1, from(fmt.Sprintf("203.0.113.%d:1", i+1))), http.StatusOK, "more sybil votes")
	}
	got := e.dumpAll()[seg.ID]
	if got.Status != store.StatusApproved || got.Votes != -12 || got.VerifiedDownvotes != 0 {
		t.Fatalf("after 12 unverified downvotes: %+v", got)
	}
	if len(e.lookup(fp, false)) != 1 {
		t.Fatal("segment stopped being served")
	}
}

// TestTakedownNeedsVerifiedQuorumThenModerator: even verified votes never hide
// on their own; a moderator transition does, and only once enough verified
// keys agree.
func TestTakedownNeedsVerifiedQuorumThenModerator(t *testing.T) {
	e := newEnv(t, envConfig{})
	fp := randomFP(t)
	seg := e.submit(newKey(t), fp)
	e.approve(seg.ID)

	rr := e.setStatus(seg.ID, "hidden")
	expect(t, rr, http.StatusConflict, "moderator takedown with no votes")
	q := decode[map[string]any](t, rr)
	if q["quorum"] != float64(3) || q["verifiedDownvotes"] != float64(0) {
		t.Fatalf("quorum response = %v", q)
	}

	voters := []key{newKey(t), newKey(t), newKey(t)}
	for _, v := range voters {
		e.trust(v, "verified")
	}
	expect(t, e.vote(voters[0], seg.ID, -1), http.StatusOK, "verified vote 1")
	expect(t, e.vote(voters[1], seg.ID, -1), http.StatusOK, "verified vote 2")
	expect(t, e.setStatus(seg.ID, "hidden"), http.StatusConflict, "takedown with 2 of 3")
	rr = e.vote(voters[2], seg.ID, -1)
	expect(t, rr, http.StatusOK, "verified vote 3")
	if tally := decode[store.Tally](t, rr); tally.VerifiedDownvotes != 3 || tally.Status != store.StatusApproved {
		t.Fatalf("tally after quorum = %+v; votes must not change status", tally)
	}
	if len(e.lookup(fp, false)) != 1 {
		t.Fatal("verified quorum alone hid the segment")
	}

	rr = e.setStatus(seg.ID, "hidden")
	expect(t, rr, http.StatusOK, "moderator takedown with quorum")
	if s := decode[store.Segment](t, rr); s.Status != store.StatusHidden {
		t.Fatalf("status = %q", s.Status)
	}
	if len(e.lookup(fp, false)) != 0 || len(e.lookup(fp, true)) != 0 {
		t.Fatal("a hidden segment is still served")
	}
	// The dump keeps it, with its status, for mirrors and curators.
	dumped, ok := e.dumpAll()[seg.ID]
	if !ok || dumped.Status != store.StatusHidden || dumped.VerifiedDownvotes != 3 {
		t.Fatalf("hidden segment in dump = %+v (present %v)", dumped, ok)
	}
	stats := decode[map[string]int](t, e.do("GET", "/api/v1/stats", ""))
	if stats["hidden"] != 1 || stats["visible"] != 0 || stats["segments"] != 1 {
		t.Fatalf("stats = %v", stats)
	}
}

func TestOnlyModeratorsModerate(t *testing.T) {
	e := newEnv(t, envConfig{})
	author, verified := newKey(t), newKey(t)
	seg := e.submit(author, randomFP(t))
	e.trust(verified, "verified")
	statusPath := "/api/v1/segments/" + seg.ID + "/status"

	expect(t, e.signed(author, "POST", statusPath, `{"status":"approved"}`), http.StatusForbidden, "new key approves")
	expect(t, e.signed(verified, "POST", statusPath, `{"status":"hidden"}`), http.StatusForbidden, "verified key hides")
	expect(t, e.signed(verified, "POST", "/api/v1/submitters/"+author.id+"/trust", `{"trust":"verified"}`), http.StatusForbidden, "verified key grants trust")

	trustPath := "/api/v1/submitters/" + author.id + "/trust"
	for _, c := range []struct {
		name, path, body string
		code             int
	}{
		{"grant moderator via API", trustPath, `{"trust":"moderator"}`, http.StatusBadRequest},
		{"unknown trust", trustPath, `{"trust":"admin"}`, http.StatusBadRequest},
		{"target is not a key id", "/api/v1/submitters/alice/trust", `{"trust":"verified"}`, http.StatusBadRequest},
		{"demote a configured moderator", "/api/v1/submitters/" + e.mod.id + "/trust", `{"trust":"banned"}`, http.StatusConflict},
		{"unknown status", statusPath, `{"status":"deleted"}`, http.StatusBadRequest},
		{"reason over 280 chars", statusPath, `{"status":"approved","reason":"` + strings.Repeat("x", 281) + `"}`, http.StatusBadRequest},
		{"unknown field", statusPath, `{"status":"approved","force":true}`, http.StatusBadRequest},
		{"missing segment", "/api/v1/segments/" + strings.Repeat("0", 32) + "/status", `{"status":"approved"}`, http.StatusNotFound},
		{"malformed segment id", "/api/v1/segments/nope/status", `{"status":"approved"}`, http.StatusNotFound},
		{"reason of exactly 280 chars", statusPath, `{"status":"approved","reason":"` + strings.Repeat("é", 280) + `"}`, http.StatusOK},
	} {
		expect(t, e.signed(e.mod, "POST", c.path, c.body), c.code, c.name)
	}
}

func TestBannedKeyCannotWrite(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	seg := e.submit(k, randomFP(t))
	e.trust(k, "banned")
	expect(t, e.signed(k, "POST", "/api/v1/segments", submission(randomFP(t), nil)), http.StatusForbidden, "banned submit")
	expect(t, e.vote(k, seg.ID, 1), http.StatusForbidden, "banned vote")
	e.trust(k, "new")
	e.submit(k, randomFP(t))
}

func TestVoteValidation(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	seg := e.submit(k, randomFP(t))
	expect(t, e.vote(k, seg.ID, 0), http.StatusBadRequest, "value 0")
	expect(t, e.vote(k, seg.ID, 2), http.StatusBadRequest, "value 2")
	expect(t, e.vote(k, strings.Repeat("f", 32), 1), http.StatusNotFound, "missing segment")
	expect(t, e.vote(k, "does-not-exist", 1), http.StatusNotFound, "malformed id")
	expect(t, e.signed(k, "POST", "/api/v1/segments/"+seg.ID+"/vote", `{"value":1,"weight":9}`), http.StatusBadRequest, "unknown field")
	rr := e.vote(k, seg.ID, 1)
	expect(t, rr, http.StatusOK, "valid vote")
	if tally := decode[store.Tally](t, rr); tally.SegmentID != seg.ID || tally.Votes != 1 {
		t.Fatalf("tally = %+v", tally)
	}
}

// --- C-2: vetted-only default feed and submission bounds -------------------

func TestDefaultFeedServesOnlyApproved(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	fp := randomFP(t)
	seg := e.submit(k, fp)
	sum := sha256.Sum256([]byte(fp))
	prefix := hex.EncodeToString(sum[:])[:5]

	byHash := func(includePending bool) []store.Segment {
		path := "/api/v1/segments/hash/" + prefix
		if includePending {
			path += "?includePending=1"
		}
		rr := e.do("GET", path, "")
		expect(t, rr, http.StatusOK, "hash lookup")
		return decode[struct {
			ByFingerprint map[string][]store.Segment `json:"byFingerprint"`
		}](t, rr).ByFingerprint[fp]
	}
	if len(e.lookup(fp, false)) != 0 || len(byHash(false)) != 0 {
		t.Fatal("a pending submission is served by default")
	}
	if len(e.lookup(fp, true)) != 1 || len(byHash(true)) != 1 {
		t.Fatal("includePending does not show the pending submission")
	}
	e.approve(seg.ID)
	if got := e.lookup(fp, false); len(got) != 1 || got[0].Status != store.StatusApproved {
		t.Fatalf("approved segment not served: %+v", got)
	}
	if len(byHash(false)) != 1 {
		t.Fatal("approved segment not served by the hash lookup")
	}
	rejected := e.submit(newKey(t), fp)
	expect(t, e.setStatus(rejected.ID, "hidden"), http.StatusOK, "reject pending")
	if got := e.lookup(fp, true); len(got) != 1 || got[0].ID != seg.ID {
		t.Fatalf("includePending served a hidden segment: %+v", got)
	}

	for _, bad := range []string{
		"/api/v1/segments?fp=" + fp + "&includePending=maybe",
		"/api/v1/segments/hash/" + prefix + "?includePending=yes",
		"/api/v1/segments?fp=fp1",
		"/api/v1/segments?fp=OSH:0000000000000000",
		"/api/v1/segments",
		"/api/v1/segments/hash/xy",
		"/api/v1/segments/hash/" + strings.Repeat("a", 17),
	} {
		expect(t, e.do("GET", bad, ""), http.StatusBadRequest, "GET "+bad)
	}
}

// TestSubmissionBounds is the C-2 table: every runtime, span, format and
// field-size bound, with the inclusive edges accepted.
func TestSubmissionBounds(t *testing.T) {
	// Rate limits are covered elsewhere; this table sends ~40 writes.
	e := newEnv(t, envConfig{opts: func(o *Options) { o.IPWritesPerMinute, o.KeyWritesPerMinute = 0, 0 }})
	k := newKey(t)
	set := func(kv ...any) func(map[string]any) {
		return func(m map[string]any) {
			for i := 0; i < len(kv); i += 2 {
				if kv[i+1] == nil {
					delete(m, kv[i].(string))
				} else {
					m[kv[i].(string)] = kv[i+1]
				}
			}
		}
	}
	fp := "osh:0123456789abcdef"
	cases := []struct {
		name string
		body string
		code int
	}{
		{"valid", submission(fp, nil), 201},
		{"valid jf fingerprint", submission("jf:0123456789abcdef0123456789abcdef", nil), 201},
		{"durationMs 0", submission(fp, set("durationMs", 0)), 400},
		{"durationMs missing", submission(fp, set("durationMs", nil)), 400},
		{"durationMs negative", submission(fp, set("durationMs", -7_200_000)), 400},
		{"durationMs over 48h", submission(fp, set("durationMs", MaxDurationMs+1)), 400},
		{"startMs negative", submission(fp, set("startMs", -1)), 400},
		{"endMs equal to startMs", submission(fp, set("endMs", 723_000)), 400},
		{"endMs before startMs", submission(fp, set("endMs", 722_000)), 400},
		{"endMs past durationMs", submission(fp, set("durationMs", 1_000_000, "startMs", 900_000, "endMs", 1_000_001)), 400},
		{"endMs equal to durationMs", submission(fp, set("durationMs", 1_000_000, "startMs", 900_000, "endMs", 1_000_000)), 201},
		{"startMs 0", submission(fp, set("startMs", 0, "endMs", 1000)), 201},
		{"whole-film skip (audit C-2 payload)", submission(fp, set("startMs", 0, "endMs", 7_200_000, "action", "skip")), 400},
		{"span exactly 10 minutes", submission(fp, set("startMs", 1_000_000, "endMs", 1_600_000)), 201},
		{"span 10 minutes + 1 ms", submission(fp, set("startMs", 1_000_000, "endMs", 1_600_001)), 400},
		{"span exactly 20% of runtime", submission(fp, set("durationMs", 100_000, "startMs", 0, "endMs", 20_000)), 201},
		{"span over 20% of runtime", submission(fp, set("durationMs", 100_000, "startMs", 0, "endMs", 20_001)), 400},
		{"fingerprint missing", submission("", nil), 400},
		{"fingerprint free-form", submission("fp1", nil), 400},
		{"fingerprint legacy oshash form", submission("oshash:abc123+7200000", nil), 400},
		{"fingerprint uppercase hex", submission("osh:0123456789ABCDEF", nil), 400},
		{"fingerprint 15 hex", submission("osh:0123456789abcde", nil), 400},
		{"fingerprint 17 hex", submission("osh:0123456789abcdef0", nil), 400},
		{"fingerprint jf 31 hex", submission("jf:0123456789abcdef0123456789abcde", nil), 400},
		{"fingerprint leading space", submission(" "+fp, nil), 400},
		{"fingerprint trailing newline", submission(fp+"\n", nil), 400},
		{"fingerprint 60 KiB (body cap)", submission("osh:"+strings.Repeat("a", 60<<10), nil), 413},
		{"category unknown", submission(fp, set("category", "bogus")), 400},
		{"category oversized", submission(fp, set("category", strings.Repeat("x", 3000))), 400},
		{"action reserved blur", submission(fp, set("action", "blur")), 400},
		{"action oversized", submission(fp, set("action", strings.Repeat("y", 3000))), 400},
		{"severity 4", submission(fp, set("severity", 4)), 400},
		{"severity -1", submission(fp, set("severity", -1)), 400},
		{"unknown field (free-text note)", submission(fp, set("note", "contains spoilers")), 400},
		{"fractional millisecond", submission(fp, set("durationMs", 1.5)), 400},
		{"number overflowing int64", strings.Replace(submission(fp, nil), `"durationMs":7200000`, `"durationMs":1e30`, 1), 400},
		{"trailing data", submission(fp, nil) + `{"again":1}`, 400},
		{"not JSON", "fingerprint=" + fp, 400},
	}
	for _, c := range cases {
		rr := e.signed(k, "POST", "/api/v1/segments", c.body)
		expect(t, rr, c.code, c.name)
		if c.code != 201 && rr.Body.Len() > 0 && !strings.Contains(rr.Body.String(), `"error"`) {
			t.Fatalf("%s: error response without an error field: %s", c.name, rr.Body.String())
		}
	}
	if got := decode[map[string]int](t, e.do("GET", "/api/v1/stats", ""))["segments"]; got != 6 {
		t.Fatalf("stored %d segments, want only the 6 valid ones", got)
	}
}

// --- C-5: rate limits, paged dump, size guard ------------------------------

// TestWriteRateLimitPerIP: the 31st write in a minute from one address is a
// 429 with Retry-After, across write endpoints and even before authentication;
// other addresses are unaffected and the bucket refills.
func TestWriteRateLimitPerIP(t *testing.T) {
	e := newEnv(t, envConfig{})
	a := from("192.0.2.10:5555")
	var last store.Segment
	for i := 0; i < 30; i++ {
		last = e.submit(newKey(t), randomFP(t), a) // a fresh key each time: this is the per-IP limit
	}
	rr := e.signed(newKey(t), "POST", "/api/v1/segments", submission(randomFP(t), nil), a)
	expect(t, rr, http.StatusTooManyRequests, "31st write from one address")
	if rr.Header().Get("Retry-After") != "2" {
		t.Fatalf("Retry-After = %q, want 2 (30/min refills one token every 2s)", rr.Header().Get("Retry-After"))
	}
	expect(t, e.vote(newKey(t), last.ID, 1, a), http.StatusTooManyRequests, "vote from the same exhausted address")
	expect(t, e.do("POST", "/api/v1/segments", "{}", a), http.StatusTooManyRequests, "unsigned junk from the exhausted address")
	e.submit(newKey(t), randomFP(t), from("192.0.2.11:5555"))

	e.clock.Advance(2 * time.Second)
	e.submit(newKey(t), randomFP(t), a)
	expect(t, e.signed(newKey(t), "POST", "/api/v1/segments", submission(randomFP(t), nil), a), http.StatusTooManyRequests, "only one token refilled")
}

func TestWriteRateLimitPerKey(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	e.trust(k, store.TrustVerified) // Exercise rate limits independently of the pending quota.
	for i := 0; i < 30; i++ {
		e.submit(k, randomFP(t), from(fmt.Sprintf("192.0.2.%d:1", i+1)))
	}
	rr := e.signed(k, "POST", "/api/v1/segments", submission(randomFP(t), nil), from("192.0.2.200:1"))
	expect(t, rr, http.StatusTooManyRequests, "31st write from one key")
	if !strings.Contains(rr.Body.String(), "from this key") {
		t.Fatalf("429 body = %s", rr.Body.String())
	}
}

func TestModeratorIsExemptFromRateLimits(t *testing.T) {
	e := newEnv(t, envConfig{})
	seg := e.submit(newKey(t), randomFP(t), from("192.0.2.1:1"))
	for i := 0; i < 40; i++ {
		status := "hidden"
		if i%2 == 1 {
			status = "pending"
		}
		expect(t, e.setStatus(seg.ID, status), http.StatusOK, fmt.Sprintf("moderator action %d", i+1))
	}
	// The moderator's traffic did not drain the shared address's bucket.
	e.submit(newKey(t), randomFP(t))
}

func TestRateLimitsCanBeTunedOrDisabled(t *testing.T) {
	e := newEnv(t, envConfig{opts: func(o *Options) { o.IPWritesPerMinute, o.KeyWritesPerMinute = 2, 0 }})
	k := newKey(t)
	e.trust(k, store.TrustVerified) // Exercise rate limits independently of the pending quota.
	e.submit(k, randomFP(t))
	e.submit(k, randomFP(t))
	expect(t, e.signed(k, "POST", "/api/v1/segments", submission(randomFP(t), nil)), http.StatusTooManyRequests, "third write at 2/min")
	for i := 0; i < 40; i++ { // per-key limit disabled
		e.submit(k, randomFP(t), from(fmt.Sprintf("192.0.2.%d:1", i+1)))
	}
}

// TestForwardedForOnlyFromTrustedProxies: behind a trusted proxy each client
// gets its own bucket; a client cannot pick a bucket by sending its own
// X-Forwarded-For, directly or through the proxy.
func TestForwardedForOnlyFromTrustedProxies(t *testing.T) {
	proxied := newEnv(t, envConfig{opts: func(o *Options) {
		o.IPWritesPerMinute, o.KeyWritesPerMinute = 2, 0
		o.TrustedProxies = []netip.Prefix{netip.MustParsePrefix("10.0.0.0/8")}
	}})
	proxy := from("10.0.0.5:443")
	client1 := header("X-Forwarded-For", "203.0.113.1")
	proxied.submit(newKey(t), randomFP(t), proxy, client1)
	proxied.submit(newKey(t), randomFP(t), proxy, client1)
	expect(t, proxied.signed(newKey(t), "POST", "/api/v1/segments", submission(randomFP(t), nil), proxy, client1), http.StatusTooManyRequests, "client 1 third write")
	// The client prepends a fake hop; the proxy appends the real address.
	spoofed := header("X-Forwarded-For", "198.18.0.99, 203.0.113.1")
	expect(t, proxied.signed(newKey(t), "POST", "/api/v1/segments", submission(randomFP(t), nil), proxy, spoofed), http.StatusTooManyRequests, "spoofed hop")
	proxied.submit(newKey(t), randomFP(t), proxy, header("X-Forwarded-For", "203.0.113.2"))

	direct := newEnv(t, envConfig{opts: func(o *Options) { o.IPWritesPerMinute, o.KeyWritesPerMinute = 2, 0 }})
	for i := 0; i < 2; i++ {
		direct.submit(newKey(t), randomFP(t), header("X-Forwarded-For", fmt.Sprintf("203.0.113.%d", i)))
	}
	expect(t, direct.signed(newKey(t), "POST", "/api/v1/segments", submission(randomFP(t), nil), header("X-Forwarded-For", "203.0.113.77")),
		http.StatusTooManyRequests, "X-Forwarded-For from an untrusted peer")
}

func TestClientKey(t *testing.T) {
	trusted, err := ParseTrustedProxies("10.0.0.0/8, 192.168.1.1 2001:db8:ffff::/48")
	if err != nil {
		t.Fatal(err)
	}
	for _, c := range []struct {
		name, remote, xff string
		trusted           []netip.Prefix
		want              string
	}{
		{"plain IPv4", "198.51.100.7:1", "", nil, "198.51.100.7"},
		{"XFF ignored without trusted proxies", "198.51.100.7:1", "1.2.3.4", nil, "198.51.100.7"},
		{"IPv4-mapped IPv6", "[::ffff:198.51.100.7]:1", "", nil, "198.51.100.7"},
		{"IPv6 grouped by /64", "[2001:db8:1:2:aaaa:bbbb:cccc:dddd]:443", "", nil, "2001:db8:1:2::/64"},
		{"trusted proxy chain", "10.0.0.5:1", "1.2.3.4, 10.0.0.2", trusted, "1.2.3.4"},
		{"trusted single-IP proxy", "192.168.1.1:1", "1.2.3.4", trusted, "1.2.3.4"},
		{"trusted IPv6 proxy", "[2001:db8:ffff::1]:1", "1.2.3.4", trusted, "1.2.3.4"},
		{"malformed hop stops at the proxy", "10.0.0.5:1", "garbage", trusted, "10.0.0.5"},
		{"no XFF behind proxy", "10.0.0.5:1", "", trusted, "10.0.0.5"},
	} {
		r := httptest.NewRequest("POST", "/", nil)
		r.RemoteAddr = c.remote
		if c.xff != "" {
			r.Header.Set("X-Forwarded-For", c.xff)
		}
		if got := clientKey(r, c.trusted); got != c.want {
			t.Errorf("%s: clientKey = %q, want %q", c.name, got, c.want)
		}
	}
	if _, err := ParseTrustedProxies("10.0.0.0/33"); err == nil {
		t.Error("invalid CIDR accepted")
	}
	if _, err := ParseTrustedProxies("proxy.local"); err == nil {
		t.Error("hostname accepted as a trusted proxy")
	}
}

// TestDumpIsPagedAndKeepsHiddenRows: /dump pages by id cursor (at most 1000
// rows), every row appears exactly once, and hidden rows stay in with status.
func TestDumpIsPagedAndKeepsHiddenRows(t *testing.T) {
	e := newEnv(t, envConfig{})
	k := newKey(t)
	want := map[string]string{}
	for i := 0; i < 5; i++ {
		s := e.submit(k, randomFP(t))
		want[s.ID] = store.StatusPending
		switch i {
		case 0:
			e.approve(s.ID)
			want[s.ID] = store.StatusApproved
		case 1:
			expect(t, e.setStatus(s.ID, "hidden"), http.StatusOK, "hide")
			want[s.ID] = store.StatusHidden
		}
	}

	seen := map[string]int{}
	cursor, pages := "", 0
	for {
		rr := e.do("GET", "/api/v1/dump?limit=2&cursor="+cursor, "")
		expect(t, rr, http.StatusOK, "dump page")
		p := decode[dumpPage](t, rr)
		pages++
		if p.Limit != 2 || p.Count != len(p.Segments) || p.Count > 2 {
			t.Fatalf("page %d: limit %d count %d len %d", pages, p.Limit, p.Count, len(p.Segments))
		}
		for _, s := range p.Segments {
			seen[s.ID]++
			if s.Status != want[s.ID] {
				t.Fatalf("segment %s dumped as %q, want %q", s.ID, s.Status, want[s.ID])
			}
		}
		if p.NextCursor == "" {
			break
		}
		cursor = p.NextCursor
	}
	if pages != 3 || len(seen) != 5 {
		t.Fatalf("walked %d pages covering %d segments; want 3 pages, 5 segments", pages, len(seen))
	}
	for id, n := range seen {
		if n != 1 {
			t.Fatalf("segment %s appeared %d times", id, n)
		}
	}

	p := decode[dumpPage](t, e.do("GET", "/api/v1/dump", ""))
	if p.Limit != 1000 || p.Count != 5 || p.NextCursor != "" {
		t.Fatalf("default page: limit %d count %d next %q", p.Limit, p.Count, p.NextCursor)
	}
	if p := decode[dumpPage](t, e.do("GET", "/api/v1/dump?limit=50000", "")); p.Limit != 1000 {
		t.Fatalf("limit 50000 was not clamped: %d", p.Limit)
	}
	for _, bad := range []string{"limit=0", "limit=-1", "limit=abc", "limit=1.5", "cursor=" + strings.Repeat("a", 129)} {
		expect(t, e.do("GET", "/api/v1/dump?"+bad, ""), http.StatusBadRequest, "dump "+bad)
	}
}

// TestDatabaseSizeGuard: once the database reaches CLEANYFIN_MAX_DB_BYTES new
// segments and votes get 507, while moderators can still clean up.
func TestDatabaseSizeGuard(t *testing.T) {
	path := filepath.Join(t.TempDir(), "full.db")
	seeded := newEnv(t, envConfig{dbPath: path})
	seg := seeded.submit(newKey(t), randomFP(t))
	size, err := seeded.st.SizeBytes(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	seeded.st.Close()

	e := newEnv(t, envConfig{dbPath: path, store: store.Options{MaxBytes: size}})
	k := newKey(t)
	rr := e.signed(k, "POST", "/api/v1/segments", submission(randomFP(t), nil))
	expect(t, rr, http.StatusInsufficientStorage, "submit when full")
	if !strings.Contains(rr.Body.String(), "storage limit") {
		t.Fatalf("507 body = %s", rr.Body.String())
	}
	expect(t, e.vote(k, seg.ID, -1), http.StatusInsufficientStorage, "vote when full")
	expect(t, e.setStatus(seg.ID, "hidden"), http.StatusOK, "moderator cleanup when full")
}

// --- C-6 and C-7 at the HTTP layer -----------------------------------------

func TestHashPrefixLookup(t *testing.T) {
	e := newEnv(t, envConfig{})
	const fp = "osh:deadbeefcafe1234"
	seg := e.submit(newKey(t), fp)
	e.approve(seg.ID)
	sum := sha256.Sum256([]byte(fp))
	full := hex.EncodeToString(sum[:])
	for _, n := range []int{4, 8, 16} {
		for _, prefix := range []string{full[:n], strings.ToUpper(full[:n])} {
			rr := e.do("GET", "/api/v1/segments/hash/"+prefix, "")
			expect(t, rr, http.StatusOK, "hash lookup "+prefix)
			got := decode[struct {
				Prefix        string                     `json:"prefix"`
				ByFingerprint map[string][]store.Segment `json:"byFingerprint"`
			}](t, rr)
			if got.Prefix != full[:n] || len(got.ByFingerprint[fp]) != 1 {
				t.Fatalf("prefix %s: %+v", prefix, got)
			}
		}
	}
}

func TestCORS(t *testing.T) {
	e := newEnv(t, envConfig{})
	rr := e.do(http.MethodOptions, "/api/v1/segments", "")
	expect(t, rr, http.StatusNoContent, "preflight")
	if rr.Header().Get("Access-Control-Allow-Origin") != "*" {
		t.Fatalf("default origin = %q", rr.Header().Get("Access-Control-Allow-Origin"))
	}
	allowed := rr.Header().Get("Access-Control-Allow-Headers")
	for _, h := range []string{"Content-Type", signing.HeaderKey, signing.HeaderTimestamp, signing.HeaderNonce, signing.HeaderSignature} {
		if !strings.Contains(allowed, h) {
			t.Fatalf("preflight does not allow %s (got %q): a browser client could not sign", h, allowed)
		}
	}
	pinned := newEnv(t, envConfig{opts: func(o *Options) { o.CORSOrigin = "https://pwa.example" }})
	if got := pinned.do("GET", "/healthz", "").Header().Get("Access-Control-Allow-Origin"); got != "https://pwa.example" {
		t.Fatalf("configured origin = %q", got)
	}
}

func TestHealthReadyStats(t *testing.T) {
	e := newEnv(t, envConfig{})
	expect(t, e.do("GET", "/healthz", ""), http.StatusOK, "healthz")
	expect(t, e.do("GET", "/readyz", ""), http.StatusOK, "readyz")
	stats := decode[map[string]int](t, e.do("GET", "/api/v1/stats", ""))
	for _, k := range []string{"segments", "pending", "approved", "hidden", "visible"} {
		if _, ok := stats[k]; !ok {
			t.Fatalf("stats missing %q: %v", k, stats)
		}
	}
}
