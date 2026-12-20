using System.Reflection;
using System.Text;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Marking;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace PluginTests;

[Trait("Category", "Plugin")]
public sealed class SubtitleScanTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cleanyfin-subtests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private sealed class VideoWithStreams(params MediaStream[] streams) : Video
    {
        public override List<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution) =>
        [
            new MediaSourceInfo
            {
                Id = Id.ToString("N"),
                MediaStreams = streams.ToList(),
            },
        ];
    }

    private class FakeSubtitleEncoder : DispatchProxy
    {
        public Func<int, string, string>? Render { get; set; }

        public static (ISubtitleEncoder Encoder, FakeSubtitleEncoder State) Create(Func<int, string, string> render)
        {
            var proxy = Create<ISubtitleEncoder, FakeSubtitleEncoder>();
            var state = (FakeSubtitleEncoder)(object)proxy;
            state.Render = render;
            return (proxy, state);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "GetSubtitles" && args is { Length: >= 4 })
            {
                var streamIndex = (int)args[2]!;
                var format = (string)args[3]!;
                var text = Render!(streamIndex, format);
                return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text)));
            }
            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    [Fact]
    public async Task ListsTracksRefusesBitmapAndExtractsTextViaEncoderAndExternalFallback()
    {
        Directory.CreateDirectory(_dir);
        var srtPath = Path.Combine(_dir, "movie.en.srt");
        await File.WriteAllTextAsync(srtPath, "1\n00:00:05,000 --> 00:00:07,000\nWhat the fuck is that?\n");

        var video = new VideoWithStreams(
            new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264" },
            new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Language = "eng", Title = "English (SRT)", Codec = "subrip", IsExternal = true, Path = srtPath },
            new MediaStream { Type = MediaStreamType.Subtitle, Index = 3, Language = "eng", Title = "English (PGS)", Codec = "pgssub", IsExternal = false },
            new MediaStream { Type = MediaStreamType.Subtitle, Index = 4, Language = "eng", Title = "English (ASS)", Codec = "ass", IsExternal = false })
        {
            Id = Guid.NewGuid(),
            Name = "Example Movie",
        };

        var tracks = SubtitleLoader.ListTracks(video);
        Assert.Equal(3, tracks.Count);
        Assert.True(tracks[0].IsText);
        Assert.False(tracks[1].IsText);
        Assert.True(tracks[2].IsText);
        Assert.True(SubtitleLoader.HasTextSubtitles(video));

        // Bitmap track (PGS) is refused cleanly with 422.
        var pgs = await SubtitleLoader.LoadTextAsync(video, 3, null, CancellationToken.None);
        Assert.Null(pgs.Text);
        Assert.Equal(422, pgs.StatusCode);
        Assert.Equal("UnsupportedSubtitleTrack", pgs.Refusal);

        // Missing track index returns 404.
        var missing = await SubtitleLoader.LoadTextAsync(video, 99, null, CancellationToken.None);
        Assert.Equal(404, missing.StatusCode);

        // External file fallback works without encoder.
        var ext = await SubtitleLoader.LoadTextAsync(video, 2, null, CancellationToken.None);
        Assert.NotNull(ext.Text);
        Assert.Equal("external-file", ext.Source);
        var extReport = ProfanityScanner.Scan(SubtitleParser.Parse(ext.Text!), minSeverity: 2, padMs: 0);
        Assert.Single(extReport.Suggestions);
        Assert.Equal(3, extReport.Suggestions[0].Severity);

        // Embedded text track extracts through Jellyfin's ISubtitleEncoder as WebVTT.
        var (encoder, _) = FakeSubtitleEncoder.Create((idx, fmt) =>
        {
            Assert.Equal(4, idx);
            Assert.Equal("vtt", fmt);
            return "WEBVTT\n\n00:00:12.000 --> 00:00:14.000\nThis is bullshit.\n";
        });
        var emb = await SubtitleLoader.LoadTextAsync(video, 4, encoder, CancellationToken.None);
        Assert.NotNull(emb.Text);
        Assert.Equal("embedded-track", emb.Source);
        var embReport = ProfanityScanner.Scan(SubtitleParser.Parse(emb.Text!), minSeverity: 2, padMs: 100);
        Assert.Single(embReport.Suggestions);
        Assert.Equal(11_900, embReport.Suggestions[0].StartMs);
        Assert.Equal(14_100, embReport.Suggestions[0].EndMs);

        // Encoder exception maps cleanly to 502 SubtitleReadFailed instead of crashing with 500.
        var (broken, _) = FakeSubtitleEncoder.Create((_, _) => throw new InvalidOperationException("ffmpeg exited 1"));
        var failed = await SubtitleLoader.LoadTextAsync(video, 4, broken, CancellationToken.None);
        Assert.Null(failed.Text);
        Assert.Equal(502, failed.StatusCode);
        Assert.Equal("SubtitleReadFailed", failed.Refusal);
    }

    [Fact]
    public void SafeAsciiFilenameStripsNonAsciiForContentDisposition()
    {
        Assert.Equal("Amlie", MarkingController.SafeAsciiFilename("Amélie", "abc123"));
        Assert.Equal("Pokmon_The_Movie", MarkingController.SafeAsciiFilename("Pokémon: The Movie", "abc123"));
        Assert.Equal("abc123", MarkingController.SafeAsciiFilename("千と千尋の神隠し", "abc123"));
        Assert.All(MarkingController.SafeAsciiFilename("Amélie \r\n \"test\"", "abc"), ch => Assert.True(char.IsAscii(ch)));
    }

    [Theory]
    [InlineData(nameof(MarkingController.Library), typeof(HttpGetAttribute), "library")]
    [InlineData(nameof(MarkingController.Subtitles), typeof(HttpGetAttribute), "items/{itemId}/subtitles")]
    [InlineData(nameof(MarkingController.SubtitleScan), typeof(HttpPostAttribute), "items/{itemId}/subtitle-scan")]
    [InlineData(nameof(MarkingController.CreateSubtitleMarks), typeof(HttpPostAttribute), "items/{itemId}/subtitle-marks")]
    [InlineData(nameof(MarkingController.AcceptProposed), typeof(HttpPostAttribute), "items/{itemId}/accept-proposed")]
    [InlineData(nameof(MarkingController.ImportPreview), typeof(HttpPostAttribute), "items/{itemId}/import-preview")]
    [InlineData(nameof(MarkingController.ImportMarks), typeof(HttpPostAttribute), "items/{itemId}/import-marks")]
    [InlineData(nameof(MarkingController.Export), typeof(HttpGetAttribute), "items/{itemId}/export")]
    public void SubtitleAndLibraryRoutesRequireAuthAndMatchContract(string action, Type httpAttr, string template)
    {
        var method = typeof(MarkingController).GetMethod(action)!;
        Assert.Empty(method.GetCustomAttributes(typeof(AllowAnonymousAttribute), false));
        var route = Assert.Single(method.GetCustomAttributes(httpAttr, false));
        var prop = httpAttr.GetProperty("Template")!;
        Assert.Equal(template, prop.GetValue(route));
    }
}
