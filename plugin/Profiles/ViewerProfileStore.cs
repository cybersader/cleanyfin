using System;
using System.IO;
using System.Security.Cryptography;
using Jellyfin.Plugin.Cleanyfin.AuthRange;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Cleanyfin.Profiles;

/// <summary>
/// Thread-safe persistent store for <c>viewer-profiles-v1.json</c> inside the plugin's private marking directory.
/// Playback reads use a stat-checked in-memory cache and fail safe (returning null on corruption so skips are not
/// silently dropped). Admin API reads/writes are strict and atomic.
/// </summary>
public sealed class ViewerProfileStore
{
    internal const string FileName = "viewer-profiles-v1.json";
    internal const int MaxConfigBytes = 256 * 1024;

    private readonly Func<string?> _rootProvider;
    private readonly ILogger<ViewerProfileStore>? _logger;
    private readonly object _lock = new();

    private string? _cachedPath;
    private DateTime _cachedMtimeUtc;
    private long _cachedLength = -1;
    private ViewerProfilesConfig? _cachedConfig;

    public ViewerProfileStore(ILogger<ViewerProfileStore>? logger = null)
        : this(() => Plugin.Instance is null ? null : HouseholdMarking.Root, logger)
    {
    }

    internal ViewerProfileStore(Func<string?> rootProvider, ILogger<ViewerProfileStore>? logger = null)
    {
        _rootProvider = rootProvider;
        _logger = logger;
    }

    /// <summary>
    /// Fast path for <see cref="MediaSegmentsActionFilter"/>. Returns the default config when no file exists yet, or
    /// <c>null</c> if the file on disk is corrupt, symlinked, or unreadable so playback fails safe (keeps all skips).
    /// </summary>
    internal ViewerProfilesConfig? TryLoadForPlayback()
    {
        var root = _rootProvider();
        if (string.IsNullOrEmpty(root))
            return ViewerProfileResolver.DefaultConfig();

        var path = Path.Combine(root, FileName);
        lock (_lock)
        {
            try
            {
                if (!PrivateTree.LinkFree(path, root))
                {
                    _logger?.LogWarning("cleanyfin: viewer profiles file is linked; failing safe by keeping all skips");
                    ClearCacheLocked();
                    return null;
                }

                if (!File.Exists(path))
                {
                    ClearCacheLocked();
                    return ViewerProfileResolver.DefaultConfig();
                }

                var info = new FileInfo(path);
                if (info.Length is <= 0 or > MaxConfigBytes)
                {
                    _logger?.LogWarning("cleanyfin: viewer profiles file has invalid size ({Size}); failing safe", info.Length);
                    ClearCacheLocked();
                    return null;
                }

                if (_cachedConfig is not null
                    && string.Equals(_cachedPath, path, StringComparison.Ordinal)
                    && _cachedMtimeUtc == info.LastWriteTimeUtc
                    && _cachedLength == info.Length)
                {
                    return _cachedConfig;
                }

                var bytes = ReadBounded(path);
                var (parsed, err) = ViewerProfileResolver.ParseJson(bytes);
                if (parsed is null)
                {
                    _logger?.LogWarning("cleanyfin: viewer profiles file failed validation ({Error}); failing safe", err);
                    ClearCacheLocked();
                    return null;
                }

                _cachedPath = path;
                _cachedMtimeUtc = info.LastWriteTimeUtc;
                _cachedLength = info.Length;
                _cachedConfig = parsed;
                return parsed;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "cleanyfin: could not read viewer profiles; failing safe by keeping all skips");
                ClearCacheLocked();
                return null;
            }
        }
    }

    /// <summary>Strict read for admin/profile APIs. Throws <see cref="StoreUnreadable"/> if the file is corrupt or linked.</summary>
    internal ViewerProfilesConfig LoadStrict()
    {
        var root = RequireRoot();
        var path = Path.Combine(root, FileName);
        lock (_lock)
        {
            if (!PrivateTree.LinkFree(path, root))
                throw new StoreUnreadable(PluginMarkingStore.LinkInStore);
            if (!File.Exists(path))
                return ViewerProfileResolver.DefaultConfig();

            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxConfigBytes)
                throw new StoreUnreadable("ViewerProfilesInvalid");

            var bytes = ReadBounded(path);
            var (parsed, _) = ViewerProfileResolver.ParseJson(bytes);
            if (parsed is null)
                throw new StoreUnreadable("ViewerProfilesInvalid");

            _cachedPath = path;
            _cachedMtimeUtc = info.LastWriteTimeUtc;
            _cachedLength = info.Length;
            _cachedConfig = parsed;
            return parsed;
        }
    }

    /// <summary>Validates, atomically saves, and returns the saved config plus its SHA-256 hex digest.</summary>
    internal (ViewerProfilesConfig? Config, string? Digest, string? Error) Save(ViewerProfilesConfig candidate)
    {
        var (normalized, error) = ViewerProfileResolver.ValidateAndNormalize(candidate);
        if (normalized is null)
            return (null, null, error);

        var bytes = ViewerProfileResolver.Serialize(normalized);
        if (bytes.Length > MaxConfigBytes)
            return (null, null, "LimitExceeded");

        var root = RequireRoot();
        var path = Path.Combine(root, FileName);
        lock (_lock)
        {
            if (!PrivateTree.LinkFree(root, root))
                throw new StoreUnreadable(PluginMarkingStore.LinkInStore);
            Directory.CreateDirectory(root);
            if (!PrivateTree.LinkFree(path, root))
                throw new StoreUnreadable(PluginMarkingStore.LinkInStore);

            PluginMarkingStore.WriteAtomic(path, bytes);
            var info = new FileInfo(path);
            _cachedPath = path;
            _cachedMtimeUtc = info.LastWriteTimeUtc;
            _cachedLength = info.Length;
            _cachedConfig = normalized;
            return (normalized, Convert.ToHexStringLower(SHA256.HashData(bytes)), null);
        }
    }

    private string RequireRoot()
    {
        var root = _rootProvider();
        if (string.IsNullOrEmpty(root))
            throw new IOException("Plugin configuration directory is unavailable.");
        return root;
    }

    private static byte[] ReadBounded(string path)
    {
        using var fs = File.OpenRead(path);
        if (fs.Length is <= 0 or > MaxConfigBytes)
            throw new StoreUnreadable("ViewerProfilesInvalid");
        var bytes = new byte[fs.Length];
        fs.ReadExactly(bytes);
        return bytes;
    }

    private void ClearCacheLocked()
    {
        _cachedPath = null;
        _cachedMtimeUtc = default;
        _cachedLength = -1;
        _cachedConfig = null;
    }
}
