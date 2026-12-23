// Package ratelimit is a small keyed token-bucket limiter for the hub's write
// endpoints. It has no dependencies (tech-stack: keep the dependency tree tiny)
// and a bounded memory footprint.
package ratelimit

import (
	"math"
	"sync"
	"time"
)

// sweepEvery is how often idle (fully refilled) buckets are dropped. A full
// bucket behaves exactly like a missing one, so dropping it loses nothing.
const sweepEvery = time.Minute

// Limiter allows up to perMinute events per key per minute, with bursts of up
// to perMinute. It tracks at most maxKeys keys; when every slot holds a key that
// is still rate-limited, new keys are refused (fail closed) instead of evicting
// a bucket and handing its owner a fresh allowance.
type Limiter struct {
	mu        sync.Mutex
	perSec    float64
	burst     float64
	maxKeys   int
	now       func() time.Time
	buckets   map[string]*bucket
	lastSweep time.Time
}

type bucket struct {
	tokens float64
	last   time.Time
}

// New returns a limiter. perMinute <= 0 disables limiting (Allow always
// succeeds). now may be nil, meaning time.Now.
func New(perMinute, maxKeys int, now func() time.Time) *Limiter {
	if now == nil {
		now = time.Now
	}
	if maxKeys < 1 {
		maxKeys = 1
	}
	l := &Limiter{maxKeys: maxKeys, now: now, buckets: make(map[string]*bucket)}
	if perMinute > 0 {
		l.perSec = float64(perMinute) / 60
		l.burst = float64(perMinute)
	}
	return l
}

// Enabled reports whether the limiter enforces anything.
func (l *Limiter) Enabled() bool { return l.perSec > 0 }

// Allow takes one token from key's bucket. When the bucket is empty it returns
// false and how long until the next token is available.
func (l *Limiter) Allow(key string) (bool, time.Duration) {
	return l.AllowN(key, 1)
}

// AllowN takes n tokens from key's bucket atomically. When fewer than n tokens
// are available it consumes nothing and returns how long until n tokens exist
// (or a 60-second wait when n exceeds the bucket's burst capacity).
func (l *Limiter) AllowN(key string, n int) (bool, time.Duration) {
	if !l.Enabled() || n <= 0 {
		return true, 0
	}
	cost := float64(n)
	l.mu.Lock()
	defer l.mu.Unlock()
	now := l.now()
	if now.Sub(l.lastSweep) >= sweepEvery {
		l.sweepLocked(now)
	}
	b, ok := l.buckets[key]
	if !ok {
		if len(l.buckets) >= l.maxKeys && now.Sub(l.lastSweep) >= time.Second {
			l.sweepLocked(now)
		}
		if len(l.buckets) >= l.maxKeys {
			return false, time.Second
		}
		b = &bucket{tokens: l.burst, last: now}
		l.buckets[key] = b
	}
	l.refill(b, now)
	if cost > l.burst {
		return false, time.Minute
	}
	if b.tokens >= cost {
		b.tokens -= cost
		return true, 0
	}
	wait := time.Duration(math.Ceil((cost - b.tokens) / l.perSec * float64(time.Second)))
	return false, wait
}

// Refund gives back one token to key, for a request that turned out to be
// exempt (for example one signed by a moderator). It never exceeds the burst.
func (l *Limiter) Refund(key string) {
	l.RefundN(key, 1)
}

// RefundN gives back n tokens to key without exceeding the burst.
func (l *Limiter) RefundN(key string, n int) {
	if !l.Enabled() || n <= 0 {
		return
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if b, ok := l.buckets[key]; ok {
		l.refill(b, l.now())
		b.tokens = math.Min(l.burst, b.tokens+float64(n))
	}
}

// Len returns the number of tracked keys.
func (l *Limiter) Len() int {
	l.mu.Lock()
	defer l.mu.Unlock()
	return len(l.buckets)
}

func (l *Limiter) refill(b *bucket, now time.Time) {
	if elapsed := now.Sub(b.last); elapsed > 0 {
		b.tokens = math.Min(l.burst, b.tokens+elapsed.Seconds()*l.perSec)
		b.last = now
	}
}

func (l *Limiter) sweepLocked(now time.Time) {
	for k, b := range l.buckets {
		l.refill(b, now)
		if b.tokens >= l.burst {
			delete(l.buckets, k)
		}
	}
	l.lastSweep = now
}
