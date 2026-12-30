using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

internal interface IEdgeFinderMedia
{
    Task<IReadOnlyList<long>> DetectCutsAsync(
        string ffmpegPath,
        string mediaPath,
        long windowStartMs,
        long windowEndMs,
        CancellationToken cancellationToken);

    Task<byte[]?> ExtractStillJpegAsync(
        string ffmpegPath,
        string mediaPath,
        long atMs,
        CancellationToken cancellationToken);
}

/// <summary>
/// FFmpeg-backed camera cut detection and in-memory JPEG still extraction for the edge finder.
/// Uses argument lists only, <c>-nostdin</c>, <c>-protocol_whitelist file</c>, <c>file:</c> input, zero temp files,
/// bounded memory and timeouts, and kills the entire FFmpeg process tree on cancellation or timeout.
/// </summary>
internal sealed partial class FfmpegEdgeFinderMedia : IEdgeFinderMedia
{
    internal const int MaxStillSidePx = 512;
    internal const int MaxStillBytes = 512 * 1024;
    internal const int MaxPreviewStillWidthPx = 960;

    // FFmpeg starts a thread for every processor of the machine, even where a container may use only two of eight. The
    // threads then hold each other up: a cut search took twice as long that way, and stills made meanwhile three times.
    // .NET knows the container's limit. The cut search leaves half of it to the person who is dragging.
    internal static int StillThreads(int processors) => Math.Clamp(processors, 1, 16);
    internal static int CutThreads(int processors) => Math.Clamp(processors / 2, 1, 16);
    internal const int CutDetectScalePx = 320;
    internal const long SeekLeadMs = 5_000;
    internal static readonly TimeSpan CutDetectTimeout = TimeSpan.FromSeconds(150); // a busy PC decoded 1080p film at about 3x real time
    internal static readonly TimeSpan StillTimeout = TimeSpan.FromSeconds(15);

    internal static FfmpegEdgeFinderMedia Shared { get; } = new();

    // Cuts between dark shots score only 3 to 5 on real footage, far below scdet's default of 10. A low threshold also
    // fires several times on one fast cut or flash, so only the strongest report in each half second is kept.
    internal const string CutThreshold = "3.5";
    internal const long MinCutSpacingMs = 500;

    [GeneratedRegex(@"lavfi\.scd\.score:\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex ScdScoreRegex();

    [GeneratedRegex(@"lavfi\.scd\.time:\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex ScdTimeRegex();

    internal static bool IsValidFfmpegPath(string? ffmpegPath)
    {
        var trimmed = ffmpegPath?.Trim();
        return !string.IsNullOrWhiteSpace(trimmed) && !trimmed.Any(char.IsControl) &&
            (Path.IsPathFullyQualified(trimmed) ||
             string.Equals(trimmed, "ffmpeg", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(trimmed, "ffmpeg.exe", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Builds FFmpeg arguments for scene-change detection on [windowStartMs, windowEndMs] using <c>-copyts</c> +
    /// <c>trim</c> + <c>-to</c> so seeking into the file never shifts reported <c>lavfi.scd.time</c> timestamps off
    /// the source clock.
    /// </summary>
    internal static IReadOnlyList<string> BuildCutDetectArguments(string mediaPath, long windowStartMs, long windowEndMs)
    {
        long startMs = Math.Max(0, windowStartMs);
        long endMs = Math.Max(startMs + 1, windowEndMs);
        long preSeekMs = startMs > SeekLeadMs ? startMs - SeekLeadMs : 0;

        var args = new List<string>(20)
        {
            "-nostdin",
            "-hide_banner",
            "-loglevel", "info",
            "-copyts",
            // Files such as TV recordings don't start at 0. The player and the stills count from the first frame.
            "-start_at_zero",
            "-threads", CutThreads(Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture),
            "-filter_threads", CutThreads(Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture),
        };
        if (preSeekMs > 0)
        {
            args.Add("-ss");
            args.Add(FormatSeconds(preSeekMs));
        }
        args.Add("-protocol_whitelist");
        args.Add("file");
        args.Add("-i");
        args.Add("file:" + mediaPath);
        args.Add("-to");
        args.Add(FormatSeconds(endMs));
        args.Add("-an");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-vf");
        args.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"trim=start={FormatSeconds(startMs)}:end={FormatSeconds(endMs)},scale=w='min({CutDetectScalePx},iw)':h='min({CutDetectScalePx},ih)':force_original_aspect_ratio=decrease,scdet=t={CutThreshold}"));
        args.Add("-f");
        args.Add("null");
        args.Add("-");
        return args;
    }

    /// <summary>
    /// Builds FFmpeg arguments to extract a single JPEG still at <paramref name="atMs"/> to stdout (<c>pipe:1</c>),
    /// scaled to at most 512 px on the long side and never written to disk.
    /// </summary>
    internal static IReadOnlyList<string> BuildStillArguments(string mediaPath, long atMs)
    {
        long targetMs = Math.Max(0, atMs);
        long preSeekMs = targetMs > SeekLeadMs ? targetMs - SeekLeadMs : 0;
        long remSeekMs = targetMs - preSeekMs;

        var args = new List<string>(22)
        {
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
        };
        if (preSeekMs > 0)
        {
            args.Add("-ss");
            args.Add(FormatSeconds(preSeekMs));
        }
        args.Add("-protocol_whitelist");
        args.Add("file");
        args.Add("-i");
        args.Add("file:" + mediaPath);
        if (remSeekMs > 0)
        {
            args.Add("-ss");
            args.Add(FormatSeconds(remSeekMs));
        }
        args.Add("-frames:v");
        args.Add("1");
        args.Add("-an");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-vf");
        args.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"scale=w='min({MaxStillSidePx},iw)':h='min({MaxStillSidePx},ih)':force_original_aspect_ratio=decrease"));
        args.Add("-c:v");
        args.Add("mjpeg");
        args.Add("-q:v");
        args.Add("5");
        args.Add("-f");
        args.Add("image2pipe");
        args.Add("pipe:1");
        return args;
    }

    /// <summary>
    /// FFmpeg arguments for the picture the review page shows while its video is still loading. It seeks once, straight
    /// to the moment, because a person is waiting; <paramref name="atMs"/> counts like the browser's player, from the
    /// first frame. The size allows for pixels that are not square, as on DVDs.
    /// </summary>
    internal static IReadOnlyList<string> BuildPreviewStillArguments(string mediaPath, long atMs) =>
    [
        "-nostdin",
        "-hide_banner",
        "-loglevel", "error",
        "-threads", StillThreads(Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture),
        "-ss", FormatSeconds(Math.Max(0, atMs)),
        "-protocol_whitelist", "file",
        "-i", "file:" + mediaPath,
        "-map", "0:v:0",
        "-frames:v", "1",
        "-an", "-sn", "-dn",
        "-vf", string.Create(CultureInfo.InvariantCulture, $"scale=w='min({MaxPreviewStillWidthPx},iw*sar)':h=-2,setsar=1"),
        "-c:v", "mjpeg",
        "-q:v", "5",
        "-f", "image2pipe",
        "pipe:1",
    ];

    internal static Task<byte[]?> ExtractPreviewStillAsync(string ffmpegPath, string mediaPath, long atMs, CancellationToken cancellationToken) =>
        ReadJpegAsync(ffmpegPath, BuildPreviewStillArguments(mediaPath, atMs), cancellationToken);

    internal static long? TryParseCutLineMs(string line)
    {
        var match = ScdTimeRegex().Match(line);
        if (!match.Success)
            return null;
        if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds < 0)
            return null;
        return (long)Math.Round(seconds * 1000.0, MidpointRounding.AwayFromZero);
    }

    public async Task<IReadOnlyList<long>> DetectCutsAsync(
        string ffmpegPath,
        string mediaPath,
        long windowStartMs,
        long windowEndMs,
        CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildCutDetectArguments(mediaPath, windowStartMs, windowEndMs))
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ?? throw new IOException("FFmpeg could not be started.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CutDetectTimeout);

        var cuts = new List<(long Ms, double Score)>();
        var stdoutDrain = DrainAsync(process.StandardOutput.BaseStream, cts.Token);
        try
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync(cts.Token).ConfigureAwait(false)) is not null)
            {
                if (TryParseCutLineMs(line) is { } cutMs && cutMs > windowStartMs && cutMs < windowEndMs)
                {
                    if (cuts.Count < 4096)
                        cuts.Add((cutMs, ParseCutScore(line)));
                }
            }
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            await stdoutDrain.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillQuietly(process);
            throw;
        }
        catch (Exception)
        {
            KillQuietly(process);
            throw;
        }
        finally
        {
            if (!process.HasExited)
                KillQuietly(process);
        }

        if (process.ExitCode != 0)
            throw new IOException("FFmpeg cut detection failed.");

        return KeepStrongestCuts(cuts);
    }

