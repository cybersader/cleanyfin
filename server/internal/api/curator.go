package api

import (
	"errors"
	"net/http"
	"strconv"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/signing"
	"github.com/cybersader/cleanyfin/server/internal/store"
)

type curatorProfileRequest struct {
	Handle      string `json:"handle"`
	DisplayName string `json:"displayName"`
	Description string `json:"description"`
}

type curatorEndorsementRequest struct {
	SegmentID string `json:"segmentId"`
	CuratorID string `json:"curatorId,omitempty"` // optional: moderators may remove another curator's endorsement
	Action    string `json:"action"`              // "endorse" (default) or "remove"
	Locked    bool   `json:"locked"`
}

// parseCuratorQuery resolves optional ?curators=<h1,h2>&curatorsOnly=true.
func (a *API) parseCuratorQuery(r *http.Request) ([]store.CuratorProfile, bool, int, string) {
	raw := strings.TrimSpace(r.URL.Query().Get("curators"))
	onlyRaw := r.URL.Query().Get("curatorsOnly")
	curatorsOnly := false
	if onlyRaw != "" {
		v, err := strconv.ParseBool(onlyRaw)
		if err != nil {
			return nil, false, http.StatusBadRequest, "curatorsOnly must be true or false"
		}
		curatorsOnly = v
	}
	if raw == "" {
		if curatorsOnly {
			return nil, false, http.StatusBadRequest, "curatorsOnly requires at least one curator in 'curators'"
		}
		return nil, false, 0, ""
	}
	parts := strings.Split(raw, ",")
	refs := make([]string, 0, len(parts))
	for _, p := range parts {
		p = strings.TrimSpace(p)
		if p == "" {
			continue
		}
		refs = append(refs, p)
	}
	if len(refs) == 0 || len(refs) > store.MaxSubscribedCurators {
		return nil, false, http.StatusBadRequest, "curators must list 1 to 10 handles or key ids"
	}
	curators, err := a.st.ResolveCurators(r.Context(), refs)
	if err != nil {
		if errors.Is(err, store.ErrNotFound) {
			return nil, false, http.StatusBadRequest, "unknown or inactive curator in 'curators'"
		}
		a.log.Error("resolve curators", "err", err)
		return nil, false, http.StatusInternalServerError, "query failed"
	}
	return curators, curatorsOnly, 0, ""
}

func (a *API) listCurators(w http.ResponseWriter, r *http.Request) {
	curators, err := a.st.ListCurators(r.Context())
	if err != nil {
		a.log.Error("list curators", "err", err)
		writeErr(w, http.StatusInternalServerError, "query failed")
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"curators": curators})
}

func (a *API) getCurator(w http.ResponseWriter, r *http.Request) {
	ref := strings.TrimSpace(r.PathValue("ref"))
	if ref == "" || len(ref) > 64 {
		writeErr(w, http.StatusBadRequest, "invalid curator handle or key id")
		return
	}
	p, err := a.st.GetCurator(r.Context(), ref)
	if err != nil {
		if errors.Is(err, store.ErrNotFound) {
			writeErr(w, http.StatusNotFound, "curator not found")
			return
		}
		a.log.Error("get curator", "err", err)
		writeErr(w, http.StatusInternalServerError, "query failed")
		return
	}
	writeJSON(w, http.StatusOK, p)
}

func (a *API) postCuratorProfile(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeWrite(w, r, maxModerateBody)
	if !ok {
		return
	}
	if c.trust != store.TrustVerified && c.trust != store.TrustModerator {
		writeErr(w, http.StatusForbidden, "only verified contributors or moderators can register a curator profile")
		return
	}
	var req curatorProfileRequest
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	saved, err := a.st.UpsertCuratorProfile(r.Context(), store.CuratorProfile{
		CuratorID:   c.id,
		Handle:      strings.TrimSpace(req.Handle),
		DisplayName: req.DisplayName,
		Description: req.Description,
	})
	if err != nil {
		switch {
		case errors.Is(err, store.ErrInvalidCurator):
			writeErr(w, http.StatusBadRequest, strings.TrimPrefix(err.Error(), store.ErrInvalidCurator.Error()+": "))
		case errors.Is(err, store.ErrCuratorHandleTaken):
			writeErr(w, http.StatusConflict, "curator handle is already taken")
		case errors.Is(err, store.ErrCuratorHandleImmutable):
			writeErr(w, http.StatusConflict, "curator handle is immutable once registered")
		default:
			a.writeStoreErr(w, "upsert curator profile", err)
		}
		return
	}
	saved.Trust = c.trust
	writeJSON(w, http.StatusOK, saved)
}

