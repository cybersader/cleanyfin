package ratelimit

import (
	"sync"
	"testing"
	"time"
)

type clock struct {
	mu sync.Mutex
	t  time.Time
}

func (c *clock) now() time.Time { c.mu.Lock(); defer c.mu.Unlock(); return c.t }
func (c *clock) add(d time.Duration) {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.t = c.t.Add(d)
}

func newClock() *clock { return &clock{t: time.Unix(1_766_000_000, 0)} }

func TestBurstThenDenyThenRefill(t *testing.T) {
	c := newClock()
	l := New(30, 100, c.now)
	for i := 0; i < 30; i++ {
		if ok, _ := l.Allow("a"); !ok {
			t.Fatalf("request %d denied inside the burst", i+1)
		}
	}
	ok, wait := l.Allow("a")
	if ok {
		t.Fatal("31st request in the same instant was allowed")
	}
	if wait != 2*time.Second { // 30/min = one token every 2s
		t.Fatalf("retry after = %v, want 2s", wait)
	}
	if ok, _ := l.Allow("b"); !ok {
		t.Fatal("an unrelated key was denied")
	}
	c.add(time.Second)
	if ok, _ := l.Allow("a"); ok {
		t.Fatal("allowed after half a token refilled")
	}
	c.add(time.Second)
	if ok, _ := l.Allow("a"); !ok {
		t.Fatal("denied after a full token refilled")
	}
	c.add(10 * time.Minute)
	for i := 0; i < 30; i++ {
		if ok, _ := l.Allow("a"); !ok {
			t.Fatalf("refill capped below the burst (request %d)", i+1)
		}
	}
	if ok, _ := l.Allow("a"); ok {
		t.Fatal("refill exceeded the burst")
	}
}

func TestDisabled(t *testing.T) {
	l := New(0, 1, nil)
	if l.Enabled() {
		t.Fatal("perMinute=0 should disable the limiter")
	}
	for i := 0; i < 1000; i++ {
		if ok, _ := l.Allow("a"); !ok {
			t.Fatal("disabled limiter denied a request")
		}
	}
}

func TestRefundNeverExceedsBurst(t *testing.T) {
	c := newClock()
	l := New(2, 10, c.now)
	l.Allow("a")
	l.Refund("a")
	l.Refund("a")
	l.Refund("a")
	for i := 0; i < 2; i++ {
		if ok, _ := l.Allow("a"); !ok {
			t.Fatalf("request %d denied after refunds", i+1)
		}
	}
	if ok, _ := l.Allow("a"); ok {
		t.Fatal("refunds pushed the bucket above its burst")
	}
}

// TestBoundedKeysFailClosed: the limiter never tracks more than maxKeys keys;
// when all are still limited, a new key is refused instead of evicting a
// limited bucket (which would hand an attacker a fresh allowance).
func TestBoundedKeysFailClosed(t *testing.T) {
	c := newClock()
	l := New(1, 2, c.now)
	l.Allow("a")
	l.Allow("b")
	if ok, _ := l.Allow("c"); ok {
		t.Fatal("a third key was admitted while both slots were rate limited")
	}
	if l.Len() != 2 {
		t.Fatalf("tracked keys = %d, want 2", l.Len())
	}
	// After a full refill the idle buckets are swept and the slot frees up.
	c.add(2 * time.Minute)
	if ok, _ := l.Allow("c"); !ok {
		t.Fatal("new key still refused after idle buckets refilled")
	}
	if l.Len() != 1 {
		t.Fatalf("tracked keys after sweep = %d, want 1", l.Len())
	}
}

func TestClockGoingBackwardsDoesNotMintTokens(t *testing.T) {
	c := newClock()
	l := New(1, 10, c.now)
	l.Allow("a")
	c.add(-time.Hour)
	if ok, _ := l.Allow("a"); ok {
		t.Fatal("a backwards clock step refilled the bucket")
	}
}

func TestConcurrentUseIsSafe(t *testing.T) {
	l := New(60, 1000, newClock().now) // frozen clock: exactly the burst may pass
	var wg sync.WaitGroup
	var mu sync.Mutex
	allowed := 0
	for i := 0; i < 8; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for j := 0; j < 50; j++ {
				if ok, _ := l.Allow("shared"); ok {
					mu.Lock()
					allowed++
					mu.Unlock()
				}
			}
		}()
	}
	wg.Wait()
	if allowed != 60 {
		t.Fatalf("allowed %d of 400 concurrent requests, want exactly the burst of 60", allowed)
	}
}
