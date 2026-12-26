using System.Collections.Immutable;
using static Cleanyfin.Marking.StrictJson;

namespace Cleanyfin.Marking;

/// <summary>
/// An edit request: the revision the editor saw, the exact values they set, and optionally the state they saw. Rejecting
/// or withdrawing a mark keeps its revision, so only the state shows that someone decided on it in between.
/// </summary>
public sealed record EditRequest(int Rev, MarkEdit Edit, string? ExpectedState = null);

/// <summary>A reviewer decision on exactly one revision.</summary>
public sealed record RevisionRequest(int Rev, string? Replaces = null);

/// <summary>Turn a capture into a mark: a draft over its search window, or exact values placed by a person.</summary>
public sealed record DraftRequest(string CaptureRef, MarkEdit? Exact, PressSeen? Seen = null);

/// <summary>One mark as the caller had it on screen.</summary>
public sealed record MarkSeen(string Ref, int Rev, string State);

/// <summary>
/// What the caller had on screen when they decided on a press: the file edition its times were chosen on, and every mark
/// that already came from it. Each part is optional; a part that is given must still be true.
/// </summary>
public sealed record PressSeen(string? BindingRev, ImmutableArray<MarkSeen>? Marks);

/// <summary>Publish options. Expiry defaults to the household's limit.</summary>
public sealed record PublishRequest(DateTimeOffset? ExpiresAt);

/// <summary>Read-only scan of either one Jellyfin subtitle stream or an uploaded .srt/.vtt payload.</summary>
public sealed record SubtitleScanRequest(int? StreamIndex, string? SubtitleText, int MinSeverity, long PadMs);

/// <summary>Batch creation of proposed marks from human-vetted subtitle suggestions.</summary>
public sealed record SubtitleMarksRequest(ImmutableArray<MarkEdit> Marks);

/// <summary>Batch acceptance of explicitly named mark revisions.</summary>
public sealed record AcceptBatchItem(string Ref, int Rev);

public sealed record AcceptBatchRequest(ImmutableArray<AcceptBatchItem> Marks);

/// <summary>Read-only preview of an uploaded .mcf or .edl filter file.</summary>
public sealed record FilterImportPreviewRequest(string Content, string? Format);

/// <summary>Batch creation of proposed marks from human-vetted imported .mcf or .edl entries.</summary>
public sealed record FilterImportMarksRequest(string Format, ImmutableArray<MarkEdit> Marks, string Origin = "external");

public sealed record QuickCaptureRequest(string? DeviceId, string? DeviceName, string? Category, string Mode, bool AnyViewer = false);

/// <summary>Request to suggest scene start and end around a saved press.</summary>
public sealed record FindEdgesRequest(long AtMs, string? Category, string? ConfirmOutsideHost = null);

/// <summary>Administrator update for the picture edge-finder job.</summary>
public sealed record EdgeFinderPictureJobUpdate(
    bool Enabled,
    string Address,
    string Model,
    string OutsideRule,
    string? ApiKey,
    bool ClearKey);

public sealed record EdgeFinderSettingsUpdateRequest(EdgeFinderPictureJobUpdate Pictures);

/// <summary>
/// Strict, closed request bodies for a household store's HTTP surface (slice 2). They carry values only: never an
/// actor, author, role or new state. What a caller says they saw can only make the server refuse. Who is acting always comes from the authenticated caller, so a body cannot claim
/// someone else's authority.
/// </summary>
public static class MarkingRequests
{
    private const int MaxRequestBytes = 16 * 1024;
    private const int MaxBatchMarks = 250;
    private const int MaxBatchRequestBytes = 256 * 1024;
    private const int MaxSubtitleScanBytes = SubtitleParser.MaxBytes + 4096;

    public static MarkingResult<EditRequest> ParseEdit(ReadOnlyMemory<byte> utf8) => Bounded(utf8, root =>
    {
        var f = Object(root, "rev", "startMs", "endMs", "?category", "?subcategory", "severity", "action", "?expectedState");
        return new EditRequest((int)Integer(f["rev"], 1, int.MaxValue), ReadEdit(f),
            Optional(f, "expectedState") is { } state ? OneOf(state, MarkStates) : null);
    });

    public static MarkingResult<RevisionRequest> ParseRevision(ReadOnlyMemory<byte> utf8) => Bounded(utf8, root =>
        new RevisionRequest((int)Integer(Object(root, "rev")["rev"], 1, int.MaxValue)));

