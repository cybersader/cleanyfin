using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.AuthRange;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>What reading one item's household snapshot found: the snapshot, or why none is used.</summary>
internal sealed record HouseholdSnapshotRead(AcceptedAnnotationSnapshot? Snapshot, string? Refusal)
{
    internal static HouseholdSnapshotRead No(string refusal) => new(null, refusal);
}

/// <summary>
/// Reads a published household snapshot (<c>snapshots/&lt;item&gt;.json</c> in the shelf root) for native Jellyfin
/// segments, and only after checking it against the verified household marking record (C-4): its exact bytes must be
/// the digest of a <c>snapshot.publish</c> event in an intact audit chain (not followed by a
/// <c>snapshot.publish-failed</c> for the same revision), it must name that event's revision and this item, and it must
/// not have expired. Anything else (missing, unreadable, linked, unaudited, tampered, expired, another item) is no
/// snapshot. Never throws.
/// </summary>
internal sealed class HouseholdSnapshots(Func<string?> shelfRoot, Func<string?> markingRoot, TimeProvider clock)
{
    internal const string Absent = "Absent", Unreadable = "Unreadable", AuditUnreadable = "AuditUnreadable",
        Unaudited = "Unaudited", Invalid = "Invalid", OtherItem = "OtherItem", Expired = "Expired";

    internal static HouseholdSnapshots ForPlugin() => new(
        () => Plugin.Instance?.ShelfRoot,
        () => Plugin.Instance is null ? null : HouseholdMarking.Root,
        TimeProvider.System);

    /// <param name="verified">The household record's events when the caller has just verified them; else they are read here.</param>
    internal HouseholdSnapshotRead Read(Guid itemId, IReadOnlyList<AuditEvent>? verified = null)
    {
        try
        {
            return ReadChecked(itemId.ToString("N"), verified);
        }
        catch (StoreUnreadable)
        {
            return HouseholdSnapshotRead.No(AuditUnreadable);
        }
        catch (Exception)
        {
            // Never into a library scan: anything else unexpected is simply no household snapshot.
            return HouseholdSnapshotRead.No(Unreadable);
        }
    }

    private HouseholdSnapshotRead ReadChecked(string item, IReadOnlyList<AuditEvent>? verified)
    {
        var shelf = shelfRoot();
        var marking = markingRoot();
        if (string.IsNullOrEmpty(shelf) || string.IsNullOrEmpty(marking))
            return HouseholdSnapshotRead.No(Absent);
        var path = Path.Combine(shelf, "snapshots", item + ".json");
        if (!PrivateTree.LinkFree(path, shelf))
            return HouseholdSnapshotRead.No(Unreadable);
        // The marking lock: the record and the file are read as one consistent state, never mid-publish.
        lock (HouseholdMarking.Lock)
        {
            if (!File.Exists(path))
                return HouseholdSnapshotRead.No(Absent);
            byte[] bytes;
            using (var s = File.OpenRead(path))
            {
                if (s.Length is <= 0 or > ResolverInputReader.MaxDocumentBytes)
                    return HouseholdSnapshotRead.No(Unreadable);
                bytes = new byte[s.Length];
                s.ReadExactly(bytes);
            }
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));

            // No record means nothing was ever published through it; a snapshot without one is not used.
            if (!Directory.Exists(marking))
                return HouseholdSnapshotRead.No(Unaudited);
            var events = verified;
            if (events is null)
            {
                var store = new PluginMarkingStore(marking); // verifies the chain, its head and every record line
                var log = AuditLog.Verify(store.AuditLines());
                if (!log.Accepted)
                    return HouseholdSnapshotRead.No(AuditUnreadable);
                events = log.Value!;
            }
            var publish = events.LastOrDefault(e => e.Type == AuditTypes.SnapshotPublish && e.Digest == digest);
            if (publish is null || events.Any(e => e.Seq > publish.Seq && e.Type == AuditTypes.SnapshotPublishFailed &&
                    e.Subject == publish.Subject && e.Digest == digest))
                return HouseholdSnapshotRead.No(Unaudited);

            var parsed = ResolverInputReader.ParseSnapshot(bytes);
            if (parsed.Value is not { } snapshot || snapshot.SnapshotRev != publish.Subject)
                return HouseholdSnapshotRead.No(Invalid);
            if (snapshot.Binding.ItemId != item)
                return HouseholdSnapshotRead.No(OtherItem);
            if (clock.GetUtcNow() >= snapshot.ExpiresAt)
                return HouseholdSnapshotRead.No(Expired);
            return new(snapshot, null);
        }
    }
}
