package main

import (
	"crypto/ed25519"
	"crypto/rand"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"testing"
	"time"

	"github.com/cybersader/cleanyfin/server/internal/signing"
)

func envMap(m map[string]string) func(string) string { return func(k string) string { return m[k] } }

func pubB64(t *testing.T) (string, string) {
	t.Helper()
	pub, _, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	return signing.EncodePublicKey(pub), signing.KeyID(pub)
}

func TestLoadConfigDefaults(t *testing.T) {
	c, err := loadConfig(envMap(nil))
	if err != nil {
		t.Fatal(err)
	}
	if c.Addr != ":8080" || c.DBPath != "./cleanyfin.db" || c.MaxDBBytes != 1<<30 {
		t.Fatalf("defaults = %+v", c)
	}
	o := c.API
	if o.SubmissionPolicy != "open" || o.CORSOrigin != "*" || o.IPWritesPerMinute != 30 || o.KeyWritesPerMinute != 30 || o.HideQuorum != 3 ||
		len(o.TrustedProxies) != 0 || len(c.ModeratorIDs) != 0 {
		t.Fatalf("api defaults = %+v", o)
	}
}

func TestLoadConfigReadsEveryVariable(t *testing.T) {
	keyA, idA := pubB64(t)
	keyB, idB := pubB64(t)
	c, err := loadConfig(envMap(map[string]string{
		"CLEANYFIN_ADDR":               "127.0.0.1:9000",
		"CLEANYFIN_DB":                 "/data/x.db",
		"CLEANYFIN_CORS_ORIGIN":        " https://pwa.example ",
		"CLEANYFIN_SUBMISSION_POLICY":  "verified",
		"CLEANYFIN_READ_ONLY":          "true",
		"CLEANYFIN_MAX_DB_BYTES":       "5000000",
		"CLEANYFIN_WRITE_RATE_PER_IP":  "10",
		"CLEANYFIN_WRITE_RATE_PER_KEY": "0",
		"CLEANYFIN_HIDE_QUORUM":        "1",
		"CLEANYFIN_TRUSTED_PROXIES":    "10.0.0.0/8, 172.16.0.1",
		"CLEANYFIN_MODERATOR_KEYS":     keyA + ", " + keyB + "\n" + keyA,
	}))
	if err != nil {
		t.Fatal(err)
	}
	if c.Addr != "127.0.0.1:9000" || c.DBPath != "/data/x.db" || c.MaxDBBytes != 5_000_000 {
		t.Fatalf("config = %+v", c)
	}
	if c.API.SubmissionPolicy != "verified" || c.API.CORSOrigin != "https://pwa.example" || !c.API.ReadOnly || c.API.IPWritesPerMinute != 10 || c.API.KeyWritesPerMinute != 0 || c.API.HideQuorum != 1 {
		t.Fatalf("api options = %+v", c.API)
	}
	if len(c.API.TrustedProxies) != 2 || c.API.TrustedProxies[1].String() != "172.16.0.1/32" {
		t.Fatalf("trusted proxies = %v", c.API.TrustedProxies)
	}
	if len(c.ModeratorIDs) != 2 || c.ModeratorIDs[0] != idA || c.ModeratorIDs[1] != idB {
		t.Fatalf("moderator ids = %v, want [%s %s] (deduplicated)", c.ModeratorIDs, idA, idB)
	}
}

// TestLoadConfigRejectsMalformedValues: a typo must stop startup rather than
// silently fall back to a default (which could switch a protection off).
func TestLoadConfigRejectsMalformedValues(t *testing.T) {
	for _, c := range []struct{ name, value string }{
		{"CLEANYFIN_READ_ONLY", "maybe"},
		{"CLEANYFIN_SUBMISSION_POLICY", "public"},
		{"CLEANYFIN_MAX_DB_BYTES", "1GB"},
		{"CLEANYFIN_MAX_DB_BYTES", "-1"},
		{"CLEANYFIN_WRITE_RATE_PER_IP", "thirty"},
		{"CLEANYFIN_WRITE_RATE_PER_KEY", "-5"},
		{"CLEANYFIN_HIDE_QUORUM", "2000000"},
		{"CLEANYFIN_TRUSTED_PROXIES", "10.0.0.0/99"},
		{"CLEANYFIN_MODERATOR_KEYS", "not-a-key"},
		{"CLEANYFIN_MODERATOR_KEYS", "AAAA"},
	} {
		if _, err := loadConfig(envMap(map[string]string{c.name: c.value})); err == nil {
			t.Errorf("%s=%q accepted", c.name, c.value)
		}
	}
}

