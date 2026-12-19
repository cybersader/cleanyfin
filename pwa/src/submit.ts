// Where a marked segment goes, and how it is authenticated.
//
// - With a cleanyfin API URL: straight to the hub, signed with this browser's key (cleanyfin-request-v1). The
//   submitter the hub records is that key's id.
// - Without one: to the Jellyfin plugin (POST /Cleanyfin/Segments with the user's Jellyfin token). The plugin
//   resolves the release fingerprint from the file and signs as the signed-in Jellyfin user's own key.

import { SEGMENTS_PATH, signRequest, type HubKey } from './signing';

/** What the person marked. */
export interface SegmentMark {
  itemId: string;
  startMs: number;
  endMs: number;
  category: string;
  severity: number;
  action: string;
}

export interface SubmitTarget {
  /** cleanyfin API base URL; empty means "through the Jellyfin plugin". */
  apiBase: string;
  jfBase: string;
  jfToken: string;
}

export interface DirectContext {
  key: HubKey;
  /** Release fingerprint (from the plugin's /Cleanyfin/Fingerprint, else jf:<item id>). */
  fingerprint: string;
  durationMs: number;
  nowMs: number;
  nonce: string;
}

export interface PreparedRequest {
  via: 'hub' | 'plugin';
  url: string;
  method: 'POST';
  headers: Record<string, string>;
  /** The exact bytes to send; for the hub, the bytes the signature covers. */
  body: Uint8Array<ArrayBuffer>;
}

const trimSlash = (s: string): string => s.trim().replace(/\/+$/, '');

/** A Jellyfin id (32 hex, with or without dashes) as the dashed form every Guid binder accepts. */
export function dashedGuid(id: string): string {
  const h = id.replace(/-/g, '').toLowerCase();
  if (!/^[0-9a-f]{32}$/.test(h)) return id;
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

/** Builds the submission request for either route. The body is serialized once, then signed and sent as is. */
export function prepareSubmission(target: SubmitTarget, mark: SegmentMark, direct: DirectContext): PreparedRequest {
  const api = trimSlash(target.apiBase);
  if (api) {
    // Field order and names are the hub's submitRequest; submitterId must equal the signing key's id.
    const json = JSON.stringify({
      fingerprint: direct.fingerprint,
      durationMs: direct.durationMs,
      startMs: mark.startMs,
      endMs: mark.endMs,
      category: mark.category,
      severity: mark.severity,
      action: mark.action,
      submitterId: direct.key.keyId,
    });
    const body = new TextEncoder().encode(json);
    return {
      via: 'hub',
      url: `${api}${SEGMENTS_PATH}`,
      method: 'POST',
      // The signed path is the hub route itself, whatever prefix a reverse proxy puts in front of it.
      headers: { 'Content-Type': 'application/json', ...signRequest(direct.key, 'POST', SEGMENTS_PATH, body, direct.nowMs, direct.nonce) },
      body,
    };
  }
  const json = JSON.stringify({
    ItemId: dashedGuid(mark.itemId),
    StartMs: mark.startMs,
    EndMs: mark.endMs,
    Category: mark.category,
    Severity: mark.severity,
    Action: mark.action,
  });
  return {
    via: 'plugin',
    url: `${trimSlash(target.jfBase)}/Cleanyfin/Segments`,
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Emby-Token': target.jfToken },
    body: new TextEncoder().encode(json),
  };
}
