package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/api"
	"github.com/cybersader/cleanyfin/server/internal/signing"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

func noEnv(string) string { return "" }

type result struct {
	code           int
	stdout, stderr string
}

func hubctl(t *testing.T, stdin string, args ...string) result {
	t.Helper()
	var out, errb bytes.Buffer
	code := run(args, strings.NewReader(stdin), &out, &errb, noEnv)
	return result{code, out.String(), errb.String()}
}

var keyLine = regexp.MustCompile(`(?m)^public key: (\S+)\nkey id:\s+(\S+)$`)

func mustKeygen(t *testing.T, path string) (pub, id string) {
	t.Helper()
	r := hubctl(t, "", "keygen", "-out", path)
	if r.code != 0 {
		t.Fatalf("keygen: %d %s", r.code, r.stderr)
	}
	m := keyLine.FindStringSubmatch(r.stdout)
	if m == nil {
		t.Fatalf("keygen output = %q", r.stdout)
	}
	return m[1], m[2]
}

func TestKeygenAndPubkey(t *testing.T) {
	path := filepath.Join(t.TempDir(), "mod.pem")
	pub, id := mustKeygen(t, path)
	k, err := signing.ParsePublicKey(pub)
	if err != nil || signing.KeyID(k) != id {
		t.Fatalf("printed key %q / id %q do not match (%v)", pub, id, err)
	}
	fi, err := os.Stat(path)
	if err != nil || fi.Mode().Perm() != 0o600 {
		t.Fatalf("key file mode = %v, %v; want 0600", fi.Mode().Perm(), err)
	}
	if r := hubctl(t, "", "keygen", "-out", path); r.code == 0 {
		t.Fatal("keygen overwrote an existing key")
	}
	if r := hubctl(t, "", "pubkey", "-key", path); r.code != 0 || !strings.Contains(r.stdout, id) {
		t.Fatalf("pubkey = %d %q", r.code, r.stdout)
	}
	if r := hubctl(t, "", "pubkey", "-key", filepath.Join(t.TempDir(), "missing.pem")); r.code == 0 {
		t.Fatal("pubkey accepted a missing file")
	}
}

