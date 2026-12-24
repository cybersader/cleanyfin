package api

import (
	"errors"
	"net/http"
	"strconv"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

func (a *API) getCalibrationsV2(w http.ResponseWriter, r *http.Request) {
	fp := r.URL.Query().Get("fp")
	if fp == "" {
		writeErr(w, http.StatusBadRequest, "missing required query param 'fp' (source release fingerprint)")
		return
	}
	if !store.ValidFingerprint(fp) {
		writeErr(w, http.StatusBadRequest, "fp must be osh:<16 hex> or jf:<32 hex>")
		return
	}
	pending, err := includePending(r)
	if err != nil {
		writeErr(w, http.StatusBadRequest, "includePending must be true or false")
		return
	}
	cals, err := a.st.CalibrationsV2BySource(r.Context(), fp, pending)
	if err != nil {
		a.log.Error("query calibrations", "err", err)
		writeErr(w, http.StatusInternalServerError, "query failed")
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"fingerprint": fp, "calibrations": cals})
}

func (a *API) getCalibrationsV2ByHash(w http.ResponseWriter, r *http.Request) {
	prefix := strings.ToLower(strings.TrimSpace(r.PathValue("prefix")))
	if !isHexPrefix(prefix) {
		writeErr(w, http.StatusBadRequest, "prefix must be 4-16 lowercase hex chars")
		return
	}
	pending, err := includePending(r)
	if err != nil {
		writeErr(w, http.StatusBadRequest, "includePending must be true or false")
		return
	}
	cals, err := a.st.CalibrationsV2ByHashPrefix(r.Context(), prefix, pending)
	if err != nil {
		a.log.Error("hash-prefix calibrations", "err", err)
		writeErr(w, http.StatusInternalServerError, "query failed")
		return
	}
	byFingerprint := make(map[string][]store.CalibrationV2)
	for _, c := range cals {
		byFingerprint[c.SourceFingerprint] = append(byFingerprint[c.SourceFingerprint], c)
	}
	writeJSON(w, http.StatusOK, map[string]any{"prefix": prefix, "byFingerprint": byFingerprint})
}

func (a *API) dumpCalibrationsV2(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	cursor := q.Get("cursor")
	if len(cursor) > maxCursorLen {
		writeErr(w, http.StatusBadRequest, "cursor must be a nextCursor value from a previous page")
		return
	}
	limit := store.MaxDumpPageSize
	if v := q.Get("limit"); v != "" {
		n, err := strconv.Atoi(v)
		if err != nil || n < 1 {
			writeErr(w, http.StatusBadRequest, "limit must be a positive integer")
			return
		}
		limit = min(n, store.MaxDumpPageSize)
	}
	published := q.Get("publishedOnly")
	if q.Has("publishedOnly") && (len(q["publishedOnly"]) != 1 || (published != "true" && published != "false")) {
		writeErr(w, http.StatusBadRequest, "publishedOnly must be true or false")
		return
	}
	cals, next, err := a.st.DumpCalibrationsV2Page(r.Context(), cursor, limit, published == "true")
	if err != nil {
		a.writeStoreErr(w, "dump v2 calibrations", err)
		return
	}
	page := map[string]any{
		"generatedAtUnix": a.opts.Now().Unix(), "count": len(cals), "limit": limit,
		"nextCursor": next, "calibrations": cals,
	}
	if published == "true" && cursor == "" && len(cals) == 0 {
		confirmed, err := a.st.EmptyCalibrationsV2Confirmed(r.Context())
		if err != nil {
			a.writeStoreErr(w, "check empty v2 calibration dump", err)
			return
		}
		if confirmed {
			page["emptyConfirmed"] = true
		}
	}
	writeJSON(w, http.StatusOK, page)
}

func (a *API) postCalibrationV2(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeSubmission(w, r, maxSubmitBody)
	if !ok {
		return
	}
	var req struct {
		SourceFingerprint string                      `json:"sourceFingerprint"`
		TargetFingerprint string                      `json:"targetFingerprint"`
		SourceDurationMs  int64                       `json:"sourceDurationMs"`
		TargetDurationMs  int64                       `json:"targetDurationMs"`
		Method            string                      `json:"method"`
		Intervals         []store.CalibrationInterval `json:"intervals"`
		SubmitterID       string                      `json:"submitterId"`
	}
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	if msg := checkClaimedSubmitter(req.SubmitterID, c.id); msg != "" {
		writeErr(w, http.StatusBadRequest, msg)
		return
	}
	cal := store.CalibrationV2{
		SourceFingerprint: req.SourceFingerprint, TargetFingerprint: req.TargetFingerprint,
		SourceDurationMs: req.SourceDurationMs, TargetDurationMs: req.TargetDurationMs,
		Method: req.Method, Intervals: req.Intervals, SubmitterID: c.id,
	}
	if err := store.ValidateCalibrationV2(cal); err != nil {
		writeErr(w, http.StatusBadRequest, strings.TrimPrefix(err.Error(), store.ErrInvalidCalibration.Error()+": "))
		return
	}
	if !a.allowNewKeyRows(w, c, 1) {
		return
	}
	saved, created, err := a.st.SubmitCalibrationV2(r.Context(), cal, a.opts.SubmissionPolicy == "verified")
	if err != nil {
		a.writeStoreErr(w, "submit v2 calibration", err)
		return
	}
	if !created {
		w.Header().Set("X-Cleanyfin-Deduplicated", "true")
		writeJSON(w, http.StatusOK, saved)
		return
	}
	writeJSON(w, http.StatusCreated, saved)
}

func (a *API) postCalibrationV2Status(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeModerator(w, r, maxModerateBody)
	if !ok {
		return
	}
	var req statusRequest
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	if !store.ValidStatus(req.Status) {
		writeErr(w, http.StatusBadRequest, "status must be pending, approved or hidden")
		return
	}
	if msg := checkReason(req.Reason); msg != "" {
		writeErr(w, http.StatusBadRequest, msg)
		return
	}
	id := r.PathValue("id")
	if !store.ValidSegmentID(id) {
		writeErr(w, http.StatusNotFound, "v2 calibration not found")
		return
	}
	cal, err := a.st.SetCalibrationV2Status(r.Context(), id, c.id, req.Status, req.Reason)
	if errors.Is(err, store.ErrNotFound) {
		writeErr(w, http.StatusNotFound, "v2 calibration not found")
		return
	}
	if err != nil {
		a.writeStoreErr(w, "set v2 calibration status", err)
		return
	}
	writeJSON(w, http.StatusOK, cal)
}
