using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cleanyfin.Marking;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

internal sealed record SubtitleTrackInfo(
    int Index,
    string Language,
    string DisplayTitle,
    string Codec,
    bool IsExternal,
    bool IsText,
    bool IsDefault,
    bool IsForced);

internal sealed record SubtitleLoadResult(string? Text, string? Source, string? Refusal, int StatusCode = 200);

/// <summary>
/// Lists and extracts text subtitles for a Jellyfin video using Jellyfin's built-in <see cref="ISubtitleEncoder"/>
/// (handles external SRT/VTT/ASS and embedded text streams inside MKV/MP4) with strict byte bounds.
/// </summary>
internal static class SubtitleLoader
{
    internal static IReadOnlyList<SubtitleTrackInfo> ListTracks(Video video)
    {
        var source = video.GetMediaSources(false).FirstOrDefault();
        if (source?.MediaStreams is null)
            return [];

        return source.MediaStreams
            .Where(m => m.Type == MediaStreamType.Subtitle)
            .Select(m => new SubtitleTrackInfo(
                m.Index,
                m.Language ?? string.Empty,
                !string.IsNullOrWhiteSpace(m.DisplayTitle)
                    ? m.DisplayTitle
                    : !string.IsNullOrWhiteSpace(m.Title)
                        ? m.Title
                        : $"{(string.IsNullOrWhiteSpace(m.Language) ? "und" : m.Language)} ({m.Codec ?? "sub"})",
                m.Codec ?? string.Empty,
                m.IsExternal,
                m.IsTextSubtitleStream,
                m.IsDefault,
                m.IsForced))
            .ToArray();
    }

    internal static bool HasTextSubtitles(Video video) =>
        video.GetMediaSources(false).FirstOrDefault()?.MediaStreams?.Any(m => m.Type == MediaStreamType.Subtitle && m.IsTextSubtitleStream) == true;

    internal static async Task<SubtitleLoadResult> LoadTextAsync(
        Video video,
        int streamIndex,
        ISubtitleEncoder? encoder,
        CancellationToken ct)
    {
        var source = video.GetMediaSources(false).FirstOrDefault();
        var stream = source?.MediaStreams?.FirstOrDefault(m => m.Type == MediaStreamType.Subtitle && m.Index == streamIndex);
        if (source is null || stream is null)
            return new(null, null, "UnknownSubtitleTrack", 404);
        if (!stream.IsTextSubtitleStream)
            return new(null, null, "UnsupportedSubtitleTrack", 422);

        if (encoder is not null)
        {
            try
            {
                await using var raw = await encoder.GetSubtitles(
                    video,
                    source.Id,
                    stream.Index,
                    "vtt",
                    0,
                    0,
                    preserveOriginalTimestamps: true,
                    ct).ConfigureAwait(false);
                var text = await ReadBoundedUtf8Async(raw, ct).ConfigureAwait(false);
                return text is null
                    ? new(null, null, "LimitExceeded", 413)
                    : new(text, stream.IsExternal ? "external-track" : "embedded-track", null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return new(null, null, "SubtitleReadFailed", 502);
            }
        }

        if (stream.IsExternal && !string.IsNullOrWhiteSpace(stream.Path) && File.Exists(stream.Path))
        {
            await using var fs = File.OpenRead(stream.Path);
            var text = await ReadBoundedUtf8Async(fs, ct).ConfigureAwait(false);
            return text is null
                ? new(null, null, "LimitExceeded", 413)
                : new(text, "external-file", null);
        }

        return new(null, null, "SubtitleExtractorUnavailable", 503);
    }

    private static async Task<string?> ReadBoundedUtf8Async(Stream stream, CancellationToken ct)
    {
        using var mem = new MemoryStream();
        var buffer = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (mem.Length + n > SubtitleParser.MaxBytes)
                return null;
            mem.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(mem.ToArray());
    }
}
