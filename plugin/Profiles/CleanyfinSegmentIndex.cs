using System;
using System.Collections.Concurrent;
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
    [property: JsonPropertyName("source")] string Source);

/// <summary>
/// Per-item index of segments emitted by <see cref="CleanyfinSegmentProvider"/>. Stored atomically under
/// <c>{MarkingRoot}/segment-index/{itemId}.json</c> with a bounded in-memory cache. When an item has no index file yet
/// (for example immediately after upgrading the plugin before rescanning), household published snapshots are read
/// lazily so household marks filter per viewer right away.
/// </summary>
public sealed class CleanyfinSegmentIndex
{
    internal const string DirectoryName = "segment-index";
    internal const int MaxIndexFileBytes = 512 * 1024;
    internal const int MaxMemoryEntries = 4096;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Func<string?> _rootProvider;
    private readonly HouseholdSnapshots _household;
    private readonly ILogger<CleanyfinSegmentIndex>? _logger;
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<ClassifiedSegment>> _cache = new();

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
        CachePut(itemId, copy);

        var root = _rootProvider();
        if (string.IsNullOrEmpty(root))
            return;

        try
        {
            var dir = Path.Combine(root, DirectoryName);
            if (!PrivateTree.LinkFree(dir, root))
                return;
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, itemId.ToString("N") + ".json");
            if (!PrivateTree.LinkFree(path, root))
                return;
            var payload = new IndexDocument(1, copy);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            if (bytes.Length > MaxIndexFileBytes)
                return;
            PluginMarkingStore.WriteAtomic(path, bytes);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "cleanyfin: failed to persist segment classification index for {ItemId}", itemId);
        }
    }

    /// <summary>Removes any cached/persisted segment classification for <paramref name="itemId"/>.</summary>
    internal void Remove(Guid itemId)
    {
        if (itemId == Guid.Empty)
            return;

        _cache.TryRemove(itemId, out _);
        var root = _rootProvider();
        if (string.IsNullOrEmpty(root))
            return;

        try
        {
            var path = Path.Combine(root, DirectoryName, itemId.ToString("N") + ".json");
            if (PrivateTree.LinkFree(path, root) && File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "cleanyfin: failed to remove segment classification index for {ItemId}", itemId);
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

        if (_cache.TryGetValue(itemId, out var cached))
            return cached;

        var fromDisk = TryLoadFromDisk(itemId);
        if (fromDisk is not null)
        {
            CachePut(itemId, fromDisk);
            return fromDisk;
        }

        // Pre-upgrade fallback: reconstruct household snapshot metadata lazily so household-marked movies filter per viewer immediately.
        var fromHousehold = TryReadHouseholdFallback(itemId, item, config);
        if (fromHousehold is not null)
            return fromHousehold;

        return null;
    }

    private IReadOnlyList<ClassifiedSegment>? TryLoadFromDisk(Guid itemId)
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
            return doc is { Version: 1, Segments: not null } ? doc.Segments : null;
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
        var accepted = CleanyfinSegmentProvider.AcceptClassified(
            itemId,
            snapshot.Annotations.Select(a => new CleanyfinSegmentProvider.ApiSegment
            {
                StartMs = a.StartMs,
                EndMs = a.EndMs,
                Category = a.Category,
                Severity = a.Severity,
                Action = a.Action,
            }),
            item?.RunTimeTicks,
            categories,
            type,
            source: "household",
            actions: CleanyfinSegmentProvider.LocalSkipActions);

        return accepted.Count == 0 ? null : accepted.Select(x => x.Classified).ToArray();
    }

    private void CachePut(Guid itemId, IReadOnlyList<ClassifiedSegment> value)
    {
        if (_cache.Count >= MaxMemoryEntries && !_cache.ContainsKey(itemId))
            _cache.Clear();
        _cache[itemId] = value;
    }

    private sealed record IndexDocument(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("segments")] ClassifiedSegment[] Segments);
}
