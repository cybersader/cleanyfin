package api

import (
	"io/fs"
	"net/http"
	"strconv"

	"github.com/cybersader/cleanyfin/server/web"
)

const webUICSP = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'"

// registerWebUI mounts the embedded browser UI at / and its static assets
// under /ui/*. Exact ServeMux patterns are used so unknown paths return 404
// and API or health routes are never intercepted.
func registerWebUI(mux *http.ServeMux) {
	mux.HandleFunc("GET /{$}", serveEmbeddedAsset("index.html", "text/html; charset=utf-8"))
	mux.HandleFunc("GET /ui/app.js", serveEmbeddedAsset("app.js", "text/javascript; charset=utf-8"))
	mux.HandleFunc("GET /ui/style.css", serveEmbeddedAsset("style.css", "text/css; charset=utf-8"))
	mux.HandleFunc("GET /ui/icon.svg", serveEmbeddedAsset("icon.svg", "image/svg+xml"))
}

func serveEmbeddedAsset(name, contentType string) http.HandlerFunc {
	data, err := fs.ReadFile(web.Assets, name)
	if err != nil {
		panic("webui: missing embedded asset " + name + ": " + err.Error())
	}
	contentLen := strconv.Itoa(len(data))
	return func(w http.ResponseWriter, r *http.Request) {
		h := w.Header()
		h.Set("Content-Type", contentType)
		h.Set("Content-Length", contentLen)
		h.Set("Content-Security-Policy", webUICSP)
		h.Set("X-Content-Type-Options", "nosniff")
		h.Set("Referrer-Policy", "no-referrer")
		h.Set("Cache-Control", "no-cache")
		w.WriteHeader(http.StatusOK)
		if r.Method != http.MethodHead {
			_, _ = w.Write(data)
		}
	}
}
