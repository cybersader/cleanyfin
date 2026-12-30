using System.Buffers.Binary;
using System.Text;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Marking;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace PluginTests;

/// <summary>Bounded WAV audio-preview endpoint auth, span validation, streaming headers, and FFmpeg hybrid seek arguments.</summary>
[Trait("Category", "Plugin")]
public sealed class AudioPreviewTests
{
    private const string ItemId = "00000000000000000000000000000001";

    private static Governance Gov(Guid userId, params string[] roles) => new(
        "gov:audio:1",
        [new Member("jf:user:" + userId.ToString("N"), [.. roles])],
        [],
        new ApprovalSettings(true, 365));

    private static Video SampleVideo(string? path = "/media/example.mkv", long runtimeMs = 600_000) => new TestVideo
    {
        Id = Guid.ParseExact(ItemId, "N"),
        Name = "Example",
        Path = path,
        RunTimeTicks = runtimeMs * TimeSpan.TicksPerMillisecond,
    };

    private static byte[] FakeWav(int pcmBytes = 480)
    {
        var bytes = new byte[44 + pcmBytes];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), uint.MaxValue);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(bytes, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), 24_000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), 48_000);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(bytes, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40, 4), uint.MaxValue);
        return bytes;
    }

    [Fact]
    public void AudioPreviewRouteRequiresAuthAndMatchesContract()
    {
        var method = typeof(MarkingController).GetMethod(nameof(MarkingController.AudioPreview))!;
        Assert.Empty(method.GetCustomAttributes(typeof(AllowAnonymousAttribute), false));
        var attr = Assert.Single(method.GetCustomAttributes(typeof(HttpGetAttribute), false).Cast<HttpGetAttribute>());
        Assert.Equal("items/{itemId}/audio-preview", attr.Template);
    }

    [Fact]
    public async Task RefusesApiKeysNonMarkersInvalidSpansAndInvisibleItems()
    {
        var apiKeyController = new MarkingController(FakeAuth.ApiKey())
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
        };
        var apiKeyRes = await Results.Run(await apiKeyController.AudioPreview(ItemId, 1000, 4000), apiKeyController.HttpContext);
        Assert.Equal(403, apiKeyRes.Status);
        Assert.Contains("NotAPerson", apiKeyRes.Body);

        var viewer = Results.NewUser("viewer");
        var viewerController = new MarkingController(FakeAuth.Person(viewer))
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
            AudioPreviewAccessOverride = (_, u) => (SampleVideo(), Gov(u, Roles.Viewer)),
        };
        var viewerRes = await Results.Run(await viewerController.AudioPreview(ItemId, 1000, 4000), viewerController.HttpContext);
        Assert.Equal(403, viewerRes.Status);
        Assert.Contains("NotPermitted", viewerRes.Body);

        var marker = Results.NewUser("marker");
        foreach (var (s, e) in new (long? S, long? E)[]
        {
            (null, 4000),
            (1000, null),
            (-1, 4000),
            (5000, 5000),
            (6000, 5000),
            (1000, 16_001), // > 15,000 ms ceiling
            (600_000, 601_000), // starts at or past runtime
        })
        {
            var ctrl = new MarkingController(FakeAuth.Person(marker))
            {
                ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
                AudioPreviewAccessOverride = (_, u) => (SampleVideo(), Gov(u, Roles.Marker)),
            };
            var bad = await Results.Run(await ctrl.AudioPreview(ItemId, s, e), ctrl.HttpContext);
            Assert.Equal(400, bad.Status);
            Assert.Contains("InvalidSpan", bad.Body);
        }

        // Invisible item and missing path both return 404.
        foreach (var video in new Video?[] { null, SampleVideo(path: "") })
        {
            var ctrl = new MarkingController(FakeAuth.Person(marker))
            {
                ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
                AudioPreviewAccessOverride = (_, u) => (video, Gov(u, Roles.Marker)),
            };
            var missing = await Results.Run(await ctrl.AudioPreview(ItemId, 1000, 4000), ctrl.HttpContext);
            Assert.Equal(404, missing.Status);
        }
    }

    [Fact]
    public async Task StreamsBoundedAudioWavWithNoStoreAndNosniffHeadersViaProviderOverride()
    {
        var marker = Results.NewUser("marker");
        string? seenPath = null;
        long seenStart = -1;
        long seenEnd = -1;
        var wav = FakeWav(960);
        MarkingController.PatchWavHeaderSizes(wav);

        var controller = new MarkingController(FakeAuth.Person(marker))
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
            AudioPreviewAccessOverride = (_, u) => (SampleVideo("/media/movie.mkv", runtimeMs: 100_000), Gov(u, Roles.Marker)),
            AudioPreviewProviderOverride = (path, start, end, _) =>
            {
                seenPath = path;
                seenStart = start;
                seenEnd = end;
                return Task.FromResult<Stream?>(new MemoryStream(wav, writable: false));
            },
        };

        // End slightly past runtime (102_000 > 100_000) clamps cleanly to runtime (100_000).
        var res = await Results.Run(await controller.AudioPreview(ItemId, 95_000, 102_000), controller.HttpContext);
        Assert.Equal(200, res.Status);
        Assert.Equal("audio/wav", res.ContentType);
        Assert.Equal("no-store", res.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", res.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("/media/movie.mkv", seenPath);
        Assert.Equal(95_000, seenStart);
        Assert.Equal(100_000, seenEnd);
        Assert.StartsWith("RIFF", res.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StillIsRefusedWithoutTheRightToMarkAndNeverKept()
    {
        var method = typeof(MarkingController).GetMethod(nameof(MarkingController.Still))!;
        Assert.Empty(method.GetCustomAttributes(typeof(AllowAnonymousAttribute), false));

        MarkingController Make(Microsoft.AspNetCore.Http.HttpContext http, string role, Video? video, byte[]? jpeg) => new(FakeAuth.Person(Results.NewUser(role)))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            AudioPreviewAccessOverride = (_, u) => (video, Gov(u, role)),
            StillProviderOverride = (_, atMs, _) => Task.FromResult(atMs == 5_000 ? jpeg : null),
        };
        async Task<(int Status, string Body)> Ask(string role, long? atMs, Video? video, byte[]? jpeg = null)
        {
            var c = Make(Results.NewContext(), role, video, jpeg);
            var r = await Results.Run(await c.Still(ItemId, atMs), c.HttpContext);
            return (r.Status, r.Body);
        }

        var apiKey = new MarkingController(FakeAuth.ApiKey()) { ControllerContext = new ControllerContext { HttpContext = Results.NewContext() } };
        Assert.Equal(403, (await Results.Run(await apiKey.Still(ItemId, 5_000), apiKey.HttpContext)).Status);
        Assert.Equal(403, (await Ask(Roles.Viewer, 5_000, SampleVideo())).Status);
        foreach (var at in new long?[] { null, -1, 600_000 })
            Assert.Equal(400, (await Ask(Roles.Marker, at, SampleVideo())).Status);
        Assert.Equal(404, (await Ask(Roles.Marker, 5_000, null)).Status);
        Assert.Equal(404, (await Ask(Roles.Marker, 5_000, SampleVideo(path: ""))).Status);
        Assert.Equal(502, (await Ask(Roles.Marker, 5_000, SampleVideo())).Status);

        var ok = Make(Results.NewContext(), Roles.Marker, SampleVideo(), [0xFF, 0xD8, 0xFF, 0xD9]);
        var res = await Results.Run(await ok.Still(ItemId, 5_000), ok.HttpContext);
        Assert.Equal(200, res.Status);
        Assert.Equal("image/jpeg", res.ContentType);
        Assert.Equal("no-store", res.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", res.Headers["X-Content-Type-Options"].ToString());
    }

    [Fact]
    public void PreviewStillSeeksOnceReadsOnlyFilesAndWritesToAPipe()
    {
        var args = FfmpegEdgeFinderMedia.BuildPreviewStillArguments("/media/film.mkv", 20_500).ToList();
        Assert.Equal("20.5", args[args.IndexOf("-ss") + 1]);
        Assert.True(args.IndexOf("-ss") < args.IndexOf("-i"));
        Assert.Equal(args.IndexOf("-ss"), args.LastIndexOf("-ss"));
        Assert.Equal("file", args[args.IndexOf("-protocol_whitelist") + 1]);
        Assert.Equal("file:/media/film.mkv", args[args.IndexOf("-i") + 1]);
        Assert.Equal("pipe:1", args[^1]);
    }

    [Fact]
    public void FfmpegUsesNoMoreThreadsThanTheServerMayUse()
    {
        Assert.Equal((1, 1), (FfmpegEdgeFinderMedia.CutThreads(1), FfmpegEdgeFinderMedia.StillThreads(1)));
        Assert.Equal((1, 2), (FfmpegEdgeFinderMedia.CutThreads(2), FfmpegEdgeFinderMedia.StillThreads(2)));
        Assert.Equal((4, 8), (FfmpegEdgeFinderMedia.CutThreads(8), FfmpegEdgeFinderMedia.StillThreads(8)));
        foreach (var args in new[] { FfmpegEdgeFinderMedia.BuildCutDetectArguments("/media/film.mkv", 60_000, 90_000), FfmpegEdgeFinderMedia.BuildPreviewStillArguments("/media/film.mkv", 60_000) })
            Assert.InRange(args.ToList().IndexOf("-threads"), 0, args.ToList().IndexOf("-i"));
    }

    [Fact]
    public void BuildsHybridFastAndAccurateSeekArgumentsAndPatchesWavHeaders()
    {
        var deep = MarkingController.BuildAudioPreviewArguments("/media/film.mkv", 20_500, 25_000);
        var inputIndex = deep.ToList().IndexOf("-i");
        Assert.True(inputIndex > 0);
        Assert.Equal("-ss", deep[inputIndex - 4]);
        Assert.Equal("15.5", deep[inputIndex - 3]); // pre-seek = startMs - 5000
        Assert.Equal("file:/media/film.mkv", deep[inputIndex + 1]);
        Assert.Equal("-ss", deep[inputIndex + 2]);
        Assert.Equal("5", deep[inputIndex + 3]); // remaining accurate seek
        Assert.Equal("-t", deep[inputIndex + 4]);
        Assert.Equal("4.5", deep[inputIndex + 5]);
        Assert.Contains("pipe:1", deep);
        Assert.Contains("wav", deep);
        Assert.Contains("24000", deep);

        var nearStart = MarkingController.BuildAudioPreviewArguments("/media/film.mkv", 2_000, 5_000);
        var nearInputIdx = nearStart.ToList().IndexOf("-i");
        Assert.DoesNotContain("-ss", nearStart.Take(nearInputIdx));
        Assert.Equal("-ss", nearStart[nearInputIdx + 2]);
        Assert.Equal("2", nearStart[nearInputIdx + 3]);
        Assert.Equal("3", nearStart[nearInputIdx + 5]);

        var wav = FakeWav(1024);
        MarkingController.PatchWavHeaderSizes(wav);
        Assert.Equal((uint)(wav.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4)));
        Assert.Equal(1024U, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40, 4)));
    }
}
