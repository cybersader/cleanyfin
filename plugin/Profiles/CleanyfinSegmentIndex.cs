using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Cleanyfin.AuthRange;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Marking;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Cleanyfin.Profiles;

/// <summary>
/// Metadata describing one Cleanyfin-emitted Media Segment so <see cref="MediaSegmentsActionFilter"/> can distinguish
/// Cleanyfin segments from other providers (such as Intro Skipper) and apply per-viewer category/severity rules.
/// </summary>
internal sealed record ClassifiedSegment(
    [property: JsonPropertyName("startTicks")] long StartTicks,
    [property: JsonPropertyName("endTicks")] long EndTicks,
    [property: JsonPropertyName("type")] MediaSegmentType Type,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("severity")] int? Severity,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("action")] string Action = "skip");

/// <summary>
/// Per-item index of segments emitted by <see cref="CleanyfinSegmentProvider"/>. Stored atomically under
/// <c>{MarkingRoot}/segment-index/{itemId}.json</c> with a bounded in-memory cache serialized under one lock so
/// concurrent playback reads can never overwrite a newer save or restore a removed entry. When an item has no index
/// file yet (for example immediately after upgrading the plugin before rescanning), household published snapshots are
/// read lazily so household marks filter per viewer right away.
/// </summary>
public sealed class CleanyfinSegmentIndex
{
    internal const string DirectoryName = "segment-index";
    internal const int CurrentVersion = 2;
    internal const int MaxIndexFileBytes = 512 * 1024;
    internal const int MaxMemoryEntries = 4096;

    private sealed record CachedEntry(int Version, IReadOnlyList<ClassifiedSegment> Segments);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Func<string?> _rootProvider;
    private readonly HouseholdSnapshots _household;
    private readonly ILogger<CleanyfinSegmentIndex>? _logger;
    private readonly object _lock = new();
    private readonly Dictionary<Guid, CachedEntry> _cache = new();

    public CleanyfinSegmentIndex(ILogger<CleanyfinSegmentIndex>? logger = null)
        : this(() => Plugin.Instance is null ? null : HouseholdMarking.Root, HouseholdSnapshots.ForPlugin(), logger)
    {
    }

    internal CleanyfinSegmentIndex(
        Func<string?> rootProvider,
        HouseholdSnapshots? household = null,
        ILogger<CleanyfinSegmentIndex>? logger = null)
    {
        _rootProvider = rootProvider;
        _household = household ?? new HouseholdSnapshots(() => null, () => null, TimeProvider.System);
        _logger = logger;
    }

