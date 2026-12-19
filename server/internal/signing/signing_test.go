package signing

import (
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"net/http"
	"strconv"
	"strings"
	"testing"
	"time"
)

func newKey(t *testing.T) (ed25519.PublicKey, ed25519.PrivateKey) {
	t.Helper()
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	return pub, priv
}

var t0 = time.Unix(1_766_000_000, 0)

func TestKeyIDIsFingerprintOfPublicKey(t *testing.T) {
	pub, _ := newKey(t)
	id := KeyID(pub)
	sum := sha256.Sum256(pub)
	if want := "ed25519:" + hex.EncodeToString(sum[:])[:32]; id != want {
		t.Fatalf("KeyID = %q, want %q", id, want)
	}
	if len(id) > 64 {
		t.Fatalf("KeyID length %d exceeds the 64-char submitterId bound", len(id))
	}
	if !ValidKeyID(id) {
		t.Fatalf("ValidKeyID(%q) = false", id)
	}
	for _, bad := range []string{"", "alice", "ed25519:", "ed25519:" + strings.Repeat("A", 32),
		"ed25519:" + strings.Repeat("a", 31), "ed25519:" + strings.Repeat("a", 33), "rsa:" + strings.Repeat("a", 32)} {
		if ValidKeyID(bad) {
			t.Errorf("ValidKeyID(%q) = true", bad)
		}
	}
}

func TestCanonicalMessageLayout(t *testing.T) {
	body := []byte(`{"value":-1}`)
	got := string(CanonicalMessage("POST", "/api/v1/segments/abc/vote", 1766000000, "nonce-nonce-nonce", body))
	sum := sha256.Sum256(body)
	want := "cleanyfin-request-v1\nPOST\n/api/v1/segments/abc/vote\n1766000000\nnonce-nonce-nonce\n" + hex.EncodeToString(sum[:])
	if got != want {
		t.Fatalf("canonical message:\n got %q\nwant %q", got, want)
	}
}

func signedHeader(t *testing.T, priv ed25519.PrivateKey, method, path string, body []byte, at time.Time) http.Header {
	t.Helper()
	h := http.Header{}
	Sign(h, priv, method, path, body, at, NewNonce())
	return h
}

func TestSignVerifyRoundTrip(t *testing.T) {
	pub, priv := newKey(t)
	body := []byte(`{"value":1}`)
	h := signedHeader(t, priv, "POST", "/api/v1/segments/x/vote", body, t0)
	v, err := Verify(h, "POST", "/api/v1/segments/x/vote", body, t0, DefaultMaxSkew)
	if err != nil {
		t.Fatalf("Verify: %v", err)
	}
	if v.KeyID != KeyID(pub) || !v.PublicKey.Equal(pub) || v.Timestamp != t0.Unix() || v.Nonce != h.Get(HeaderNonce) {
		t.Fatalf("Verified = %+v", v)
	}
}

// TestVerifyRejects covers every way a request can fail authentication.
func TestVerifyRejects(t *testing.T) {
	_, priv := newKey(t)
	_, other := newKey(t)
	body := []byte(`{"value":1}`)
	const method, path = "POST", "/api/v1/segments/x/vote"
	good := func() http.Header { return signedHeader(t, priv, method, path, body, t0) }

	cases := []struct {
		name   string
		h      func() http.Header
		method string
		path   string
		body   []byte
		now    time.Time
		want   error
	}{
		{"no headers", func() http.Header { return http.Header{} }, method, path, body, t0, ErrMissing},
		{"missing signature", func() http.Header { h := good(); h.Del(HeaderSignature); return h }, method, path, body, t0, ErrMissing},
		{"missing nonce", func() http.Header { h := good(); h.Del(HeaderNonce); return h }, method, path, body, t0, ErrMissing},
		{"key not base64", func() http.Header { h := good(); h.Set(HeaderKey, "%%%"); return h }, method, path, body, t0, ErrMalformed},
		{"key wrong length", func() http.Header {
			h := good()
			h.Set(HeaderKey, base64.StdEncoding.EncodeToString(make([]byte, 31)))
			return h
		}, method, path, body, t0, ErrMalformed},
		{"key unpadded", func() http.Header {
			h := good()
			h.Set(HeaderKey, strings.TrimRight(h.Get(HeaderKey), "="))
			return h
		}, method, path, body, t0, ErrMalformed},
		{"signature wrong length", func() http.Header {
			h := good()
			h.Set(HeaderSignature, base64.StdEncoding.EncodeToString(make([]byte, 63)))
			return h
		}, method, path, body, t0, ErrMalformed},
		{"timestamp with plus sign", func() http.Header { h := good(); h.Set(HeaderTimestamp, "+"+h.Get(HeaderTimestamp)); return h }, method, path, body, t0, ErrMalformed},
		{"timestamp with leading zero", func() http.Header { h := good(); h.Set(HeaderTimestamp, "0"+h.Get(HeaderTimestamp)); return h }, method, path, body, t0, ErrMalformed},
		{"timestamp not a number", func() http.Header { h := good(); h.Set(HeaderTimestamp, "soon"); return h }, method, path, body, t0, ErrMalformed},
		{"nonce too short", func() http.Header { h := good(); h.Set(HeaderNonce, "short"); return h }, method, path, body, t0, ErrMalformed},
		{"nonce bad charset", func() http.Header { h := good(); h.Set(HeaderNonce, "nonce with spaces!!"); return h }, method, path, body, t0, ErrMalformed},
		{"nonce too long", func() http.Header { h := good(); h.Set(HeaderNonce, strings.Repeat("n", 65)); return h }, method, path, body, t0, ErrMalformed},
		{"stale by 301s", good, method, path, body, t0.Add(301 * time.Second), ErrExpired},
		{"future by 301s", good, method, path, body, t0.Add(-301 * time.Second), ErrExpired},
		{"tampered body", good, method, path, []byte(`{"value":-1}`), t0, ErrBadSignature},
		{"other path (vote reused on another segment)", good, method, "/api/v1/segments/y/vote", body, t0, ErrBadSignature},
		{"other method", good, "PUT", path, body, t0, ErrBadSignature},
		{"nonce swapped after signing", func() http.Header { h := good(); h.Set(HeaderNonce, NewNonce()); return h }, method, path, body, t0, ErrBadSignature},
		{"key swapped after signing", func() http.Header {
			h := good()
			h.Set(HeaderKey, EncodePublicKey(other.Public().(ed25519.PublicKey)))
			return h
		}, method, path, body, t0, ErrBadSignature},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			_, err := Verify(c.h(), c.method, c.path, c.body, c.now, DefaultMaxSkew)
			if !errors.Is(err, c.want) {
				t.Fatalf("Verify error = %v, want %v", err, c.want)
			}
		})
	}
}

