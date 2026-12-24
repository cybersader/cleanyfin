import { $, loginForm, marking, signOut } from './common.js';
import {
  CORE_CATEGORIES,
  SEVERITY_OPTIONS,
  categoryLabel,
  clampInt,
  cloneConfig,
  formatParentalRating,
  normalizeRules,
  resolveUserPreview,
  severityShort,
  slugifyProfileId,
  summarizeRules,
} from './profiles-core.js';

let serverState = null;
let draftConfig = null;
let selectedPresetId = null;
let dirty = false;
let busy = false;
let resetArmed = false;
let resetArmTimer = null;

function setStatus(text, isError = false) {
  const el = $('pageStatus');
  el.textContent = text;
  el.dataset.state = isError ? 'error' : '';
}

function disarmReset() {
  resetArmed = false;
  if (resetArmTimer !== null) {
    clearTimeout(resetArmTimer);
    resetArmTimer = null;
  }
  const btn = document.getElementById('resetPresetsBtn');
  if (btn) btn.textContent = 'Reset built-in presets';
}

function setBusy(flag) {
  busy = flag;
  const fs = document.getElementById('adminFieldset');
  if (fs) fs.disabled = busy;
  $('saveProfilesBtn').disabled = busy || !dirty;
}

function markDirty(flag = true) {
  dirty = flag;
  if (flag) disarmReset();
  $('dirtyBadge').hidden = !dirty;
  $('saveProfilesBtn').disabled = busy || !dirty;
}

function buildRuleGrid(container, rules, onChange) {
  container.replaceChildren();
  const normalized = normalizeRules(rules);
  for (const rule of normalized) {
    const row = document.createElement('div');
    row.className = 'rule-row';

    const label = document.createElement('label');
    label.className = 'rule-toggle';
    const cb = document.createElement('input');
    cb.type = 'checkbox';
    cb.checked = rule.filter;
    const span = document.createElement('span');
    span.textContent = categoryLabel(rule.category);
    label.append(cb, span);

    const sel = document.createElement('select');
    sel.ariaLabel = `${categoryLabel(rule.category)} minimum severity`;
    for (const opt of SEVERITY_OPTIONS) {
      const o = document.createElement('option');
      o.value = String(opt.value);
      o.textContent = opt.label;
      if (opt.value === rule.minimumSeverity) o.selected = true;
      sel.append(o);
    }
    sel.disabled = !rule.filter;

    const commit = () => {
      sel.disabled = !cb.checked;
      onChange(rule.category, cb.checked, clampInt(sel.value, 0, 3, rule.minimumSeverity));
    };
    cb.addEventListener('change', commit);
    sel.addEventListener('change', commit);

    row.append(label, sel);
    container.append(row);
  }
}

function renderViewerSelf(me) {
  $('viewerSelfSection').hidden = false;
  $('adminWorkspace').hidden = true;
  const eff = me.effective;
  $('viewerSelfSummary').textContent = `${eff.profileName}, ${eff.sourceDetail}.`;
  $('viewerSelfBadge').textContent = eff.isUnfiltered ? 'Unfiltered' : 'Filtered';

  const list = $('viewerSelfRules');
  list.replaceChildren();
  for (const r of normalizeRules(eff.rules)) {
    const li = document.createElement('li');
    const name = document.createElement('span');
    name.textContent = categoryLabel(r.category);
    const val = document.createElement('span');
    val.className = r.filter ? 'rule-on' : 'rule-off';
    val.textContent = r.filter ? `Skip ${severityShort(r.minimumSeverity)}` : 'Allow';
    li.append(name, val);
    list.append(li);
  }
}

function populateProfileSelect(select, selectedId) {
  select.replaceChildren();
  for (const p of draftConfig.profiles) {
    const o = document.createElement('option');
    o.value = p.id;
    o.textContent = p.name;
    if (p.id === selectedId) o.selected = true;
    select.append(o);
  }
}

function renderFallbackSection() {
  const fb = draftConfig.parentalFallback;
  $('fallbackEnabled').checked = Boolean(fb.enabled);
  $('kidsMaxScore').value = String(fb.kidsMaxScore);
  $('teensMaxScore').value = String(fb.teensMaxScore);
  $('kidsMaxScore').disabled = !fb.enabled;
  $('teensMaxScore').disabled = !fb.enabled;
  $('kidsProfileId').disabled = !fb.enabled;
  $('teensProfileId').disabled = !fb.enabled;
  populateProfileSelect($('kidsProfileId'), fb.kidsProfileId);
  populateProfileSelect($('teensProfileId'), fb.teensProfileId);
  populateProfileSelect($('defaultProfileId'), draftConfig.defaultProfileId);
}

