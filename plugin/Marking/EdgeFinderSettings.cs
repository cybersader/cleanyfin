using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.AuthRange;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

internal sealed record EdgeFinderPictureJobSettings(
    bool Enabled,
    string Address,
    string Model,
    string OutsideRule)
{
    internal static EdgeFinderPictureJobSettings Default { get; } = new(false, string.Empty, string.Empty, "never");

    internal bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(Address) && !string.IsNullOrWhiteSpace(Model);
}

internal sealed record EdgeFinderSettingsDocument(EdgeFinderPictureJobSettings Pictures)
{
    internal static EdgeFinderSettingsDocument Default { get; } = new(EdgeFinderPictureJobSettings.Default);
}

/// <summary>
/// Persistent settings and write-only API key storage for the edge finder inside <c>cleanyfin-marking-v1/</c>.
/// The key lives in its own owner-only (0600) file written atomically, and is never returned, logged, audited,
/// or included in exception messages.
/// </summary>
public sealed class EdgeFinderSettingsStore
{
    internal const string SettingsFileName = "edge-finder-settings-v1.json";
    internal const string PicturesKeyFileName = "edge-finder-pictures-v1.key";
    internal const int MaxSettingsBytes = 16 * 1024;
    internal const int MaxKeyBytes = 4096;

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly Func<string?> _rootProvider;

    public EdgeFinderSettingsStore()
        : this(() => Plugin.Instance is null ? null : HouseholdMarking.Root)
    {
    }

    internal EdgeFinderSettingsStore(Func<string?> rootProvider)
    {
        _rootProvider = rootProvider;
    }

    internal (EdgeFinderSettingsDocument Settings, bool HasKey) Load()
    {
        var root = RequireRoot();
        lock (HouseholdMarking.Lock)
        {
            var settingsPath = Path.Combine(root, SettingsFileName);
            var keyPath = Path.Combine(root, PicturesKeyFileName);
            EnsureLinkFree(settingsPath, root);
            EnsureLinkFree(keyPath, root);

            var settings = ReadSettingsLocked(settingsPath);
            var hasKey = HasNonEmptyKeyLocked(keyPath);
            return (settings, hasKey);
        }
    }

    internal (EdgeFinderSettingsDocument Settings, bool HasKey) Save(EdgeFinderSettingsUpdateRequest update)
    {
        var root = RequireRoot();
        var next = new EdgeFinderSettingsDocument(new EdgeFinderPictureJobSettings(
            update.Pictures.Enabled,
            update.Pictures.Address,
            update.Pictures.Model,
            update.Pictures.OutsideRule));

        lock (HouseholdMarking.Lock)
        {
            EnsureLinkFree(root, root);
            Directory.CreateDirectory(root);

            var settingsPath = Path.Combine(root, SettingsFileName);
            var keyPath = Path.Combine(root, PicturesKeyFileName);
            EnsureLinkFree(settingsPath, root);
            EnsureLinkFree(keyPath, root);

            if (update.Pictures.ClearKey)
            {
                if (File.Exists(keyPath))
                    File.Delete(keyPath);
            }
            else if (update.Pictures.ApiKey is { Length: > 0 } newKey)
            {
                WriteAtomicOwnerOnly(keyPath, Encoding.UTF8.GetBytes(newKey));
            }

            PluginMarkingStore.WriteAtomic(settingsPath, SerializeSettings(next));
            return (next, HasNonEmptyKeyLocked(keyPath));
        }
    }

    /// <summary>Reads the write-only pictures API key from disk for an outgoing model call, or null if absent.</summary>
    internal string? ReadPicturesKey()
    {
        var root = RequireRoot();
        lock (HouseholdMarking.Lock)
        {
            var keyPath = Path.Combine(root, PicturesKeyFileName);
            EnsureLinkFree(keyPath, root);
            if (!File.Exists(keyPath))
                return null;

            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(keyPath) & ~PrivateFile) != 0)
            {
                File.SetUnixFileMode(keyPath, PrivateFile);
            }

