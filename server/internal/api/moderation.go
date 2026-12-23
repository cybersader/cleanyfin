package api

import (
	"net/http"
	"regexp"
	"strconv"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

func (a *API) authorizeModerator(w http.ResponseWriter, r *http.Request, maxBody int64) (caller, bool) {
	c, ok := a.authorizeWrite(w, r, maxBody)
	if !ok {
		return caller{}, false
	}
	if c.trust != store.TrustModerator || a.opts.ReadOnly {
		writeErr(w, http.StatusForbidden, "this operation requires a moderator key on the upstream hub")
		return caller{}, false
	}
	return c, true
}

func (a *API) postReleaseStatus(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeModerator(w, r, maxModerateBody)
	if !ok {
		return
	}
	fp := r.PathValue("fingerprint")
	var req struct {
		statusRequest
		FromStatus string `json:"fromStatus"`
	}
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	switch {
	case !store.ValidFingerprint(fp):
		writeErr(w, http.StatusBadRequest, "invalid release fingerprint")
		return
	case req.Status != store.StatusApproved && req.Status != store.StatusHidden:
		writeErr(w, http.StatusBadRequest, "status must be approved or hidden")
		return
	case req.FromStatus != "" && !store.ValidStatus(req.FromStatus):
		writeErr(w, http.StatusBadRequest, "fromStatus must be pending, approved or hidden")
		return
	}
	if msg := checkReason(req.Reason); msg != "" {
		writeErr(w, http.StatusBadRequest, msg)
		return
	}
	n, err := a.st.SetReleaseStatus(r.Context(), fp, c.id, req.FromStatus, req.Status, req.Reason, a.opts.HideQuorum)
	if err != nil {
		a.writeStoreErr(w, "set release status", err)
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"fingerprint": fp, "status": req.Status, "updated": n})
}

var caseRefPattern = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9._:/-]{0,79}$`)

func (a *API) postTakedown(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeModerator(w, r, 16<<10)
	if !ok {
		return
	}
	var req struct {
		SegmentIDs  []string `json:"segmentIds"`
		Fingerprint string   `json:"fingerprint"`
		CaseRef     string   `json:"caseRef"`
		Reason      string   `json:"reason"`
	}
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid takedown request")
		return
	}
	req.Reason = strings.TrimSpace(req.Reason)
	if !caseRefPattern.MatchString(req.CaseRef) || req.Reason == "" || checkReason(req.Reason) != "" || strings.ContainsAny(req.Reason, "@\r\n") {
		writeErr(w, http.StatusBadRequest, "provide an opaque caseRef (up to 80 characters) and a short reason (up to 280 characters) without personal or contact information")
		return
	}
	if (req.Fingerprint != "" && (!store.ValidFingerprint(req.Fingerprint) || req.SegmentIDs != nil)) ||
		(req.Fingerprint == "" && (len(req.SegmentIDs) == 0 || len(req.SegmentIDs) > 200)) {
		writeErr(w, http.StatusBadRequest, "provide either one valid fingerprint or 1 to 200 segmentIds")
		return
	}
	seen := make(map[string]bool)
	for _, id := range req.SegmentIDs {
		if !store.ValidSegmentID(id) || seen[id] {
			writeErr(w, http.StatusBadRequest, "segmentIds must contain distinct, valid segment IDs")
			return
		}
		seen[id] = true
	}
	n, err := a.st.Takedown(r.Context(), req.Fingerprint, req.SegmentIDs, c.id, req.CaseRef, req.Reason)
	if err != nil {
		a.writeStoreErr(w, "takedown", err)
		return
	}
	writeJSON(w, http.StatusOK, map[string]int{"removed": n})
}

func (a *API) getModerationLog(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Cache-Control", "private, no-store")
	// The v1 signature covers the routed path (without query) and SHA-256
	// of an empty body. Reuse the nonce, trust and address protections.
	if _, ok := a.authorizeModerator(w, r, 0); !ok {
		return
	}
	q := r.URL.Query()
	limit, after := 100, int64(0)
	var err error
	if q.Has("limit") {
		limit, err = strconv.Atoi(q.Get("limit"))
		if err != nil || limit < 1 || limit > 1000 {
			writeErr(w, http.StatusBadRequest, "limit must be between 1 and 1000")
			return
		}
	}
	if q.Has("afterSeq") {
		after, err = strconv.ParseInt(q.Get("afterSeq"), 10, 64)
		if err != nil || after < 0 {
			writeErr(w, http.StatusBadRequest, "afterSeq must be a non-negative integer")
			return
		}
	}
	entries, err := a.st.ModerationPage(r.Context(), after, limit)
	if err != nil {
		a.writeStoreErr(w, "read moderation log", err)
		return
	}
	if len(entries) > 0 {
		after = entries[len(entries)-1].Seq
	}
	writeJSON(w, http.StatusOK, map[string]any{"entries": entries, "nextAfterSeq": after})
}