// TestSendAgainstRealHub drives the full moderation loop through hubctl: a
// contributor submits, a non-moderator is refused, the configured moderator
// approves, and the segment is then served.
func TestSendAgainstRealHub(t *testing.T) {
	dir := t.TempDir()
	modPath, contribPath := filepath.Join(dir, "mod.pem"), filepath.Join(dir, "contrib.pem")
	_, modID := mustKeygen(t, modPath)
	_, contribID := mustKeygen(t, contribPath)

	st, err := store.Open(filepath.Join(dir, "hub.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	if err := st.SyncModerators(context.Background(), []string{modID}); err != nil {
		t.Fatal(err)
	}
	hub := httptest.NewServer(api.New(st, slog.New(slog.NewTextHandler(io.Discard, nil)), api.DefaultOptions()))
	defer hub.Close()

	body := `{"fingerprint":"osh:00000000deadbeef","durationMs":7200000,"startMs":1000,"endMs":5000,"category":"profanity","severity":1,"action":"mute"}`
	r := hubctl(t, "", "send", "-key", contribPath, "-hub", hub.URL, "post", "/api/v1/segments", body)
	if r.code != 0 || !strings.Contains(r.stderr, "201") {
		t.Fatalf("submit: %d %s %s", r.code, r.stderr, r.stdout)
	}
	var seg store.Segment
	if err := json.Unmarshal([]byte(r.stdout), &seg); err != nil || seg.SubmitterID != contribID {
		t.Fatalf("submitted segment = %+v (%v)", seg, err)
	}
	statusPath := "/api/v1/segments/" + seg.ID + "/status"

	if r := hubctl(t, "", "send", "-key", contribPath, "-hub", hub.URL, "POST", statusPath, `{"status":"approved"}`); r.code != 1 || !strings.Contains(r.stderr, "403") {
		t.Fatalf("non-moderator approve: %d %s", r.code, r.stderr)
	}

	approve := filepath.Join(dir, "approve.json")
	if err := os.WriteFile(approve, []byte(`{"status":"approved","reason":"checked against the film"}`), 0o600); err != nil {
		t.Fatal(err)
	}
	if r := hubctl(t, "", "send", "-key", modPath, "-hub", hub.URL+"/", "POST", statusPath, "@"+approve); r.code != 0 {
		t.Fatalf("moderator approve: %d %s %s", r.code, r.stderr, r.stdout)
	}
	if r := hubctl(t, `{"value":1}`, "send", "-key", modPath, "-hub", hub.URL, "POST", "/api/v1/segments/"+seg.ID+"/vote", "-"); r.code != 0 {
		t.Fatalf("vote from stdin: %d %s", r.code, r.stderr)
	}

	if r := hubctl(t, "", "send", "-key", modPath, "-hub", hub.URL, "GET", "/api/v1/moderation/log?limit=1&afterSeq=1"); r.code != 0 || !strings.Contains(r.stdout, seg.ID) {
		t.Fatalf("signed log: %d %s %s", r.code, r.stderr, r.stdout)
	}
	resp, err := http.Get(hub.URL + "/api/v1/segments?fp=osh:00000000deadbeef")
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	var got struct {
		Segments []store.Segment `json:"segments"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&got); err != nil || len(got.Segments) != 1 || got.Segments[0].Status != store.StatusApproved {
		t.Fatalf("served after approval = %+v (%v)", got, err)
	}
}

func TestSendRejectsBadArguments(t *testing.T) {
	path := filepath.Join(t.TempDir(), "k.pem")
	mustKeygen(t, path)
	for _, args := range [][]string{
		{"send", "-key", path, "POST"},
		{"send", "-key", path, "POST", "api/v1/segments"},
		{"send", "-key", path, "POST", "/api/v1/segments?x=1"},
		{"bogus"},
		{},
	} {
		if r := hubctl(t, "", args...); r.code != 2 {
			t.Errorf("hubctl %v exit = %d, want 2 (usage)", args, r.code)
		}
	}
	if r := hubctl(t, "", "send", "-hub", "http://127.0.0.1:1", "POST", "/api/v1/segments", "{}"); r.code != 1 {
		t.Errorf("send without -key exit = %d, want 1", r.code)
	}
}

func TestBackupLiveWAL(t *testing.T) {
	dir := t.TempDir()
	source, out := filepath.Join(dir, "live.db"), filepath.Join(dir, "backup one.db")
	st, err := store.Open(source)
	if err != nil {
		t.Fatal(err)
	}
	defer st.Close()
	fp := "osh:1234567890abcdef"
	seg, err := st.InsertSegment(t.Context(), store.Segment{Fingerprint: fp, DurationMs: 100000, StartMs: 100, EndMs: 500, SubmitterID: "test", Category: "profanity", Action: "mute"})
	if err != nil {
		t.Fatal(err)
	}
	if info, err := os.Stat(source + "-wal"); err != nil || info.Size() == 0 {
		t.Fatalf("missing live WAL: %v", err)
	}
	runBackup := func(src string) result { return hubctl(t, "", "backup", "-db", src, "-out", out) }
	if r := runBackup(source); r.code != 0 {
		t.Fatalf("backup failed: %s", r.stderr)
	}
	if _, err := st.Takedown(t.Context(), fp, nil, "mod", "CASE-1", "test"); err != nil {
		t.Fatal(err)
	}
	if r := runBackup(source); r.code == 0 {
		t.Fatal("overwrote existing backup")
	}
	missing := filepath.Join(dir, "missing.db")
	if r := runBackup(missing); r.code == 0 {
		t.Fatal("backed up nonexistent source")
	}
	if _, err := os.Stat(missing); !os.IsNotExist(err) {
		t.Fatal("created nonexistent source")
	}
	restored, err := store.Open(out)
	if err != nil {
		t.Fatal(err)
	}
	defer restored.Close()
	rows, err := restored.SegmentsByFingerprint(t.Context(), fp, true)
	if err != nil || len(rows) != 1 || rows[0].ID != seg.ID {
		t.Fatalf("snapshot lost committed WAL data: %v %v", rows, err)
	}
}