    /// <summary>Records the exact set of Cleanyfin segments just produced for <paramref name="itemId"/>.</summary>
    internal void Save(Guid itemId, IReadOnlyList<ClassifiedSegment> segments)
    {
        if (itemId == Guid.Empty)
            return;

        var copy = segments.Count == 0 ? Array.Empty<ClassifiedSegment>() : segments.ToArray();
        var cached = new CachedEntry(CurrentVersion, copy);
        var root = _rootProvider();

        lock (_lock)
        {
            if (string.IsNullOrEmpty(root))
            {
                CachePutLocked(itemId, cached);
                return;
            }

            var dir = Path.Combine(root, DirectoryName);
            var path = Path.Combine(dir, itemId.ToString("N") + ".json");
            try
            {
                if (!PrivateTree.LinkFree(dir, root))
                {
                    CachePutLocked(itemId, cached);
                    return;
                }

                Directory.CreateDirectory(dir);
                if (!PrivateTree.LinkFree(path, root))
                {
                    CachePutLocked(itemId, cached);
                    return;
                }

                var payload = new IndexDocument(CurrentVersion, copy);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
                if (bytes.Length > MaxIndexFileBytes)
                {
                    _logger?.LogWarning("cleanyfin: segment classification index for {ItemId} exceeded {Limit} bytes; dropping stale disk file", itemId, MaxIndexFileBytes);
                    TryDeleteStaleDiskFileLocked(root, path);
                    CachePutLocked(itemId, cached);
                    return;
                }

                PluginMarkingStore.WriteAtomic(path, bytes);
                CachePutLocked(itemId, cached);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "cleanyfin: failed to persist segment classification index for {ItemId}", itemId);
                TryDeleteStaleDiskFileLocked(root, path);
                CachePutLocked(itemId, cached);
            }
        }
    }

    /// <summary>Removes any cached/persisted segment classification for <paramref name="itemId"/>.</summary>
    internal void Remove(Guid itemId)
    {
        if (itemId == Guid.Empty)
            return;

        var root = _rootProvider();
        lock (_lock)
        {
            _cache.Remove(itemId);
            if (string.IsNullOrEmpty(root))
                return;

            var path = Path.Combine(root, DirectoryName, itemId.ToString("N") + ".json");
            try
            {
                if (PrivateTree.LinkFree(path, root) && File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "cleanyfin: failed to remove segment classification index for {ItemId}", itemId);
            }
        }
    }

    /// <summary>
    /// Returns the classified Cleanyfin segments for <paramref name="itemId"/>, or <c>null</c> if this item has never
    /// been indexed by Cleanyfin (and has no published household snapshot).
    /// </summary>
    internal IReadOnlyList<ClassifiedSegment>? GetForItem(Guid itemId, BaseItem? item, PluginConfiguration? config)
    {
        if (itemId == Guid.Empty)
            return null;

        CachedEntry? found = null;
        lock (_lock)
        {
            if (_cache.TryGetValue(itemId, out var cached))
            {
                found = cached;
            }
            else
            {
                var fromDisk = TryLoadFromDiskLocked(itemId);
                if (fromDisk is not null)
                {
                    CachePutLocked(itemId, fromDisk);
                    found = fromDisk;
                }
            }
        }

        if (found is not null)
        {
            // Legacy v1 index files predate mute indexing; merge current household mutes so upgraded installs work immediately.
            if (found.Version < CurrentVersion)
            {
                var fallback = TryReadHouseholdFallback(itemId, item, config);
                if (fallback is { Count: > 0 })
                {
                    var extraMutes = fallback.Where(s => string.Equals(s.Action, CleanyfinSegmentProvider.MuteAction, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (extraMutes.Length > 0)
                    {
                        var merged = new ClassifiedSegment[found.Segments.Count + extraMutes.Length];
                        for (int i = 0; i < found.Segments.Count; i++) merged[i] = found.Segments[i];
                        for (int i = 0; i < extraMutes.Length; i++) merged[found.Segments.Count + i] = extraMutes[i];
                        return merged;
                    }
                }
            }

            return found.Segments;
        }

        // Pre-upgrade fallback: reconstruct household snapshot metadata lazily outside _lock (acquires HouseholdMarking.Lock).
        return TryReadHouseholdFallback(itemId, item, config);
    }

    private CachedEntry? TryLoadFromDiskLocked(Guid itemId)
    {
        var root = _rootProvider();
        if (string.IsNullOrEmpty(root))
            return null;

        var path = Path.Combine(root, DirectoryName, itemId.ToString("N") + ".json");
        try
        {
            if (!PrivateTree.LinkFree(path, root) || !File.Exists(path))
                return null;
            using var fs = File.OpenRead(path);
            if (fs.Length is <= 0 or > MaxIndexFileBytes)
                return null;
            var bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
            var doc = JsonSerializer.Deserialize<IndexDocument>(bytes, JsonOptions);
            return doc is { Version: >= 1 and <= CurrentVersion, Segments: not null }
                ? new CachedEntry(doc.Version, doc.Segments)
                : null;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "cleanyfin: failed to read segment classification index for {ItemId}", itemId);
            return null;
        }
    }

    private IReadOnlyList<ClassifiedSegment>? TryReadHouseholdFallback(Guid itemId, BaseItem? item, PluginConfiguration? config)
    {
        var read = _household.Read(itemId);
        if (read.Snapshot is not { } snapshot)
            return null;

        if (item is not null && !string.IsNullOrEmpty(item.Path) && File.Exists(item.Path)
            && new FileInfo(item.Path).Length != snapshot.Binding.SizeBytes)
        {
            return null;
        }

        var type = CleanyfinSegmentProvider.EffectiveSegmentType(config?.SegmentType);
        var categories = CleanyfinSegmentProvider.ParseCategories(config?.SegmentCategories);
        var apiAnnotations = snapshot.Annotations.Select(a => new CleanyfinSegmentProvider.ApiSegment
        {
            StartMs = a.StartMs,
            EndMs = a.EndMs,
            Category = a.Category,
            Severity = a.Severity,
            Action = a.Action,
        }).ToArray();

        var effectiveTicks = CleanyfinSegmentProvider.HouseholdRunTimeTicks(item?.RunTimeTicks, snapshot.Binding.DurationMs);
        var skips = CleanyfinSegmentProvider.AcceptClassified(
            itemId,
            apiAnnotations,
            effectiveTicks,
            categories,
            type,
            source: "household",
            actions: CleanyfinSegmentProvider.LocalSkipActions,
            classifiedAction: CleanyfinSegmentProvider.SkipAction);

        var mutes = CleanyfinSegmentProvider.AcceptClassified(
            itemId,
            apiAnnotations,
            effectiveTicks,
            categories,
            type,
            source: "household",
            actions: CleanyfinSegmentProvider.LocalMuteActions,
            classifiedAction: CleanyfinSegmentProvider.MuteAction);

        if (skips.Count == 0 && mutes.Count == 0)
            return null;

        var combined = new ClassifiedSegment[skips.Count + mutes.Count];
        int idx = 0;
        foreach (var s in skips) combined[idx++] = s.Classified;
        foreach (var m in mutes) combined[idx++] = m.Classified;
        return combined;
    }

    private void TryDeleteStaleDiskFileLocked(string root, string path)
    {
        try
        {
            if (PrivateTree.LinkFree(path, root) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort stale file cleanup.
        }
    }

    private void CachePutLocked(Guid itemId, CachedEntry value)
    {
        if (_cache.Count >= MaxMemoryEntries && !_cache.ContainsKey(itemId))
            _cache.Clear();
        _cache[itemId] = value;
    }

    private sealed record IndexDocument(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("segments")] ClassifiedSegment[] Segments);
}
