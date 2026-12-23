package api

import (
	"encoding/json"
	"errors"
	"net/http"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

func (a *API) authorizeSubmission(w http.ResponseWriter, r *http.Request, maxBody int64) (caller, bool) {
	c, ok := a.authorizeWrite(w, r, maxBody)
	if ok && a.opts.SubmissionPolicy == "verified" && c.trust != store.TrustVerified && c.trust != store.TrustModerator {
		writeErr(w, http.StatusForbidden, "this hub accepts submissions only from verified contributors and moderators")
		return caller{}, false
	}
	return c, ok
}

func parseSegment(raw []byte, key string) (store.Segment, string) {
	var req submitRequest
	if err := decodeStrict(raw, &req); err != nil {
		return store.Segment{}, "invalid JSON body: " + err.Error()
	}
	if msg := validateSubmission(req, key); msg != "" {
		return store.Segment{}, msg
	}
	return store.Segment{
		Fingerprint: req.Fingerprint, DurationMs: req.DurationMs,
		StartMs: req.StartMs, EndMs: req.EndMs, Category: req.Category,
		Severity: req.Severity, Action: req.Action, SubmitterID: key,
	}, ""
}

func submissionError(err error) (int, string) {
	switch {
	case errors.Is(err, store.ErrStorageFull):
		return http.StatusInsufficientStorage, "hub storage limit reached; new submissions and votes are paused"
	case errors.Is(err, store.ErrSubmissionForbidden):
		return http.StatusForbidden, store.ErrSubmissionForbidden.Error()
	case errors.Is(err, store.ErrPendingQuota):
		return http.StatusTooManyRequests, store.ErrPendingQuota.Error()
	case errors.Is(err, store.ErrTakenDown):
		return http.StatusUnavailableForLegalReasons, store.ErrTakenDown.Error()
	}
	return 0, ""
}

func (a *API) postSegment(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeSubmission(w, r, maxSubmitBody)
	if !ok {
		return
	}
	seg, msg := parseSegment(c.body, c.id)
	if msg != "" {
		writeErr(w, http.StatusBadRequest, msg)
		return
	}
	saved, err := a.st.SubmitSegments(r.Context(), c.id, []store.Segment{seg}, a.opts.SubmissionPolicy == "verified")
	if err != nil {
		a.writeStoreErr(w, "insert segment", err)
		return
	}
	result := saved[0]
	if result.Err != nil {
		a.writeStoreErr(w, "insert segment", result.Err)
		return
	}
	if !result.Created {
		w.Header().Set("X-Cleanyfin-Deduplicated", "true")
		writeJSON(w, http.StatusOK, result.Segment)
		return
	}
	writeJSON(w, http.StatusCreated, result.Segment)
}

type batchResult struct {
	Index  int    `json:"index"`
	Status int    `json:"status"`
	ID     string `json:"id,omitempty"`
	Error  string `json:"error,omitempty"`
}

type batchResponse struct {
	Submitted  int           `json:"submitted"`
	Duplicates int           `json:"duplicates"`
	Rejected   int           `json:"rejected"`
	Results    []batchResult `json:"results"`
}

func (a *API) postBatch(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeSubmission(w, r, 256<<10)
	if !ok {
		return
	}
	var req struct {
		Segments []json.RawMessage `json:"segments"`
	}
	if err := decodeStrict(c.body, &req); err != nil || len(req.Segments) < 1 || len(req.Segments) > 200 {
		writeErr(w, http.StatusBadRequest, "expected a JSON object with only a segments array of 1 to 200 items")
		return
	}
	out := batchResponse{Results: make([]batchResult, len(req.Segments))}
	var valid []store.Segment
	var indices []int
	for i, raw := range req.Segments {
		item := &out.Results[i]
		item.Index = i
		seg, msg := parseSegment(raw, c.id)
		if msg != "" {
			item.Status, item.Error = http.StatusBadRequest, msg
			out.Rejected++
			continue
		}
		valid = append(valid, seg)
		indices = append(indices, i)
	}
	saved, err := a.st.SubmitSegments(r.Context(), c.id, valid, a.opts.SubmissionPolicy == "verified")
	if err != nil {
		a.writeStoreErr(w, "insert batch", err)
		return
	}
	for i, result := range saved {
		item := &out.Results[indices[i]]
		item.ID = result.Segment.ID
		switch {
		case result.Err != nil:
			item.Status, item.Error = submissionError(result.Err)
			out.Rejected++
		case result.Created:
			item.Status = http.StatusCreated
			out.Submitted++
		default:
			item.Status = http.StatusOK
			out.Duplicates++
		}
	}
	status := http.StatusOK
	if out.Submitted > 0 {
		status = http.StatusCreated
	} else if out.Rejected == len(out.Results) {
		// Preserve a common rejection code (in particular 429 or 451).
		status = out.Results[0].Status
		for _, item := range out.Results {
			if item.Status != status {
				status = http.StatusBadRequest
				break
			}
		}
	}
	writeJSON(w, status, out)
}