    private static double ParseCutScore(string line) =>
        ScdScoreRegex().Match(line) is { Success: true } m &&
        double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var score) ? score : 0;

    /// <summary>Keeps the highest-scoring cut in any run of cuts closer together than <see cref="MinCutSpacingMs"/>.</summary>
    internal static long[] KeepStrongestCuts(IEnumerable<(long Ms, double Score)> cuts)
    {
        var kept = new List<long>();
        foreach (var (ms, _) in cuts.OrderByDescending(c => c.Score).ThenBy(c => c.Ms))
        {
            if (kept.All(k => Math.Abs(k - ms) >= MinCutSpacingMs))
                kept.Add(ms);
        }
        return kept.Order().ToArray();
    }

    public Task<byte[]?> ExtractStillJpegAsync(
        string ffmpegPath,
        string mediaPath,
        long atMs,
        CancellationToken cancellationToken) =>
        ReadJpegAsync(ffmpegPath, BuildStillArguments(mediaPath, atMs), cancellationToken);

    private static async Task<byte[]?> ReadJpegAsync(string ffmpegPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info);
        if (process is null)
            return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(StillTimeout);

        using var output = new MemoryStream();
        var stderrDrain = DrainAsync(process.StandardError.BaseStream, cts.Token);
        try
        {
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > MaxStillBytes)
                {
                    KillQuietly(process);
                    return null;
                }
                output.Write(buffer, 0, read);
            }
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            await stderrDrain.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            KillQuietly(process);
            throw;
        }
        catch (Exception)
        {
            KillQuietly(process);
            return null;
        }
        finally
        {
            if (!process.HasExited)
                KillQuietly(process);
        }

        if (process.ExitCode != 0 || output.Length < 4)
            return null;

        var bytes = output.ToArray();
        // Verify JPEG SOI marker (0xFF 0xD8).
        if (bytes[0] != 0xFF || bytes[1] != 0xD8)
            return null;
        return bytes;
    }

    private static string FormatSeconds(long ms) =>
        (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);

    private static async Task DrainAsync(Stream stream, CancellationToken ct)
    {
        var sink = new byte[4096];
        try
        {
            while (await stream.ReadAsync(sink, ct).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(1000);
            }
        }
        catch (Exception)
        {
        }
    }
}
