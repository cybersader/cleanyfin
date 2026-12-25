using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.AuthRange;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>
/// The store could not be read as written: a broken audit chain, a removed head, an unreadable line, a capture or mark
/// with no audit event, or a link inside the store's directory. The message is the refusal name the API returns.
/// </summary>
internal sealed class StoreUnreadable(string reason, int? line = null) : Exception(reason)
{
    internal int? Line { get; } = line;
}

/// <summary>
/// The household marking record (R16) in one private directory under Jellyfin's plugin configurations folder:
/// <c>captures.jsonl</c>, <c>marks.jsonl</c> and the hash-chained <c>audit.jsonl</c>, plus <c>audit.head</c> (count and
/// digest of the newest line) so dropping the newest lines is evident too. Each audit line is flushed before the
/// capture or mark line it records. Everything is re-read and re-verified when the store is opened, including that
/// every capture and mark line has its event; the household service opens it for every request, so an edit on disk is
/// noticed at once. This is evidence of accidents, not protection against whoever controls the disk.
/// No Jellyfin types, so the contract tests compile it as is.
/// </summary>
internal sealed class PluginMarkingStore : InMemoryMarkingStore
{
    /// <summary>Refusal name for a link at or below the store's directory.</summary>
    internal const string LinkInStore = "LinkInStore";

    private readonly string _root, _captures, _marks, _audit, _head;
    private long _count;

    /// <param name="directory">
    /// The store's own directory. It and everything below it must be free of links; its ancestors belong to the
    /// operator and may be links (a data directory moved to another disk).
    /// </param>
    internal PluginMarkingStore(string directory)
    {
        _root = Path.GetFullPath(directory);
        NoLinks(_root);
        Directory.CreateDirectory(_root);
        _captures = Path.Combine(_root, "captures.jsonl");
        _marks = Path.Combine(_root, "marks.jsonl");
        _audit = Path.Combine(_root, "audit.jsonl");
        _head = Path.Combine(_root, "audit.head");
        var audit = ReadLines(_audit);
        var verified = AuditLog.Verify(audit);
        if (!verified.Accepted)
            throw new StoreUnreadable("AuditChainBroken", verified.Line);
        CheckHead(audit);
        _count = audit.Count;
        var captures = ReadLines(_captures).Select(l => Require(MarkingDocuments.ParseCapture(Encoding.UTF8.GetBytes(l)))).ToList();
        var marks = ReadLines(_marks).Select(l => Require(MarkingDocuments.ParseMark(Encoding.UTF8.GetBytes(l)))).ToList();
        try
        {
            Load(captures, marks, audit);
        }
        catch (UnauditedRecord e)
        {
            // A capture or mark that no event records is never loaded silently: refuse by name and line.
            throw new StoreUnreadable(e.Reason, e.Line);
        }
        catch (InvalidDataException)
        {
            // Duplicate capture refs or mark revisions out of order.
            throw new StoreUnreadable("StoreInconsistent");
        }
    }

    internal static string Head(IReadOnlyList<string> lines) => lines.Count == 0 ? AuditLog.Genesis : AuditLog.LineDigest(lines[^1]);

    private void CheckHead(List<string> audit)
    {
        NoLinks(_head);
        if (!File.Exists(_head))
        {
            // A log without its recorded head means the head was removed; refuse rather than re-trust the log.
            if (audit.Count > 0)
                throw new StoreUnreadable("AuditHeadMissing");
            return;
        }
        var parts = File.ReadAllText(_head, new UTF8Encoding(false, true)).TrimEnd('\n').Split(' ');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
            count < 0 || count > audit.Count || (count == 0 ? AuditLog.Genesis : AuditLog.LineDigest(audit[(int)count - 1])) != parts[1])
            throw new StoreUnreadable("AuditTruncated", (int)Math.Min(audit.Count + 1, int.MaxValue));
    }

    protected override void OnAuditLine(string line)
    {
        AppendLine(_audit, line);
        _count++;
        NoLinks(_head);
        WriteAtomic(_head, Encoding.UTF8.GetBytes(FormattableString.Invariant($"{_count} {AuditLog.LineDigest(line)}\n")));
    }

    protected override void OnCaptureLine(Capture capture) =>
        AppendLine(_captures, Encoding.UTF8.GetString(MarkingDocuments.WriteCapture(capture)));

    protected override void OnMarkLine(Mark mark) =>
        AppendLine(_marks, Encoding.UTF8.GetString(MarkingDocuments.WriteStoredMark(mark)));

    private void NoLinks(string path)
    {
        if (!PrivateTree.LinkFree(path, _root))
            throw new StoreUnreadable(LinkInStore);
    }

    private void AppendLine(string path, string line)
    {
        NoLinks(path);
        using var f = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        f.Write(Encoding.UTF8.GetBytes(line + "\n"));
        f.Flush(true);
    }

    /// <summary>Replaces <paramref name="path"/> through a flushed temp file in the same directory. Callers check links.</summary>
    internal static void WriteAtomic(string path, byte[] bytes)
    {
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
            File.Move(tmp, path, true);
        }
        finally
        {
            if (created && File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    private List<string> ReadLines(string path)
    {
        NoLinks(path);
        try
        {
            return File.Exists(path)
                ? File.ReadAllText(path, new UTF8Encoding(false, true)).Split('\n').Where(l => l.Length > 0).ToList()
                : [];
        }
        catch (DecoderFallbackException)
        {
            throw new StoreUnreadable("UnreadableLine");
        }
    }

    private static T Require<T>(MarkingResult<T> result) where T : class =>
        result.Value ?? throw new StoreUnreadable("UnreadableLine");
}
