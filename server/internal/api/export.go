package api

import (
	"fmt"
	"net/http"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

// exportSegments serves approved (or opt-in pending) segments for one release
// fingerprint as upstream MovieContentFilter (.mcf, WEBVTT MovieContentFilter 1.1.0)
// or Kodi/MPlayer 3-column (.edl). Metadata-only (R01): timestamps and taxonomy only.
func (a *API) exportSegments(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	fp := q.Get("fp")
	if fp == "" {
		writeErr(w, http.StatusBadRequest, "missing required query param 'fp' (release fingerprint)")
		return
	}
	if !store.ValidFingerprint(fp) {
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
	curators, curatorsOnly, curStatus, curErr := a.parseCuratorQuery(r)
	if curStatus != 0 {
		writeErr(w, curStatus, curErr)
		return
	}
	segs, err := a.st.SegmentsByFingerprint(r.Context(), fp, pending)
	if err != nil {
		a.log.Error("export segments", "err", err)
		writeErr(w, http.StatusInternalServerError, "export failed")
		return
	}
	if len(curators) > 0 {
		segs, err = a.st.AnnotateSegmentsWithCurators(r.Context(), segs, curators, curatorsOnly)
		if err != nil {
			a.log.Error("annotate exported segments with curators", "err", err)
			writeErr(w, http.StatusInternalServerError, "export failed")
			return
		}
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
	_, _ = w.Write([]byte(FormatMCF(segs)))
}

// FormatEDL renders segments in strict 3-column Kodi/MPlayer EDL format
// (start_sec\tend_sec\taction where 0=cut/skip, 1=mute, 2=scene marker).
// Note: mpv uses its own "# mpv EDL v0" format, not Kodi 3-column EDL.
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

// FormatMCF renders segments in upstream MovieContentFilter 1.1.0 container
// format (WEBVTT MovieContentFilter 1.1.0 + NOTE START/END header + cues in
// category=severity=channel form). Informational "mark" entries are omitted
// from actionable filter cues because upstream MCF has no non-filtering action.
func FormatMCF(segs []store.Segment) string {
	var maxEnd int64
	for _, s := range segs {
		if s.DurationMs > maxEnd {
			maxEnd = s.DurationMs
		}
		if s.EndMs > maxEnd {
			maxEnd = s.EndMs
		}
	}

	var sb strings.Builder
	sb.WriteString("WEBVTT MovieContentFilter 1.1.0\n\n")
	fmt.Fprintf(&sb, "NOTE\nSTART %s\nEND %s\n\n", formatVTTTime(0), formatVTTTime(maxEnd))

	for _, s := range segs {
		if s.Action == "mark" {
			continue
		}
		cat := mcfCategory(s.Category)
		sev := mcfSeverity(s.Severity)
		ch := "both"
		if s.Action == "mute" {
			ch = "audio"
		}
		fmt.Fprintf(&sb, "%s --> %s\n%s=%s=%s\n\n",
			formatVTTTime(s.StartMs), formatVTTTime(s.EndMs), cat, sev, ch)
	}
	return sb.String()
}

func mcfCategory(cat string) string {
	switch cat {
	case "profanity":
		return "language"
	case "sexual_dialogue", "sex_scene":
		return "sex"
	case "nudity":
		return "nudity"
	case "violence":
		return "violence"
	case "gore":
		return "gore"
	case "disturbing":
		return "horror"
	case "substance_use":
		return "drugs"
	case "crude":
		return "crude"
	default:
		return "other"
	}
}

func mcfSeverity(sev int) string {
	switch {
	case sev <= 1:
		return "low"
	case sev == 2:
		return "medium"
	default:
		return "high"
	}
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
