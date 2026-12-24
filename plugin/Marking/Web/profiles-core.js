// Pure helpers for the per-viewer profiles page (no DOM dependencies).

export const CATEGORY_LABELS = {
  profanity: 'Profanity',
  sexual_dialogue: 'Sexual dialogue',
  sex_scene: 'Sex scenes',
  nudity: 'Nudity',
  violence: 'Violence',
  gore: 'Gore',
  disturbing: 'Disturbing content',
  substance_use: 'Substance use',
  crude: 'Crude humor',
};

export const SEVERITY_OPTIONS = [
  { value: 0, label: '0, all (including info)' },
  { value: 1, label: '1, mild and above' },
  { value: 2, label: '2, strong and above' },
  { value: 3, label: '3, extreme only' },
];

export const CORE_CATEGORIES = Object.keys(CATEGORY_LABELS);

export function categoryLabel(category) {
  return CATEGORY_LABELS[category] ?? category;
}

export function severityShort(level) {
  switch (level) {
    case 0: return 'all (0+)';
    case 1: return 'mild+ (1+)';
    case 2: return 'strong+ (2+)';
    case 3: return 'extreme (3)';
    default: return String(level);
  }
}

export function formatParentalRating(score) {
  if (score === null || score === undefined) return 'No Jellyfin rating limit';
  const hint = score === 0 ? 'G / TV-G'
    : score <= 7 ? 'TV-Y7'
    : score <= 10 ? 'PG / TV-PG'
    : score <= 13 ? 'PG-13'
    : score <= 14 ? 'TV-14'
    : score <= 17 ? 'R / TV-MA'
    : 'Adults only';
  return `Jellyfin max rating ${score} (${hint})`;
}

export function normalizeRules(rules) {
  const byCat = new Map((rules ?? []).map((r) => [r.category, r]));
  return CORE_CATEGORIES.map((cat) => {
    const found = byCat.get(cat);
    return found
      ? { category: cat, filter: Boolean(found.filter), minimumSeverity: clampInt(found.minimumSeverity, 0, 3, 1) }
      : { category: cat, filter: false, minimumSeverity: 3 };
  });
}

export function cloneConfig(config) {
  return JSON.parse(JSON.stringify(config));
}

export function clampInt(raw, min, max, fallback) {
  const n = Number.parseInt(String(raw), 10);
  if (Number.isNaN(n)) return fallback;
  return Math.max(min, Math.min(max, n));
}

export function slugifyProfileId(name, existingIds) {
  const base = String(name ?? '')
    .toLowerCase()
    .trim()
    .replace(/[^a-z0-9_-]+/g, '-')
    .replace(/^[^a-z0-9]+/, '')
    .replace(/-+$/, '')
    .slice(0, 40) || 'custom';
  const taken = new Set(existingIds);
  if (!taken.has(base)) return base;
  for (let i = 2; i < 100; i++) {
    const candidate = `${base.slice(0, 44)}-${i}`;
    if (!taken.has(candidate)) return candidate;
  }
  return `${base.slice(0, 38)}-${Date.now().toString(36).slice(-6)}`;
}

/** Mirrors server-side ViewerProfileResolver.Resolve so admins see the exact live effect before clicking Save. */
export function resolveUserPreview(config, user) {
  const byId = new Map((config.profiles ?? []).map((p) => [p.id, p]));
  const assignment = config.users?.[user.userId];
  if (assignment?.mode === 'custom' && Array.isArray(assignment.customRules)) {
    const rules = normalizeRules(assignment.customRules);
    return {
      profileName: 'Custom rules',
      sourceDetail: 'Custom rules assigned to this account',
      isUnfiltered: !rules.some((r) => r.filter),
      rules,
    };
  }
  if (assignment?.mode === 'profile' && assignment.profileId && byId.has(assignment.profileId)) {
    const p = byId.get(assignment.profileId);
    const rules = normalizeRules(p.rules);
    return {
      profileName: p.name,
      sourceDetail: `Assigned explicitly to ${p.name}`,
      isUnfiltered: !rules.some((r) => r.filter),
      rules,
    };
  }

  const fb = config.parentalFallback;
  if (fb?.enabled && user.maxParentalRatingScore !== null && user.maxParentalRatingScore !== undefined) {
    const score = user.maxParentalRatingScore;
    if (score <= fb.kidsMaxScore && byId.has(fb.kidsProfileId)) {
      const p = byId.get(fb.kidsProfileId);
      const rules = normalizeRules(p.rules);
      return {
        profileName: p.name,
        sourceDetail: `Automatic from Jellyfin parental rating (${score} <= ${fb.kidsMaxScore})`,
        isUnfiltered: !rules.some((r) => r.filter),
        rules,
      };
    }
    if (score <= fb.teensMaxScore && byId.has(fb.teensProfileId)) {
      const p = byId.get(fb.teensProfileId);
      const rules = normalizeRules(p.rules);
      return {
        profileName: p.name,
        sourceDetail: `Automatic from Jellyfin parental rating (${score} <= ${fb.teensMaxScore})`,
        isUnfiltered: !rules.some((r) => r.filter),
        rules,
      };
    }
  }

  const def = byId.get(config.defaultProfileId) ?? config.profiles?.[0];
  const rules = normalizeRules(def?.rules);
  return {
    profileName: def?.name ?? 'Household Default',
    sourceDetail: `Household default (${def?.name ?? 'Household Default'})`,
    isUnfiltered: !rules.some((r) => r.filter),
    rules,
  };
}

export function summarizeRules(rules) {
  const norm = normalizeRules(rules);
  const active = norm.filter((r) => r.filter);
  if (active.length === 0) return 'Unfiltered (receives zero Cleanyfin skips)';
  if (active.length === norm.length) {
    const mins = new Set(active.map((r) => r.minimumSeverity));
    if (mins.size === 1) {
      return `Skips all 9 categories at ${severityShort(active[0].minimumSeverity)}`;
    }
    return `Skips all 9 categories (mixed levels)`;
  }
  return `Skips ${active.length} of 9 categories`;
}
