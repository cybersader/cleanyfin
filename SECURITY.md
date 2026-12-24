# Security policy

Report flaws that expose household activity, let someone change another viewer's rules or defeat a server-side access check. Native skips and live muting depend on cooperative players, so a missed skip or mute alone is not evidence of a security defect.

## Reporting a vulnerability

**Please report privately. Do not open a public issue, discussion or pull request for a suspected vulnerability.**

1. Use GitHub's private reporting form:
   [Report a vulnerability](https://github.com/cybersader/cleanyfin/security/advisories/new).
2. If that form is unavailable, open an issue titled only "Security contact request", with no details, and a
   maintainer will reply with a private channel.

Please include:

- the affected component (see [Scope](#scope)) and the commit, branch or release;
- the Jellyfin version and client, if the plugin is involved;
- steps to reproduce, or a proof of concept, using synthetic or test data only;
- the impact as you understand it: what an attacker can do and what they need first.

Do not include real household data, viewing history, access tokens or media files. If a reproduction needs media,
describe it (container, codecs, duration) instead of attaching it.

## What to expect

This is a small volunteer project, so these are targets, not guarantees:

| Step | Target |
| --- | --- |
| Acknowledge your report | within 7 days |
| First assessment (confirmed, needs information, or not a vulnerability) | within 14 days |
| Fix or mitigation for a confirmed high-impact issue | as soon as practical, normally within 90 days |

We will keep you informed, agree a disclosure date with you, and credit you in the advisory unless you prefer not to
be named. Please give us a reasonable chance to ship a fix before disclosing publicly, keep testing to your own
installations, and avoid harm to other people's data or services.

## Scope

In scope, on the `main` branch and the most recent release:

- **Jellyfin plugin** (`plugin/`): the segment provider and its controllers, household marking endpoints and pages,
  filtered playback (auth-range, shelves, pointer files), and the private trees it keeps under Jellyfin's plugin
  configurations folder. Report cross-account leaks in profile settings, native segment responses or mute spans, and any way to retrieve a local review audio preview without signing in, having marking permission and being allowed to see that item. The preview is limited to 15 seconds and must never be stored or sent to a Hub.
- **Android TV companion** (`tv-companion/`): Quick Connect, token storage, accessibility key handling and overlays, phone handoff, exact device targeting for live muting, and recovery of app-owned mutes after a crash. Report a session that can control a different TV or override someone else's mute.
- **Hub server** (`server/`): signed submissions, voting, moderator authorization, takedowns, the private moderation log, public dumps, mirror sync validation, read-only enforcement and storage. Catalog downloads are public. Report unexpected transmission of household library IDs during local matching. Explicit title links, shared marks and calibrations disclose exact release identifiers.
- **Delivery and marking libraries** (`delivery/`): plan resolution, strict document readers, the household marking
  service, its stores and hash-chained audit log, and the marking CLI.
- **PWA** (`pwa/`): the standalone marking app, its token handling and the data it submits.
- Container and CI configuration in this repository (`docker-compose.yml`, `server/Dockerfile`, `.github/workflows/`).

Examples of what we want to hear about: changing a viewer's profile without authorization or bypassing a household's review gate; reading or changing
another user's captures, marks or policy; hiding or forging hub segments or votes at scale; leaking which titles a
household owns or watches beyond what the documentation states; path traversal or symlink escapes from the plugin's
private trees; audit records that claim something that did not happen; and injection or cross-site issues on pages the
plugin serves.

## Non-goals

These are outside the threat model and are not treated as vulnerabilities on their own:

- **A malicious Jellyfin administrator or anyone who controls the server's disk.** The household audit log makes
  accidents and casual edits evident; it is not protection against the person who owns the machine.
- **Viewers deliberately defeating filtering on a device they control**, for example by playing the file outside
  Jellyfin, ignoring native segments or turning off client-side muting. This does not excuse an authorization failure in the plugin.
- **Accuracy of community segment data.** Wrong or missing segments are data quality issues; report them as ordinary
  issues. A way to corrupt data *at scale* or without credentials is in scope.
- **Vulnerabilities in Jellyfin, .NET, Go, browsers or other upstream software**, unless Cleanyfin uses them in an
  unsafe way. Please report those upstream.
- **Denial of service by sheer volume** against a self-hosted hub with no rate limiting configured, unless a small
  number of requests causes it.
- Findings from automated scanners without a demonstrated impact, missing security headers on pages that serve no
  sensitive data, and issues that require a compromised client device.

## Supported versions

Cleanyfin is pre-1.0. Only the latest commit on `main` and the most recent release receive security fixes.