            try
            {
                using var fs = new FileStream(keyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length is <= 0 or > MaxKeyBytes)
                    throw new StoreUnreadable("EdgeFinderKeyInvalid");
                var bytes = new byte[fs.Length];
                fs.ReadExactly(bytes);
                var text = new UTF8Encoding(false, true).GetString(bytes).Trim();
                if (text.Length == 0 || text.Any(char.IsControl))
                    throw new StoreUnreadable("EdgeFinderKeyInvalid");
                return text;
            }
            catch (DecoderFallbackException)
            {
                throw new StoreUnreadable("EdgeFinderKeyInvalid");
            }
        }
    }

    private static EdgeFinderSettingsDocument ReadSettingsLocked(string path)
    {
        if (!File.Exists(path))
            return EdgeFinderSettingsDocument.Default;

        byte[] bytes;
        using (var fs = File.OpenRead(path))
        {
            if (fs.Length is <= 0 or > MaxSettingsBytes)
                throw new StoreUnreadable("EdgeFinderSettingsInvalid");
            bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
        }

        return ParseStoredSettings(bytes);
    }

    internal static EdgeFinderSettingsDocument ParseStoredSettings(ReadOnlyMemory<byte> utf8)
    {
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(utf8.Span);
            using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 6 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new StoreUnreadable("EdgeFinderSettingsInvalid");

            if (!root.TryGetProperty("version", out var vEl) || !vEl.TryGetInt32(out var version) || version != 1)
                throw new StoreUnreadable("EdgeFinderSettingsInvalid");

            if (!root.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Object ||
                !jobs.TryGetProperty("pictures", out var pic) || pic.ValueKind != JsonValueKind.Object)
                throw new StoreUnreadable("EdgeFinderSettingsInvalid");

            if (!pic.TryGetProperty("enabled", out var enEl) || enEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !pic.TryGetProperty("address", out var addrEl) || addrEl.ValueKind != JsonValueKind.String ||
                !pic.TryGetProperty("model", out var modEl) || modEl.ValueKind != JsonValueKind.String ||
                !pic.TryGetProperty("outsideRule", out var ruleEl) || ruleEl.ValueKind != JsonValueKind.String)
                throw new StoreUnreadable("EdgeFinderSettingsInvalid");

            var enabled = enEl.GetBoolean();
            var address = addrEl.GetString()!.Trim();
            var model = modEl.GetString()!.Trim();
            var rule = ruleEl.GetString()!;

            if (!MarkingRequests.EdgeFinderOutsideRules.Contains(rule, StringComparer.Ordinal))
                throw new StoreUnreadable("EdgeFinderSettingsInvalid");
            if (address.Length > 512 || model.Length > 256 || address.Any(char.IsControl) || model.Any(char.IsControl))
                throw new StoreUnreadable("EdgeFinderSettingsInvalid");
            if (address.Length > 0 && !MarkingRequests.TryNormalizeHttpBaseAddress(address, out address))
                throw new StoreUnreadable("EdgeFinderSettingsInvalid");

            return new EdgeFinderSettingsDocument(new EdgeFinderPictureJobSettings(enabled, address, model, rule));
        }
        catch (StoreUnreadable)
        {
            throw;
        }
        catch (Exception)
        {
            throw new StoreUnreadable("EdgeFinderSettingsInvalid");
        }
    }

    private static byte[] SerializeSettings(EdgeFinderSettingsDocument doc)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);
            w.WriteStartObject("jobs");
            w.WriteStartObject("pictures");
            w.WriteBoolean("enabled", doc.Pictures.Enabled);
            w.WriteString("address", doc.Pictures.Address);
            w.WriteString("model", doc.Pictures.Model);
            w.WriteString("outsideRule", doc.Pictures.OutsideRule);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static bool HasNonEmptyKeyLocked(string keyPath)
    {
        if (!File.Exists(keyPath))
            return false;
        var info = new FileInfo(keyPath);
        return info.Length > 0;
    }

    internal static void WriteAtomicOwnerOnly(string path, byte[] bytes)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = PrivateFile;

            using (var f = new FileStream(tmp, options))
            {
                created = true;
                f.Write(bytes);
                f.Flush(true);
            }

            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tmp, PrivateFile);

            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (created && File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    private static void EnsureLinkFree(string path, string root)
    {
        if (!PrivateTree.LinkFree(path, root))
            throw new StoreUnreadable(PluginMarkingStore.LinkInStore);
    }

    private string RequireRoot()
    {
        var root = _rootProvider();
        if (string.IsNullOrEmpty(root))
            throw new IOException("Plugin configuration directory is unavailable.");
        return root;
    }
}

