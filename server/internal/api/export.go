package api

import (
	"fmt"
	"net/http"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

// exportSegments serves approved (or opt-in pending) segments for one release
// fingerprint as standard MovieContentFilter (.mcf / WebVTT) or Kodi/mpv (.edl).
// Metadata-only (R01): timestamps and taxonomy labels only.
func (a *API) exportSegments(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	fp := q.Get("fp")
	if fp == "" {
		writeErr(w, http.StatusBadRequest, "missing required query param 'fp' (release fingerprint)")
		return
	}
	if !fingerprintRE.MatchString(fp) {
		writeErr(w, http.StatusBadRequest, "fp must be osh:<16 hex> or jf:<32 hex>")
		return
	}
	format := strings.ToLower(strings.TrimSpace(q.Get("format")))
	if format == "" {
		format = "mcf"
	}
	if format != "mcf" && format != "edl" {
		writeErr(w, http.StatusBadRequest, "format must be 'mcf' or 'edl'")
		return
	}
	pending, err := includePending(r)
	if err != nil {
		writeErr(w, http.StatusBadRequest, "includePending must be true or false")
		return
	}
	segs, err := a.st.SegmentsByFingerprint(r.Context(), fp, pending)
	if err != nil {
		a.log.Error("export segments", "err", err)
		writeErr(w, http.StatusInternalServerError, "export failed")
		return
	}

	safeName := strings.ReplaceAll(fp, ":", "_")
	w.Header().Set("Content-Disposition", fmt.Sprintf(`attachment; filename="%s.%s"`, safeName, format))
	if format == "edl" {
		w.Header().Set("Content-Type", "text/plain; charset=utf-8")
		w.WriteHeader(http.StatusOK)
		_, _ = w.Write([]byte(FormatEDL(segs)))
		return
	}
	w.Header().Set("Content-Type", "text/vtt; charset=utf-8")
	w.WriteHeader(http.StatusOK)
	_, _ = w.Write([]byte(FormatMCF(segs, fp)))
}

// FormatEDL renders segments in strict 3-column Kodi/MPlayer/mpv EDL format
// (start_sec\tend_sec\taction where 0=skip/cut, 1=mute, 2=scene marker).
func FormatEDL(segs []store.Segment) string {
	var sb strings.Builder
	for _, s := range segs {
		code := 0
		switch s.Action {
		case "mute":
			code = 1
		case "mark":
			code = 2
		}
		fmt.Fprintf(&sb, "%.3f\t%.3f\t%d\n", float64(s.StartMs)/1000.0, float64(s.EndMs)/1000.0, code)
	}
	return sb.String()
}

// FormatMCF renders segments in WebVTT-based MovieContentFilter (.mcf) format.
func FormatMCF(segs []store.Segment, label string) string {
	var sb strings.Builder
	sb.WriteString("WEBVTT\n\n")
	sb.WriteString("NOTE Cleanyfin metadata-only filter export (timestamps and taxonomy only)")
	if clean := strings.TrimSpace(strings.NewReplacer("\r", " ", "\n", " ").Replace(label)); clean != "" {
		sb.WriteString(": ")
		sb.WriteString(clean)
	}
	sb.WriteString("\n\n")
	for i, s := range segs {
		fmt.Fprintf(&sb, "%d\n%s --> %s\ncategory=%s severity=%d action=%s\n\n",
			i+1, formatVTTTime(s.StartMs), formatVTTTime(s.EndMs), s.Category, s.Severity, s.Action)
	}
	return sb.String()
}

func formatVTTTime(ms int64) string {
	if ms < 0 {
		ms = 0
	}
	totalSec := ms / 1000
	remMs := ms % 1000
	hours := totalSec / 3600
	minutes := (totalSec % 3600) / 60
	seconds := totalSec % 60
	return fmt.Sprintf("%02d:%02d:%02d.%03d", hours, minutes, seconds, remMs)
}
