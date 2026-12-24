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
/// silently dropped). Admin API reads/writes are strict, revision-checked, and staged so audit events precede
/// making new rules visible on disk and in memory.
/// </summary>
public sealed class ViewerProfileStore
{
    internal const string FileName = "viewer-profiles-v1.json";
    internal const string DefaultRevision = "default";
    internal const int MaxConfigBytes = 512 * 1024;

    private readonly Func<string?> _rootProvider;
    private readonly ILogger<ViewerProfileStore>? _logger;
    private readonly object _lock = new();

    private string? _cachedPath;
    private DateTime _cachedMtimeUtc;
    private long _cachedLength = -1;
    private ViewerProfilesConfig? _cachedConfig;
    private string? _cachedRevision;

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

                SetCacheLocked(path, info, parsed, Convert.ToHexStringLower(SHA256.HashData(bytes)));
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
    internal ViewerProfilesConfig LoadStrict() => LoadStrictWithRevision().Config;

    /// <summary>Strict read returning the current configuration along with its optimistic-concurrency revision token.</summary>
    internal (ViewerProfilesConfig Config, string Revision) LoadStrictWithRevision()
    {
        var root = RequireRoot();
        var path = Path.Combine(root, FileName);
        lock (_lock)
        {
            if (!PrivateTree.LinkFree(path, root))
                throw new StoreUnreadable(PluginMarkingStore.LinkInStore);
            if (!File.Exists(path))
                return (ViewerProfileResolver.DefaultConfig(), DefaultRevision);

            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxConfigBytes)
                throw new StoreUnreadable("ViewerProfilesInvalid");

            if (_cachedConfig is not null
                && _cachedRevision is not null
                && string.Equals(_cachedPath, path, StringComparison.Ordinal)
                && _cachedMtimeUtc == info.LastWriteTimeUtc
                && _cachedLength == info.Length)
            {
                return (_cachedConfig, _cachedRevision);
            }

            var bytes = ReadBounded(path);
            var (parsed, _) = ViewerProfileResolver.ParseJson(bytes);
            if (parsed is null)
                throw new StoreUnreadable("ViewerProfilesInvalid");

            var rev = Convert.ToHexStringLower(SHA256.HashData(bytes));
            SetCacheLocked(path, info, parsed, rev);
            return (parsed, rev);
        }
    }

    /// <summary>
    /// Validates and stages a new configuration to a flushed temp file without making it active yet, so callers can
    /// record the audit event first and then call <see cref="StagedProfileWrite.Commit"/> to atomically rename and
    /// update the in-memory cache. Disposing without committing removes the temp file cleanly.
    /// </summary>
    internal (StagedProfileWrite? Staged, string? Error) StageSave(ViewerProfilesConfig candidate)
    {
        var (normalized, error) = ViewerProfileResolver.ValidateAndNormalize(candidate);
        if (normalized is null)
            return (null, error);

        var bytes = ViewerProfileResolver.Serialize(normalized);
        if (bytes.Length > MaxConfigBytes)
            return (null, "LimitExceeded");

        var root = RequireRoot();
        var path = Path.Combine(root, FileName);
        lock (_lock)
        {
            if (!PrivateTree.LinkFree(root, root))
                throw new StoreUnreadable(PluginMarkingStore.LinkInStore);
            Directory.CreateDirectory(root);
            if (!PrivateTree.LinkFree(path, root))
                throw new StoreUnreadable(PluginMarkingStore.LinkInStore);
        }

        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                f.Write(bytes);
                f.Flush(true);
            }

            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            return (new StagedProfileWrite(this, root, path, tmp, normalized, digest), null);
        }
        catch
        {
            if (created && File.Exists(tmp))
                File.Delete(tmp);
            throw;
        }
    }

    /// <summary>Validates, atomically saves, and returns the saved config plus its SHA-256 hex digest.</summary>
    internal (ViewerProfilesConfig? Config, string? Digest, string? Error) Save(ViewerProfilesConfig candidate)
    {
        var (staged, error) = StageSave(candidate);
        if (staged is null)
            return (null, null, error);

        using (staged)
        {
            staged.Commit();
            return (staged.Config, staged.Digest, null);
        }
    }

    internal void CommitStaged(string root, string path, string tmp, ViewerProfilesConfig config, string digest)
    {
        lock (_lock)
        {
            if (!PrivateTree.LinkFree(path, root))
                throw new StoreUnreadable(PluginMarkingStore.LinkInStore);
            File.Move(tmp, path, overwrite: true);
            var info = new FileInfo(path);
            SetCacheLocked(path, info, config, digest);
        }
    }

    internal sealed class StagedProfileWrite(
        ViewerProfileStore owner,
        string root,
        string path,
        string tmpPath,
        ViewerProfilesConfig config,
        string digest) : IDisposable
    {
        private bool _committed;

        internal ViewerProfilesConfig Config { get; } = config;
        internal string Digest { get; } = digest;

        internal void Commit()
        {
            if (_committed)
                return;
            owner.CommitStaged(root, path, tmpPath, Config, Digest);
            _committed = true;
        }

        public void Dispose()
        {
            if (!_committed && File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); }
                catch { /* best-effort temp cleanup */ }
            }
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

    private void SetCacheLocked(string path, FileInfo info, ViewerProfilesConfig config, string revision)
    {
        _cachedPath = path;
        _cachedMtimeUtc = info.LastWriteTimeUtc;
        _cachedLength = info.Length;
        _cachedConfig = config;
        _cachedRevision = revision;
    }

    private void ClearCacheLocked()
    {
        _cachedPath = null;
        _cachedMtimeUtc = default;
        _cachedLength = -1;
        _cachedConfig = null;
        _cachedRevision = null;
    }
}