/// <summary>
/// Separate plain append-only JSONL audit log (<c>edge-finder-audit.jsonl</c>) for outside edge-finder searches.
/// Kept distinct from <c>audit.jsonl</c> so older builds (such as v0.2.0) can still open the household marking store
/// without schema errors. Written with owner-only permissions under <see cref="HouseholdMarking.Lock"/>.
/// </summary>
public sealed class EdgeFinderAuditLog
{
    internal const string FileName = "edge-finder-audit.jsonl";
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly Func<string?> _rootProvider;

    public EdgeFinderAuditLog()
        : this(() => Plugin.Instance is null ? null : HouseholdMarking.Root)
    {
    }

    internal EdgeFinderAuditLog(Func<string?> rootProvider)
    {
        _rootProvider = rootProvider;
    }

    /// <summary>
    /// Appends the pre-send entry with <c>stillsPlanned</c> BEFORE the first still leaves the server.
    /// Throws on any I/O or symlink error so the caller refuses the search and sends nothing.
    /// </summary>
    internal void AppendPlanned(
        string searchId,
        DateTimeOffset at,
        string actor,
        string job,
        string itemId,
        string host,
        int stillsPlanned)
    {
        var line = FormatEntry(searchId, at, actor, job, itemId, host, stillsPlanned: stillsPlanned, stillsSent: null);
        AppendLine(line);
    }

    /// <summary>
    /// Appends the post-send entry with <c>stillsSent</c> after an outside search finishes.
    /// Returns false without throwing if the second write fails so the completed result is still returned.
    /// </summary>
    internal bool TryAppendCompleted(
        string searchId,
        DateTimeOffset at,
        string actor,
        string job,
        string itemId,
        string host,
        int stillsSent)
    {
        try
        {
            var line = FormatEntry(searchId, at, actor, job, itemId, host, stillsPlanned: null, stillsSent: stillsSent);
            AppendLine(line);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void AppendLine(byte[] lineWithNewline)
    {
        var root = _rootProvider();
        if (string.IsNullOrEmpty(root))
            throw new IOException("Plugin configuration directory is unavailable.");

        lock (HouseholdMarking.Lock)
        {
            if (!PrivateTree.LinkFree(root, root))
                throw new StoreUnreadable(PluginMarkingStore.LinkInStore);
            Directory.CreateDirectory(root);

            var path = Path.Combine(root, FileName);
            if (!PrivateTree.LinkFree(path, root))
                throw new StoreUnreadable(PluginMarkingStore.LinkInStore);

            var options = new FileStreamOptions
            {
                Mode = FileMode.Append,
                Access = FileAccess.Write,
                Share = FileShare.Read,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = PrivateFile;

            using var fs = new FileStream(path, options);
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~PrivateFile) != 0)
            {
                File.SetUnixFileMode(path, PrivateFile);
            }

            fs.Write(lineWithNewline);
            fs.Flush(true);
        }
    }

    private static byte[] FormatEntry(
        string searchId,
        DateTimeOffset at,
        string actor,
        string job,
        string itemId,
        string host,
        int? stillsPlanned,
        int? stillsSent)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);
            w.WriteString("searchId", searchId);
            w.WriteString("at", FormatUtc(at));
            w.WriteString("actor", actor);
            w.WriteString("job", job);
            w.WriteString("itemId", itemId);
            w.WriteString("host", host);
            if (stillsPlanned.HasValue)
                w.WriteNumber("stillsPlanned", stillsPlanned.Value);
            if (stillsSent.HasValue)
                w.WriteNumber("stillsSent", stillsSent.Value);
            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    private static string FormatUtc(DateTimeOffset time)
    {
        var utc = time.UtcDateTime;
        var whole = utc.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var fraction = utc.Ticks % TimeSpan.TicksPerSecond;
        return fraction == 0
            ? whole + "Z"
            : whole + "." + fraction.ToString("D7", System.Globalization.CultureInfo.InvariantCulture).TrimEnd('0') + "Z";
    }
}