func (a *API) postCuratorEndorsement(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeWrite(w, r, maxVoteBody)
	if !ok {
		return
	}
	var req curatorEndorsementRequest
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	action := strings.ToLower(strings.TrimSpace(req.Action))
	if action == "" {
		action = "endorse"
	}
	if action != "endorse" && action != "remove" {
		writeErr(w, http.StatusBadRequest, "action must be endorse or remove")
		return
	}
	targetCuratorID := strings.TrimSpace(req.CuratorID)
	if targetCuratorID == "" {
		targetCuratorID = c.id
	} else if !signing.ValidKeyID(targetCuratorID) {
		writeErr(w, http.StatusBadRequest, "curatorId must be ed25519:<32 lowercase hex>")
		return
	}
	endorse := action == "endorse"
	if endorse {
		if targetCuratorID != c.id {
			writeErr(w, http.StatusForbidden, "cannot endorse segments on behalf of another curator")
			return
		}
		if c.trust != store.TrustVerified && c.trust != store.TrustModerator {
			writeErr(w, http.StatusForbidden, "only verified contributors or moderators can endorse segments as a curator")
			return
		}
	} else {
		// Any non-banned registered key (including a demoted 'new' curator) may
		// remove its own endorsements; moderators may also remove another curator's.
		if targetCuratorID != c.id && c.trust != store.TrustModerator {
			writeErr(w, http.StatusForbidden, "only moderators can remove another curator's endorsement")
			return
		}
	}
	if !store.ValidSegmentID(req.SegmentID) {
		writeErr(w, http.StatusNotFound, "segment not found")
		return
	}
	saved, changed, err := a.st.SetCuratorEndorsement(r.Context(), c.id, targetCuratorID, req.SegmentID, endorse, req.Locked)
	if err != nil {
		switch {
		case errors.Is(err, store.ErrCuratorNotRegistered):
			writeErr(w, http.StatusConflict, "register a curator profile via POST /api/v1/curators/profile before endorsing segments")
		case errors.Is(err, store.ErrSegmentNotApproved):
			writeErr(w, http.StatusConflict, "only approved segments can be endorsed by a curator")
		default:
			a.writeStoreErr(w, "set curator endorsement", err)
		}
		return
	}
	if !endorse {
		writeJSON(w, http.StatusOK, map[string]any{"curatorId": targetCuratorID, "segmentId": req.SegmentID, "removed": changed})
		return
	}
	code := http.StatusOK
	if changed {
		code = http.StatusCreated
	}
	writeJSON(w, code, saved)
}

func (a *API) dumpCurators(w http.ResponseWriter, r *http.Request) {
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
	profiles, next, err := a.st.DumpCuratorsPage(r.Context(), cursor, limit)
	if err != nil {
		a.log.Error("dump curators", "err", err)
		writeErr(w, http.StatusInternalServerError, "dump failed")
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"generatedAtUnix": a.opts.Now().Unix(),
		"count":           len(profiles),
		"limit":           limit,
		"nextCursor":      next,
		"curators":        profiles,
	})
}

func (a *API) dumpCuratorEndorsements(w http.ResponseWriter, r *http.Request) {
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
	endorsements, next, err := a.st.DumpCuratorEndorsementsPage(r.Context(), cursor, limit)
	if err != nil {
		if errors.Is(err, store.ErrInvalidCursor) {
			writeErr(w, http.StatusBadRequest, "cursor must be a nextCursor value from a previous page")
			return
		}
		a.log.Error("dump curator endorsements", "err", err)
		writeErr(w, http.StatusInternalServerError, "dump failed")
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"generatedAtUnix": a.opts.Now().Unix(),
		"count":           len(endorsements),
		"limit":           limit,
		"nextCursor":      next,
		"endorsements":    endorsements,
	})
}