func TestServerTimeoutsAreSet(t *testing.T) {
	srv := newHTTPServer(":0", http.NotFoundHandler(), defaultTimeouts)
	if srv.ReadHeaderTimeout != 10*time.Second || srv.ReadTimeout != 30*time.Second ||
		srv.WriteTimeout != 60*time.Second || srv.IdleTimeout != 120*time.Second {
		t.Fatalf("timeouts = header %v read %v write %v idle %v", srv.ReadHeaderTimeout, srv.ReadTimeout, srv.WriteTimeout, srv.IdleTimeout)
	}
	if srv.MaxHeaderBytes != 64<<10 {
		t.Fatalf("MaxHeaderBytes = %d", srv.MaxHeaderBytes)
	}
}

// startServer runs newHTTPServer with short timeouts on a loopback port.
func startServer(t *testing.T, h http.Handler) string {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	srv := newHTTPServer(ln.Addr().String(), h, serverTimeouts{
		ReadHeader: 200 * time.Millisecond, Read: 300 * time.Millisecond, Write: time.Second, Idle: 300 * time.Millisecond,
	})
	go func() { _ = srv.Serve(ln) }()
	t.Cleanup(func() { _ = srv.Close() })
	return ln.Addr().String()
}

// waitClosed reads until the server closes the connection; it fails if the
// connection is still open after the deadline.
func waitClosed(t *testing.T, conn net.Conn, within time.Duration) {
	t.Helper()
	_ = conn.SetReadDeadline(time.Now().Add(within))
	// io.Copy returns nil at EOF; a reset also means the server closed it.
	if _, err := io.Copy(io.Discard, conn); errors.Is(err, os.ErrDeadlineExceeded) {
		t.Fatalf("connection still open after %v", within)
	}
}

func TestSlowHeadersAreCutOff(t *testing.T) {
	addr := startServer(t, http.NotFoundHandler())
	conn, err := net.Dial("tcp", addr)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	fmt.Fprint(conn, "GET / HTTP/1.1\r\nHost: x\r\n") // never finishes the headers
	waitClosed(t, conn, 5*time.Second)
}

func TestStalledBodyIsCutOff(t *testing.T) {
	readErr := make(chan error, 1)
	addr := startServer(t, http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_, err := io.ReadAll(r.Body)
		readErr <- err
	}))
	conn, err := net.Dial("tcp", addr)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	fmt.Fprint(conn, "POST / HTTP/1.1\r\nHost: x\r\nContent-Length: 100\r\n\r\n0123456789") // 10 of 100 bytes
	select {
	case err := <-readErr:
		if err == nil {
			t.Fatal("a stalled body was read to completion")
		}
	case <-time.After(5 * time.Second):
		t.Fatal("a stalled body held the handler for 5s; ReadTimeout is not applied")
	}
}

func TestIdleKeepAliveIsClosed(t *testing.T) {
	addr := startServer(t, http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { w.WriteHeader(http.StatusNoContent) }))
	conn, err := net.Dial("tcp", addr)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	fmt.Fprint(conn, "GET / HTTP/1.1\r\nHost: x\r\n\r\n")
	buf := make([]byte, 64)
	_ = conn.SetReadDeadline(time.Now().Add(5 * time.Second))
	if _, err := conn.Read(buf); err != nil {
		t.Fatalf("no response: %v", err)
	}
	waitClosed(t, conn, 5*time.Second)
}
