using System.Text;
using Cleanyfin.Delivery;

namespace Cleanyfin.Marking;

/// <summary>
/// The household's marking record: append-only captures, every mark revision, and the hash-chained audit log.
/// In-memory and plain-file implementations live here; the household plugin implements the same interface behind its
/// endpoints (R16, slice 2: <c>PluginMarkingStore</c>). A separate compute service (AI suggestions, fingerprinting, alignment, possibly on other
/// hardware) reaches the household only through <see cref="MarkingService.AddCapture"/> as a <c>suggester</c>:
/// it can add suggested captures and never accept or publish.
/// </summary>
public interface IMarkingStore
{
    /// <summary>
    /// Appends one capture and its <c>capture.add</c> event. Refs are unique; captures are never edited. The event is
    /// durable before the capture is, so a failure between the two leaves an event with no capture (a retry stores it),
    /// never a capture with no event.
    /// </summary>
    AuditEvent AppendCapture(Capture capture, DateTimeOffset at, string actor);
    Capture? FindCapture(string captureRef);
    IReadOnlyList<Capture> Captures();

    /// <summary>
    /// Stores one mark revision and the event that records it (<see cref="MarkingAudit.For(Mark)"/>): rev 1 for a new
    /// ref, the next rev for an edit, or the same rev when only its state changes. Earlier revisions are kept. As with
    /// captures, the event is durable before the revision is.
    /// </summary>
    AuditEvent PutMark(Mark mark, DateTimeOffset at, string actor);
    /// <summary>The given revision, or the latest when <paramref name="rev"/> is null.</summary>
    Mark? FindMark(string markRef, int? rev = null);
    IReadOnlyList<Mark> LatestMarks();

    /// <summary>Appends one chained audit event; the store assigns seq and prev.</summary>
    AuditEvent AppendAudit(DateTimeOffset at, string actor, string type, string subject, string? digest);
    IReadOnlyList<string> AuditLines();
}

/// <summary>
/// Which audit event records each stored line, and the load-time check that every line has one. A capture or mark
/// revision with no matching event was never audited (a crash or I/O failure under an older write order, or a line
/// added by hand); a store holding one is refused on open, by name and line, rather than loaded silently.
/// </summary>
public static class MarkingAudit
{
    public const string UnauditedCapture = "UnauditedCapture", UnauditedMark = "UnauditedMark";

    public static (string Type, string Subject, string? Digest) For(Capture capture) =>
        (AuditTypes.CaptureAdd, capture.Ref, null);

    public static (string Type, string Subject, string? Digest) For(Mark mark) => (mark.State switch
    {
        MarkingService.Proposed => mark.Rev == 1 ? AuditTypes.MarkCreate : AuditTypes.MarkEdit,
        MarkingService.Accepted => AuditTypes.MarkAccept,
        MarkingService.Rejected => AuditTypes.MarkReject,
        MarkingService.Withdrawn => AuditTypes.MarkWithdraw,
        _ => throw new MarkingRejected(MarkingRefusal.InvalidValue),
    }, MarkingService.Subject(mark), mark.ContentSha256);

    /// <summary>
    /// The first capture line or mark line (1-based, in its own file) without its own matching event, or null when
    /// every line is accounted for. Each event accounts for at most one line. An event with no line is allowed: it is
    /// the record of a write that failed after its event was made durable.
    /// </summary>
    public static UnauditedRecord? FindUnaudited(IReadOnlyList<Capture> captures, IReadOnlyList<Mark> markLines,
        IReadOnlyList<AuditEvent> events)
    {
        var open = new Dictionary<(string, string, string?), int>();
        foreach (var e in events)
            open[(e.Type, e.Subject, e.Digest)] = open.GetValueOrDefault((e.Type, e.Subject, e.Digest)) + 1;
        bool Take((string, string, string?) key)
        {
            if (open.GetValueOrDefault(key) == 0)
                return false;
            open[key]--;
            return true;
        }
        for (int i = 0; i < captures.Count; i++)
            if (!Take(For(captures[i])))
                return new UnauditedRecord(UnauditedCapture, "captures.jsonl", i + 1);
        for (int i = 0; i < markLines.Count; i++)
            if (!Take(For(markLines[i])))
                return new UnauditedRecord(UnauditedMark, "marks.jsonl", i + 1);
        return null;
    }
}

/// <summary>A stored capture or mark line that no audit event records. <see cref="Reason"/> names which.</summary>
public sealed class UnauditedRecord(string reason, string file, int line)
    : IOException($"{reason}: line {line} of {file} has no audit event.")
{
    public string Reason { get; } = reason;
    public string File { get; } = file;
    public int Line { get; } = line;
}

