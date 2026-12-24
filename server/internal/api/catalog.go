package api

import (
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"strconv"
	"strings"

	"github.com/cybersader/cleanyfin/server/internal/store"
)

func (a *API) postReleaseTitle(w http.ResponseWriter, r *http.Request) {
	c, ok := a.authorizeSubmission(w, r, maxSubmitBody)
	if !ok {
		return
	}
	var req struct {
		Fingerprint string `json:"fingerprint"`
		Scheme      string `json:"scheme"`
		ExternalID  string `json:"externalId"`
		DurationMs  int64  `json:"durationMs"`
		SubmitterID string `json:"submitterId"`
	}
	if err := decodeStrict(c.body, &req); err != nil {
		writeErr(w, http.StatusBadRequest, "invalid JSON body: "+err.Error())
		return
	}
	if msg := checkClaimedSubmitter(req.SubmitterID, c.id); msg != "" {
		writeErr(w, http.StatusBadRequest, msg)
		return
	}
	rt := store.ReleaseTitle{
		Fingerprint: req.Fingerprint, Scheme: req.Scheme, ExternalID: req.ExternalID,
		DurationMs: req.DurationMs, SubmitterID: c.id,
	}
	if err := store.ValidateReleaseTitle(rt); err != nil {
		writeErr(w, http.StatusBadRequest, strings.TrimPrefix(err.Error(), store.ErrInvalidReleaseTitle.Error()+": "))
		return
	}
	if !a.allowNewKeyRows(w, c, 1) {
		return
	}
	saved, created, err := a.st.SubmitReleaseTitle(r.Context(), rt, a.opts.SubmissionPolicy == "verified")
	if err != nil {
		a.writeStoreErr(w, "submit release title", err)
		return
	}
	if !created {
		w.Header().Set("X-Cleanyfin-Deduplicated", "true")
		writeJSON(w, http.StatusOK, saved)
		return
	}
	writeJSON(w, http.StatusCreated, saved)
}

func (a *API) postReleaseTitleStatus(w http.ResponseWriter, r *http.Request) {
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
		writeErr(w, http.StatusNotFound, "release title not found")
		return
	}
	rt, err := a.st.SetReleaseTitleStatus(r.Context(), id, c.id, req.Status, req.Reason)
	if errors.Is(err, store.ErrNotFound) {
		writeErr(w, http.StatusNotFound, "release title not found")
		return
	}
	if err != nil {
		a.writeStoreErr(w, "set release title status", err)
		return
	}
	writeJSON(w, http.StatusOK, rt)
}

func (a *API) getCatalog(w http.ResponseWriter, r *http.Request) {
	if r.URL.RawQuery != "" {
		writeErr(w, http.StatusBadRequest, "the catalog takes no query parameters")
		return
	}
	gen := a.st.CatalogGeneration()
	a.catalogMu.RLock()
	cached := a.catalogCache
	a.catalogMu.RUnlock()

	var (
		count int
		etag  string
		data  []byte
	)
	if cached.valid && cached.gen == gen {
		count, etag, data = cached.count, cached.etag, cached.raw
	} else {
		releases, err := a.st.Catalog(r.Context())
		if err != nil {
			a.writeStoreErr(w, "query catalog", err)
			return
		}
		// Hash the ordered releases alone. The response clock changes on each fetch.
		encoded, err := json.Marshal(releases)
		if err != nil {
			a.log.Error("encode catalog", "err", err)
			writeErr(w, http.StatusInternalServerError, "encode catalog failed")
			return
		}
		sum := sha256.Sum256(encoded)
		etag = fmt.Sprintf(`"%x"`, sum[:16])
		count = len(releases)
		data = encoded
		a.catalogMu.Lock()
		if a.st.CatalogGeneration() == gen {
			a.catalogCache = catalogCacheEntry{gen: gen, valid: true, count: count, etag: etag, raw: data}
		}
		a.catalogMu.Unlock()
	}
	w.Header().Set("ETag", etag)
	w.Header().Set("Cache-Control", "public, max-age=300")
	if matchesCatalogETag(r.Header.Values("If-None-Match"), etag) {
		w.WriteHeader(http.StatusNotModified)
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"generatedAtUnix": a.opts.Now().Unix(), "count": count, "releases": json.RawMessage(data),
	})
}

// If-None-Match uses weak comparison. A comma inside a quoted tag is data.
func matchesCatalogETag(values []string, etag string) bool {
	list := strings.TrimSpace(strings.Join(values, ","))
	if list == "*" {
		return true
	}
	for list != "" {
		list = strings.TrimLeft(list, " \t,")
		list = strings.TrimPrefix(list, "W/")
		if !strings.HasPrefix(list, `"`) {
			return false
		}
		end := strings.IndexByte(list[1:], '"')
		if end < 0 {
			return false
		}
		tag := list[:end+2]
		list = strings.TrimLeft(list[end+2:], " \t")
		if list != "" && list[0] != ',' {
			return false
		}
		if tag == etag {
			return true
		}
	}
	return false
}

func (a *API) dumpReleaseTitles(w http.ResponseWriter, r *http.Request) {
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
	titles, next, err := a.st.DumpReleaseTitlesPage(r.Context(), cursor, limit, published == "true")
	if err != nil {
		a.writeStoreErr(w, "dump release titles", err)
		return
	}
	page := map[string]any{
		"generatedAtUnix": a.opts.Now().Unix(), "count": len(titles), "limit": limit,
		"nextCursor": next, "releaseTitles": titles,
	}
	if published == "true" && cursor == "" && len(titles) == 0 {
		confirmed, err := a.st.EmptyReleaseTitlesConfirmed(r.Context())
		if err != nil {
			a.writeStoreErr(w, "check empty title dump", err)
			return
		}
		page["emptyConfirmed"] = confirmed
	}
	writeJSON(w, http.StatusOK, page)
}
