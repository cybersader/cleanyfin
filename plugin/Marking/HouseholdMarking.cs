using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Cleanyfin.AuthRange;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>One request's view of the household: a freshly opened store, the governance in force and the service.</summary>
internal sealed record MarkingSession(PluginMarkingStore Store, Governance Governance, string GovernanceSource,
    MarkingService Service, string Actor, ImmutableArray<string> Roles);

/// <summary>
/// The household marking service inside the plugin. Identity is the authenticated Jellyfin user. Default roles come from
/// Jellyfin's administrator flag (administrators are admin + reviewer; everyone else is a viewer who may flag a moment);
/// once <c>governance.json</c> exists it is authoritative. Every request runs under one lock against a store reopened
/// and re-verified from disk.
/// </summary>
internal sealed class HouseholdMarking(IUserManager users, ILibraryManager library, IServerApplicationHost host, Editions editions)
{
    internal const string Directory = "cleanyfin-marking-v1";
    internal static readonly object Lock = new();

    internal static string Root => Path.Combine(Plugin.Instance!.ConfigurationsPath, Directory);
    // A private, atomically replaced household policy flag. Absence means off; corruption never enables it.
    private static string TestFlag => Path.Combine(Root, "test-playback-v1.flag");
    internal static bool TestPlayback => TestPlaybackRevision is not null;
    internal static Guid? TestPlaybackRevision
    {
        get
        {
            ShelfStore.NoLinks(TestFlag);
            try
            {
                using var f = File.OpenRead(TestFlag);
                if (f.Length != 32) return null;
                var b = new byte[32]; f.ReadExactly(b);
                return Guid.TryParseExact(Encoding.ASCII.GetString(b), "N", out var rev) && rev != Guid.Empty ? rev : null;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
    }
    internal static void SetTestPlayback(bool enabled)
    {
        ShelfStore.NoLinks(TestFlag);
        if (!enabled) { File.Delete(TestFlag); return; }
        if (TestPlayback) return;
        var temp = TestFlag + "." + Guid.NewGuid().ToString("N");
        try { using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { f.Write(Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N"))); f.Flush(true); } File.Move(temp, TestFlag, true); }
        finally { File.Delete(temp); }
    }

    internal string ServerRef => host.SystemId;
    internal string ServerVersion => host.ApplicationVersionString;

    internal IReadOnlyList<Jellyfin.Database.Implementations.Entities.User> AllUsers() =>
        users.GetUsers().OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Id).ToArray();

    internal Jellyfin.Database.Implementations.Entities.User? FindUser(Guid id) => users.GetUserById(id);

    internal static string UserRef(Guid id) => "jf:user:" + id.ToString("N");

    internal T Use<T>(Guid user, Func<MarkingSession, T> body)
    {
        lock (Lock)
        {
            var store = new PluginMarkingStore(Root);
            var (governance, source) = LoadGovernance();
            var taxonomy = LoadTaxonomy();
            var actor = UserRef(user);
            var roles = governance.Find(actor)?.Roles ?? [];
            return body(new(store, governance, source, new MarkingService(store, governance, taxonomy, TimeProvider.System, store),
                actor, roles));
        }
    }

    /// <summary>
    /// Whether this person is a household administrator, without opening the marking store: the TV app asks every few
    /// seconds. An unreadable governance file means no, so a damaged file never stops someone's own playback.
    /// </summary>
    internal bool IsAdmin(Guid user)
    {
        try
        {
            return File.Exists(Path.Combine(Root, "governance.json"))
                ? LoadGovernance().Governance.Find(UserRef(user))?.Roles.Contains(Roles.Admin) == true
                : users.GetUserById(user)?.HasPermission(PermissionKind.IsAdministrator) == true;
        }
        catch (Exception e) when (e is StoreUnreadable or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private (Governance Governance, string Source) LoadGovernance()
    {
        var path = Path.Combine(Root, "governance.json");
        ShelfStore.NoLinks(path);
        if (File.Exists(path))
        {
            var parsed = MarkingDocuments.ParseGovernance(ReadBounded(path));
            return (parsed.Value ?? throw new StoreUnreadable("GovernanceInvalid"), "file");
        }
        var members = users.GetUsers().OrderBy(u => u.Id).Select(u => new Member(UserRef(u.Id),
            u.HasPermission(PermissionKind.IsAdministrator) ? [Roles.Admin, Roles.Reviewer] : [Roles.Viewer])).ToImmutableArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', members.Select(m => m.User + "=" + string.Join(',', m.Roles))))))[..16];
        return (new Governance("gov:default:" + digest, members, [], new ApprovalSettings(true, 365)), "jellyfin-default");
    }

    private static Taxonomy LoadTaxonomy()
    {
        var path = Path.Combine(Root, "taxonomy.json");
        ShelfStore.NoLinks(path);
        if (!File.Exists(path))
            return Taxonomy.Empty;
        return MarkingDocuments.ParseTaxonomy(ReadBounded(path)).Value ?? throw new StoreUnreadable("TaxonomyInvalid");
    }

    private static byte[] ReadBounded(string path)
    {
        using var s = File.OpenRead(path);
        if (s.Length is <= 0 or > 1024 * 1024)
            throw new StoreUnreadable("DocumentTooLarge");
        var b = new byte[s.Length];
        s.ReadExactly(b);
        return b;
    }

    /// <summary>The Jellyfin video a caller may see, or null. Shelf pointers are not marking targets.</summary>
    internal Video? Visible(string itemId, Guid user)
    {
        if (!GrantTable<Binding>.IsHandle(itemId) || users.GetUserById(user) is not { } u)
            return null;
        var item = library.GetItemById<Video>(Guid.ParseExact(itemId, "N"), u);
        return item != null && item.IsVisibleStandalone(u) && !Plugin.Instance!.IsShelfPath(item.Path) ? item : null;
    }

    internal bool IsFilteredPointer(string itemId) =>
        GrantTable<Binding>.IsHandle(itemId) && library.GetItemById(Guid.ParseExact(itemId, "N")) is Video v && Plugin.Instance!.IsShelfPath(v.Path);

    /// <summary>Searches visible movies and episodes in the caller's Jellyfin library (never shelf pointers).</summary>
    internal IReadOnlyList<Video> SearchLibrary(Guid user, string? query, int limit)
    {
        if (users.GetUserById(user) is not { } u)
            return [];
        var capped = Math.Clamp(limit, 1, 50);
        var result = library.GetItemsResult(new InternalItemsQuery(u)
        {
            SearchTerm = string.IsNullOrWhiteSpace(query) ? null : query.Trim(),
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true,
            Limit = capped,
            OrderBy = [(ItemSortBy.SortName, SortOrder.Ascending)],
        });
        return result.Items
            .OfType<Video>()
            .Where(v => v.IsVisibleStandalone(u) && !Plugin.Instance!.IsShelfPath(v.Path))
            .ToArray();
    }

    /// <summary>
    /// The exact edition a mark belongs to: full SHA-256 and stream layout of the file's bytes, valid while the file's
    /// change signals are unchanged (<see cref="Editions"/>). A household file is hashed once in the background; until
    /// then this refuses with <c>VerificationPending</c>, so no mark is ever bound to a file whose identity was guessed.
    /// </summary>
    internal SourceBinding Bind(Video video) => editions.Verify(video).Binding(host.SystemId);

    internal EditionStatus EditionStatus(Video video) => editions.Status(video);

    internal static string BindingPrefix(string itemId) => "bind:" + itemId + ":";

    /// <summary>
    /// Where a published snapshot goes: the shelf's <c>snapshots/&lt;item&gt;.json</c>, which the shelf resolver already
    /// reads. <see cref="MarkingService.Publish"/> stages the bytes there before its audit event and renames them into
    /// place after it.
    /// </summary>
    internal static FileSnapshotTarget SnapshotTarget(string itemId)
    {
        var dir = Path.Combine(Plugin.Instance!.ShelfRoot, "snapshots");
        ShelfStore.NoLinks(dir);
        System.IO.Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, itemId + ".json");
        ShelfStore.NoLinks(path);
        return new FileSnapshotTarget(path);
    }

    /// <summary>Atomically replaces a file in one of the plugin's private trees, refusing links inside that tree.</summary>
    internal static void Atomic(string path, byte[] bytes)
    {
        ShelfStore.NoLinks(path);
        PluginMarkingStore.WriteAtomic(path, bytes);
    }

    /// <summary>The review-page timing register: an operator file in the marking folder, else the one built in.</summary>
    internal static byte[] TimingRegister()
    {
        var path = Path.Combine(Root, "review-timing-v1.json");
        ShelfStore.NoLinks(path);
        if (File.Exists(path))
            return ReadBounded(path);
        using var s = typeof(HouseholdMarking).Assembly.GetManifestResourceStream("Cleanyfin.Review.Timing.v1")!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}