/// <summary>Plans this household issued, so a capture on a filtered clock can be mapped back to source time.</summary>
public interface IIssuedPlanLookup
{
    PlaybackPlan? FindIssuedPlan(string planRev);
}

public class InMemoryMarkingStore : IMarkingStore, IIssuedPlanLookup
{
    private readonly List<Capture> _captures = [];
    private readonly Dictionary<string, List<Mark>> _marks = new(StringComparer.Ordinal);
    private readonly List<string> _markOrder = [];
    private readonly List<string> _audit = [];
    private DateTimeOffset? _lastAuditAt;
    private readonly Dictionary<string, PlaybackPlan> _plans = new(StringComparer.Ordinal);
    protected readonly object Gate = new();

    public void RegisterIssuedPlan(PlaybackPlan plan)
    {
        lock (Gate)
            _plans[plan.Revision] = plan;
    }

    public PlaybackPlan? FindIssuedPlan(string planRev)
    {
        lock (Gate)
            return _plans.GetValueOrDefault(planRev);
    }

    public AuditEvent AppendCapture(Capture capture, DateTimeOffset at, string actor)
    {
        lock (Gate)
        {
            if (_captures.Any(c => c.Ref == capture.Ref))
                throw new MarkingRejected(MarkingRefusal.DuplicateReference);
            var (type, subject, digest) = MarkingAudit.For(capture);
            // Audit first: if the capture write then fails, the record holds an event with no capture, never the reverse.
            var e = Audit(at, actor, type, subject, digest);
            OnCaptureLine(capture);
            _captures.Add(capture);
            return e;
        }
    }

    public Capture? FindCapture(string captureRef)
    {
        lock (Gate)
            return _captures.FirstOrDefault(c => c.Ref == captureRef);
    }

    public IReadOnlyList<Capture> Captures()
    {
        lock (Gate)
            return _captures.ToArray();
    }

    public AuditEvent PutMark(Mark mark, DateTimeOffset at, string actor)
    {
        lock (Gate)
        {
            MarkingDocuments.CheckMark(mark);
            var slot = Placement(mark);
            var (type, subject, digest) = MarkingAudit.For(mark);
            var e = Audit(at, actor, type, subject, digest);
            OnMarkLine(mark);
            Apply(mark, slot);
            return e;
        }
    }

    public Mark? FindMark(string markRef, int? rev = null)
    {
        lock (Gate)
        {
            if (!_marks.TryGetValue(markRef, out var revisions))
                return null;
            return rev is null ? revisions[^1] : revisions.FirstOrDefault(m => m.Rev == rev);
        }
    }

    public IReadOnlyList<Mark> LatestMarks()
    {
        lock (Gate)
            return _markOrder.Select(r => _marks[r][^1]).ToArray();
    }

    public AuditEvent AppendAudit(DateTimeOffset at, string actor, string type, string subject, string? digest)
    {
        lock (Gate)
            return Audit(at, actor, type, subject, digest);
    }

    /// <summary>Validates, persists, then remembers one event: memory never holds an event the disk refused.</summary>
    private AuditEvent Audit(DateTimeOffset at, string actor, string type, string subject, string? digest)
    {
        // A small backward clock step (such as NTP) must never write an out-of-order audit line that breaks the chain.
        if (_lastAuditAt is { } prev && at < prev)
            at = prev;
        var (e, line) = AuditLog.Next(_audit.Count == 0 ? null : _audit[^1], _audit.Count, at, actor, type, subject, digest);
        OnAuditLine(line);
        _audit.Add(line);
        _lastAuditAt = e.At;
        return e;
    }

    public IReadOnlyList<string> AuditLines()
    {
        lock (Gate)
            return _audit.ToArray();
    }

    /// <summary>Persists one audit line. Runs before the data line it records; a throw stops the write.</summary>
    protected virtual void OnAuditLine(string line) { }
    /// <summary>Persists one capture, after its event is durable.</summary>
    protected virtual void OnCaptureLine(Capture capture) { }
    /// <summary>Persists one mark revision or state change, after its event is durable.</summary>
    protected virtual void OnMarkLine(Mark mark) { }