    /// <summary>An acceptance, which may name the mark on a replaced file that this one stands in for.</summary>
    public static MarkingResult<RevisionRequest> ParseAccept(ReadOnlyMemory<byte> utf8) => Bounded(utf8, root =>
    {
        var f = Object(root, "rev", "?replaces");
        return new RevisionRequest((int)Integer(f["rev"], 1, int.MaxValue), Optional(f, "replaces") is { } old ? Reference(old) : null);
    });

    public static MarkingResult<DraftRequest> ParseDraft(ReadOnlyMemory<byte> utf8) => Bounded(utf8, root =>
    {
        var f = Object(root, "captureRef", "?exact", "?expectedBindingRev", "?knownMarks");
        MarkEdit? exact = null;
        if (Optional(f, "exact") is { } e)
            exact = ReadEdit(Object(e, "startMs", "endMs", "?category", "?subcategory", "severity", "action"));
        ImmutableArray<MarkSeen>? known = Optional(f, "knownMarks") is not { } list ? null
            : [.. Array(list, MaxBatchMarks).Select(item =>
            {
                var m = Object(item, "ref", "rev", "state");
                return new MarkSeen(Reference(m["ref"]), (int)Integer(m["rev"], 1, int.MaxValue), OneOf(m["state"], MarkStates));
            })];
        string? binding = Optional(f, "expectedBindingRev") is { } b ? Reference(b) : null;
        return new DraftRequest(Reference(f["captureRef"]), exact,
            binding is null && known is null ? null : new PressSeen(binding, known));
    });

    private static readonly string[] MarkStates =
        [MarkingService.Proposed, MarkingService.Accepted, MarkingService.Rejected, MarkingService.Withdrawn];

    public static MarkingResult<PublishRequest> ParsePublish(ReadOnlyMemory<byte> utf8) => Bounded(utf8, root =>
    {
        var f = Object(root, "?expiresAt");
        return new PublishRequest(Optional(f, "expiresAt") is { } t ? Timestamp(t) : null);
    });

    public static MarkingResult<SubtitleScanRequest> ParseSubtitleScan(ReadOnlyMemory<byte> utf8) =>
        Bounded(utf8, MaxSubtitleScanBytes, root =>
        {
            var f = Object(root, "?streamIndex", "?subtitleText", "?minSeverity", "?padMs");
            int? streamIndex = Optional(f, "streamIndex") is { } si ? (int)Integer(si, 0, 10_000) : null;
            string? subtitleText = Optional(f, "subtitleText") is { } st ? Text(st, SubtitleParser.MaxBytes) : null;
            Check((streamIndex is null) != (subtitleText is null), MarkingRefusal.ConflictingInput);
            int minSeverity = Optional(f, "minSeverity") is { } ms ? (int)Integer(ms, 1, 3) : 2;
            long padMs = Optional(f, "padMs") is { } pm ? Integer(pm, 0, ProfanityScanner.MaxPadMs) : 150;
            return new SubtitleScanRequest(streamIndex, subtitleText, minSeverity, padMs);
        });

    public static MarkingResult<SubtitleMarksRequest> ParseSubtitleMarks(ReadOnlyMemory<byte> utf8) =>
        Bounded(utf8, MaxBatchRequestBytes, root =>
        {
            var f = Object(root, "marks");
            var items = Array(f["marks"], MaxBatchMarks, 1).Select(item =>
            {
                var mf = Object(item, "startMs", "endMs", "?category", "?subcategory", "severity", "action", "?flags");
                var edit = ReadEdit(mf);
                Check(edit.Action != "cut", MarkingRefusal.InvalidValue);
                ImmutableArray<string> flags = default;
                if (Optional(mf, "flags") is { } fl)
                    flags = Array(fl, 8).Select(x => OneOf(x, MarkReviewFlags.All)).Distinct(StringComparer.Ordinal).ToImmutableArray();
                return edit with { Category = edit.Category ?? "profanity", ReviewFlags = flags };
            }).ToImmutableArray();
            return new SubtitleMarksRequest(items);
        });

