using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Cleanyfin.Marking;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>Lightweight projection of a Jellyfin playback session for server-side quick capture.</summary>
internal sealed record PlayingSessionSnapshot(
    string SessionId,
    Guid UserId,
    string DeviceId,
    string DeviceName,
    string ItemId,
    string MediaSourceId,
    long PositionMs,
    long RuntimeMs,
    bool IsPaused,
    DateTimeOffset? LastPlaybackCheckIn,
    bool PositionAlreadyAdvanced = false);

/// <summary>
/// Ephemeral per-user TV-to-phone handoff intent. Deliberately omits the title name so <c>GET /handoff</c> always
/// re-checks item visibility and resolves the name fresh (never leaking revoked or filtered titles).
/// </summary>
internal sealed record TvHandoffIntent(
    string ItemId,
    long AtMs,
    string? CaptureRef,
    string? DeviceName,
    string Author,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

/// <summary>Result of resolving an active TV session and building an honest <c>capture-v1</c> server-side.</summary>
internal sealed record QuickCapturePlan(
    string? Refusal,
    int StatusCode,
    PlayingSessionSnapshot? Session,
    Capture? Capture,
    long AtMs);

/// <summary>
/// In-memory per-user TV-to-phone handoff state (3-minute TTL) and per-user quick-capture rate limiter (15/min).
/// Keyed strictly by <see cref="Guid"/> user id so intents never leak across household members or admins.
/// </summary>
public sealed class TvHandoffStore
{
    internal static readonly TimeSpan HandoffTtl = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);
    internal const int MaxRequestsPerMinute = 15;

    private readonly object _gate = new();
    private readonly Dictionary<Guid, TvHandoffIntent> _handoffs = new();
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> _rates = new();

    internal bool TryAllowRate(Guid userId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_rates.TryGetValue(userId, out var q))
            {
                q = new Queue<DateTimeOffset>();
                _rates[userId] = q;
            }

            var cutoff = now - RateWindow;
            while (q.Count > 0 && q.Peek() <= cutoff)
            {
                q.Dequeue();
            }

            if (q.Count >= MaxRequestsPerMinute)
            {
                return false;
            }

            q.Enqueue(now);
            return true;
        }
    }

    internal void SetHandoff(Guid userId, TvHandoffIntent intent)
    {
        lock (_gate)
        {
            _handoffs[userId] = intent;
        }
    }

    internal TvHandoffIntent? GetHandoff(Guid userId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_handoffs.TryGetValue(userId, out var intent))
            {
                return null;
            }

            if (now >= intent.ExpiresAtUtc)
            {
                _handoffs.Remove(userId);
                return null;
            }

            return intent;
        }
    }

    internal void ClearHandoff(Guid userId)
    {
        lock (_gate)
        {
            _handoffs.Remove(userId);
        }
    }
}

/// <summary>
/// Pure server-side session disambiguation (C-11) and honest <c>capture-v1</c> construction for TV remote quick-mark.
/// </summary>
internal static class QuickCapture
{
    internal static readonly TimeSpan StaleThreshold = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan PausedStaleThreshold = TimeSpan.FromMinutes(5);
    internal const long ReactionMs = 5_000;
    internal const long AfterMs = 1_500;
    internal const long MaxWindowMs = 600_000;
    internal const long DedupeBucketSeconds = 2;

    /// <summary>
    /// Uses the player's own last report when <paramref name="clock"/> has one. Otherwise the session position stands as
    /// is: Jellyfin advances <c>PlayState.PositionTicks</c> by +1 s/s without updating <c>LastPlaybackCheckIn</c>, so
    /// adding the check-in age on top would count the elapsed time twice.
    /// </summary>
    internal static PlayingSessionSnapshot WithPlayerReport(PlayingSessionSnapshot session, TvPlaybackClock? clock) =>
        clock?.TryGetLatestForSession(session.SessionId, session.UserId, Guid.Parse(session.ItemId)) is { } report
            ? session with { PositionMs = report.PositionMs, LastPlaybackCheckIn = DateTimeOffset.FromUnixTimeMilliseconds(report.ReportedAtMs) }
            : session with { PositionAlreadyAdvanced = true };

