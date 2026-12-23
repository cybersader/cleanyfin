(function () {
  "use strict";

  const SIGNING_SCHEME = "cleanyfin-request-v1";
  const HEADER_KEY = "X-Cleanyfin-Key";
  const HEADER_TIMESTAMP = "X-Cleanyfin-Timestamp";
  const HEADER_NONCE = "X-Cleanyfin-Nonce";
  const HEADER_SIGNATURE = "X-Cleanyfin-Signature";

  // RFC 8410 PKCS#8 DER prefix for a 32-byte Ed25519 private key seed.
  const ED25519_PKCS8_PREFIX = new Uint8Array([
    0x30, 0x2e, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06,
    0x03, 0x2b, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20
  ]);

  const FINGERPRINT_RE = /^(osh:[0-9a-f]{16}|jf:[0-9a-f]{32})$/;
  const SEGMENT_ID_RE = /^[0-9a-f]{32}$/;
  const KEY_ID_RE = /^ed25519:[0-9a-f]{32}$/;
  const CURATOR_HANDLE_RE = /^[a-z0-9][a-z0-9_-]{1,31}$/;

  const SEVERITY_LABELS = ["0 (mild)", "1 (low)", "2 (moderate)", "3 (severe)"];

  const state = {
    readOnly: false,
    mirror: null,
    cryptoSupported: false,
    cryptoError: "",
    activeKey: null, // { privateKey, pubBase64, keyId, generatedPem }
    curators: [],
    curatorsLoaded: false,
    dumpRows: [],
    dumpNextCursor: "",
    dumpLoaded: false
  };

  function $(id) {
    return document.getElementById(id);
  }

  function setStatus(id, message, tone) {
    const el = $(id);
    if (!el) return;
    el.textContent = message || "";
    el.classList.remove("is-ok", "is-error", "is-warn");
    if (tone === "ok") el.classList.add("is-ok");
    if (tone === "error") el.classList.add("is-error");
    if (tone === "warn") el.classList.add("is-warn");
  }

  function toHex(bytes) {
    let out = "";
    for (let i = 0; i < bytes.length; i++) {
      out += bytes[i].toString(16).padStart(2, "0");
    }
    return out;
  }

  function toBase64(bytes) {
    let bin = "";
    for (let i = 0; i < bytes.length; i++) {
      bin += String.fromCharCode(bytes[i]);
    }
    return btoa(bin);
  }

  function toBase64Url(bytes) {
    return toBase64(bytes).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
  }

  function fromBase64(input) {
    const cleaned = input.replace(/\s+/g, "").replace(/-/g, "+").replace(/_/g, "/");
    if (!cleaned || /[^A-Za-z0-9+/=]/.test(cleaned)) {
      throw new Error("Input contains invalid base64 characters.");
    }
    const padLen = (4 - (cleaned.length % 4)) % 4;
    const padded = cleaned + "=".repeat(padLen);
    const bin = atob(padded);
    const out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) {
      out[i] = bin.charCodeAt(i);
    }
    return out;
  }

  function formatPkcs8Pem(derBytes) {
    const b64 = toBase64(derBytes);
    const lines = [];
    for (let i = 0; i < b64.length; i += 64) {
      lines.push(b64.slice(i, i + 64));
    }
    return "-----BEGIN PRIVATE KEY-----\n" + lines.join("\n") + "\n-----END PRIVATE KEY-----\n";
  }

  function wrapRawSeedAsPkcs8(seed32) {
    const out = new Uint8Array(ED25519_PKCS8_PREFIX.length + 32);
    out.set(ED25519_PKCS8_PREFIX, 0);
    out.set(seed32, ED25519_PKCS8_PREFIX.length);
    return out;
  }

  function formatMs(ms) {
    const safe = Math.max(0, Number(ms) || 0);
    const totalSec = Math.floor(safe / 1000);
    const remMs = safe % 1000;
    const h = Math.floor(totalSec / 3600);
    const m = Math.floor((totalSec % 3600) / 60);
    const s = totalSec % 60;
    return (
      String(h).padStart(2, "0") + ":" +
      String(m).padStart(2, "0") + ":" +
      String(s).padStart(2, "0") + "." +
      String(remMs).padStart(3, "0")
    );
  }

  function formatRelativeAge(unixSeconds) {
    const ts = Number(unixSeconds);
    if (!Number.isFinite(ts) || ts <= 0) return "unknown time";
    const diff = Math.max(0, Math.floor(Date.now() / 1000) - ts);
    if (diff < 60) return "just now";
    if (diff < 3600) {
      const mins = Math.floor(diff / 60);
      return mins + (mins === 1 ? " minute ago" : " minutes ago");
    }
    if (diff < 86400) {
      const hrs = Math.floor(diff / 3600);
      return hrs + (hrs === 1 ? " hour ago" : " hours ago");
    }
    const days = Math.floor(diff / 86400);
    return days + (days === 1 ? " day ago" : " days ago");
  }

  function formatUtcTime(unixSeconds) {
    const ts = Number(unixSeconds);
    if (!Number.isFinite(ts) || ts <= 0) return "unknown";
    return new Date(ts * 1000).toISOString().replace("T", " ").replace(/\.\d+Z$/, " UTC");
  }

  function shortId(id) {
    if (!id) return "";
    if (id.length <= 18) return id;
    return id.slice(0, 10) + "..." + id.slice(-6);
  }

  function clearChildren(el) {
    while (el.firstChild) {
      el.removeChild(el.firstChild);
    }
  }

  async function copyText(text) {
    if (navigator.clipboard && typeof navigator.clipboard.writeText === "function") {
      await navigator.clipboard.writeText(text);
      return;
    }
    const ta = document.createElement("textarea");
    ta.value = text;
    ta.setAttribute("readonly", "");
    ta.className = "sr-only";
    document.body.appendChild(ta);
    ta.select();
    const ok = document.execCommand("copy");
    document.body.removeChild(ta);
    if (!ok) {
      throw new Error("Clipboard copy was blocked by the browser.");
    }
  }

  function flashButtonLabel(button, copiedText) {
    const original = button.dataset.origLabel || button.textContent;
    button.dataset.origLabel = original;
    button.textContent = copiedText;
    window.setTimeout(function () {
      button.textContent = original;
    }, 1600);
  }

  function downloadBlob(blob, filename) {
    const url = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.href = url;
    link.download = filename;
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
    window.setTimeout(function () {
      URL.revokeObjectURL(url);
    }, 1000);
  }

  async function parseResponseBody(resp) {
    const text = await resp.text();
    if (!text) return null;
    try {
      return JSON.parse(text);
    } catch (_err) {
      return { raw: text };
    }
  }

  function formatApiError(resp, data) {
    if (data && typeof data === "object") {
      if (data.error && typeof data.quorum === "number") {
        return (
          data.error +
          " (" + data.verifiedDownvotes + " of " + data.quorum +
          " verified downvotes, " + data.verifiedUpvotes + " verified upvotes)."
        );
      }
      if (data.error) {
        return "HTTP " + resp.status + ": " + data.error;
      }
    }
    return "HTTP " + resp.status + " " + resp.statusText;
  }

  // --- Tabs ------------------------------------------------------------------

  function switchTab(tabName) {
    const tabs = document.querySelectorAll("[role='tab']");
    const panels = document.querySelectorAll("[role='tabpanel']");
    tabs.forEach(function (tab) {
      const active = tab.dataset.tab === tabName;
      tab.classList.toggle("is-active", active);
      tab.setAttribute("aria-selected", active ? "true" : "false");
    });
    panels.forEach(function (panel) {
      panel.hidden = panel.id !== "panel-" + tabName;
    });
    if (tabName === "curators" && !state.curatorsLoaded) {
      loadCurators();
    }
  }

  function wireTabs() {
    const tabs = document.querySelectorAll("[role='tab']");
    tabs.forEach(function (tab) {
      tab.addEventListener("click", function () {
        switchTab(tab.dataset.tab);
      });
    });
  }

  // --- Stats & Mirror Detection ---------------------------------------------

  function applyMirrorAndCryptoState() {
    const modeBadge = $("hub-mode-badge");
    const freshness = $("hub-freshness");
    const overviewMirror = $("overview-mirror-banner");
    const overviewMirrorDetail = $("overview-mirror-detail");
    const consoleMirror = $("console-mirror-banner");
    const consoleMirrorDetail = $("console-mirror-detail");
    const cryptoBanner = $("console-crypto-banner");
    const cryptoDetail = $("console-crypto-detail");
    const keySection = $("console-key-section");

    modeBadge.classList.remove("badge-neutral", "badge-ok", "badge-accent", "badge-danger");

    if (state.readOnly) {
      modeBadge.textContent = "Read-only mirror";
      modeBadge.classList.add("badge-accent");

      let mirrorMsg = "This hub serves a read-only mirror. Submit new segments, votes, curator updates, and moderation actions to the upstream hub instead.";
      if (state.mirror) {
        const syncedCount = Number(state.mirror.segmentCount) || 0;
        const age = formatRelativeAge(state.mirror.syncedAtUnix);
        const utc = formatUtcTime(state.mirror.syncedAtUnix);
        freshness.textContent = "Synced " + age;
        freshness.hidden = false;
        mirrorMsg =
          "Synced " + age + " (" + utc + ") with " + syncedCount.toLocaleString() +
          " segments from upstream " + (state.mirror.sourceUrl || "source") +
          ". Writes are disabled on this mirror and should be sent to the upstream hub.";
      } else {
        freshness.hidden = true;
      }

      overviewMirrorDetail.textContent = mirrorMsg;
      overviewMirror.hidden = false;
      consoleMirrorDetail.textContent = mirrorMsg;
      consoleMirror.hidden = false;
    } else {
      modeBadge.textContent = "Read-write hub";
      modeBadge.classList.add("badge-ok");
      freshness.hidden = true;
      overviewMirror.hidden = true;
      consoleMirror.hidden = true;
    }

    const showCryptoWarning = !state.readOnly && !state.cryptoSupported;
    cryptoBanner.hidden = !showCryptoWarning;
    if (showCryptoWarning && state.cryptoError) {
      cryptoDetail.textContent =
        state.cryptoError +
        " Use the hubctl command-line tool (hubctl keygen, hubctl pubkey, and hubctl send) to sign requests locally.";
    }

    keySection.hidden = state.readOnly;

    const writeOnlyNodes = document.querySelectorAll("[data-write-only='true']");
    writeOnlyNodes.forEach(function (node) {
      node.hidden = state.readOnly;
      const controls = node.querySelectorAll("input, select, textarea, button");
      controls.forEach(function (ctrl) {
        ctrl.disabled = state.readOnly || !state.cryptoSupported || !state.activeKey;
      });
    });

    const loadKeyBtn = $("btn-load-key");
    const genKeyBtn = $("btn-generate-key");
    const keyInput = $("key-input");
    if (loadKeyBtn) loadKeyBtn.disabled = state.readOnly || !state.cryptoSupported;
    if (genKeyBtn) genKeyBtn.disabled = state.readOnly || !state.cryptoSupported;
    if (keyInput) keyInput.disabled = state.readOnly || !state.cryptoSupported;

    const endorseAction = $("endorse-action");
    const endorseLocked = $("endorse-locked");
    if (endorseAction && endorseLocked && endorseAction.value === "remove") {
      endorseLocked.disabled = true;
    }

    if (state.dumpLoaded) {
      renderDumpTable();
    }
  }

  async function loadStats() {
    setStatus("stats-status", "Loading hub statistics...", "");
    try {
      const resp = await fetch("/api/v1/stats", { headers: { Accept: "application/json" } });
      const data = await parseResponseBody(resp);
      if (!resp.ok || !data) {
        throw new Error(formatApiError(resp, data));
      }

      const allowMethods = resp.headers.get("Access-Control-Allow-Methods") || "";
      const postAllowed = !allowMethods || allowMethods
        .split(",")
        .map(function (m) { return m.trim().toUpperCase(); })
        .includes("POST");

      state.mirror = data.mirror || null;
      state.readOnly = Boolean(data.mirror) || !postAllowed;

      $("stat-approved").textContent = (Number(data.approved) || 0).toLocaleString();
      $("stat-pending").textContent = (Number(data.pending) || 0).toLocaleString();
      $("stat-hidden").textContent = (Number(data.hidden) || 0).toLocaleString();
      $("stat-total").textContent = (Number(data.segments) || 0).toLocaleString();

      applyMirrorAndCryptoState();
      setStatus("stats-status", "Updated just now.", "ok");
    } catch (err) {
      const badge = $("hub-mode-badge");
      badge.textContent = "Unavailable";
      badge.classList.remove("badge-neutral", "badge-ok", "badge-accent");
      badge.classList.add("badge-danger");
      setStatus("stats-status", "Could not load hub stats: " + err.message, "error");
    }
  }

  // --- Fingerprint Lookup & Export -------------------------------------------

  function buildLookupParams(forExportFormat) {
    const fp = $("lookup-fp").value.trim();
    const curators = $("lookup-curators").value.trim();
    const includePending = $("lookup-include-pending").checked;
    const applyCalibration = $("lookup-apply-calibration").checked;
    const curatorsOnly = $("lookup-curators-only").checked;

    const params = new URLSearchParams();
    params.set("fp", fp);
    if (forExportFormat) {
      params.set("format", forExportFormat);
    } else if (applyCalibration) {
      params.set("applyCalibration", "true");
    }
    if (includePending) {
      params.set("includePending", "true");
    }
    if (curators) {
      params.set("curators", curators);
      if (curatorsOnly) {
        params.set("curatorsOnly", "true");
      }
    } else if (curatorsOnly) {
      params.set("curatorsOnly", "true");
    }
    return { fp: fp, params: params };
  }

  function renderStatusBadge(status) {
    const span = document.createElement("span");
    span.className = "badge";
    span.textContent = status || "unknown";
    if (status === "approved") span.classList.add("badge-ok");
    if (status === "pending") span.classList.add("badge-warn");
    if (status === "hidden") span.classList.add("badge-danger");
    return span;
  }

  function populateSegmentInConsole(seg) {
    $("vote-segment-id").value = seg.id || "";
    $("endorse-segment-id").value = seg.id || "";
    $("mod-segment-id").value = seg.id || "";
    if (seg.submitterId) {
      $("mod-submitter-id").value = seg.submitterId;
    }
    switchTab("console");
  }

  function renderLookupResults(segments) {
    const wrap = $("lookup-results-wrap");
    const tbody = $("lookup-tbody");
    clearChildren(tbody);

    if (!segments || segments.length === 0) {
      wrap.hidden = true;
      return;
    }

    segments.forEach(function (seg) {
      const tr = document.createElement("tr");

      // Time span
      const tdTime = document.createElement("td");
      const timeMain = document.createElement("span");
      timeMain.className = "mono";
      timeMain.textContent = formatMs(seg.startMs) + " to " + formatMs(seg.endMs);
      const timeSub = document.createElement("span");
      timeSub.className = "cell-sub";
      const spanSec = ((Number(seg.endMs) - Number(seg.startMs)) / 1000).toFixed(1);
      timeSub.textContent = spanSec + "s span of " + formatMs(seg.durationMs);
      tdTime.appendChild(timeMain);
      tdTime.appendChild(timeSub);
      tr.appendChild(tdTime);

      // Category
      const tdCat = document.createElement("td");
      tdCat.textContent = seg.category || "";
      if (Array.isArray(seg.endorsedBy) && seg.endorsedBy.length > 0) {
        const sub = document.createElement("span");
        sub.className = "cell-sub";
        sub.textContent =
          (seg.curatorLocked ? "Locked by " : "Endorsed by ") + seg.endorsedBy.join(", ");
        tdCat.appendChild(sub);
      }
      tr.appendChild(tdCat);

      // Severity
      const tdSev = document.createElement("td");
      tdSev.textContent = SEVERITY_LABELS[seg.severity] || String(seg.severity);
      tr.appendChild(tdSev);

      // Action
      const tdAct = document.createElement("td");
      tdAct.className = "mono";
      tdAct.textContent = seg.action || "";
      tr.appendChild(tdAct);

      // Status
      const tdStatus = document.createElement("td");
      tdStatus.appendChild(renderStatusBadge(seg.status));
      tr.appendChild(tdStatus);

      // Votes
      const tdVotes = document.createElement("td");
      tdVotes.textContent = String(Number(seg.votes) || 0);
      const vSub = document.createElement("span");
      vSub.className = "cell-sub";
      vSub.textContent =
        "Verified +" + (Number(seg.verifiedUpvotes) || 0) +
        " / -" + (Number(seg.verifiedDownvotes) || 0);
      tdVotes.appendChild(vSub);
      tr.appendChild(tdVotes);

      // Segment ID + quick actions
      const tdId = document.createElement("td");
      const code = document.createElement("code");
      code.className = "mono";
      code.title = seg.id || "";
      code.textContent = shortId(seg.id);
      tdId.appendChild(code);

      const actWrap = document.createElement("div");
      actWrap.className = "cell-actions";

      const copyBtn = document.createElement("button");
      copyBtn.type = "button";
      copyBtn.className = "btn btn-ghost btn-small";
      copyBtn.textContent = "Copy ID";
      copyBtn.addEventListener("click", function () {
        copyText(seg.id || "").then(function () {
          flashButtonLabel(copyBtn, "Copied");
        }).catch(function () {});
      });
      actWrap.appendChild(copyBtn);

      const useBtn = document.createElement("button");
      useBtn.type = "button";
      useBtn.className = "btn btn-ghost btn-small";
      useBtn.textContent = "Use in Console";
      useBtn.addEventListener("click", function () {
        populateSegmentInConsole(seg);
      });
      actWrap.appendChild(useBtn);

      tdId.appendChild(actWrap);
      tr.appendChild(tdId);

      tbody.appendChild(tr);
    });

    wrap.hidden = false;
  }

  async function runLookup(event) {
    if (event) event.preventDefault();
    const calNote = $("lookup-calibration-note");
    calNote.hidden = true;
    calNote.textContent = "";

    const req = buildLookupParams(null);
    if (!req.fp) {
      setStatus("lookup-status", "Enter a release fingerprint first (osh:<16 hex> or jf:<32 hex>).", "error");
      return;
    }

    setStatus("lookup-status", "Looking up segments for " + req.fp + "...", "");
    try {
      const resp = await fetch("/api/v1/segments?" + req.params.toString(), {
        headers: { Accept: "application/json" }
      });
      const data = await parseResponseBody(resp);
      if (!resp.ok || !data) {
        renderLookupResults([]);
        throw new Error(formatApiError(resp, data));
      }

      const segments = Array.isArray(data.segments) ? data.segments : [];
      renderLookupResults(segments);

      if (data.calibrationConflict) {
        calNote.textContent =
          "Release calibration was skipped because approved calibration links for this fingerprint disagree on the target offset.";
        calNote.hidden = false;
      } else if (data.calibration) {
        const offsetMs = Number(data.calibration.offsetMs) || 0;
        const sign = offsetMs >= 0 ? "+" : "";
        calNote.textContent =
          "Applied single-hop release calibration from " + data.calibration.targetFingerprint +
          " with offset " + sign + offsetMs + " ms.";
        calNote.hidden = false;
      }

      if (segments.length === 0) {
        setStatus("lookup-status", "No matching segments found for " + req.fp + ".", "warn");
      } else {
        setStatus(
          "lookup-status",
          "Found " + segments.length + (segments.length === 1 ? " segment" : " segments") + " for " + req.fp + ".",
          "ok"
        );
      }
    } catch (err) {
      setStatus("lookup-status", err.message, "error");
    }
  }

  async function runExport(format) {
    const req = buildLookupParams(format);
    if (!req.fp) {
      setStatus("lookup-status", "Enter a release fingerprint before exporting.", "error");
      return;
    }
    setStatus("lookup-status", "Preparing ." + format + " export for " + req.fp + "...", "");
    try {
      const resp = await fetch("/api/v1/segments/export?" + req.params.toString());
      if (!resp.ok) {
        const data = await parseResponseBody(resp);
        throw new Error(formatApiError(resp, data));
      }
      const text = await resp.text();
      const safeName = req.fp.replace(/:/g, "_") + "." + format;
      const mime = format === "mcf" ? "text/vtt;charset=utf-8" : "text/plain;charset=utf-8";
      downloadBlob(new Blob([text], { type: mime }), safeName);
      setStatus("lookup-status", "Downloaded " + safeName + ".", "ok");
    } catch (err) {
      setStatus("lookup-status", "Export failed: " + err.message, "error");
    }
  }

  // --- Curators Directory ----------------------------------------------------

  function renderCurators() {
    const list = $("curators-list");
    clearChildren(list);

    const query = $("curator-search").value.trim().toLowerCase();
    const filtered = state.curators.filter(function (c) {
      if (!query) return true;
      return (
        (c.handle || "").toLowerCase().includes(query) ||
        (c.displayName || "").toLowerCase().includes(query) ||
        (c.description || "").toLowerCase().includes(query) ||
        (c.curatorId || "").toLowerCase().includes(query)
      );
    });

    if (filtered.length === 0) {
      const empty = document.createElement("p");
      empty.className = "section-note";
      empty.textContent = state.curators.length === 0
        ? "No active curators are registered on this hub yet."
        : "No curators match your current filter.";
      list.appendChild(empty);
      return;
    }

    filtered.forEach(function (c) {
      const row = document.createElement("article");
      row.className = "curator-row";

      const main = document.createElement("div");
      main.className = "curator-main";

      const heading = document.createElement("div");
      heading.className = "curator-heading";

      const handleEl = document.createElement("span");
      handleEl.className = "curator-handle";
      handleEl.textContent = c.handle || "";
      heading.appendChild(handleEl);

      const nameEl = document.createElement("span");
      nameEl.className = "curator-name";
      nameEl.textContent = c.displayName || "";
      heading.appendChild(nameEl);

      if (c.trust) {
        const trustBadge = document.createElement("span");
        trustBadge.className = "badge " + (c.trust === "moderator" ? "badge-accent" : "badge-ok");
        trustBadge.textContent = c.trust;
        heading.appendChild(trustBadge);
      }

      main.appendChild(heading);

      if (c.description) {
        const bio = document.createElement("p");
        bio.className = "curator-bio";
        bio.textContent = c.description;
        main.appendChild(bio);
      }

      const meta = document.createElement("div");
      meta.className = "curator-meta";

      const keySpan = document.createElement("span");
      keySpan.className = "mono";
      keySpan.textContent = c.curatorId || "";
      meta.appendChild(keySpan);

      const count = Number(c.endorsementCount) || 0;
      const countSpan = document.createElement("span");
      countSpan.textContent =
        count.toLocaleString() + (count === 1 ? " approved endorsement" : " approved endorsements");
      meta.appendChild(countSpan);

      main.appendChild(meta);
      row.appendChild(main);

      const actions = document.createElement("div");
      actions.className = "curator-actions";

      const copyHandleBtn = document.createElement("button");
      copyHandleBtn.type = "button";
      copyHandleBtn.className = "btn btn-secondary";
      copyHandleBtn.textContent = "Copy handle for Jellyfin settings";
      copyHandleBtn.addEventListener("click", function () {
        copyText(c.handle || "").then(function () {
          flashButtonLabel(copyHandleBtn, "Copied handle");
        }).catch(function (err) {
          setStatus("curators-status", err.message, "error");
        });
      });
      actions.appendChild(copyHandleBtn);

      const filterBtn = document.createElement("button");
      filterBtn.type = "button";
      filterBtn.className = "btn btn-ghost";
      filterBtn.textContent = "Use in Lookup";
      filterBtn.addEventListener("click", function () {
        $("lookup-curators").value = c.handle || "";
        switchTab("overview");
      });
      actions.appendChild(filterBtn);

      row.appendChild(actions);
      list.appendChild(row);
    });
  }

  async function loadCurators() {
    setStatus("curators-status", "Loading curator directory...", "");
    try {
      const resp = await fetch("/api/v1/curators", { headers: { Accept: "application/json" } });
      const data = await parseResponseBody(resp);
      if (!resp.ok || !data) {
        throw new Error(formatApiError(resp, data));
      }
      state.curators = Array.isArray(data.curators) ? data.curators : [];
      state.curatorsLoaded = true;
      renderCurators();
      setStatus(
        "curators-status",
        "Loaded " + state.curators.length + (state.curators.length === 1 ? " active curator." : " active curators."),
        "ok"
      );
    } catch (err) {
      setStatus("curators-status", "Could not load curators: " + err.message, "error");
    }
  }

  // --- WebCrypto Ed25519 Key & Request Signing -------------------------------

  async function detectWebCryptoEd25519() {
    if (!window.crypto || !window.crypto.subtle) {
      state.cryptoSupported = false;
      state.cryptoError = window.isSecureContext
        ? "This browser does not expose WebCrypto SubtleCrypto."
        : "WebCrypto requires a secure context (HTTPS or localhost).";
      return;
    }
    try {
      await crypto.subtle.generateKey("Ed25519", false, ["sign", "verify"]);
      state.cryptoSupported = true;
      state.cryptoError = "";
    } catch (_err) {
      state.cryptoSupported = false;
      state.cryptoError = "This browser does not support WebCrypto Ed25519 keys.";
    }
  }

  async function deriveKeyId(rawPubBytes) {
    const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", rawPubBytes));
    return "ed25519:" + toHex(digest.slice(0, 16));
  }

  async function importPrivateKeyInput(rawInput) {
    const trimmed = rawInput.trim();
    if (!trimmed) {
      throw new Error("Paste an Ed25519 PKCS#8 PEM or base64 private key first.");
    }
    if (/BEGIN\s+ENCRYPTED\s+PRIVATE\s+KEY/i.test(trimmed)) {
      throw new Error("Encrypted PEM keys are not supported in-browser. Decrypt to an unencrypted PKCS#8 key or use hubctl.");
    }
    if (/BEGIN\s+PUBLIC\s+KEY/i.test(trimmed)) {
      throw new Error("That is a public key. Paste a PKCS#8 Ed25519 private key instead.");
    }

    const bodyText = trimmed
      .replace(/-----BEGIN [^-]+-----/g, "")
      .replace(/-----END [^-]+-----/g, "");
    const rawBytes = fromBase64(bodyText);

    let pkcs8Bytes;
    if (rawBytes.length === 32) {
      pkcs8Bytes = wrapRawSeedAsPkcs8(rawBytes);
    } else if (rawBytes.length === 64) {
      pkcs8Bytes = wrapRawSeedAsPkcs8(rawBytes.slice(0, 32));
    } else {
      pkcs8Bytes = rawBytes;
    }

    // Import extractable briefly so we can derive the matching raw public key via JWK x.
    const extractableKey = await crypto.subtle.importKey(
      "pkcs8",
      pkcs8Bytes,
      "Ed25519",
      true,
      ["sign"]
    );
    const jwk = await crypto.subtle.exportKey("jwk", extractableKey);
    if (!jwk || jwk.kty !== "OKP" || jwk.crv !== "Ed25519" || typeof jwk.x !== "string") {
      throw new Error("Key is not a valid Ed25519 private key.");
    }
    const rawPub = fromBase64(jwk.x);
    if (rawPub.length !== 32) {
      throw new Error("Derived Ed25519 public key had unexpected length.");
    }

    // Hold a non-extractable signing key in memory for subsequent requests.
    const signingKey = await crypto.subtle.importKey(
      "pkcs8",
      pkcs8Bytes,
      "Ed25519",
      false,
      ["sign"]
    );
    const keyId = await deriveKeyId(rawPub);
    return {
      privateKey: signingKey,
      pubBase64: toBase64(rawPub),
      keyId: keyId,
      generatedPem: null
    };
  }

  async function generateLocalKeypair() {
    const pair = await crypto.subtle.generateKey("Ed25519", true, ["sign", "verify"]);
    const rawPub = new Uint8Array(await crypto.subtle.exportKey("raw", pair.publicKey));
    const pkcs8 = new Uint8Array(await crypto.subtle.exportKey("pkcs8", pair.privateKey));
    const signingKey = await crypto.subtle.importKey("pkcs8", pkcs8, "Ed25519", false, ["sign"]);
    const keyId = await deriveKeyId(rawPub);
    return {
      privateKey: signingKey,
      pubBase64: toBase64(rawPub),
      keyId: keyId,
      generatedPem: formatPkcs8Pem(pkcs8)
    };
  }

  function newNonce() {
    const bytes = new Uint8Array(16);
    crypto.getRandomValues(bytes);
    return toBase64Url(bytes);
  }

  async function signAndSend(method, path, payloadObj) {
    if (state.readOnly) {
      throw new Error("This hub is a read-only mirror and does not accept signed writes.");
    }
    if (!state.cryptoSupported) {
      throw new Error("WebCrypto Ed25519 is unavailable in this browser context. Use hubctl instead.");
    }
    if (!state.activeKey) {
      throw new Error("Load or generate an Ed25519 signing key first.");
    }

    const upperMethod = method.toUpperCase();
    const bodyText = payloadObj === undefined ? "" : JSON.stringify(payloadObj);
    const bodyBytes = new TextEncoder().encode(bodyText);
    const bodyHash = toHex(new Uint8Array(await crypto.subtle.digest("SHA-256", bodyBytes)));
    const timestamp = String(Math.floor(Date.now() / 1000));
    const nonce = newNonce();

    const canonical = [
      SIGNING_SCHEME,
      upperMethod,
      path.split("?")[0],
      timestamp,
      nonce,
      bodyHash
    ].join("\n");

    const sigBuffer = await crypto.subtle.sign(
      "Ed25519",
      state.activeKey.privateKey,
      new TextEncoder().encode(canonical)
    );
    const sigBase64 = toBase64(new Uint8Array(sigBuffer));

    const headers = new Headers();
    headers.set(HEADER_KEY, state.activeKey.pubBase64);
    headers.set(HEADER_TIMESTAMP, timestamp);
    headers.set(HEADER_NONCE, nonce);
    headers.set(HEADER_SIGNATURE, sigBase64);
    if (bodyBytes.length > 0) {
      headers.set("Content-Type", "application/json");
    }

    const resp = await fetch(path, {
      method: upperMethod,
      headers: headers,
      body: bodyBytes.length > 0 ? bodyBytes : undefined
    });
    const data = await parseResponseBody(resp);
    if (!resp.ok) {
      throw new Error(formatApiError(resp, data));
    }
    return data;
  }

  async function lookupActiveCuratorProfile(keyId) {
    const row = $("key-active-curator-row");
    const out = $("key-active-curator");
    row.hidden = true;
    out.textContent = "";
    try {
      const resp = await fetch("/api/v1/curators/" + keyId, {
        headers: { Accept: "application/json" }
      });
      if (!resp.ok) return;
      const profile = await parseResponseBody(resp);
      if (!profile || !profile.handle) return;
      if (!state.activeKey || state.activeKey.keyId !== keyId) return;

      out.textContent =
        profile.handle + " (" + (profile.displayName || "unnamed") +
        (profile.trust ? ", trust: " + profile.trust : "") + ")";
      row.hidden = false;

      if (!$("curator-handle").value.trim()) {
        $("curator-handle").value = profile.handle || "";
        $("curator-display-name").value = profile.displayName || "";
        $("curator-description").value = profile.description || "";
      }
    } catch (_err) {
      // Optional enrichment only.
    }
  }

  function setActiveKey(keyObj, message) {
    state.activeKey = keyObj;
    $("log-rows").replaceChildren();
    $("log-wrap").hidden = true;
    $("log-form").reset();
    $("takedown-form").reset();
    setStatus("log-feedback", "", "");
    $("key-input").value = "";

    const activeBar = $("key-active-bar");
    const loadArea = $("key-load-area");
    const dlBtn = $("btn-download-pem");

    if (keyObj) {
      $("key-active-id").textContent = keyObj.keyId;
      $("key-active-pub").textContent = keyObj.pubBase64;
      dlBtn.hidden = !keyObj.generatedPem;
      activeBar.hidden = false;
      loadArea.hidden = true;
      setStatus("key-status", message || "Signing key loaded in browser memory.", "ok");
      lookupActiveCuratorProfile(keyObj.keyId);
    } else {
      $("key-active-id").textContent = "";
      $("key-active-pub").textContent = "";
      $("key-active-curator-row").hidden = true;
      $("key-active-curator").textContent = "";
      dlBtn.hidden = true;
      activeBar.hidden = true;
      loadArea.hidden = false;
      setStatus("key-status", message || "Signing key cleared from browser memory.", "");
    }
    applyMirrorAndCryptoState();
  }

  // --- Console Actions -------------------------------------------------------

  async function submitVote(value) {
    const segId = $("vote-segment-id").value.trim().toLowerCase();
    if (!SEGMENT_ID_RE.test(segId)) {
      setStatus("vote-status", "Segment ID must be 32 lowercase hex characters.", "error");
      return;
    }
    setStatus("vote-status", "Signing and submitting vote...", "");
    try {
      const tally = await signAndSend("POST", "/api/v1/segments/" + segId + "/vote", { value: value });
      setStatus(
        "vote-status",
        "Vote recorded. Score is now " + tally.votes +
        " (verified +" + tally.verifiedUpvotes + " / -" + tally.verifiedDownvotes +
        ", status: " + tally.status + ").",
        "ok"
      );
    } catch (err) {
      setStatus("vote-status", err.message, "error");
    }
  }

  async function submitCuratorProfile(event) {
    event.preventDefault();
    const handle = $("curator-handle").value.trim().toLowerCase();
    const displayName = $("curator-display-name").value.trim();
    const description = $("curator-description").value.trim();

    if (!CURATOR_HANDLE_RE.test(handle)) {
      setStatus("curator-profile-status", "Handle must be 2 to 32 lowercase letters, digits, hyphens, or underscores.", "error");
      return;
    }
    if (!displayName) {
      setStatus("curator-profile-status", "Display name is required.", "error");
      return;
    }

    setStatus("curator-profile-status", "Signing and saving curator profile...", "");
    try {
      const saved = await signAndSend("POST", "/api/v1/curators/profile", {
        handle: handle,
        displayName: displayName,
        description: description
      });
      setStatus(
        "curator-profile-status",
        "Saved curator profile '" + saved.handle + "' (" + saved.displayName + ").",
        "ok"
      );
      if (state.activeKey) {
        lookupActiveCuratorProfile(state.activeKey.keyId);
      }
      if (state.curatorsLoaded) {
        loadCurators();
      }
    } catch (err) {
      setStatus("curator-profile-status", err.message, "error");
    }
  }

  async function submitEndorsement(event) {
    event.preventDefault();
    const segmentId = $("endorse-segment-id").value.trim().toLowerCase();
    const action = $("endorse-action").value;
    const locked = $("endorse-locked").checked;
    const curatorId = $("endorse-curator-id").value.trim();

    if (!SEGMENT_ID_RE.test(segmentId)) {
      setStatus("endorse-status", "Segment ID must be 32 lowercase hex characters.", "error");
      return;
    }
    if (curatorId && !KEY_ID_RE.test(curatorId)) {
      setStatus("endorse-status", "Target curator ID must match ed25519:<32 lowercase hex>.", "error");
      return;
    }

    const payload = {
      segmentId: segmentId,
      action: action,
      locked: action === "endorse" ? locked : false
    };
    if (curatorId) {
      payload.curatorId = curatorId;
    }

    setStatus("endorse-status", "Signing endorsement request...", "");
    try {
      const res = await signAndSend("POST", "/api/v1/curators/endorsements", payload);
      if (action === "remove") {
        setStatus(
          "endorse-status",
          res.removed
            ? "Removed endorsement for segment " + shortId(segmentId) + "."
            : "No existing endorsement was present for segment " + shortId(segmentId) + ".",
          "ok"
        );
      } else {
        setStatus(
          "endorse-status",
          (res.locked ? "Endorsed and locked " : "Endorsed ") + "segment " + shortId(segmentId) + ".",
          "ok"
        );
      }
      if (state.curatorsLoaded) {
        loadCurators();
      }
    } catch (err) {
      setStatus("endorse-status", err.message, "error");
    }
  }

  async function applySegmentStatus(segmentId, newStatus, reason) {
    const cleanId = segmentId.trim().toLowerCase();
    if (!SEGMENT_ID_RE.test(cleanId)) {
      setStatus("mod-status-feedback", "Segment ID must be 32 lowercase hex characters.", "error");
      return false;
    }
    setStatus("mod-status-feedback", "Signing status change to " + newStatus + "...", "");
    try {
      const updated = await signAndSend("POST", "/api/v1/segments/" + cleanId + "/status", {
        status: newStatus,
        reason: reason || ""
      });
      setStatus(
        "mod-status-feedback",
        "Segment " + shortId(updated.id) + " is now " + updated.status + ".",
        "ok"
      );
      state.dumpRows = state.dumpRows.map(function (row) {
        return row.id === updated.id ? updated : row;
      });
      if (state.dumpLoaded) {
        renderDumpTable();
      }
      loadStats();
      return true;
    } catch (err) {
      setStatus("mod-status-feedback", err.message, "error");
      return false;
    }
  }

  async function submitModStatus(event) {
    event.preventDefault();
    await applySegmentStatus(
      $("mod-segment-id").value,
      $("mod-status-select").value,
      $("mod-status-reason").value.trim()
    );
  }

  function refreshModeratedRows() {
    loadStats();
    if (state.dumpLoaded) loadDump(false);
    if (!$("lookup-results-wrap").hidden) runLookup();
  }

  async function submitReleaseStatus(event) {
    event.preventDefault();
    const fp = $("release-fp").value.trim();
    if (!FINGERPRINT_RE.test(fp)) {
      setStatus("release-feedback", "Enter a valid osh: or jf: release fingerprint.", "error");
      return;
    }
    const payload = { status: $("release-status").value, reason: $("release-reason").value.trim() };
    const from = $("release-from").value;
    if (from) payload.fromStatus = from;
    if (!window.confirm("Set all " + (from || "matching") + " segments on " + fp + " to " + payload.status + "?")) return;
    try {
      const result = await signAndSend("POST", "/api/v1/releases/" + fp + "/status", payload);
      setStatus("release-feedback", "Updated " + result.updated + " segments on " + fp + ".", "ok");
      refreshModeratedRows();
    } catch (err) {
      setStatus("release-feedback", err.message, "error");
    }
  }

  async function submitTakedown(event) {
    event.preventDefault();
    const target = $("takedown-target").value.trim();
    const payload = { caseRef: $("takedown-case").value.trim(), reason: $("takedown-reason").value.trim() };
    if (FINGERPRINT_RE.test(target)) {
      payload.fingerprint = target;
    } else {
      const ids = target.split(/[\s,]+/);
      if (ids.length > 200 || !ids.every(id => SEGMENT_ID_RE.test(id))) {
        setStatus("takedown-feedback", "Enter a release fingerprint or a list of valid segment IDs.", "error");
        return;
      }
      payload.segmentIds = ids;
    }
    const scope = payload.fingerprint ? "every segment on " + target : payload.segmentIds.length + " selected segments";
    if (!window.confirm("Permanently remove " + scope + " for case " + payload.caseRef + "? This cannot be undone.")) return;
    try {
      const result = await signAndSend("POST", "/api/v1/takedowns", payload);
      $("takedown-form").reset();
      setStatus("takedown-feedback", "Permanently removed " + result.removed + " segments.", "ok");
      refreshModeratedRows();
    } catch (err) {
      setStatus("takedown-feedback", err.message, "error");
    }
  }

  async function loadModerationLog(event) {
    event.preventDefault();
    const key = state.activeKey;
    const after = $("log-after").value;
    const rows = $("log-rows");
    rows.replaceChildren();
    $("log-wrap").hidden = true;
    try {
      const page = await signAndSend("GET", "/api/v1/moderation/log?limit=100&afterSeq=" + encodeURIComponent(after));
      if (state.activeKey !== key) return;
      for (const item of page.entries) {
        const row = rows.insertRow();
        const values = [item.seq, formatUtcTime(item.createdAt), item.targetKind + " " + item.targetId,
          item.from + " to " + item.to, item.actorId, item.caseRef || "", item.reason];
        for (const value of values) row.insertCell().textContent = value;
      }
      $("log-wrap").hidden = !page.entries.length;
      $("log-after").value = page.nextAfterSeq;
      setStatus("log-feedback", page.entries.length ? "Showing " + page.entries.length + " entries. Submit again to read the next page." : "No later entries were found.", "ok");
    } catch (err) {
      if (state.activeKey === key) setStatus("log-feedback", err.message, "error");
    }
  }

  async function submitModTrust(event) {
    event.preventDefault();
    const targetId = $("mod-submitter-id").value.trim().toLowerCase();
    const trust = $("mod-trust-select").value;
    const reason = $("mod-trust-reason").value.trim();

    if (!KEY_ID_RE.test(targetId)) {
      setStatus("mod-trust-feedback", "Contributor key ID must match ed25519:<32 lowercase hex>.", "error");
      return;
    }
    setStatus("mod-trust-feedback", "Signing trust update...", "");
    try {
      const res = await signAndSend("POST", "/api/v1/submitters/" + targetId + "/trust", {
        trust: trust,
        reason: reason
      });
      setStatus(
        "mod-trust-feedback",
        "Updated " + shortId(res.submitterId) + " from " + res.previous + " to " + res.trust + ".",
        "ok"
      );
    } catch (err) {
      setStatus("mod-trust-feedback", err.message, "error");
    }
  }

  // --- Dump Queue Inspector --------------------------------------------------

  function renderDumpTable() {
    const wrap = $("dump-table-wrap");
    const tbody = $("dump-tbody");
    clearChildren(tbody);

    const filter = $("dump-status-filter").value;
    const rows = state.dumpRows.filter(function (s) {
      return filter === "all" || s.status === filter;
    });

    if (rows.length === 0) {
      wrap.hidden = true;
      return;
    }

    const canModerateInline = !state.readOnly && state.cryptoSupported && Boolean(state.activeKey);

    rows.forEach(function (seg) {
      const tr = document.createElement("tr");

      // Fingerprint + ID
      const tdFp = document.createElement("td");
      const fpCode = document.createElement("code");
      fpCode.className = "mono";
      fpCode.textContent = seg.fingerprint || "";
      const idSub = document.createElement("span");
      idSub.className = "cell-sub mono";
      idSub.title = seg.id || "";
      idSub.textContent = shortId(seg.id);
      tdFp.appendChild(fpCode);
      tdFp.appendChild(idSub);
      tr.appendChild(tdFp);

      // Time span
      const tdTime = document.createElement("td");
      tdTime.className = "mono";
      tdTime.textContent = formatMs(seg.startMs) + " to " + formatMs(seg.endMs);
      tr.appendChild(tdTime);

      // Category + action + severity
      const tdCat = document.createElement("td");
      tdCat.textContent = (seg.category || "") + " (" + (seg.action || "") + ")";
      const sevSub = document.createElement("span");
      sevSub.className = "cell-sub";
      sevSub.textContent = "Severity " + (SEVERITY_LABELS[seg.severity] || seg.severity);
      tdCat.appendChild(sevSub);
      tr.appendChild(tdCat);

      // Status
      const tdStatus = document.createElement("td");
      tdStatus.appendChild(renderStatusBadge(seg.status));
      tr.appendChild(tdStatus);

      // Votes
      const tdVotes = document.createElement("td");
      tdVotes.textContent = String(Number(seg.votes) || 0);
      const vSub = document.createElement("span");
      vSub.className = "cell-sub";
      vSub.textContent =
        "Verified +" + (Number(seg.verifiedUpvotes) || 0) +
        " / -" + (Number(seg.verifiedDownvotes) || 0);
      tdVotes.appendChild(vSub);
      tr.appendChild(tdVotes);

      // Submitter
      const tdSub = document.createElement("td");
      const subCode = document.createElement("code");
      subCode.className = "mono";
      subCode.title = seg.submitterId || "";
      subCode.textContent = shortId(seg.submitterId);
      tdSub.appendChild(subCode);
      tr.appendChild(tdSub);

      // Actions
      const tdAct = document.createElement("td");
      const actWrap = document.createElement("div");
      actWrap.className = "cell-actions";

      const selectBtn = document.createElement("button");
      selectBtn.type = "button";
      selectBtn.className = "btn btn-ghost btn-small";
      selectBtn.textContent = "Select";
      selectBtn.addEventListener("click", function () {
        populateSegmentInConsole(seg);
      });
      actWrap.appendChild(selectBtn);

      if (canModerateInline && seg.status !== "approved") {
        const approveBtn = document.createElement("button");
        approveBtn.type = "button";
        approveBtn.className = "btn btn-secondary btn-small";
        approveBtn.textContent = "Approve";
        approveBtn.addEventListener("click", function () {
          $("mod-segment-id").value = seg.id;
          $("mod-status-select").value = "approved";
          applySegmentStatus(seg.id, "approved", $("mod-status-reason").value.trim());
        });
        actWrap.appendChild(approveBtn);
      }

      if (canModerateInline && seg.status !== "hidden") {
        const hideBtn = document.createElement("button");
        hideBtn.type = "button";
        hideBtn.className = "btn btn-danger btn-small";
        hideBtn.textContent = "Hide";
        hideBtn.addEventListener("click", function () {
          $("mod-segment-id").value = seg.id;
          $("mod-status-select").value = "hidden";
          applySegmentStatus(seg.id, "hidden", $("mod-status-reason").value.trim());
        });
        actWrap.appendChild(hideBtn);
      }

      tdAct.appendChild(actWrap);
      tr.appendChild(tdAct);
      tbody.appendChild(tr);
    });

    wrap.hidden = false;
  }

  async function loadDump(append) {
    const cursor = append ? state.dumpNextCursor : "";
    setStatus("dump-status", append ? "Loading next dump page..." : "Loading dump rows...", "");
    try {
      const params = new URLSearchParams();
      params.set("limit", "200");
      if (cursor) params.set("cursor", cursor);
      const resp = await fetch("/api/v1/dump?" + params.toString(), {
        headers: { Accept: "application/json" }
      });
      const data = await parseResponseBody(resp);
      if (!resp.ok || !data) {
        throw new Error(formatApiError(resp, data));
      }

      const incoming = Array.isArray(data.segments) ? data.segments : [];
      state.dumpRows = append ? state.dumpRows.concat(incoming) : incoming;
      state.dumpNextCursor = data.nextCursor || "";
      state.dumpLoaded = true;

      $("btn-dump-more").hidden = !state.dumpNextCursor;
      renderDumpTable();

      const pendingCount = state.dumpRows.filter(function (s) { return s.status === "pending"; }).length;
      const filter = $("dump-status-filter").value;
      const shownCount = state.dumpRows.filter(function (s) {
        return filter === "all" || s.status === filter;
      }).length;

      setStatus(
        "dump-status",
        "Loaded " + state.dumpRows.length + " dump rows (" + pendingCount + " pending, " +
        shownCount + " matching current filter)." +
        (state.dumpNextCursor ? " More pages are available." : ""),
        "ok"
      );
    } catch (err) {
      setStatus("dump-status", "Could not load dump: " + err.message, "error");
    }
  }

  // --- Wiring & Init ---------------------------------------------------------

  function wireEvents() {
    wireTabs();

    $("btn-refresh-stats").addEventListener("click", loadStats);
    $("lookup-form").addEventListener("submit", runLookup);
    $("btn-export-mcf").addEventListener("click", function () { runExport("mcf"); });
    $("btn-export-edl").addEventListener("click", function () { runExport("edl"); });

    $("btn-refresh-curators").addEventListener("click", loadCurators);
    $("curator-search").addEventListener("input", renderCurators);

    $("btn-load-key").addEventListener("click", async function () {
      try {
        const keyObj = await importPrivateKeyInput($("key-input").value);
        setActiveKey(keyObj, "Private key loaded in browser memory for " + keyObj.keyId + ".");
      } catch (err) {
        setStatus("key-status", "Could not load private key: " + err.message, "error");
      }
    });

    $("btn-generate-key").addEventListener("click", async function () {
      try {
        const keyObj = await generateLocalKeypair();
        setActiveKey(
          keyObj,
          "Generated fresh Ed25519 keypair locally (" + keyObj.keyId + "). Download the PKCS#8 PEM if you want to reuse it later."
        );
      } catch (err) {
        setStatus("key-status", "Could not generate keypair: " + err.message, "error");
      }
    });

    $("btn-clear-key").addEventListener("click", function () {
      setActiveKey(null, "Signing key cleared from browser memory.");
    });

    $("btn-copy-key-id").addEventListener("click", function () {
      if (!state.activeKey) return;
      const btn = $("btn-copy-key-id");
      copyText(state.activeKey.keyId).then(function () {
        flashButtonLabel(btn, "Copied");
      }).catch(function (err) {
        setStatus("key-status", err.message, "error");
      });
    });

    $("btn-copy-pub-key").addEventListener("click", function () {
      if (!state.activeKey) return;
      const btn = $("btn-copy-pub-key");
      copyText(state.activeKey.pubBase64).then(function () {
        flashButtonLabel(btn, "Copied");
      }).catch(function (err) {
        setStatus("key-status", err.message, "error");
      });
    });

    $("btn-download-pem").addEventListener("click", function () {
      if (!state.activeKey || !state.activeKey.generatedPem) return;
      const name = "cleanyfin-" + state.activeKey.keyId.replace("ed25519:", "").slice(0, 12) + ".pem";
      downloadBlob(new Blob([state.activeKey.generatedPem], { type: "application/x-pem-file" }), name);
      setStatus("key-status", "Downloaded " + name + ". Keep this file private.", "ok");
    });

    $("vote-form").addEventListener("submit", function (event) { event.preventDefault(); });
    $("btn-vote-up").addEventListener("click", function () { submitVote(1); });
    $("btn-vote-down").addEventListener("click", function () { submitVote(-1); });
    $("curator-profile-form").addEventListener("submit", submitCuratorProfile);
    $("endorsement-form").addEventListener("submit", submitEndorsement);

    $("endorse-action").addEventListener("change", function () {
      const isRemove = $("endorse-action").value === "remove";
      $("endorse-locked").disabled = isRemove || state.readOnly || !state.cryptoSupported || !state.activeKey;
      if (isRemove) $("endorse-locked").checked = false;
    });

    $("btn-load-dump").addEventListener("click", function () { loadDump(false); });
    $("btn-dump-more").addEventListener("click", function () { loadDump(true); });
    $("dump-status-filter").addEventListener("change", function () {
      if (state.dumpLoaded) renderDumpTable();
    });

    $("release-form").addEventListener("submit", submitReleaseStatus);
    $("takedown-form").addEventListener("submit", submitTakedown);
    $("log-form").addEventListener("submit", loadModerationLog);
    $("mod-status-form").addEventListener("submit", submitModStatus);
    $("mod-trust-form").addEventListener("submit", submitModTrust);
  }

  async function init() {
    wireEvents();
    await detectWebCryptoEd25519();
    applyMirrorAndCryptoState();
    await loadStats();
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", init);
  } else {
    init();
  }
})();
