package api

import (
	"fmt"
	"net/http"
	"net/netip"
	"strings"
)

// ParseTrustedProxies parses a comma- or space-separated list of CIDRs or bare
// IPs (CLEANYFIN_TRUSTED_PROXIES).
func ParseTrustedProxies(s string) ([]netip.Prefix, error) {
	var out []netip.Prefix
	for _, f := range strings.FieldsFunc(s, func(r rune) bool { return r == ',' || r == ' ' || r == '\t' || r == '\n' }) {
		if strings.Contains(f, "/") {
			p, err := netip.ParsePrefix(f)
			if err != nil {
				return nil, fmt.Errorf("trusted proxy %q: %w", f, err)
			}
			out = append(out, p.Masked())
			continue
		}
		a, err := netip.ParseAddr(f)
		if err != nil {
			return nil, fmt.Errorf("trusted proxy %q: %w", f, err)
		}
		a = a.Unmap()
		out = append(out, netip.PrefixFrom(a, a.BitLen()))
	}
	return out, nil
}

// clientKey returns the rate-limit identity of the client that sent r: the TCP
// peer address, or, when that peer is a trusted proxy, the right-most
// X-Forwarded-For entry that is not itself a trusted proxy. Without trusted
// proxies X-Forwarded-For is ignored, so clients cannot pick their own bucket.
// IPv6 clients are grouped by /64, the smallest block one subscriber gets.
func clientKey(r *http.Request, trusted []netip.Prefix) string {
	key, _ := clientKeys(r, trusted)
	return key
}

// clientKeys also returns the allocation-wide bucket for IPv6 clients.
func clientKeys(r *http.Request, trusted []netip.Prefix) (string, string) {
	addr, ok := peerAddr(r.RemoteAddr)
	if !ok {
		return "peer:" + r.RemoteAddr, ""
	}
	if isTrusted(addr, trusted) {
		hops := forwardedHops(r.Header.Values("X-Forwarded-For"))
		for i := len(hops) - 1; i >= 0; i-- {
			hop, err := netip.ParseAddr(hops[i])
			if err != nil {
				break // malformed: stop at the last address a trusted proxy vouched for
			}
			addr = hop.Unmap().WithZone("")
			if !isTrusted(addr, trusted) {
				break
			}
		}
	}
	if addr.Is6() {
		p, _ := addr.Prefix(64)
		allocation, _ := addr.Prefix(48)
		return p.String(), allocation.String()
	}
	return addr.String(), ""
}

func peerAddr(remote string) (netip.Addr, bool) {
	if ap, err := netip.ParseAddrPort(remote); err == nil {
		return ap.Addr().Unmap().WithZone(""), true
	}
	if a, err := netip.ParseAddr(remote); err == nil {
		return a.Unmap().WithZone(""), true
	}
	return netip.Addr{}, false
}

func forwardedHops(values []string) []string {
	var hops []string
	for _, v := range values {
		for _, h := range strings.Split(v, ",") {
			if h = strings.TrimSpace(h); h != "" {
				hops = append(hops, h)
			}
		}
	}
	return hops
}

func isTrusted(a netip.Addr, trusted []netip.Prefix) bool {
	for _, p := range trusted {
		if p.Contains(a) {
			return true
		}
	}
	return false
}
