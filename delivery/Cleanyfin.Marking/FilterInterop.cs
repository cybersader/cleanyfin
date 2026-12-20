using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cleanyfin.Marking;

/// <summary>One parsed entry from an imported .mcf or .edl filter file, before a reviewer decides to add it.</summary>
public sealed record ImportedFilterEntry(
    int Index,
    long StartMs,
    long EndMs,
    string Category,
    int Severity,
    string Action,
    string? Subcategory,
    string RawLabel,
    bool AlreadyCovered);

public sealed record FilterImportReport(
    string Format,
    int TotalEntries,
    int SkippedLines,
    ImmutableArray<ImportedFilterEntry> Entries);

/// <summary>
/// Pure import and export for upstream MovieContentFilter 1.1.0 (.mcf / WebVTT) and Kodi/MPlayer (.edl) filter files (R11).
/// Metadata-only timestamps and taxonomy labels; never auto-accepts or auto-publishes imported entries.
/// </summary>
public static partial class FilterInterop
{
    public const int MaxBytes = 1024 * 1024;
    public const int MaxEntries = 2_000;

    [GeneratedRegex(@"^\s*(?:(?<h>\d{1,3}):)?(?<m>\d{2}):(?<s>\d{2})[.,](?<ms>\d{1,3})\s*-->\s*(?:(?<eh>\d{1,3}):)?(?<em>\d{2}):(?<es>\d{2})[.,](?<ems>\d{1,3})(?:\s.*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex VttRangeRegex();

    [GeneratedRegex(@"^\s*(?<start>\d+(?:\.\d+)?)\s+(?<end>\d+(?:\.\d+)?)\s+(?<act>\d+)(?:\s+(?<rest>.*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex EdlLineRegex();

    [GeneratedRegex(@"\b(?<k>category|severity|action|subcategory)\s*[:=]\s*(?<v>[^\s,;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueRegex();

    /// <summary>Detects "mcf" or "edl" from file extension or content when the caller passes "auto".</summary>
    public static string DetectFormat(string content, string? formatHint = null)
    {
        if (!string.IsNullOrWhiteSpace(formatHint))
        {
            var h = formatHint.Trim().ToLowerInvariant().TrimStart('.');
            if (h is "mcf" or "vtt")
                return "mcf";
            if (h == "edl")
                return "edl";
        }

        var trimmed = (content ?? string.Empty).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("-->", StringComparison.Ordinal))
            return "mcf";
        return "edl";
    }

    public static FilterImportReport Parse(
        string content,
        string? formatHint = null,
        long? durationMs = null,
        IReadOnlyList<(long StartMs, long EndMs)>? existingIntervals = null)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new(DetectFormat(content ?? string.Empty, formatHint), 0, 0, []);
        if (Encoding.UTF8.GetByteCount(content) > MaxBytes)
            throw new ArgumentException("Filter file exceeds maximum allowed size.", nameof(content));

        var format = DetectFormat(content, formatHint);
        return format == "mcf"
            ? ParseMcf(content, durationMs, existingIntervals)
            : ParseEdl(content, durationMs, existingIntervals);
    }

    public static FilterImportReport ParseEdl(
        string content,
        long? durationMs = null,
        IReadOnlyList<(long StartMs, long EndMs)>? existingIntervals = null)
    {
        var text = content.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var entries = ImmutableArray.CreateBuilder<ImportedFilterEntry>();
        int skipped = 0;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                continue;
            if (entries.Count >= MaxEntries)
            {
                skipped++;
                continue;
            }

            var m = EdlLineRegex().Match(line);
            if (!m.Success)
            {
                skipped++;
                continue;
            }

            if (!double.TryParse(m.Groups["start"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sSec) ||
                !double.TryParse(m.Groups["end"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var eSec) ||
                !int.TryParse(m.Groups["act"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ||
                code is < 0 or > 3)
            {
                skipped++;
                continue;
            }

            long startMs = Math.Max(0, (long)Math.Round(sSec * 1000.0, MidpointRounding.AwayFromZero));
            long endMs = (long)Math.Round(eSec * 1000.0, MidpointRounding.AwayFromZero);
            if (durationMs is { } dur && dur > 0)
            {
                if (startMs >= dur)
                {
                    skipped++;
                    continue;
                }
                endMs = Math.Min(dur, endMs);
            }
            if (endMs <= startMs)
            {
                skipped++;
                continue;
            }

            var rest = m.Groups["rest"].Value.Trim();
            string defaultAction = code switch
            {
                1 => "mute",
                2 => "mark",
                _ => "skip", // 0 (Cut) and 3 (Commercial) map to skip; imported EDL is never frame-qualified cut.
            };
            string defaultCategory = code == 1 ? "profanity" : "disturbing";
            var (category, severity, action, subcategory) = ParseMetadata(rest, defaultCategory, 2, defaultAction);
            bool covered = existingIntervals is not null && existingIntervals.Any(e => e.StartMs < endMs && e.EndMs > startMs);
            string label = rest.Length > 0 ? Truncate(rest, 120) : $"EDL action {code} ({action}; default category, review before accepting)";

            entries.Add(new ImportedFilterEntry(
                entries.Count + 1, startMs, endMs, category!, severity, action, subcategory, label, covered));
        }

        return new("edl", entries.Count, skipped, entries.ToImmutable());
    }

    public static FilterImportReport ParseMcf(
        string content,
        long? durationMs = null,
        IReadOnlyList<(long StartMs, long EndMs)>? existingIntervals = null)
    {
        var text = content.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = text.Split('\n');
        var entries = ImmutableArray.CreateBuilder<ImportedFilterEntry>();
        int skipped = 0;

        int i = 0;
        while (i < lines.Length)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 ||
                line.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("MCF", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }
            if (line.StartsWith("NOTE", StringComparison.Ordinal) ||
                line.StartsWith("STYLE", StringComparison.Ordinal) ||
                line.StartsWith("REGION", StringComparison.Ordinal))
            {
                i++;
                while (i < lines.Length && lines[i].Trim().Length > 0)
                    i++;
                continue;
            }

            var range = VttRangeRegex().Match(line);
            if (!range.Success)
            {
                i++;
                continue;
            }

            long startMs = ParseTimestamp(range.Groups["h"].Value, range.Groups["m"].Value, range.Groups["s"].Value, range.Groups["ms"].Value);
            long endMs = ParseTimestamp(range.Groups["eh"].Value, range.Groups["em"].Value, range.Groups["es"].Value, range.Groups["ems"].Value);

            i++;
            var body = new StringBuilder();
            while (i < lines.Length && lines[i].Trim().Length > 0)
            {
                if (body.Length > 0)
                    body.Append(' ');
                body.Append(lines[i].Trim());
                i++;
            }

            if (entries.Count >= MaxEntries)
            {
                skipped++;
                continue;
            }

            if (durationMs is { } dur && dur > 0)
            {
                if (startMs >= dur)
                {
                    skipped++;
                    continue;
                }
                endMs = Math.Min(dur, endMs);
            }
            if (endMs <= startMs)
            {
                skipped++;
                continue;
            }

            var raw = body.ToString().Trim();
            // Do not silently coerce unrecognized MCF categories into profanity; count them as skipped instead.
            var (category, severity, action, subcategory) = ParseMetadata(raw, null, 2, "skip");
            if (category is null)
            {
                skipped++;
                continue;
            }
            bool covered = existingIntervals is not null && existingIntervals.Any(e => e.StartMs < endMs && e.EndMs > startMs);

            entries.Add(new ImportedFilterEntry(
                entries.Count + 1, startMs, endMs, category, severity, action, subcategory,
                raw.Length > 0 ? Truncate(raw, 120) : $"{category}, severity {severity}, {action}", covered));
        }

        return new("mcf", entries.Count, skipped, entries.ToImmutable());
    }

    /// <summary>
    /// Exports marks to standard 3-column Kodi/MPlayer EDL (<c>start_sec\tend_sec\taction</c>).
    /// Strictly uses the 3-column numeric format so Kodi/MPlayer parsers accept it without comment hiccups
    /// (mpv uses its own <c># mpv EDL v0</c> format, rendered by <c>MpvEdlRenderer</c>).
    /// </summary>
    public static string ExportEdl(IEnumerable<Mark> marks)
    {
        var sb = new StringBuilder();
        foreach (var m in marks.Where(m => m.IsComplete).OrderBy(m => m.StartMs).ThenBy(m => m.EndMs))
        {
            int code = m.Action switch
            {
                "mute" => 1,
                "mark" => 2,
                _ => 0, // skip and cut export as EDL action 0 (cut/skip)
            };
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.000}\t{1:0.000}\t{2}\n",
                m.StartMs / 1000.0, m.EndMs / 1000.0, code);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Exports actionable marks to upstream MovieContentFilter 1.1.0 (<c>WEBVTT MovieContentFilter 1.1.0</c>,
    /// <c>NOTE START/END</c>, cues in <c>category=severity=channel</c> form). Informational <c>mark</c> entries
    /// are omitted because upstream MCF has no non-filtering action; <c>skip</c>/<c>cut</c> emit <c>both</c>
    /// and <c>mute</c> emits <c>audio</c>.
    /// </summary>
    public static string ExportMcf(IEnumerable<Mark> marks, long? durationMs = null)
    {
        var ordered = marks.Where(m => m.IsComplete).OrderBy(m => m.StartMs).ThenBy(m => m.EndMs).ToArray();
        long maxEnd = durationMs is > 0 ? durationMs.Value : 0;
        foreach (var m in ordered)
        {
            if (m.EndMs > maxEnd)
                maxEnd = m.EndMs;
        }

        var sb = new StringBuilder();
        sb.Append("WEBVTT MovieContentFilter 1.1.0\n\n");
        sb.Append("NOTE\nSTART ").Append(FormatVttTimestamp(0))
          .Append("\nEND ").Append(FormatVttTimestamp(maxEnd)).Append("\n\n");

        foreach (var m in ordered)
        {
            if (m.Action == "mark")
                continue;
            var cat = ToMcfCategory(m.Category!);
            var sev = ToMcfSeverity(m.Severity!.Value);
            var ch = m.Action == "mute" ? "audio" : "both";
            sb.Append(FormatVttTimestamp(m.StartMs)).Append(" --> ").Append(FormatVttTimestamp(m.EndMs)).Append('\n');
            sb.Append(cat).Append('=').Append(sev).Append('=').Append(ch).Append("\n\n");
        }
        return sb.ToString();
    }

    private static string ToMcfCategory(string category) => category switch
    {
        "profanity" => "language",
        "sexual_dialogue" or "sex_scene" => "sex",
        "nudity" => "nudity",
        "violence" => "violence",
        "gore" => "gore",
        "disturbing" => "horror",
        "substance_use" => "drugs",
        "crude" => "crude",
        _ => "other",
    };

    private static string ToMcfSeverity(int severity) => severity switch
    {
        <= 1 => "low",
        2 => "medium",
        _ => "high",
    };

    private static (string? Category, int Severity, string Action, string? Subcategory) ParseMetadata(
        string text, string? defaultCategory, int defaultSeverity, string defaultAction)
    {
        string? category = null;
        int? severity = null;
        string? action = null;
        string? subcategory = null;

        foreach (Match kv in KeyValueRegex().Matches(text))
        {
            var k = kv.Groups["k"].Value.ToLowerInvariant();
            var v = kv.Groups["v"].Value.Trim();
            switch (k)
            {
                case "category":
                    category = MapCategory(v) ?? category;
                    break;
                case "severity":
                    severity = MapSeverity(v) ?? severity;
                    break;
                case "action":
                    action = MapAction(v) ?? action;
                    break;
                case "subcategory":
                    if (StrictJson.IsConceptId(v))
                        subcategory = v;
                    break;
            }
        }

        // Fall back to token scanning for upstream MCF cue lines like "profanity / high / mute" or "violence, skip".
        if (category is null || severity is null || action is null)
        {
            var tokens = Regex.Split(text.ToLowerInvariant(), @"[^a-z0-9_:-]+");
            foreach (var tok in tokens)
            {
                if (tok.Length == 0)
                    continue;
                category ??= MapCategory(tok);
                severity ??= MapSeverity(tok);
                action ??= MapAction(tok);
            }
        }

        // Default action when MCF names a category without an explicit action: mute for profanity, skip otherwise.
        string? finalCategory = category ?? defaultCategory;
        string finalAction = action ?? (category == "profanity" ? "mute" : defaultAction);
        if (finalAction == "cut")
            finalAction = "skip";
        return (finalCategory, severity ?? defaultSeverity, finalAction, subcategory);
    }

    private static string? MapCategory(string token)
    {
        var t = token.ToLowerInvariant();
        if (CoreCategories.IsCore(t))
            return t;
        return t switch
        {
            "language" or "swearing" or "curse" or "cursing" or "blasphemy" or "vulgarity" => "profanity",
            "sexual-dialogue" or "sexual_content_dialogue" or "innuendo" => "sexual_dialogue",
            "sex" or "sexual" or "sex-scene" or "intimacy" or "sensuality" => "sex_scene",
            "nude" or "immodesty" => "nudity",
            "fighting" or "combat" or "action-violence" => "violence",
            "blood" or "graphic-violence" or "gruesome" => "gore",
            "horror" or "scary" or "frightening" or "fear" or "intense" => "disturbing",
            "drugs" or "drug" or "alcohol" or "smoking" or "substance" or "substance-use" => "substance_use",
            "toilet" or "gross" or "crude-humor" => "crude",
            _ => null,
        };
    }

    private static int? MapSeverity(string token) => token.ToLowerInvariant() switch
    {
        "0" or "none" => 0,
        "1" or "low" or "mild" => 1,
        "2" or "medium" or "med" or "moderate" or "strong" => 2,
        "3" or "high" or "severe" or "extreme" => 3,
        _ => null,
    };

    private static string? MapAction(string token) => token.ToLowerInvariant() switch
    {
        "mute" or "audio" or "silence" => "mute",
        "skip" or "cut" or "video" or "both" or "blank" => "skip",
        "mark" or "flag" or "warn" => "mark",
        _ => null,
    };

    private static long ParseTimestamp(string h, string m, string s, string ms)
    {
        long hours = h.Length == 0 ? 0 : long.Parse(h, CultureInfo.InvariantCulture);
        long minutes = long.Parse(m, CultureInfo.InvariantCulture);
        long seconds = long.Parse(s, CultureInfo.InvariantCulture);
        long millis = long.Parse(ms.PadRight(3, '0'), CultureInfo.InvariantCulture);
        return (((hours * 60L) + minutes) * 60L + seconds) * 1000L + millis;
    }

    private static string FormatVttTimestamp(long ms)
    {
        long totalSeconds = ms / 1000;
        long remMs = ms % 1000;
        long hours = totalSeconds / 3600;
        long minutes = (totalSeconds % 3600) / 60;
        long seconds = totalSeconds % 60;
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}.{3:000}", hours, minutes, seconds, remMs);
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
}