    /// <summary>
    /// Loads previously persisted state without re-chaining it, refusing any capture or mark line that no audit event
    /// records (<see cref="UnauditedRecord"/>). Used by <see cref="FileMarkingStore"/> and the plugin's store.
    /// </summary>
    protected void Load(IReadOnlyList<Capture> captures, IReadOnlyList<Mark> markLines, IReadOnlyList<string> auditLines)
    {
        var verified = AuditLog.Verify(auditLines);
        if (!verified.Accepted)
            throw new InvalidDataException($"audit.jsonl chain is broken at line {verified.Line}.");
        if (MarkingAudit.FindUnaudited(captures, markLines, verified.Value!) is { } missing)
            throw missing;
        foreach (var c in captures)
            AppendCaptureCore(c);
        foreach (var m in markLines)
            PutMarkCore(m);
        _audit.AddRange(auditLines);
        if (verified.Value!.Count > 0)
            _lastAuditAt = verified.Value[^1].At;
    }

    private void AppendCaptureCore(Capture c)
    {
        if (_captures.Any(x => x.Ref == c.Ref))
            throw new InvalidDataException("Duplicate capture ref in the store.");
        _captures.Add(c);
    }

    private void PutMarkCore(Mark m)
    {
        try { Apply(m, Placement(m)); }
        catch (MarkingRejected) { throw new InvalidDataException("Mark revisions in the store are out of order."); }
    }

    private static bool SameContent(Mark a, Mark b) =>
        MarkingDocuments.WriteMark(a with { State = "proposed" }).AsSpan().SequenceEqual(MarkingDocuments.WriteMark(b with { State = "proposed" }));

    private enum Slot { NewRef, NextRev, SameRev }

    /// <summary>Where a revision goes, or <c>StaleRevision</c>; changes nothing, so it runs before any write.</summary>
    private Slot Placement(Mark mark)
    {
        if (!_marks.TryGetValue(mark.Ref, out var revisions))
            return mark.Rev == 1 ? Slot.NewRef : throw new MarkingRejected(MarkingRefusal.StaleRevision);
        var latest = revisions[^1];
        if (mark.Rev == latest.Rev + 1)
            return Slot.NextRev;
        if (mark.Rev == latest.Rev && SameContent(mark, latest))
            return Slot.SameRev;
        throw new MarkingRejected(MarkingRefusal.StaleRevision);
    }

    private void Apply(Mark mark, Slot slot)
    {
        switch (slot)
        {
            case Slot.NewRef:
                _marks[mark.Ref] = [mark];
                _markOrder.Add(mark.Ref);
                break;
            case Slot.NextRev:
                _marks[mark.Ref].Add(mark);
                break;
            default:
                _marks[mark.Ref][^1] = mark;
                break;
        }
    }
}

/// <summary>
/// Three JSON Lines files in one private directory: <c>captures.jsonl</c>, <c>marks.jsonl</c> (every revision and state
/// change, latest line wins) and <c>audit.jsonl</c>. Each event is flushed before the line it records. Everything is
/// re-read strictly on open, and a capture or mark line without its event is refused. For the CLI and the disposable
/// lab; the plugin's store (slice 2) adds a recorded audit head behind the same interface.
/// </summary>
public sealed class FileMarkingStore : InMemoryMarkingStore
{
    private readonly string _captures, _marks, _audit;

    public FileMarkingStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _captures = Path.Combine(directory, "captures.jsonl");
        _marks = Path.Combine(directory, "marks.jsonl");
        _audit = Path.Combine(directory, "audit.jsonl");
        var audit = ReadLines(_audit);
        var verified = AuditLog.Verify(audit);
        if (!verified.Accepted)
            throw new InvalidDataException($"audit.jsonl chain is broken at line {verified.Line}.");
        Load(ReadLines(_captures).Select(l => Require(MarkingDocuments.ParseCapture(Encoding.UTF8.GetBytes(l)))).ToList(),
            ReadLines(_marks).Select(l => Require(MarkingDocuments.ParseMark(Encoding.UTF8.GetBytes(l)))).ToList(), audit);
    }

    protected override void OnAuditLine(string line) => AppendLine(_audit, line);
    protected override void OnCaptureLine(Capture capture) =>
        AppendLine(_captures, Encoding.UTF8.GetString(MarkingDocuments.WriteCapture(capture)));
    protected override void OnMarkLine(Mark mark) =>
        AppendLine(_marks, Encoding.UTF8.GetString(MarkingDocuments.WriteStoredMark(mark)));

    private static void AppendLine(string path, string line)
    {
        using var f = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        f.Write(Encoding.UTF8.GetBytes(line + "\n"));
        f.Flush(true);
    }

    private static List<string> ReadLines(string path) =>
        File.Exists(path) ? File.ReadAllText(path, new UTF8Encoding(false, true)).Split('\n').Where(l => l.Length > 0).ToList() : [];

    private static T Require<T>(MarkingResult<T> result) where T : class =>
        result.Value ?? throw new InvalidDataException($"Unreadable store line: {result.Reason}.");
}