func TestVerifyAcceptsEdgeOfWindow(t *testing.T) {
	_, priv := newKey(t)
	for _, d := range []time.Duration{300 * time.Second, -300 * time.Second} {
		h := signedHeader(t, priv, "POST", "/p", nil, t0)
		if _, err := Verify(h, "POST", "/p", nil, t0.Add(d), DefaultMaxSkew); err != nil {
			t.Fatalf("skew %v: %v", d, err)
		}
	}
}

func TestParsePublicKey(t *testing.T) {
	pub, _ := newKey(t)
	got, err := ParsePublicKey(EncodePublicKey(pub))
	if err != nil || !got.Equal(pub) {
		t.Fatalf("round trip failed: %v", err)
	}
	for _, bad := range []string{"", "abc", base64.StdEncoding.EncodeToString(make([]byte, 33)), base64.RawURLEncoding.EncodeToString(pub)} {
		if _, err := ParsePublicKey(bad); err == nil {
			t.Errorf("ParsePublicKey(%q) accepted", bad)
		}
	}
}

func TestNewNonceIsValidAndUnique(t *testing.T) {
	seen := map[string]bool{}
	for i := 0; i < 1000; i++ {
		n := NewNonce()
		if !validNonce(n) {
			t.Fatalf("NewNonce() = %q is not a valid nonce", n)
		}
		if seen[n] {
			t.Fatalf("NewNonce repeated %q", n)
		}
		seen[n] = true
	}
}

func TestReplayCache(t *testing.T) {
	c := NewReplayCache(3)
	now := t0.Unix()
	if r := c.Remember("k", "n1", now+300, now); r != Fresh {
		t.Fatalf("first use = %v, want Fresh", r)
	}
	if r := c.Remember("k", "n1", now+300, now+10); r != Replayed {
		t.Fatalf("replay = %v, want Replayed", r)
	}
	if r := c.Remember("other", "n1", now+300, now); r != Fresh {
		t.Fatalf("same nonce, other key = %v, want Fresh", r)
	}
	if r := c.Remember("k", "n2", now+300, now); r != Fresh {
		t.Fatalf("third entry = %v, want Fresh", r)
	}
	// Full of live entries: refuse rather than forget one (forgetting would
	// reopen a replay window).
	if r := c.Remember("k", "n3", now+300, now+1); r != Full {
		t.Fatalf("at capacity = %v, want Full", r)
	}
	// Once the entries expire they are swept and the slot is reusable.
	later := now + 301
	if r := c.Remember("k", "n3", later+300, later); r != Fresh {
		t.Fatalf("after expiry = %v, want Fresh", r)
	}
	if c.Len() != 1 {
		t.Fatalf("Len after sweep = %d, want 1", c.Len())
	}
}

func TestSignUsesCanonicalTimestampHeader(t *testing.T) {
	_, priv := newKey(t)
	h := signedHeader(t, priv, "POST", "/p", nil, t0)
	if h.Get(HeaderTimestamp) != strconv.FormatInt(t0.Unix(), 10) {
		t.Fatalf("timestamp header = %q", h.Get(HeaderTimestamp))
	}
}