function renderPresetEditor() {
  const profiles = draftConfig.profiles;
  if (!profiles.some((p) => p.id === selectedPresetId)) {
    selectedPresetId = profiles[0]?.id ?? null;
  }
  populateProfileSelect($('presetSelect'), selectedPresetId);
  const preset = profiles.find((p) => p.id === selectedPresetId);
  if (!preset) return;

  $('presetNameInput').value = preset.name;
  $('deletePresetBtn').hidden = Boolean(preset.builtIn);

  buildRuleGrid($('presetRulesGrid'), preset.rules, (category, filter, minimumSeverity) => {
    preset.rules = normalizeRules(preset.rules).map((r) =>
      r.category === category ? { category, filter, minimumSeverity } : r,
    );
    markDirty(true);
    renderUsersSection();
  });
}

function renderUsersSection() {
  const list = $('usersList');
  list.replaceChildren();
  const users = serverState?.users ?? [];
  $('userCount').textContent = `${users.length}`;

  for (const user of users) {
    const li = document.createElement('li');
    li.className = 'profile-user-row';

    const top = document.createElement('div');
    top.className = 'profile-user-top';

    const info = document.createElement('div');
    info.className = 'profile-user-info';
    const titleLine = document.createElement('div');
    titleLine.className = 'profile-user-title';
    const nameEl = document.createElement('strong');
    nameEl.textContent = user.name;
    titleLine.append(nameEl);
    if (user.isAdmin) {
      const adminPill = document.createElement('span');
      adminPill.className = 'pill';
      adminPill.textContent = 'Admin';
      titleLine.append(adminPill);
    }

    const meta = document.createElement('p');
    meta.className = 'hint';
    meta.textContent = formatParentalRating(user.maxParentalRatingScore);

    const preview = resolveUserPreview(draftConfig, user);
    const effLine = document.createElement('p');
    effLine.className = 'profile-user-effective';
    effLine.textContent = `Effective: ${preview.profileName} (${preview.sourceDetail}). ${summarizeRules(preview.rules)}.`;

    info.append(titleLine, meta, effLine);

    const controlWrap = document.createElement('label');
    controlWrap.className = 'profile-user-select';
    controlWrap.textContent = 'Assigned profile';
    const sel = document.createElement('select');

    const autoOpt = document.createElement('option');
    autoOpt.value = 'auto';
    autoOpt.textContent = 'Auto (follow Jellyfin rating or default)';
    sel.append(autoOpt);

    for (const p of draftConfig.profiles) {
      const opt = document.createElement('option');
      opt.value = `profile:${p.id}`;
      opt.textContent = p.name;
      sel.append(opt);
    }

    const customOpt = document.createElement('option');
    customOpt.value = 'custom';
    customOpt.textContent = 'Custom rules for this account';
    sel.append(customOpt);

    const current = draftConfig.users[user.userId];
    if (current?.mode === 'custom') {
      sel.value = 'custom';
    } else if (current?.mode === 'profile' && current.profileId) {
      sel.value = `profile:${current.profileId}`;
    } else {
      sel.value = 'auto';
    }

    sel.addEventListener('change', () => {
      const v = sel.value;
      if (v === 'auto') {
        delete draftConfig.users[user.userId];
      } else if (v === 'custom') {
        const seed = normalizeRules(preview.rules);
        draftConfig.users[user.userId] = { mode: 'custom', customRules: seed };
      } else if (v.startsWith('profile:')) {
        draftConfig.users[user.userId] = { mode: 'profile', profileId: v.slice('profile:'.length) };
      }
      markDirty(true);
      renderUsersSection();
    });

    controlWrap.append(sel);
    top.append(info, controlWrap);
    li.append(top);

    if (draftConfig.users[user.userId]?.mode === 'custom') {
      const customWrap = document.createElement('div');
      customWrap.className = 'profile-custom-wrap';
      const grid = document.createElement('div');
      grid.className = 'rule-grid';
      buildRuleGrid(grid, draftConfig.users[user.userId].customRules, (category, filter, minimumSeverity) => {
        const entry = draftConfig.users[user.userId];
        entry.customRules = normalizeRules(entry.customRules).map((r) =>
          r.category === category ? { category, filter, minimumSeverity } : r,
        );
        markDirty(true);
        const updatedPreview = resolveUserPreview(draftConfig, user);
        effLine.textContent = `Effective: ${updatedPreview.profileName} (${updatedPreview.sourceDetail}). ${summarizeRules(updatedPreview.rules)}.`;
      });
      customWrap.append(grid);
      li.append(customWrap);
    }

    list.append(li);
  }
}

function renderAdminWorkspace() {
  $('viewerSelfSection').hidden = true;
  $('adminWorkspace').hidden = false;
  renderUsersSection();
  renderFallbackSection();
  renderPresetEditor();
  markDirty(false);
}

