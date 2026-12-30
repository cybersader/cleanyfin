using System.Security.Cryptography;
using System.Text;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.AuthRange;
using Jellyfin.Plugin.Cleanyfin.Marking;
using static Marking.Contract.Tests.MarkingTests;

namespace Marking.Contract.Tests;

/// <summary>
/// The record holds what happened, through I/O failures: a capture or mark is durable only after its audit event, a
/// store with an unaudited line is refused by name on open, and a publish whose bytes never landed does not end the
/// record as a success. Faults are real file-system failures (a directory where a file is appended or renamed), run
/// against the CLI's file store and the plugin's store as shipped.
/// </summary>
[Trait("Category", "Marking")]
public class DurabilityTests
{
    public static TheoryData<string> Stores => new() { "file", "plugin" };

    // ---------- captures ----------

    [Theory, MemberData(nameof(Stores))]
    public void AFailedAuditAppendLeavesNoCaptureBehind(string kind)
    {
        var dir = Scratch();
        try
        {
            var store = Open(kind, dir);
            Require(Service(store).AddCapture(Phone[0]));
            var before = store.AuditLines();

            AssertIoFailure(Faulted(Path.Combine(dir, "audit.jsonl"), () => Service(store).AddCapture(Phone[1])));
            // Nothing that is not on disk is remembered either.
            Assert.Null(store.FindCapture(Phone[1].Ref));
            Assert.Equal(before, store.AuditLines());

            var reopened = Open(kind, dir);
            Assert.Null(reopened.FindCapture(Phone[1].Ref));
            Assert.Equal(before, reopened.AuditLines());

            // The offline queue's retry is stored and audited once.
            Require(Service(reopened).AddCapture(Phone[1]));
            var again = Open(kind, dir);
            Assert.NotNull(again.FindCapture(Phone[1].Ref));
            Assert.Single(Events(again), e => e.Type == AuditTypes.CaptureAdd && e.Subject == Phone[1].Ref);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory, MemberData(nameof(Stores))]
    public void ACaptureWriteThatFailsAfterItsEventLeavesAnIntentAndARetryCompletesIt(string kind)
    {
        var dir = Scratch();
        try
        {
            var store = Open(kind, dir);
            Require(Service(store).AddCapture(Phone[0]));

            AssertIoFailure(Faulted(Path.Combine(dir, "captures.jsonl"), () => Service(store).AddCapture(Phone[1])));
            Assert.Null(store.FindCapture(Phone[1].Ref));

            // An event with no capture is the record of a failed write; it loads, and nothing unaudited does.
            var reopened = Open(kind, dir);
            Assert.Null(reopened.FindCapture(Phone[1].Ref));
            Assert.Equal(AuditTypes.CaptureAdd, Events(reopened)[^1].Type);
            Assert.Equal(Phone[1].Ref, Events(reopened)[^1].Subject);

            Require(Service(reopened).AddCapture(Phone[1]));
            var again = Open(kind, dir);
            Assert.NotNull(again.FindCapture(Phone[1].Ref));
            Assert.Null(MarkingAudit.FindUnaudited(again.Captures(), [], Events(again)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory, MemberData(nameof(Stores))]
    public void ABackwardClockStepNeverCorruptsTheAuditChain(string kind)
    {
        var dir = Scratch();
        try
        {
            var store = Open(kind, dir);
            Require(new MarkingService(store, Gov, Tax, new FixedClock(Issued.AddSeconds(5)), store).AddCapture(Phone[0]));

            // Host clock steps back 1 second (e.g., NTP adjustment) before the next write.
            var nextOpen = Open(kind, dir);
            Require(new MarkingService(nextOpen, Gov, Tax, new FixedClock(Issued.AddSeconds(4)), nextOpen).AddCapture(Phone[1]));

            var reopened = Open(kind, dir);
            Assert.Equal(2, reopened.Captures().Count);
            Assert.True(AuditLog.Verify(reopened.AuditLines()).Accepted);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory, MemberData(nameof(Stores))]
    public void ADurableCaptureWithoutItsEventIsRefusedOnOpenByName(string kind)
    {
        var dir = Scratch();
        try
        {
            var store = Open(kind, dir);
            Require(Service(store).AddCapture(Phone[0]));
            // What the old write order left after a crash between the capture and its event, or a line added by hand.
            File.AppendAllText(Path.Combine(dir, "captures.jsonl"),
                Encoding.UTF8.GetString(MarkingDocuments.WriteCapture(Phone[1])) + "\n");

            var (reason, line) = Refusal(kind, dir);
            Assert.Equal(MarkingAudit.UnauditedCapture, reason);
            Assert.Equal(2, line);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------- marks ----------

    [Theory, MemberData(nameof(Stores))]
    public void AnAcceptWhoseMarkWriteFailsIsNotAnAcceptanceAndARetryCompletesIt(string kind)
    {
        var dir = Scratch();
        try
        {
            var store = Open(kind, dir);
            var service = Service(store);
            Require(service.AddCapture(Phone[0]));
            var draft = Require(service.CaptureToDraftMark(Phone[0].Ref, MarkRef, Binding.BindingRev, Parent));
            var edited = Require(service.Edit(draft.Ref, draft.Rev, Golden, Parent));

            AssertIoFailure(Faulted(Path.Combine(dir, "marks.jsonl"), () => service.Accept(edited.Ref, edited.Rev, Parent)));
            Assert.Equal(MarkingService.Proposed, store.FindMark(MarkRef)!.State);

            var reopened = Open(kind, dir);
            Assert.Equal(MarkingService.Proposed, reopened.FindMark(MarkRef)!.State);
            Require(Service(reopened).Accept(edited.Ref, edited.Rev, Parent));
            var again = Open(kind, dir);
            Assert.Equal(MarkingService.Accepted, again.FindMark(MarkRef)!.State);
            Assert.Single(Require(Service(again).Publish(Binding, Parent, "home:review:1")).Snapshot.Annotations);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory, MemberData(nameof(Stores))]
    public void ADurableMarkRevisionWithoutItsEventIsRefusedOnOpenByName(string kind)
    {
        var dir = Scratch();
        try
        {
            var store = Open(kind, dir);
            var service = Service(store);
            Require(service.AddCapture(Phone[0]));
            var draft = Require(service.CaptureToDraftMark(Phone[0].Ref, MarkRef, Binding.BindingRev, Parent));
            var edited = Require(service.Edit(draft.Ref, draft.Rev, Golden, Parent));
            // An accepted state with no mark.accept: the old order's crash window between the mark and its event.
            File.AppendAllText(Path.Combine(dir, "marks.jsonl"),
                Encoding.UTF8.GetString(MarkingDocuments.WriteMark(edited with { State = MarkingService.Accepted })) + "\n");

            var (reason, line) = Refusal(kind, dir);
            Assert.Equal(MarkingAudit.UnauditedMark, reason);
            Assert.Equal(3, line);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void EachEventAccountsForOneLineOnly()
    {
        var (service, store) = Household();
        Require(service.CaptureToDraftMark(Phone[0].Ref, MarkRef, Binding.BindingRev, Parent));
        var events = Events(store);
        var marks = new[] { store.FindMark(MarkRef)! };
        Assert.Null(MarkingAudit.FindUnaudited(store.Captures(), marks, events));
        // The same line twice needs two events.
        var twice = MarkingAudit.FindUnaudited(store.Captures(), [marks[0], marks[0]], events);
        Assert.Equal(MarkingAudit.UnauditedMark, twice!.Reason);
        Assert.Equal(2, twice.Line);
        // A capture line whose event is missing is named too.
        var noCaptureEvents = events.Where(e => e.Type != AuditTypes.CaptureAdd).ToList();
        Assert.Equal(MarkingAudit.UnauditedCapture, MarkingAudit.FindUnaudited(store.Captures(), marks, noCaptureEvents)!.Reason);
    }

    // ---------- publish ----------

    [Theory, MemberData(nameof(Stores))]
    public void APublishWhoseBytesNeverLandedRecordsNoPublish(string kind)
    {
        var dir = Scratch();
        try
        {
            var store = Open(kind, dir);
            var service = Service(store);
            Require(service.AddCapture(Phone[0]));
            Accepted(service, MarkRef, Golden);
            var before = store.AuditLines();

            // The snapshot directory does not exist, so staging the bytes fails before any event.
            var target = new FileSnapshotTarget(Path.Combine(dir, "missing", "snapshot.json"));
            AssertIoFailure(Record.Exception(() => service.Publish(Binding, Parent, "home:review:1", null, target)));

            var reopened = Open(kind, dir);
            Assert.Equal(before, reopened.AuditLines());
            Assert.Equal(AuditTypes.MarkAccept, Events(reopened)[^1].Type);
            Assert.DoesNotContain(Events(reopened), e => e.Type == AuditTypes.SnapshotPublish);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory, MemberData(nameof(Stores))]
    public void APublishWhoseRenameFailsEndsTheRecordOnItsFailure(string kind)
    {
        var dir = Scratch();
        try
        {
            var store = Open(kind, dir);
            var service = Service(store);
            Require(service.AddCapture(Phone[0]));
            Accepted(service, MarkRef, Golden);

            // A directory where the snapshot belongs: the bytes stage, the event is written, the rename fails.
            var snapshots = Path.Combine(dir, "snapshots");
            var destination = Path.Combine(snapshots, "item.json");
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "keep"), "x");
            AssertIoFailure(Record.Exception(() =>
                service.Publish(Binding, Parent, "home:review:1", null, new FileSnapshotTarget(destination))));

            var reopened = Open(kind, dir);
            var events = Events(reopened);
            Assert.Equal(AuditTypes.SnapshotPublishFailed, events[^1].Type);
            Assert.Equal(AuditTypes.SnapshotPublish, events[^2].Type);
            Assert.Equal(events[^2].Subject, events[^1].Subject);
            Assert.Equal(events[^2].Digest, events[^1].Digest);
            Assert.True(SchemaAccepts("audit-event-v1.schema.json", Encoding.UTF8.GetBytes(reopened.AuditLines()[^1])));
            // The staged bytes were cleaned up and nothing replaced the destination.
            Assert.Equal(new[] { "item.json" }, Directory.GetFileSystemEntries(snapshots).Select(p => Path.GetFileName(p)).ToArray());
            Assert.True(Directory.Exists(destination));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory, MemberData(nameof(Stores))]
    public void ASuccessfulPublishLandsExactlyTheRecordedBytes(string kind)
    {
        var dir = Scratch();
        try
        {
            var store = Open(kind, dir);
            var service = Service(store);
            Require(service.AddCapture(Phone[0]));
            Accepted(service, MarkRef, Golden);
            var snapshots = Path.Combine(dir, "snapshots");
            Directory.CreateDirectory(snapshots);
            var destination = Path.Combine(snapshots, "item.json");
            File.WriteAllText(destination, "previous");

            var published = Require(service.Publish(Binding, Parent, "home:review:1", null, new FileSnapshotTarget(destination)));

            var bytes = File.ReadAllBytes(destination);
            Assert.Equal(published.Utf8, bytes);
            var tail = Events(Open(kind, dir))[^1];
            Assert.Equal(AuditTypes.SnapshotPublish, tail.Type);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), tail.Digest);
            Assert.Equal(published.Event.Seq, tail.Seq);
            Assert.Equal(new[] { "item.json" }, Directory.GetFileSystemEntries(snapshots).Select(p => Path.GetFileName(p)).ToArray());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------- private trees and operator symlinks (C-10) ----------

    [Fact]
    public void AMarkingStoreBelowASymlinkedDataDirectoryOpens()
    {
        var dir = Scratch();
        try
        {
            // /var/lib/jellyfin moved to a larger disk and replaced by a symlink.
            var disk = Path.Combine(dir, "disk", "jellyfin");
            Directory.CreateDirectory(disk);
            var dataDir = Path.Combine(dir, "var-lib-jellyfin");
            Directory.CreateSymbolicLink(dataDir, disk);
            var configurations = Path.Combine(dataDir, "plugins", "configurations");
            var root = Path.Combine(configurations, "cleanyfin-marking-v1");

            var store = new PluginMarkingStore(root);
            Require(Service(store).AddCapture(Phone[0]));
            var reopened = new PluginMarkingStore(root);
            Assert.NotNull(reopened.FindCapture(Phone[0].Ref));
            Assert.True(File.Exists(Path.Combine(disk, "plugins", "configurations", "cleanyfin-marking-v1", "audit.jsonl")));

            // The rule the shelf store applies: the plugin-owned tree is checked, the operator's path above it is not.
            var audit = Path.Combine(root, "audit.jsonl");
            Assert.Equal(root, PrivateTree.OwnedRoot(audit, configurations));
            Assert.True(PrivateTree.LinkFree(audit, PrivateTree.OwnedRoot(audit, configurations)!));
            // The previous walk to the file-system root refused this install outright.
            Assert.False(PrivateTree.LinkFree(audit, Path.GetPathRoot(audit)!));
            Assert.Equal(Path.Combine(disk, "plugins", "configurations", "cleanyfin-marking-v1"), PrivateTree.RealPath(root));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ALinkInsideTheMarkingTreeIsStillRefused()
    {
        var dir = Scratch();
        try
        {
            var elsewhere = Path.Combine(dir, "media");
            Directory.CreateDirectory(elsewhere);
            var configurations = Path.Combine(dir, "configurations");

            // A file in the store that is a link.
            var root = Path.Combine(configurations, "cleanyfin-marking-v1");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(elsewhere, "audit.jsonl"), "");
            File.CreateSymbolicLink(Path.Combine(root, "audit.jsonl"), Path.Combine(elsewhere, "audit.jsonl"));
            Assert.Equal(PluginMarkingStore.LinkInStore, Assert.Throws<StoreUnreadable>(() => new PluginMarkingStore(root)).Message);

            // The store's own directory as a link.
            var linkedRoot = Path.Combine(configurations, "linked-marking");
            Directory.CreateSymbolicLink(linkedRoot, elsewhere);
            Assert.Equal(PluginMarkingStore.LinkInStore, Assert.Throws<StoreUnreadable>(() => new PluginMarkingStore(linkedRoot)).Message);

            // A file that becomes a link after the store was opened is refused at the write, and nothing lands there.
            var fresh = Path.Combine(configurations, "fresh-marking");
            var store = new PluginMarkingStore(fresh);
            File.CreateSymbolicLink(Path.Combine(fresh, "captures.jsonl"), Path.Combine(elsewhere, "captures.jsonl"));
            Assert.Equal(PluginMarkingStore.LinkInStore,
                Assert.Throws<StoreUnreadable>(() => Service(store).AddCapture(Phone[0])).Message);
            Assert.False(File.Exists(Path.Combine(elsewhere, "captures.jsonl")));

            // The shelf tree follows the same rule: a linked folder inside it is refused.
            var shelf = Path.Combine(configurations, "cleanyfin-shelves-v1");
            Directory.CreateDirectory(shelf);
            Directory.CreateSymbolicLink(Path.Combine(shelf, "snapshots"), elsewhere);
            var snapshot = Path.Combine(shelf, "snapshots", "item.json");
            Assert.Equal(shelf, PrivateTree.OwnedRoot(snapshot, configurations));
            Assert.False(PrivateTree.LinkFree(snapshot, PrivateTree.OwnedRoot(snapshot, configurations)!));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ThePrivateTreeRuleOnlyAcceptsPathsInsideTheOwnedRoot()
    {
        var dir = Scratch();
        try
        {
            var configurations = Path.Combine(dir, "configurations");
            var root = Path.Combine(configurations, "cleanyfin-marking-v1");
            Directory.CreateDirectory(root);
            Assert.True(PrivateTree.LinkFree(root, root));
            Assert.True(PrivateTree.LinkFree(Path.Combine(root, "not-yet", "audit.jsonl"), root));
            Assert.False(PrivateTree.LinkFree(Path.Combine(configurations, "other", "x"), root));
            Assert.False(PrivateTree.LinkFree(Path.Combine(root, "..", "cleanyfin-marking-v1-evil", "x"), root));
            Assert.False(PrivateTree.LinkFree(root + "-sibling", root));
            Assert.Null(PrivateTree.OwnedRoot(configurations, configurations));
            Assert.Null(PrivateTree.OwnedRoot(Path.Combine(dir, "elsewhere", "x"), configurations));
            Assert.Equal(root, PrivateTree.OwnedRoot(Path.Combine(root, "a", "b"), configurations + Path.DirectorySeparatorChar));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------- helpers ----------

    private static InMemoryMarkingStore Open(string kind, string dir) =>
        kind == "file" ? new FileMarkingStore(dir) : new PluginMarkingStore(dir);

    private static MarkingService Service(InMemoryMarkingStore store) => new(store, Gov, Tax, new FixedClock(Issued), store);

    private static IReadOnlyList<AuditEvent> Events(InMemoryMarkingStore store) => Require(AuditLog.Verify(store.AuditLines()));

    /// <summary>Why a store directory is refused on open, as each store reports it.</summary>
    private static (string Reason, int? Line) Refusal(string kind, string dir)
    {
        if (kind == "file")
        {
            var e = Assert.Throws<UnauditedRecord>(() => new FileMarkingStore(dir));
            return (e.Reason, e.Line);
        }
        var p = Assert.Throws<StoreUnreadable>(() => new PluginMarkingStore(dir));
        return (p.Message, p.Line);
    }

    /// <summary>Runs <paramref name="act"/> with a directory where the file at <paramref name="path"/> is written.</summary>
    private static Exception? Faulted(string path, Action act)
    {
        var aside = path + ".aside";
        var existed = File.Exists(path);
        if (existed)
            File.Move(path, aside);
        Directory.CreateDirectory(path);
        try
        {
            return Record.Exception(act);
        }
        finally
        {
            Directory.Delete(path, true);
            if (existed)
                File.Move(aside, path);
        }
    }

    private static void AssertIoFailure(Exception? e) =>
        Assert.True(e is IOException or UnauthorizedAccessException, e?.ToString() ?? "no exception");
}
