using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cleanyfin.Marking;

/// <summary>One parsed subtitle cue on the source timeline. Text stays ephemeral and is never stored in marks or snapshots.</summary>
public sealed record SubtitleCue(int Index, long StartMs, long EndMs, string Text);

/// <summary>One profanity match found in a subtitle track, ready for human review before any mark is created.</summary>
public sealed record SubtitleSuggestion(
    int CueIndex,
    long StartMs,
    long EndMs,
    int Severity,
    ImmutableArray<string> MatchedTerms,
    string PreviewText,
    bool AlreadyCovered);

public sealed record SubtitleScanReport(int CueCount, ImmutableArray<SubtitleSuggestion> Suggestions);

/// <summary>
/// Parses WebVTT (.vtt) and SubRip (.srt) text subtitles into source-clock cues. Strips inline styling tags without
/// merging adjacent words and enforces byte and cue ceilings so malformed inputs cannot exhaust memory.
/// </summary>
public static partial class SubtitleParser
{
    public const int MaxBytes = 2 * 1024 * 1024;
    public const int MaxCues = 20_000;

    [GeneratedRegex(@"^\s*(?:(?<h>\d{1,3}):)?(?<m>\d{2}):(?<s>\d{2})[.,](?<ms>\d{1,3})\s*-->\s*(?:(?<eh>\d{1,3}):)?(?<em>\d{2}):(?<es>\d{2})[.,](?<ems>\d{1,3})(?:\s.*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex TimingLineRegex();

    [GeneratedRegex(@"<[^>]+>|\{\\[^}]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex MarkupRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    public static ImmutableArray<SubtitleCue> Parse(string content)
    {
        if (string.IsNullOrEmpty(content))
            return [];
        if (Encoding.UTF8.GetByteCount(content) > MaxBytes)
            throw new ArgumentException("Subtitle payload exceeds maximum allowed size.", nameof(content));

        // Normalize UTF-8 BOM and CRLF/CR line endings.
        var text = content.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = text.Split('\n');
        var cues = ImmutableArray.CreateBuilder<SubtitleCue>();

        int i = 0;
        while (i < lines.Length && cues.Count < MaxCues)
        {
            var line = lines[i].Trim();

            // Skip empty lines and WebVTT header / NOTE / STYLE / REGION blocks.
            if (line.Length == 0 ||
                line.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("NOTE", StringComparison.Ordinal) ||
                line.StartsWith("STYLE", StringComparison.Ordinal) ||
                line.StartsWith("REGION", StringComparison.Ordinal))
            {
                if (line.StartsWith("NOTE", StringComparison.Ordinal) ||
                    line.StartsWith("STYLE", StringComparison.Ordinal) ||
                    line.StartsWith("REGION", StringComparison.Ordinal))
                {
                    i++;
                    while (i < lines.Length && lines[i].Trim().Length > 0)
                        i++;
                }
                else
                {
                    i++;
                }
                continue;
            }

            var match = TimingLineRegex().Match(line);
            if (!match.Success)
            {
                // Could be an SRT sequence number or VTT cue identifier before the timing line.
                i++;
                continue;
            }

            long startMs = ParseTimestamp(match.Groups["h"].Value, match.Groups["m"].Value, match.Groups["s"].Value, match.Groups["ms"].Value);
            long endMs = ParseTimestamp(match.Groups["eh"].Value, match.Groups["em"].Value, match.Groups["es"].Value, match.Groups["ems"].Value);

            i++;
            var body = new StringBuilder();
            while (i < lines.Length && lines[i].Trim().Length > 0)
            {
                if (body.Length > 0)
                    body.Append(' ');
                body.Append(lines[i].Trim());
                i++;
            }

            if (endMs > startMs)
            {
                var cleaned = CleanText(body.ToString());
                if (cleaned.Length > 0)
                    cues.Add(new SubtitleCue(cues.Count + 1, startMs, endMs, cleaned));
            }
        }

        return cues.ToImmutable();
    }

    private static long ParseTimestamp(string h, string m, string s, string ms)
    {
        long hours = h.Length == 0 ? 0 : long.Parse(h, CultureInfo.InvariantCulture);
        long minutes = long.Parse(m, CultureInfo.InvariantCulture);
        long seconds = long.Parse(s, CultureInfo.InvariantCulture);
        long millis = long.Parse(ms.PadRight(3, '0'), CultureInfo.InvariantCulture);
        return (((hours * 60L) + minutes) * 60L + seconds) * 1000L + millis;
    }

    internal static string CleanText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        // Replace markup with a space so "<i>foo</i><i>bar</i>" never fuses words.
        var noTags = MarkupRegex().Replace(raw, " ");
        var decoded = noTags
            .Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("&apos;", "'", StringComparison.OrdinalIgnoreCase)
            .Replace("&#39;", "'", StringComparison.OrdinalIgnoreCase)
            .Replace("&#x27;", "'", StringComparison.OrdinalIgnoreCase)
            .Replace("&quot;", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("&lt;", "<", StringComparison.OrdinalIgnoreCase)
            .Replace("&gt;", ">", StringComparison.OrdinalIgnoreCase)
            .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
            .Replace('\u2019', '\'')
            .Replace('\u2018', '\'');
        return WhitespaceRegex().Replace(decoded, " ").Trim();
    }
}

/// <summary>
/// Curated, transparent, severity-tiered English profanity scanner for subtitle cues.
/// Whole-word and explicit phrase matching prevents substring false positives (Scunthorpe problem) while still catching
/// common censored subtitle spellings (f***, sh*t, b*tch). Pure metadata suggestion: never accepts or publishes marks.
/// </summary>
public static partial class ProfanityScanner
{
    public const int MaxPreviewLength = 180;
    public const long MaxPadMs = 2_000;

    private sealed record Rule(string Label, int Severity, Regex Pattern);

    // Whole-word boundaries using ASCII/Unicode letter lookarounds so hyphens, quotes, and punctuation delimit cleanly
    // while substrings like "classic", "assassin", "cockpit", "scunthorpe", "shell", "scrap", "dickens" never match.
    private static Rule Word(string label, int severity, string innerPattern) =>
        new(label, severity, new Regex($@"(?<![\p{{L}}\p{{Nd}}])(?:{innerPattern})(?![\p{{L}}\p{{Nd}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled));

    private static readonly ImmutableArray<Rule> Rules =
    [
        // Severity 3: extreme
        Word("motherfucker", 3, @"mother[\s-]*fuck(?:er|ers|ing|in'?|ed|s)?|m[\*\-]{2,6}f[\*\-]{2,5}(?:er|ers|ing)?"),
        Word("fuck", 3, @"fuck(?:ing|in'?|ed|er|ers|s|head|heads|wad|wads|wit|wits|face|tard|off)?|clusterfuck(?:s)?|f[\*\-]{2,3}k(?:ing|in'?|ed|er|ers|s)?|f[\*\-]{3,5}(?:ing|in'?|ed|er|ers)?"),
        Word("cunt", 3, @"cunt(?:s|y)?|c[\*\-]{2}t(?:s)?"),
        Word("slur", 3, @"nigg(?:er|ers|a|as)|faggot(?:s)?|kike(?:s)?|chink(?:s)?|spic(?:s)?"),

        // Severity 2: strong
        Word("bullshit", 2, @"bullshit(?:ting|ted|ter|ters|s)?|horseshit|apeshit|batshit|dipshit(?:s)?|shithead(?:s)?|shitload(?:s)?|shitshow(?:s)?|shithole(?:s)?"),
        Word("shit", 2, @"shit(?:ty|tier|tiest|ting|ted|s)?|sh[\*\-]t(?:ty|ting|s)?"),
        Word("son of a bitch", 2, @"son\s+of\s+a\s+bitch(?:es)?"),
        Word("bitch", 2, @"bitch(?:es|ing|ed|y|ier|iest)?|b[\*\-]tch(?:es|ing|y)?"),
        Word("asshole", 2, @"asshole(?:s)?|a[\*\-]{2}hole(?:s)?"),
        Word("cocksucker", 2, @"cocksuck(?:er|ers|ing)"),
        Word("dickhead", 2, @"dickhead(?:s)?|dickwad(?:s)?"),
        Word("bastard", 2, @"bastard(?:s)?"),
        Word("goddamn", 2, @"god[\s-]*damn(?:ed|it)?"),
        Word("whore", 2, @"whore(?:s|house|houses)?|manwhore(?:s)?"),
        Word("slut", 2, @"slut(?:s|ty)?"),
        Word("douchebag", 2, @"douchebag(?:s)?|douche(?:s)?"),
        Word("prick", 2, @"prick(?:s)?"),
        Word("piss off", 2, @"piss(?:ed|ing)?\s+off"),

        // Severity 1: mild
        Word("damn", 1, @"damn(?:ed|it|ing)?|dammit"),
        Word("hell", 1, @"hell"),
        Word("ass", 1, @"ass(?:es)?|badass(?:es)?|jackass(?:es)?|smartass(?:es)?|dumbass(?:es)?|half-?ass(?:ed)?"),
        Word("crap", 1, @"crap(?:py|pier|piest)?"),
        Word("piss", 1, @"piss(?:ed|ing|es)?"),
        Word("dick", 1, @"dick(?:s)?"),
        Word("cock", 1, @"cock(?:s)?"),
    ];

    public static SubtitleScanReport Scan(
        IReadOnlyList<SubtitleCue> cues,
        int minSeverity = 2,
        long padMs = 150,
        long? durationMs = null,
        IReadOnlyList<(long StartMs, long EndMs)>? existingIntervals = null)
    {
        int floor = Math.Clamp(minSeverity, 1, 3);
        long pad = Math.Clamp(padMs, 0, MaxPadMs);
        var suggestions = ImmutableArray.CreateBuilder<SubtitleSuggestion>();

        foreach (var cue in cues)
        {
            int maxSev = 0;
            List<string>? matched = null;

            foreach (var rule in Rules)
            {
                if (rule.Severity < floor)
                    continue;
                if (!rule.Pattern.IsMatch(cue.Text))
                    continue;
                if (rule.Severity > maxSev)
                    maxSev = rule.Severity;
                matched ??= [];
                if (!matched.Contains(rule.Label, StringComparer.Ordinal))
                    matched.Add(rule.Label);
            }

            if (matched is null || maxSev < floor)
                continue;

            long start = Math.Max(0, cue.StartMs - pad);
            long end = cue.EndMs + pad;
            if (durationMs is { } dur && dur > 0)
                end = Math.Min(dur, end);
            if (end <= start)
                end = start + 1;

            bool covered = existingIntervals is not null && existingIntervals.Any(e => e.StartMs < cue.EndMs && e.EndMs > cue.StartMs);
            string preview = cue.Text.Length <= MaxPreviewLength
                ? cue.Text
                : cue.Text[..(MaxPreviewLength - 1)].TrimEnd() + "…";

            suggestions.Add(new SubtitleSuggestion(
                cue.Index,
                start,
                end,
                maxSev,
                matched.ToImmutableArray(),
                preview,
                covered));
        }

        return new SubtitleScanReport(cues.Count, suggestions.ToImmutable());
    }
}