async function loadState() {
  setStatus('Loading filter profiles…');
  try {
    const res = await marking('profiles/state');
    if (res.status === 401) {
      location.reload();
      return;
    }
    if (res.status !== 200 || !res.body) {
      setStatus(`Could not load profiles (${res.refusal ?? `HTTP ${res.status}`}).`, true);
      return;
    }
    serverState = res.body;
    setStatus('');
    if (!serverState.isAdmin) {
      renderViewerSelf(serverState.me);
      return;
    }
    draftConfig = cloneConfig(serverState.config);
    draftConfig.users = draftConfig.users ?? {};
    if (!selectedPresetId) selectedPresetId = 'kids';
    renderAdminWorkspace();
  } catch (err) {
    setStatus(err instanceof TypeError ? 'Cannot reach the server. Check your connection and reload.' : `Could not load profiles: ${err.message}`, true);
  }
}

function wireAdminControls() {
  $('fallbackEnabled').addEventListener('change', (e) => {
    draftConfig.parentalFallback.enabled = e.target.checked;
    markDirty(true);
    renderFallbackSection();
    renderUsersSection();
  });

  $('kidsMaxScore').addEventListener('change', (e) => {
    const val = clampInt(e.target.value, 0, 18, draftConfig.parentalFallback.kidsMaxScore);
    draftConfig.parentalFallback.kidsMaxScore = val;
    if (draftConfig.parentalFallback.teensMaxScore < val) {
      draftConfig.parentalFallback.teensMaxScore = val;
      $('teensMaxScore').value = String(val);
    }
    e.target.value = String(val);
    markDirty(true);
    renderUsersSection();
  });

  $('teensMaxScore').addEventListener('change', (e) => {
    const val = clampInt(e.target.value, 0, 18, draftConfig.parentalFallback.teensMaxScore);
    draftConfig.parentalFallback.teensMaxScore = Math.max(val, draftConfig.parentalFallback.kidsMaxScore);
    e.target.value = String(draftConfig.parentalFallback.teensMaxScore);
    markDirty(true);
    renderUsersSection();
  });

  $('kidsProfileId').addEventListener('change', (e) => {
    draftConfig.parentalFallback.kidsProfileId = e.target.value;
    markDirty(true);
    renderUsersSection();
  });

  $('teensProfileId').addEventListener('change', (e) => {
    draftConfig.parentalFallback.teensProfileId = e.target.value;
    markDirty(true);
    renderUsersSection();
  });

  $('defaultProfileId').addEventListener('change', (e) => {
    draftConfig.defaultProfileId = e.target.value;
    markDirty(true);
    renderUsersSection();
  });

  $('presetSelect').addEventListener('change', (e) => {
    selectedPresetId = e.target.value;
    renderPresetEditor();
  });

  $('presetNameInput').addEventListener('input', (e) => {
    const preset = draftConfig.profiles.find((p) => p.id === selectedPresetId);
    if (!preset) return;
    preset.name = e.target.value;
    markDirty(true);
    populateProfileSelect($('presetSelect'), selectedPresetId);
    renderFallbackSection();
    renderUsersSection();
  });

  $('presetAllBtn').addEventListener('click', () => {
    const preset = draftConfig.profiles.find((p) => p.id === selectedPresetId);
    if (!preset) return;
    preset.rules = CORE_CATEGORIES.map((category) => ({ category, filter: true, minimumSeverity: 1 }));
    markDirty(true);
    renderPresetEditor();
    renderUsersSection();
  });

  $('presetNoneBtn').addEventListener('click', () => {
    const preset = draftConfig.profiles.find((p) => p.id === selectedPresetId);
    if (!preset) return;
    preset.rules = CORE_CATEGORIES.map((category) => ({ category, filter: false, minimumSeverity: 3 }));
    markDirty(true);
    renderPresetEditor();
    renderUsersSection();
  });

  $('newPresetBtn').addEventListener('click', () => {
    $('newPresetBox').hidden = false;
    $('newPresetName').value = '';
    $('newPresetName').focus();
  });

  $('cancelNewPresetBtn').addEventListener('click', () => {
    $('newPresetBox').hidden = true;
  });

  $('confirmNewPresetBtn').addEventListener('click', () => {
    const name = $('newPresetName').value.trim();
    if (!name) {
      setStatus('Enter a display name for the new custom profile.', true);
      return;
    }
    if (draftConfig.profiles.length >= 20) {
      setStatus('You can create at most 20 profiles.', true);
      return;
    }
    const id = slugifyProfileId(name, draftConfig.profiles.map((p) => p.id));
    const base = draftConfig.profiles.find((p) => p.id === selectedPresetId);
    const rules = normalizeRules(base?.rules);
    draftConfig.profiles.push({ id, name, builtIn: false, rules });
    selectedPresetId = id;
    $('newPresetBox').hidden = true;
    setStatus('');
    markDirty(true);
    renderFallbackSection();
    renderPresetEditor();
    renderUsersSection();
  });

  $('deletePresetBtn').addEventListener('click', () => {
    const preset = draftConfig.profiles.find((p) => p.id === selectedPresetId);
    if (!preset || preset.builtIn) return;
    draftConfig.profiles = draftConfig.profiles.filter((p) => p.id !== preset.id);
    if (draftConfig.defaultProfileId === preset.id) draftConfig.defaultProfileId = 'household-default';
    if (draftConfig.parentalFallback.kidsProfileId === preset.id) draftConfig.parentalFallback.kidsProfileId = 'kids';
    if (draftConfig.parentalFallback.teensProfileId === preset.id) draftConfig.parentalFallback.teensProfileId = 'teens';
    for (const [uid, assignment] of Object.entries(draftConfig.users)) {
      if (assignment?.mode === 'profile' && assignment.profileId === preset.id) {
        delete draftConfig.users[uid];
      }
    }
    selectedPresetId = 'kids';
    markDirty(true);
    renderFallbackSection();
    renderPresetEditor();
    renderUsersSection();
  });

  $('resetPresetsBtn').addEventListener('click', async () => {
    if (busy) return;
    if (!resetArmed) {
      resetArmed = true;
      $('resetPresetsBtn').textContent = 'Click again to confirm reset';
      setStatus(dirty
        ? 'Resetting built-in presets will discard unsaved edits and immediately update live presets. Click again to confirm.'
        : 'Click again to reset the four built-in presets back to defaults.');
      resetArmTimer = setTimeout(() => {
        disarmReset();
        setStatus('');
      }, 6000);
      return;
    }
    disarmReset();
    setBusy(true);
    setStatus('Resetting built-in presets…');
    try {
      const headers = serverState?.revision ? { 'X-Cleanyfin-Profiles-Rev': serverState.revision } : {};
      const res = await marking('profiles/reset-presets', { method: 'POST', headers });
      if (res.status === 401) {
        location.reload();
        return;
      }
      if (res.status === 409 && res.refusal === 'StaleRevision') {
        setStatus('Another administrator saved changes since this page loaded. Reload the page before resetting.', true);
        return;
      }
      if (res.status !== 200 || !res.body) {
        setStatus(`Could not reset built-in presets (${res.refusal ?? `HTTP ${res.status}`}).`, true);
        return;
      }
      serverState = res.body;
      draftConfig = cloneConfig(serverState.config);
      draftConfig.users = draftConfig.users ?? {};
      renderAdminWorkspace();
      setStatus('Built-in presets reset to defaults.');
    } catch (err) {
      setStatus(err instanceof TypeError ? 'Cannot reach the server. Check your connection and try again.' : `Could not reset built-in presets: ${err.message}`, true);
    } finally {
      setBusy(false);
    }
  });

  $('saveProfilesBtn').addEventListener('click', async () => {
    if (busy) return;
    for (const p of draftConfig.profiles) {
      p.name = String(p.name ?? '').trim();
      if (!p.name) {
        setStatus('Every profile needs a non-empty display name before saving.', true);
        return;
      }
    }
    setBusy(true);
    setStatus('Saving profile settings…');
    try {
      const headers = serverState?.revision ? { 'X-Cleanyfin-Profiles-Rev': serverState.revision } : {};
      const res = await marking('profiles/config', { method: 'PUT', body: draftConfig, headers });
      if (res.status === 401) {
        location.reload();
        return;
      }
      if (res.status === 409 && res.refusal === 'StaleRevision') {
        setStatus('Another administrator saved changes since this page loaded. Reload the page so you do not overwrite their updates.', true);
        return;
      }
      if (res.status !== 200 || !res.body) {
        setStatus(`Could not save profile settings (${res.refusal ?? `HTTP ${res.status}`}).`, true);
        return;
      }
      serverState = res.body;
      draftConfig = cloneConfig(serverState.config);
      draftConfig.users = draftConfig.users ?? {};
      renderAdminWorkspace();
      setStatus('Profile settings saved. New rules apply the next time each viewer starts playback.');
    } catch (err) {
      setStatus(err instanceof TypeError ? 'Cannot reach the server. Check your connection and try again.' : `Could not save profile settings: ${err.message}`, true);
    } finally {
      setBusy(false);
    }
  });
}

window.addEventListener('beforeunload', (e) => {
  if (!dirty) return;
  e.preventDefault();
  e.returnValue = '';
});

$('signOutBtn').addEventListener('click', async () => {
  await signOut();
  location.reload();
});

wireAdminControls();

loginForm('Profiles browser', (s) => {
  $('who').textContent = s.name;
  loadState();
});
