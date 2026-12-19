// Package signing implements cleanyfin-request-v1, the hub's request-signing
// scheme. Every write carries an Ed25519 signature over a canonical description
// of the request, so a submitter, voter or moderator is identified by a key it
// holds rather than by a string it claims.
//
// A client signs these six lines, joined by "\n" with no trailing newline:
//
//	cleanyfin-request-v1
//	<HTTP method, e.g. POST>
//	<request path as routed by the hub, e.g. /api/v1/segments/<id>/vote>
//	<X-Cleanyfin-Timestamp: Unix seconds, canonical decimal>
//	<X-Cleanyfin-Nonce: 16-64 chars of [A-Za-z0-9_-], unique per key>
//	<lowercase hex SHA-256 of the exact request body bytes>
//
// and sends the public key, timestamp, nonce and signature as headers. The
// key and signature are standard base64 (RFC 4648, padded).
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
	"sync"
	"time"
)

// Scheme is the first line of every canonical message. Bump it, never reuse it,
// if the canonical form changes.
const Scheme = "cleanyfin-request-v1"

// Request headers carrying the signature.
const (
	HeaderKey       = "X-Cleanyfin-Key"
	HeaderTimestamp = "X-Cleanyfin-Timestamp"
	HeaderNonce     = "X-Cleanyfin-Nonce"
	HeaderSignature = "X-Cleanyfin-Signature"
)

// KeyIDPrefix starts every key identity, naming the algorithm.
const KeyIDPrefix = "ed25519:"

// DefaultMaxSkew is how far a signed timestamp may sit from the hub clock, in
// either direction.
const DefaultMaxSkew = 5 * time.Minute

const (
	minNonceLen = 16
	maxNonceLen = 64
)

// Errors returned by Verify. All of them mean "not authenticated".
var (
	ErrMissing      = errors.New("missing signature headers (X-Cleanyfin-Key, -Timestamp, -Nonce, -Signature)")
	ErrMalformed    = errors.New("malformed signature headers")
	ErrExpired      = errors.New("signature timestamp outside the allowed window")
	ErrBadSignature = errors.New("signature does not verify")
)

// KeyID derives the public identity of a key: "ed25519:" and the first 32 hex
// characters (128 bits) of SHA-256 of the raw 32-byte public key.
func KeyID(pub ed25519.PublicKey) string {
	sum := sha256.Sum256(pub)
	return KeyIDPrefix + hex.EncodeToString(sum[:16])
}

// ValidKeyID reports whether s has exactly the shape KeyID produces.
func ValidKeyID(s string) bool {
	rest, ok := strings.CutPrefix(s, KeyIDPrefix)
	return ok && len(rest) == 32 && isLowerHex(rest)
}

// ParsePublicKey decodes a standard-base64 raw Ed25519 public key.
func ParsePublicKey(s string) (ed25519.PublicKey, error) {
	raw, err := base64.StdEncoding.Strict().DecodeString(s)
	if err != nil || len(raw) != ed25519.PublicKeySize {
		return nil, ErrMalformed
	}
	return ed25519.PublicKey(raw), nil
}

// EncodePublicKey is the inverse of ParsePublicKey.
func EncodePublicKey(pub ed25519.PublicKey) string {
	return base64.StdEncoding.EncodeToString(pub)
}

// CanonicalMessage returns the exact bytes that are signed for a request.
func CanonicalMessage(method, path string, timestamp int64, nonce string, body []byte) []byte {
	sum := sha256.Sum256(body)
	return []byte(strings.Join([]string{
		Scheme,
		method,
		path,
		strconv.FormatInt(timestamp, 10),
		nonce,
		hex.EncodeToString(sum[:]),
	}, "\n"))
}

// NewNonce returns a random 22-character nonce (128 bits, base64url).
func NewNonce() string {
	b := make([]byte, 16)
	if _, err := rand.Read(b); err != nil {
		panic("signing: crypto/rand failed: " + err.Error())
	}
	return base64.RawURLEncoding.EncodeToString(b)
}

// Sign sets the four signature headers on h for a request with the given
// method, hub-routed path and body. path must be the path the hub routes (for
// example "/api/v1/segments"), without any reverse-proxy prefix or query.
func Sign(h http.Header, priv ed25519.PrivateKey, method, path string, body []byte, at time.Time, nonce string) {
	pub := priv.Public().(ed25519.PublicKey)
	ts := at.Unix()
	sig := ed25519.Sign(priv, CanonicalMessage(method, path, ts, nonce, body))
	h.Set(HeaderKey, EncodePublicKey(pub))
	h.Set(HeaderTimestamp, strconv.FormatInt(ts, 10))
	h.Set(HeaderNonce, nonce)
	h.Set(HeaderSignature, base64.StdEncoding.EncodeToString(sig))
}

