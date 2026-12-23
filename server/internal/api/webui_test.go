package api

import (
	"io/fs"
	"net/http"
	"regexp"
	"strings"
	"testing"

	"github.com/cybersader/cleanyfin/server/internal/signing"
	"github.com/cybersader/cleanyfin/server/web"
)

func TestWebUIServesAssetsWithStrictHeaders(t *testing.T) {
	e := newEnv(t, envConfig{})

	cases := []struct {
		path        string
		contentType string
		contains    string
	}{
		{path: "/", contentType: "text/html; charset=utf-8", contains: "<title>Cleanyfin Hub</title>"},
		{path: "/ui/app.js", contentType: "text/javascript; charset=utf-8", contains: signing.Scheme},
		{path: "/ui/style.css", contentType: "text/css; charset=utf-8", contains: "#0e0e10"},
		{path: "/ui/icon.svg", contentType: "image/svg+xml", contains: "<svg"},
	}

	for _, tc := range cases {
		rr := e.do(http.MethodGet, tc.path, "")
		expect(t, rr, http.StatusOK, "GET "+tc.path)

		if got := rr.Header().Get("Content-Type"); got != tc.contentType {
			t.Errorf("GET %s Content-Type = %q, want %q", tc.path, got, tc.contentType)
		}
		if got := rr.Header().Get("Content-Security-Policy"); got != webUICSP {
			t.Errorf("GET %s CSP = %q, want %q", tc.path, got, webUICSP)
		}
		if got := rr.Header().Get("X-Content-Type-Options"); got != "nosniff" {
			t.Errorf("GET %s X-Content-Type-Options = %q, want nosniff", tc.path, got)
		}
		if got := rr.Header().Get("Referrer-Policy"); got != "no-referrer" {
			t.Errorf("GET %s Referrer-Policy = %q, want no-referrer", tc.path, got)
		}
		if got := rr.Header().Get("Cache-Control"); got != "no-cache" {
			t.Errorf("GET %s Cache-Control = %q, want no-cache", tc.path, got)
		}
		if !strings.Contains(rr.Body.String(), tc.contains) {
			t.Errorf("GET %s body missing expected substring %q", tc.path, tc.contains)
		}

		headRR := e.do(http.MethodHead, tc.path, "")
		expect(t, headRR, http.StatusOK, "HEAD "+tc.path)
		if headRR.Body.Len() != 0 {
			t.Errorf("HEAD %s wrote %d body bytes, want 0", tc.path, headRR.Body.Len())
		}
	}
}