    public static MarkingResult<AcceptBatchRequest> ParseAcceptBatch(ReadOnlyMemory<byte> utf8) =>
        Bounded(utf8, 64 * 1024, root =>
        {
            var f = Object(root, "marks");
            var items = Array(f["marks"], MaxBatchMarks, 1).Select(item =>
            {
                var mf = Object(item, "ref", "rev");
                return new AcceptBatchItem(Reference(mf["ref"]), (int)Integer(mf["rev"], 1, int.MaxValue));
            }).ToImmutableArray();
            Check(items.Select(i => i.Ref).Distinct(StringComparer.Ordinal).Count() == items.Length, MarkingRefusal.DuplicateReference);
            return new AcceptBatchRequest(items);
        });

    public static MarkingResult<FilterImportPreviewRequest> ParseFilterImportPreview(ReadOnlyMemory<byte> utf8) =>
        Bounded(utf8, FilterInterop.MaxBytes + 4096, root =>
        {
            var f = Object(root, "content", "?format");
            var content = Text(f["content"], FilterInterop.MaxBytes);
            var fmt = Optional(f, "format") is { } fm ? OneOf(fm, ["auto", "mcf", "edl"]) : "auto";
            return new FilterImportPreviewRequest(content, fmt);
        });

    public static MarkingResult<FilterImportMarksRequest> ParseFilterImportMarks(ReadOnlyMemory<byte> utf8) =>
        Bounded(utf8, MaxBatchRequestBytes, root =>
        {
            var f = Object(root, "format", "marks", "?origin");
            var fmt = OneOf(f["format"], ["mcf", "edl"]);
            var origin = Optional(f, "origin") is { } o ? OneOf(o, ["self", "external"]) : "external";
            var items = Array(f["marks"], MaxBatchMarks, 1).Select(item =>
            {
                var mf = Object(item, "startMs", "endMs", "category", "?subcategory", "severity", "action");
                var edit = ReadEdit(mf);
                Check(edit.Action != "cut", MarkingRefusal.InvalidValue);
                return edit;
            }).ToImmutableArray();
            return new FilterImportMarksRequest(fmt, items, origin);
        });

    private static readonly string[] QuickCaptureCategories = [.. CoreCategories.Quick, .. CoreCategories.All];