// Verified is what a valid signature proves.
type Verified struct {
	KeyID     string
	PublicKey ed25519.PublicKey
	Timestamp int64
	Nonce     string
}

// Verify checks the signature headers in h for a request with the given method,
// routed path and body, at time now. It does not track nonces; the caller must
// pass the result through a ReplayCache.
func Verify(h http.Header, method, path string, body []byte, now time.Time, maxSkew time.Duration) (Verified, error) {
	keyB64, tsStr := h.Get(HeaderKey), h.Get(HeaderTimestamp)
	nonce, sigB64 := h.Get(HeaderNonce), h.Get(HeaderSignature)
	if keyB64 == "" || tsStr == "" || nonce == "" || sigB64 == "" {
		return Verified{}, ErrMissing
	}
	pub, err := ParsePublicKey(keyB64)
	if err != nil {
		return Verified{}, ErrMalformed
	}
	sig, err := base64.StdEncoding.Strict().DecodeString(sigB64)
	if err != nil || len(sig) != ed25519.SignatureSize {
		return Verified{}, ErrMalformed
	}
	ts, err := strconv.ParseInt(tsStr, 10, 64)
	// Only the canonical decimal form is accepted ("+5", "05" and the like are
	// refused), so the signed line is exactly the header value.
	if err != nil || ts <= 0 || strconv.FormatInt(ts, 10) != tsStr {
		return Verified{}, ErrMalformed
	}
	if !validNonce(nonce) {
		return Verified{}, ErrMalformed
	}
	skew := int64(maxSkew / time.Second)
	if d := now.Unix() - ts; d > skew || d < -skew {
		return Verified{}, ErrExpired
	}
	if !ed25519.Verify(pub, CanonicalMessage(method, path, ts, nonce, body), sig) {
		return Verified{}, ErrBadSignature
	}
	return Verified{KeyID: KeyID(pub), PublicKey: pub, Timestamp: ts, Nonce: nonce}, nil
}

func validNonce(n string) bool {
	if len(n) < minNonceLen || len(n) > maxNonceLen {
		return false
	}
	for i := 0; i < len(n); i++ {
		c := n[i]
		if !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_') {
			return false
		}
	}
	return true
}

func isLowerHex(s string) bool {
	for i := 0; i < len(s); i++ {
		c := s[i]
		if !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f') {
			return false
		}
	}
	return true
}

// ReplayResult is the outcome of ReplayCache.Remember.
type ReplayResult int

const (
	// Fresh means the nonce had not been seen for this key and is now recorded.
	Fresh ReplayResult = iota
	// Replayed means the nonce was already used by this key inside its window.
	Replayed
	// Full means the cache is at capacity; the request should be retried later.
	Full
)

// ReplayCache remembers each (key, nonce) pair until its signed timestamp
// leaves the acceptance window, so a captured request cannot be replayed. It is
// bounded: when full of unexpired entries it refuses new ones rather than
// forgetting old ones.
type ReplayCache struct {
	mu        sync.Mutex
	seen      map[string]int64 // key "\x00" nonce -> last accepted unix second
	max       int
	lastPrune int64
}

// NewReplayCache returns a cache holding at most max live entries.
func NewReplayCache(max int) *ReplayCache {
	if max < 1 {
		max = 1
	}
	return &ReplayCache{seen: make(map[string]int64), max: max}
}

// Remember records nonce for keyID. expiresAt is the last Unix second at which
// the request's timestamp would still be accepted (timestamp + max skew).
func (c *ReplayCache) Remember(keyID, nonce string, expiresAt, now int64) ReplayResult {
	c.mu.Lock()
	defer c.mu.Unlock()
	k := keyID + "\x00" + nonce
	if exp, ok := c.seen[k]; ok && exp >= now {
		return Replayed
	}
	// Sweep expired entries once a minute, or (at most once a second) when full,
	// so a flood at capacity cannot turn every request into a full scan.
	if now-c.lastPrune >= 60 || (len(c.seen) >= c.max && now > c.lastPrune) {
		c.pruneLocked(now)
	}
	if len(c.seen) >= c.max {
		return Full
	}
	c.seen[k] = expiresAt
	return Fresh
}

// Len returns the number of tracked entries (for tests and metrics).
func (c *ReplayCache) Len() int {
	c.mu.Lock()
	defer c.mu.Unlock()
	return len(c.seen)
}

func (c *ReplayCache) pruneLocked(now int64) {
	for k, exp := range c.seen {
		if exp < now {
			delete(c.seen, k)
		}
	}
	c.lastPrune = now
}