func TestWebUIStrictCSPAndZeroExternalDeps(t *testing.T) {
	htmlBytes, err := fs.ReadFile(web.Assets, "index.html")
	if err != nil {
		t.Fatalf("read index.html: %v", err)
	}
	cssBytes, err := fs.ReadFile(web.Assets, "style.css")
	if err != nil {
		t.Fatalf("read style.css: %v", err)
	}
	jsBytes, err := fs.ReadFile(web.Assets, "app.js")
	if err != nil {
		t.Fatalf("read app.js: %v", err)
	}
	svgBytes, err := fs.ReadFile(web.Assets, "icon.svg")
	if err != nil {
		t.Fatalf("read icon.svg: %v", err)
	}

	html := string(htmlBytes)
	css := string(cssBytes)
	js := string(jsBytes)
	svg := string(svgBytes)

	// No inline <style> tags or style="..." attributes.
	if strings.Contains(strings.ToLower(html), "<style") {
		t.Error("index.html contains an inline <style> tag")
	}
	if strings.Contains(strings.ToLower(svg), "<style") {
		t.Error("icon.svg contains an inline <style> tag")
	}
	styleAttrRE := regexp.MustCompile(`(?i)\bstyle\s*=`)
	if styleAttrRE.MatchString(html) {
		t.Error("index.html contains an inline style= attribute")
	}
	if styleAttrRE.MatchString(svg) {
		t.Error("icon.svg contains an inline style= attribute")
	}
	inlineEventRE := regexp.MustCompile(`(?i)\s+on[a-z]+\s*=`)
	if inlineEventRE.MatchString(html) {
		t.Error("index.html contains an inline event handler attribute")
	}
	if inlineEventRE.MatchString(svg) {
		t.Error("icon.svg contains an inline event handler attribute")
	}

	// Only external same-origin /ui/app.js script tag allowed; no inline script code.
	scriptTagRE := regexp.MustCompile(`(?is)<script\b([^>]*)>(.*?)</script>`)
	matches := scriptTagRE.FindAllStringSubmatch(html, -1)
	if len(matches) != 1 {
		t.Fatalf("expected exactly 1 <script> tag in index.html, got %d", len(matches))
	}
	if !strings.Contains(matches[0][1], `src="/ui/app.js"`) || strings.TrimSpace(matches[0][2]) != "" {
		t.Errorf("unexpected <script> tag: attrs=%q body=%q", matches[0][1], matches[0][2])
	}

	// No external CDN URLs in HTML or CSS.
	extURLRE := regexp.MustCompile(`(?i)https?://`)
	if extURLRE.MatchString(html) {
		t.Error("index.html must not reference external http/https URLs")
	}
	if extURLRE.MatchString(css) {
		t.Error("style.css must not reference external http/https URLs")
	}

	// Verify app.js uses the exact server routes and signing constants.
	for _, want := range []string{
		signing.Scheme,
		signing.HeaderKey,
		signing.HeaderTimestamp,
		signing.HeaderNonce,
		signing.HeaderSignature,
		"/api/v1/stats",
		"/api/v1/segments",
		"/api/v1/segments/export",
		"/api/v1/curators",
		"/api/v1/curators/profile",
		"/api/v1/curators/endorsements",
		"/api/v1/submitters/",
		"/api/v1/dump",
	} {
		if !strings.Contains(js, want) {
			t.Errorf("app.js missing expected constant/route %q", want)
		}
	}
	for _, bad := range []string{"/api/v1/curators/me", "/api/v1/contributors/", "innerHTML"} {
		if strings.Contains(js, bad) {
			t.Errorf("app.js must not contain %q", bad)
		}
	}

	// Ensure no middle-dot separators in any embedded asset.
	for name, content := range map[string]string{
		"index.html": html,
		"style.css":  css,
		"app.js":     js,
		"icon.svg":   svg,
	} {
		for _, dot := range []string{"\u00b7", "\u2022", "\u2219"} {
			if strings.Contains(content, dot) {
				t.Errorf("%s contains prohibited middle-dot separator %q", name, dot)
			}
		}
	}
}

func TestWebUIDoesNotStealAPIRoutesOrUnknownPaths(t *testing.T) {
	e := newEnv(t, envConfig{})

	expect(t, e.do(http.MethodGet, "/healthz", ""), http.StatusOK, "healthz")
	expect(t, e.do(http.MethodGet, "/readyz", ""), http.StatusOK, "readyz")
	expect(t, e.do(http.MethodGet, "/api/v1/stats", ""), http.StatusOK, "stats")
	expect(t, e.do(http.MethodGet, "/api/v1/curators", ""), http.StatusOK, "curators")

	for _, missing := range []string{
		"/does-not-exist",
		"/ui",
		"/ui/",
		"/ui/missing.js",
		"/ui/embed.go",
		"/api/v1/unknown",
		"/api/v1/segments/not-a-route/extra",
	} {
		rr := e.do(http.MethodGet, missing, "")
		expect(t, rr, http.StatusNotFound, "GET "+missing)
		if strings.Contains(rr.Body.String(), "<title>Cleanyfin Hub</title>") {
			t.Errorf("GET %s unexpectedly served index.html", missing)
		}
	}

	expect(t, e.do(http.MethodPost, "/", ""), http.StatusMethodNotAllowed, "POST /")
}

func TestWebUIWorksInReadOnlyMirrorMode(t *testing.T) {
	e := newEnv(t, envConfig{
		opts: func(o *Options) { o.ReadOnly = true },
	})

	rr := e.do(http.MethodGet, "/", "")
	expect(t, rr, http.StatusOK, "GET / on read-only mirror")
	if got := rr.Header().Get("Content-Security-Policy"); got != webUICSP {
		t.Errorf("mirror GET / CSP = %q, want %q", got, webUICSP)
	}

	statsRR := e.do(http.MethodGet, "/api/v1/stats", "")
	expect(t, statsRR, http.StatusOK, "GET /api/v1/stats on read-only mirror")
	if allow := statsRR.Header().Get("Access-Control-Allow-Methods"); strings.Contains(allow, "POST") {
		t.Errorf("read-only mirror advertised POST in Access-Control-Allow-Methods: %q", allow)
	}

	postRR := e.do(http.MethodPost, "/api/v1/segments", `{}`)
	expect(t, postRR, http.StatusMethodNotAllowed, "POST /api/v1/segments on read-only mirror")
}
