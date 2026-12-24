using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>
/// Tracks exact server-clock millisecond timestamps from non-automated <see cref="ISessionManager.PlaybackProgress"/>
/// events so the Google TV companion's live muter avoids Jellyfin's synthetic +1 s/s <c>PositionTicks</c> double-count
/// and the whole-second precision limit of HTTP <c>Date</c> headers.
/// </summary>
public sealed class TvPlaybackClock : IDisposable
{
    internal sealed record Sample(
        string SessionId,
        Guid UserId,
        string DeviceName,
        Guid ItemId,
        string ItemName,
        long PositionMs,
        long ReportedAtMs,
        bool Paused,
        long RuntimeMs);

    private readonly ISessionManager? _sessions;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Sample> _bySession = new(StringComparer.Ordinal);

    public TvPlaybackClock(ISessionManager sessions)
        : this(sessions, TimeProvider.System)
    {
    }

    internal TvPlaybackClock(ISessionManager? sessions, TimeProvider clock)
    {
        _sessions = sessions;
        _clock = clock;
        if (_sessions is not null)
        {
            _sessions.PlaybackProgress += OnPlaybackProgress;
            _sessions.PlaybackStopped += OnPlaybackStopped;
            _sessions.SessionEnded += OnSessionEnded;
        }
    }

    /// <summary>Records one client-reported playback progress sample (test seam and event handler).</summary>
    internal void RecordProgress(
        string? sessionId,
        Guid userId,
        string? deviceName,
        Guid itemId,
        string? itemName,
        long? positionTicks,
        bool paused,
        bool isAutomated,
        long? runTimeTicks)
    {
        // Ignore Jellyfin's automated 1-second synthetic timer ticks so position + elapsed is never double-counted.
        if (isAutomated || string.IsNullOrEmpty(sessionId) || userId == Guid.Empty || itemId == Guid.Empty || positionTicks is null or < 0)
            return;

        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var posMs = positionTicks.Value / TimeSpan.TicksPerMillisecond;
        var runtimeMs = runTimeTicks is > 0 ? runTimeTicks.Value / TimeSpan.TicksPerMillisecond : 0L;
        _bySession[sessionId] = new Sample(
            sessionId,
            userId,
            deviceName ?? string.Empty,
            itemId,
            string.IsNullOrWhiteSpace(itemName) ? "current video" : itemName,
            posMs,
            nowMs,
            paused,
            runtimeMs);
    }

    internal void ClearSession(string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId))
            _bySession.TryRemove(sessionId, out _);
    }

    internal Sample? TryGetLatestForSession(string? sessionId, Guid expectedUserId, Guid expectedItemId)
    {
        if (string.IsNullOrEmpty(sessionId))
            return null;
        if (!_bySession.TryGetValue(sessionId, out var sample))
            return null;
        return sample.UserId == expectedUserId && sample.ItemId == expectedItemId ? sample : null;
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        var session = e.Session;
        var item = e.Item;
        if (session is null || item is null)
            return;

        RecordProgress(
            session.Id,
            session.UserId,
            session.DeviceName,
            item.Id,
            item.Name,
            e.PlaybackPositionTicks,
            e.IsPaused,
            e.IsAutomated,
            item.RunTimeTicks);
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e) =>
        ClearSession(e.Session?.Id);

    private void OnSessionEnded(object? sender, SessionEventArgs e) =>
        ClearSession(e.SessionInfo?.Id);

    public void Dispose()
    {
        if (_sessions is not null)
        {
            _sessions.PlaybackProgress -= OnPlaybackProgress;
            _sessions.PlaybackStopped -= OnPlaybackStopped;
            _sessions.SessionEnded -= OnSessionEnded;
        }
    }
}
