package api

import (
	"errors"
	"net/http"
	"strconv"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

type submitCalibrationRequest struct {
	SourceFingerprint string `json:"sourceFingerprint"`
	TargetFingerprint string `json:"targetFingerprint"`
	OffsetMs          int64  `json:"offsetMs"`
	SourceDurationMs  int64  `json:"sourceDurationMs"`
	TargetDurationMs  int64  `json:"targetDurationMs"`
	AnchorCount       int    `json:"anchorCount"`
	SubmitterID       string `json:"submitterId"`
}

func (a *API) getCalibrations(w http.ResponseWriter, r *http.Request) {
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
	cals, err := a.st.CalibrationsBySource(r.Context(), fp, pending)
	if err != nil {
		a.log.Error("query calibrations", "err", err)
		writeErr(w, http.StatusInternalServerError, "query failed")
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"fingerprint": fp, "calibrations": cals})
}

func (a *API) getCalibrationsByHash(w http.ResponseWriter, r *http.Request) {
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
	cals, err := a.st.CalibrationsByHashPrefix(r.Context(), prefix, pending)
	if err != nil {
		a.log.Error("hash-prefix calibrations", "err", err)
		writeErr(w, http.StatusInternalServerError, "query failed")
		return
	}
	byFingerprint := make(map[string][]store.Calibration)
	for _, c := range cals {
		byFingerprint[c.SourceFingerprint] = append(byFingerprint[c.SourceFingerprint], c)
	}
	writeJSON(w, http.StatusOK, map[string]any{"prefix": prefix, "byFingerprint": byFingerprint})
}

func (a *API) dumpCalibrations(w http.ResponseWriter, r *http.Request) {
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
	cals, next, err := a.st.DumpCalibrationsPage(r.Context(), cursor, limit)
	if err != nil {
		a.log.Error("dump calibrations", "err", err)
		writeErr(w, http.StatusInternalServerError, "dump failed")
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"generatedAtUnix": a.opts.Now().Unix(),
		"count":           len(cals),
		"limit":           limit,
		"nextCursor":      next,
		"calibrations":    cals,
	})
}

func (a *API) postCalibration(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeSubmission(w, r, maxSubmitBody)
	if !ok {
		return
	}
	var req submitCalibrationRequest
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	if msg := checkClaimedSubmitter(req.SubmitterID, c.id); msg != "" {
		writeErr(w, http.StatusBadRequest, msg)
		return
	}
	cal := store.Calibration{
		SourceFingerprint: req.SourceFingerprint,
		TargetFingerprint: req.TargetFingerprint,
		OffsetMs:          req.OffsetMs,
		SourceDurationMs:  req.SourceDurationMs,
		TargetDurationMs:  req.TargetDurationMs,
		AnchorCount:       req.AnchorCount,
		SubmitterID:       c.id,
	}
	if err := store.ValidateCalibration(cal); err != nil {
		writeErr(w, http.StatusBadRequest, strings.TrimPrefix(err.Error(), store.ErrInvalidCalibration.Error()+": "))
		return
	}
	saved, created, err := a.st.SubmitCalibration(r.Context(), cal, a.opts.SubmissionPolicy == "verified")
	if err != nil {
		if errors.Is(err, store.ErrInvalidCalibration) {
			writeErr(w, http.StatusBadRequest, strings.TrimPrefix(err.Error(), store.ErrInvalidCalibration.Error()+": "))
			return
		}
		a.writeStoreErr(w, "insert calibration", err)
		return
	}
	if !created {
		w.Header().Set("X-Cleanyfin-Deduplicated", "true")
		writeJSON(w, http.StatusOK, saved)
		return
	}
	writeJSON(w, http.StatusCreated, saved)
}

func (a *API) postCalibrationStatus(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("id")
	c, ok := a.authorizeWrite(w, r, maxModerateBody)
	if !ok {
		return
	}
	if c.trust != store.TrustModerator {
		writeErr(w, http.StatusForbidden, "only moderator keys can change calibration status")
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
	if !store.ValidSegmentID(id) {
		writeErr(w, http.StatusNotFound, "calibration not found")
		return
	}
	cal, err := a.st.SetCalibrationStatus(r.Context(), id, c.id, req.Status, req.Reason)
	if err != nil {
		if errors.Is(err, store.ErrNotFound) {
			writeErr(w, http.StatusNotFound, "calibration not found")
			return
		}
		a.writeStoreErr(w, "set calibration status", err)
		return
	}
	a.log.Info("moderation", "calibration", id, "status", cal.Status, "moderator", c.id)
	writeJSON(w, http.StatusOK, cal)
}