    /// <summary>Parses a server-side TV quick-capture request. An empty body defaults to <c>mode = "both"</c>.</summary>
    public static MarkingResult<QuickCaptureRequest> ParseQuickCapture(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.IsEmpty)
            return MarkingResult<QuickCaptureRequest>.Allow(new(null, null, null, "both"));
        return Bounded(utf8, root =>
        {
            var f = Object(root, "?deviceId", "?deviceName", "?category", "?mode", "?viewers");
            var deviceId = OptionalTextOrEmpty(f, "deviceId", 128);
            var deviceName = OptionalTextOrEmpty(f, "deviceName", 128);
            var category = Optional(f, "category") is { } c ? OneOf(c, QuickCaptureCategories, MarkingRefusal.UnknownCategory) : null;
            var mode = Optional(f, "mode") is { } m ? OneOf(m, ["mark", "handoff", "both"]) : "both";
            var anyViewer = Optional(f, "viewers") is { } v && OneOf(v, ["own", "anyone"]) == "anyone";
            return new QuickCaptureRequest(deviceId, deviceName, category, mode, anyViewer);
        });
    }

    public static MarkingResult<FindEdgesRequest> ParseFindEdges(ReadOnlyMemory<byte> utf8) => Bounded(utf8, root =>
    {
        var f = Object(root, "atMs", "?category", "?confirmOutsideHost");
        long atMs = Integer(f["atMs"], 0);
        string? category = null;
        if (Optional(f, "category") is { } catEl && catEl.ValueKind != System.Text.Json.JsonValueKind.Null)
        {
            Check(catEl.ValueKind == System.Text.Json.JsonValueKind.String, MarkingRefusal.UnknownCategory);
            var raw = catEl.GetString()!;
            if (raw.Length > 0)
            {
                Check(CoreCategories.IsCore(raw), MarkingRefusal.UnknownCategory);
                category = raw;
            }
        }
        string? confirmOutsideHost = Optional(f, "confirmOutsideHost") is { } host ? ReadTrimmedString(host, 256) : null;
        return new FindEdgesRequest(atMs, category, confirmOutsideHost);
    });

    public static readonly string[] EdgeFinderOutsideRules = ["never", "ask", "always"];

    public static MarkingResult<EdgeFinderSettingsUpdateRequest> ParseEdgeFinderSettings(ReadOnlyMemory<byte> utf8) => Bounded(utf8, root =>
    {
        var f = Object(root, "jobs");
        var jobs = Object(f["jobs"], "pictures");
        var p = Object(jobs["pictures"], "enabled", "address", "model", "outsideRule", "?apiKey", "?clearKey");
        bool enabled = Boolean(p["enabled"]);
        string address = ReadTrimmedString(p["address"], 512);
        string model = ReadTrimmedString(p["model"], 256);
        string outsideRule = OneOf(p["outsideRule"], EdgeFinderOutsideRules);

        string? apiKey = null;
        if (Optional(p, "apiKey") is { } keyEl && keyEl.ValueKind != System.Text.Json.JsonValueKind.Null)
        {
            var rawKey = ReadTrimmedString(keyEl, 4096);
            if (rawKey.Length > 0)
                apiKey = rawKey;
        }
        bool clearKey = Optional(p, "clearKey") is { } ck && Boolean(ck);

        Check(!(apiKey is not null && clearKey), MarkingRefusal.ConflictingInput);
        Check(apiKey is null || address.Length > 0, MarkingRefusal.InvalidValue);
        if (address.Length > 0)
            Check(TryNormalizeHttpBaseAddress(address, out address), MarkingRefusal.InvalidValue);
        if (enabled)
            Check(address.Length > 0 && model.Length > 0, MarkingRefusal.InvalidValue);

        return new EdgeFinderSettingsUpdateRequest(new EdgeFinderPictureJobUpdate(
            enabled, address, model, outsideRule, apiKey, clearKey));
    });

    /// <summary>Validates an edge-finder model base URL: http or https only, no userinfo, no query, no fragment.</summary>
    public static bool TryNormalizeHttpBaseAddress(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var trimmed = raw.Trim();
        if (trimmed.Length > 512 || trimmed.Any(char.IsControl))
            return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (string.IsNullOrEmpty(uri.Host) || uri.HostNameType == UriHostNameType.Unknown)
            return false;
        // Reject raw '@' in authority even if Uri.UserInfo was empty (e.g. "http://@host").
        var schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return false;
        var afterScheme = trimmed[(schemeEnd + 3)..];
        var slashIdx = afterScheme.IndexOf('/');
        var authority = slashIdx >= 0 ? afterScheme[..slashIdx] : afterScheme;
        if (authority.Contains('@', StringComparison.Ordinal))
            return false;

        normalized = trimmed.TrimEnd('/');
        return true;
    }

    private static string ReadTrimmedString(System.Text.Json.JsonElement el, int maxLen)
    {
        Check(el.ValueKind == System.Text.Json.JsonValueKind.String, MarkingRefusal.InvalidValue);
        var s = el.GetString()!;
        Check(s.Length <= maxLen, MarkingRefusal.LimitExceeded);
        Check(!s.Any(char.IsControl), MarkingRefusal.InvalidValue);
        return s.Trim();
    }

    private static string? OptionalTextOrEmpty(Dictionary<string, System.Text.Json.JsonElement> f, string key, int maxLen)
    {
        if (Optional(f, key) is not { } el)
            return null;
        Check(el.ValueKind == System.Text.Json.JsonValueKind.String, MarkingRefusal.InvalidValue);
        var s = el.GetString()!;
        Check(s.Length <= maxLen, MarkingRefusal.LimitExceeded);
        var trimmed = s.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static MarkEdit ReadEdit(Dictionary<string, System.Text.Json.JsonElement> f) => new(
        Integer(f["startMs"], 0), Integer(f["endMs"], 1),
        Optional(f, "category") is { } c ? OneOf(c, CoreCategories.All, MarkingRefusal.UnknownCategory) : null,
        Optional(f, "subcategory") is { } s ? Text(s, 128, MarkingRefusal.UnknownConcept) : null,
        (int)Integer(f["severity"], 0, 3), OneOf(f["action"], ["skip", "cut", "mute", "mark"]));

    private static MarkingResult<T> Bounded<T>(ReadOnlyMemory<byte> utf8, Func<System.Text.Json.JsonElement, T> read) where T : class =>
        Bounded(utf8, MaxRequestBytes, read);

    private static MarkingResult<T> Bounded<T>(ReadOnlyMemory<byte> utf8, int maxBytes, Func<System.Text.Json.JsonElement, T> read) where T : class =>
        utf8.Length > maxBytes ? MarkingResult<T>.Refuse(MarkingRefusal.LimitExceeded) : Parse(utf8, read);
}