    /// <summary>
    /// Picks the playing sessions a TV request may act on. A caller always gets their own playback. With
    /// <paramref name="anyViewer"/>, an administrator also gets whoever is watching on the one named TV, so a shared TV
    /// works when the family switches accounts. The name is required for that, so another room is never picked by accident.
    /// </summary>
    internal static (string? Refusal, IReadOnlyList<PlayingSessionSnapshot> Matches) Candidates(
        IReadOnlyList<PlayingSessionSnapshot> sessions,
        Guid userId,
        string? deviceId,
        string? deviceName,
        bool anyViewer,
        Func<bool> isAdmin,
        DateTimeOffset nowUtc)
    {
        var here = sessions
            .Where(s => !string.IsNullOrWhiteSpace(s.ItemId))
            .Where(s => deviceId is null || string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            .Where(s => deviceName is null || string.Equals(s.DeviceName?.Trim(), deviceName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var own = here.Where(s => s.UserId == userId).ToArray();
        if (!anyViewer)
            return (own.Length == 0 ? "NoActiveSession" : null, own);
        if (!isAdmin())
            return (own.Length == 0 ? "AdminRequired" : null, own);
        if (deviceId is null && deviceName is null)
            return (own.Length > 0 ? null : here.Length > 0 ? "DeviceNameRequired" : "NoActiveSession", own);

        // A player that crashed or switched accounts can leave its old session behind for a while.
        var live = here.Length > 1 ? here.Where(s => !IsStale(s, nowUtc)).ToArray() : here;
        var matches = live.Length > 0 ? live : here;

        // On the same physical player (DeviceId), a paused leftover cannot be active alongside an unpaused session.
        if (matches.Length > 1)
        {
            var playingDevices = matches
                .Where(s => !s.IsPaused && !string.IsNullOrEmpty(s.DeviceId))
                .Select(s => s.DeviceId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (playingDevices.Count > 0)
                matches = matches.Where(s => !s.IsPaused || !playingDevices.Contains(s.DeviceId)).ToArray();
        }

        // Two TVs can share a default name. The caller's own playback then wins, as it did before this setting existed.
        if (matches.Length > 1 && matches.Where(s => s.UserId == userId).ToArray() is { Length: 1 } mine)
            matches = mine;
        return (matches.Length == 0 ? "NoActiveSession" : null, matches);
    }

    private static bool IsStale(PlayingSessionSnapshot s, DateTimeOffset nowUtc) =>
        s.LastPlaybackCheckIn is not { } at || nowUtc - at > (s.IsPaused ? PausedStaleThreshold : StaleThreshold);

    internal static QuickCapturePlan SelectAndBuild(
        IReadOnlyList<PlayingSessionSnapshot> sessions,
        Guid userId,
        string actor,
        string serverRef,
        QuickCaptureRequest request,
        DateTimeOffset nowUtc,
        Func<bool>? isAdmin = null)
    {
        var (refusal, matches) = Candidates(sessions, userId, request.DeviceId, request.DeviceName, request.AnyViewer,
            isAdmin ?? (() => false), nowUtc);
        if (refusal is not null)
        {
            return new QuickCapturePlan(refusal, 409, null, null, 0);
        }

        if (matches.Count > 1)
        {
            return new QuickCapturePlan("AmbiguousSession", 409, null, null, 0);
        }

        var active = matches[0];
        if (active.LastPlaybackCheckIn is not { } reportedAt)
        {
            return new QuickCapturePlan("StaleSession", 409, active, null, 0);
        }

        var age = nowUtc - reportedAt;
        var threshold = active.IsPaused ? PausedStaleThreshold : StaleThreshold;
        if (age > threshold)
        {
            return new QuickCapturePlan("StaleSession", 409, active, null, 0);
        }

        var ageMs = age.TotalMilliseconds <= 0 ? 0L : (long)Math.Round(age.TotalMilliseconds);
        var posMs = Math.Max(0L, active.PositionMs);
        var atMs = active.IsPaused || active.PositionAlreadyAdvanced ? posMs : posMs + ageMs;
        if (active.RuntimeMs > 0 && atMs > active.RuntimeMs)
        {
            atMs = active.RuntimeMs;
        }

        // Paused playback does not drift with report age, so only widen for report age while playing.
        var beforeMs = active.IsPaused ? ReactionMs : Math.Min(MaxWindowMs, ReactionMs + ageMs);
        var captureRef = DeterministicRef(userId, active.SessionId, active.ItemId, nowUtc);
        var capture = new Capture(
            captureRef,
            nowUtc,
            actor,
            "hotkey",
            new CaptureTarget(serverRef, active.ItemId, string.IsNullOrWhiteSpace(active.MediaSourceId) ? active.ItemId : active.MediaSourceId),
            new CaptureClock("source", null),
            "point",
            atMs,
            null,
            new CaptureWindow(beforeMs, AfterMs),
            new ObservedPosition(posMs, reportedAt.ToUniversalTime(), active.IsPaused),
            request.Category,
            null);

        return new QuickCapturePlan(null, 200, active, capture, atMs);
    }

    /// <summary>Deterministic 2-second bucket ref so retries and remote double-taps deduplicate cleanly.</summary>
    internal static string DeterministicRef(Guid userId, string sessionId, string itemId, DateTimeOffset nowUtc)
    {
        var bucket = nowUtc.ToUnixTimeSeconds() / DedupeBucketSeconds;
        var input = $"{userId:N}|{sessionId}|{itemId}|{bucket}";
        var hex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        return "cap:tv:" + hex[..24];
    }
}
