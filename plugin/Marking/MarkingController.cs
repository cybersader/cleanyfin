using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;
using Jellyfin.Data;
using Jellyfin.Plugin.Cleanyfin.AuthRange;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Profiles;
using Jellyfin.Plugin.Cleanyfin.Signing;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>
/// The household marking API (slice 2) and the pages that use it, all on Jellyfin's own origin. Every action is
/// taken as the authenticated Jellyfin user; request bodies carry values only, never an actor or a role, and every
/// role check happens here on the server through <see cref="MarkingService"/>. API keys are refused: they name no person.
/// </summary>
[ApiController]
[Authorize]
[Route("Cleanyfin/marking")]
public sealed class MarkingController(IAuthorizationContext auth, ILibraryManager? library = null,
    IMediaSegmentManager? segments = null, ILogger<MarkingController>? logger = null,
    ISubtitleEncoder? subtitleEncoder = null, IHttpClientFactory? httpClientFactory = null,
    HubSigningKeys? signingKeys = null, ISessionManager? sessionManager = null,
    TvHandoffStore? handoffStore = null, IMediaEncoder? mediaEncoder = null,
    ViewerProfileStore? profileStore = null, CleanyfinSegmentIndex? segmentIndex = null,
    TvPlaybackClock? tvPlaybackClock = null, EdgeFinderSettingsStore? edgeFinderSettings = null,
    EdgeFinderService? edgeFinderService = null) : ControllerBase
{
    internal const long MaxAudioPreviewMs = 15_000;
    private const int MaxAudioPreviewBytes = 2 * 1024 * 1024;
    private static readonly SemaphoreSlim AudioPreviewSlots = new(2);
    private static readonly SemaphoreSlim StillSlots = new(2);

    internal sealed record ProfileUserInfo(Guid UserId, string Name, bool IsAdmin, int? MaxParentalRatingScore);

    internal Func<PluginConfiguration?>? ConfigurationOverride { get; init; }
    internal Func<DateTimeOffset>? ClockOverride { get; init; }
    internal Func<string>? NonceOverride { get; init; }
    internal Func<string, long, long, CancellationToken, Task<Stream?>>? AudioPreviewProviderOverride { get; init; }
    internal Func<string, Guid, (Video? Video, Governance Governance)>? AudioPreviewAccessOverride { get; init; }
    internal Func<string, long, CancellationToken, Task<byte[]?>>? StillProviderOverride { get; init; }
    internal Func<Guid, (bool IsAdmin, IReadOnlyList<ProfileUserInfo> Users)>? ProfileAccessOverride { get; init; }
    internal Action<DateTimeOffset, string, string, string, string>? ProfileAuditOverride { get; init; }
    internal Func<Guid, Guid, (Video? Video, int? MaxParentalRatingScore)>? MuteAccessOverride { get; init; }
    internal Func<string, Guid, (Video? Video, Governance Governance, bool IsFilteredPointer)>? EdgeFinderAccessOverride { get; init; }
    internal Func<Guid, bool>? EdgeFinderAdminOverride { get; init; }
    internal Func<string?>? EdgeFinderFfmpegOverride { get; init; }
    internal bool EdgeFinderSkipFileExistsCheck { get; init; }
    private const int MaxBody = 64 * 1024;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid UserId, string HubUrl, string Fingerprint), HashSet<HubShare.SegmentKey>> ConfirmedHubShares = new();
    private static readonly string[] VersionedAssetResources =
    [
        "marking.css",
        "common.js",
        "capture.js",
        "capture-core.js",
        "scenes.css",
        "scenes.js",
        "scenes-core.js",
        "tools.js",
        "tools-core.js",
        "profiles.js",
        "profiles-core.js",
    ];
    private static readonly string[] HtmlPages = ["capture.html", "scenes.html", "tools.html", "profiles.html"];
    private static readonly Lazy<string> MarkingAssetVersion = new(ComputeMarkingAssetVersion);
    private static readonly Dictionary<string, string> Assets = new(StringComparer.Ordinal)
    {
        ["common.js"] = "text/javascript; charset=utf-8",
        ["capture.js"] = "text/javascript; charset=utf-8",
        ["capture-core.js"] = "text/javascript; charset=utf-8",
        ["scenes.js"] = "text/javascript; charset=utf-8",
        ["scenes-core.js"] = "text/javascript; charset=utf-8",
        ["scenes.css"] = "text/css; charset=utf-8",
        ["tools.js"] = "text/javascript; charset=utf-8",
        ["tools-core.js"] = "text/javascript; charset=utf-8",
        ["profiles.js"] = "text/javascript; charset=utf-8",
        ["profiles-core.js"] = "text/javascript; charset=utf-8",
        ["marking.css"] = "text/css; charset=utf-8",
        ["osd.js"] = "text/javascript; charset=utf-8",
        ["osd.css"] = "text/css; charset=utf-8",
        ["icon.svg"] = "image/svg+xml",
        ["icon-192.png"] = "image/png",
        ["icon-512.png"] = "image/png",
    };

    private HouseholdMarking Household => (HouseholdMarking)HttpContext.RequestServices?.GetService(typeof(HouseholdMarking))!;
    private ViewerProfileStore Profiles => profileStore ?? (ViewerProfileStore)HttpContext.RequestServices?.GetService(typeof(ViewerProfileStore))!;
    private CleanyfinSegmentIndex SegmentIndex => segmentIndex ?? (CleanyfinSegmentIndex)HttpContext.RequestServices?.GetService(typeof(CleanyfinSegmentIndex))!;
    private TvPlaybackClock? PlaybackClock => tvPlaybackClock ?? (TvPlaybackClock?)HttpContext.RequestServices?.GetService(typeof(TvPlaybackClock));
    private EdgeFinderSettingsStore EdgeSettings => edgeFinderSettings ?? (EdgeFinderSettingsStore)HttpContext.RequestServices?.GetService(typeof(EdgeFinderSettingsStore))!;
    private EdgeFinderService EdgeFinder => edgeFinderService ?? (EdgeFinderService)HttpContext.RequestServices?.GetService(typeof(EdgeFinderService))!;

    // ---------------- pages (static, no data; everything else needs a login) ----------------

    [AllowAnonymous, HttpGet("capture")]
    public IActionResult CapturePage() => Page("capture.html", "text/html; charset=utf-8");

    /// <summary>The scene list and trimmer a parent uses after pressing the button. The TV app's QR codes open this address.</summary>
    [AllowAnonymous, HttpGet("review")]
    public IActionResult ReviewPage() => Page("scenes.html", "text/html; charset=utf-8");

    /// <summary>Exact frame controls, subtitle scan, import and export, community data and settings.</summary>
    [AllowAnonymous, HttpGet("tools")]
    public IActionResult ToolsPage() => Page("tools.html", "text/html; charset=utf-8");

    [AllowAnonymous, HttpGet("profiles")]
    public IActionResult ProfilesPage() => Page("profiles.html", "text/html; charset=utf-8");

    [AllowAnonymous, HttpGet("assets/{name}")]
    public IActionResult Asset(string name) => Assets.TryGetValue(name, out var type) ? Page(name, type) : NotFound();

    /// <summary>Lets a phone add the capture page to its home screen as an app.</summary>
    [AllowAnonymous, HttpGet("manifest.webmanifest")]
    public IActionResult Manifest() => Page("manifest.webmanifest", "application/manifest+json; charset=utf-8");

    // Short addresses a person can type or remember. Redirects keep any reverse-proxy base path.

    [AllowAnonymous, HttpGet("~/cleanyfin")]
    public IActionResult ShortCapture() => Redirect(Request.PathBase.Add("/Cleanyfin/marking/capture").Value!);

    [AllowAnonymous, HttpGet("~/cleanyfin/review")]
    public IActionResult ShortReview() => Redirect(Request.PathBase.Add("/Cleanyfin/marking/review").Value!);

    [AllowAnonymous, HttpGet("~/cleanyfin/tools")]
    public IActionResult ShortTools() => Redirect(Request.PathBase.Add("/Cleanyfin/marking/tools").Value!);

    [AllowAnonymous, HttpGet("~/cleanyfin/profiles")]
    public IActionResult ShortProfiles() => Redirect(Request.PathBase.Add("/Cleanyfin/marking/profiles").Value!);

    private IActionResult Page(string name, string type)
    {
        using var s = typeof(MarkingController).Assembly.GetManifestResourceStream("Cleanyfin.Marking.Web." + name);
        if (s == null)
            return NotFound();
        using var m = new MemoryStream();
        s.CopyTo(m);
        var bytes = m.ToArray();
        var v = MarkingAssetVersion.Value;
        // Pages and modules name their files plainly; the content hash is added here so a phone never keeps an old copy.
        var isPage = HtmlPages.Contains(name);
        if (isPage || (name.EndsWith(".js", StringComparison.Ordinal) && VersionedAssetResources.Contains(name)))
        {
            var text = Encoding.UTF8.GetString(bytes);
            foreach (var asset in VersionedAssetResources)
                text = isPage
                    ? text.Replace($"\"assets/{asset}\"", $"\"assets/{asset}?v={v}\"", StringComparison.Ordinal)
                    : text.Replace($"from './{asset}';", $"from './{asset}?v={v}';", StringComparison.Ordinal);
            bytes = Encoding.UTF8.GetBytes(text);
        }
        var h = Response.Headers;
        h.CacheControl = isPage ? "no-store" : "no-cache";
        h["X-Content-Type-Options"] = "nosniff";
        h["Referrer-Policy"] = "no-referrer";
        h["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
            "media-src 'self' blob:; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        return File(bytes, type);
    }

    private static string ComputeMarkingAssetVersion()
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var resource in VersionedAssetResources)
        {
            using var stream = typeof(MarkingController).Assembly.GetManifestResourceStream("Cleanyfin.Marking.Web." + resource);
            if (stream is null)
                continue;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            hasher.AppendData(ms.ToArray());
        }
        return Convert.ToHexString(hasher.GetHashAndReset())[..12].ToLowerInvariant();
    }

    // ---------------- identity ----------------

    [HttpGet("me")]
    public async Task<IActionResult> Me() => await Act(null, (h, user) =>
    {
        // Derive hub signing identity outside the household lock and only when a hub URL is configured.
        var (hubConfigured, hubKeyId) = HubShare.ResolveHubMeta(ConfiguredHubUrl(), signingKeys, user);
        return h.Use(user, s => Json(new JsonObject
        {
            ["user"] = s.Actor,
            ["roles"] = new JsonArray(s.Roles.Select(r => (JsonNode)r!).ToArray()),
            ["mayMark"] = s.Governance.MayMark(s.Actor),
            ["mayReview"] = s.Governance.MayReview(s.Actor),
            ["suggester"] = s.Governance.IsSuggester(s.Actor),
            ["selfApproval"] = s.Governance.Approval.SelfApproval,
            ["governanceRev"] = s.Governance.Rev,
            ["governanceSource"] = s.GovernanceSource,
            ["serverRef"] = h.ServerRef,
            ["hubConfigured"] = hubConfigured,
            ["hubKeyId"] = hubKeyId,
        }));
    });

    private string ConfiguredHubUrl()
    {
        var cfg = ConfigurationOverride is not null ? ConfigurationOverride() : Plugin.Instance?.Configuration;
        return PluginConfiguration.PrimaryUrl(cfg?.ApiBaseUrl);
    }

    private IReadOnlyList<string> ConfiguredHubUrls()
    {
        var cfg = ConfigurationOverride is not null ? ConfigurationOverride() : Plugin.Instance?.Configuration;
        return PluginConfiguration.ParseHubUrls(cfg?.ApiBaseUrl);
    }

    [HttpGet("test-playback")]
    public async Task<IActionResult> TestPlayback() => await Act(null, (h, user) => h.Use(user, s =>
    {
        var enabled = HouseholdMarking.TestPlayback;
        var reports = new JsonArray();
        if (enabled && System.IO.File.Exists(Path.Combine(Plugin.Instance!.ShelfRoot, "evidence-register-v2.json")))
            foreach (var row in PointerEvidence.Load(HttpContext, test: true).Register.Rows.Where(r => PointerEvidence.CurrentBuild(r.Tuple, h.ServerVersion)))
                reports.Add(new JsonObject { ["layout"] = row.Tuple.Source.Container + ": " + row.Tuple.Source.TrackLayout,
                    ["player"] = row.Tuple.AppId + " " + row.Tuple.AppVersion + " · " + row.Tuple.DeviceMode + " · Jellyfin " + row.Tuple.JellyfinVersion,
                    ["silence"] = row.TestSeams!.Silence, ["pop"] = row.TestSeams.Pop, ["picture"] = row.TestSeams.KeptPicture,
                    ["sync"] = row.TestSeams.Sync, ["loss"] = row.TestSeams.KeptSoundLoss });
        return Json(new JsonObject { ["enabled"] = enabled, ["canChange"] = s.Roles.Contains(Roles.Admin), ["reports"] = reports });
    }));

    [HttpPost("test-playback/{setting}")]
    public async Task<IActionResult> ChangeTestPlayback(string setting) => await Act(null, (h, user) => h.Use(user, s =>
    {
        if (!s.Roles.Contains(Roles.Admin)) return Refuse(MarkingRefusal.NotPermitted);
        if (setting is not ("on" or "off")) return BadRequest();
        HouseholdMarking.SetTestPlayback(setting == "on");
        return NoContent();
    }));

    // ---------------- captures ----------------

    /// <summary>One capture-v1, as taken. Re-sending the identical capture is harmless (offline queue retries).</summary>
    [HttpPost("captures")]
    public async Task<IActionResult> AddCapture() => await Act(await Body(), (h, user, body) =>
    {
        var parsed = MarkingDocuments.ParseCapture(body);
        if (!parsed.Accepted)
            return Refuse(parsed.Reason!.Value);
        var capture = parsed.Value!;
        if (capture.Target.ServerRef != h.ServerRef || capture.Target.MediaSourceId != capture.Target.ItemId)
            return Refuse("BindingMismatch", 422);
        if (h.Visible(capture.Target.ItemId, user) == null)
            return h.IsFilteredPointer(capture.Target.ItemId) ? Refuse("FilteredItemNotSupported", 422) : Refuse("UnknownItem", 404);
        return h.Use(user, s =>
        {
            // The author is the person signed in. A body cannot speak for someone else.
            if (capture.Author != s.Actor)
                return Refuse(MarkingRefusal.NotPermitted);
            if (s.Store.FindCapture(capture.Ref) is { } existing)
                return MarkingDocuments.WriteCapture(existing).AsSpan().SequenceEqual(MarkingDocuments.WriteCapture(capture))
                    ? Json(new JsonObject { ["status"] = "already-stored", ["ref"] = capture.Ref })
                    : Refuse(MarkingRefusal.DuplicateReference);
            var added = s.Service.AddCapture(capture);
            return added.Accepted
                ? Json(new JsonObject { ["status"] = "stored", ["ref"] = capture.Ref }, 201)
                : Refuse(added.Reason!.Value);
        });
    });

    /// <summary>
    /// Server-side TV remote quick-mark and/or TV-to-phone handoff. Resolves the signed-in user's active playing
    /// session via <see cref="ISessionManager"/> (strict C-11 disambiguation; never guesses across devices), stores an
    /// honest <c>capture-v1</c> with a 2-second deterministic dedupe ref, and optionally records a 3-minute per-user
    /// handoff intent so opening Cleanyfin on a phone jumps straight to the captured moment.
    /// </summary>
    [HttpPost("quick-capture")]
    public async Task<IActionResult> QuickCapturePost() => await Act(await Body(), (h, user, body) =>
    {
        var parsed = MarkingRequests.ParseQuickCapture(body);
        if (!parsed.Accepted)
            return Refuse(parsed.Reason!.Value);
        var req = parsed.Value!;
        var now = (ClockOverride ?? (() => DateTimeOffset.UtcNow))().ToUniversalTime();
        var store = handoffStore ?? HttpContext.RequestServices?.GetService(typeof(TvHandoffStore)) as TvHandoffStore;
        if (store is not null && !store.TryAllowRate(user, now))
            return Refuse("RateLimited", 429);

        var mgr = sessionManager ?? HttpContext.RequestServices?.GetService(typeof(ISessionManager)) as ISessionManager;
        if (mgr is null)
            return Refuse("SessionManagerUnavailable", 503);

        var snapshots = mgr.Sessions
            .Where(s => s.NowPlayingItem is not null && (req.AnyViewer || s.UserId == user))
            .Select(s =>
            {
                var itemId = s.NowPlayingItem!.Id.ToString("N");
                var posMs = s.PlayState?.PositionTicks is { } pt && pt > 0 ? pt / TimeSpan.TicksPerMillisecond : 0L;
                var runtimeMs = s.NowPlayingItem.RunTimeTicks is { } rt && rt > 0 ? rt / TimeSpan.TicksPerMillisecond : 0L;
                DateTimeOffset? checkIn = s.LastPlaybackCheckIn == default
                    ? null
                    : new DateTimeOffset(DateTime.SpecifyKind(s.LastPlaybackCheckIn, DateTimeKind.Utc));
                return QuickCapture.WithPlayerReport(new PlayingSessionSnapshot(
                    s.Id ?? string.Empty,
                    s.UserId,
                    s.DeviceId ?? string.Empty,
                    s.DeviceName ?? string.Empty,
                    itemId,
                    itemId,
                    posMs,
                    runtimeMs,
                    s.PlayState?.IsPaused ?? false,
                    checkIn), PlaybackClock);
            })
            .ToArray();

        var actor = "jf:user:" + user.ToString("N");
        var plan = QuickCapture.SelectAndBuild(snapshots, user, actor, h.ServerRef, req, now, () => IsHouseholdAdmin(h, user));
        if (plan.Refusal is not null || plan.Session is null || plan.Capture is null)
            return Refuse(plan.Refusal ?? "NoActiveSession", plan.StatusCode);

        var itemId = plan.Session.ItemId;
        if (h.IsFilteredPointer(itemId))
            return Refuse("FilteredItemNotSupported", 422);
        if (h.Visible(itemId, user) is not { } video)
            return Refuse("UnknownItem", 404);

        string status = "handoff-only";
        int httpStatus = 200;
        string? storedRef = null;
        long resolvedAtMs = plan.AtMs;

        if (req.Mode is "mark" or "both")
        {
            var capture = plan.Capture;
            var captureReply = h.Use(user, s =>
            {
                if (s.Store.FindCapture(capture.Ref) is { } existing)
                {
                    if (existing.Author != s.Actor || existing.Target.ItemId != capture.Target.ItemId)
                        return Refuse(MarkingRefusal.DuplicateReference);
                    status = "already-stored";
                    httpStatus = 200;
                    storedRef = existing.Ref;
                    resolvedAtMs = existing.AtMs;
                    return (IActionResult?)null;
                }
                var added = s.Service.AddCapture(capture);
                if (!added.Accepted)
                    return Refuse(added.Reason!.Value);
                status = "stored";
                httpStatus = 201;
                storedRef = capture.Ref;
                return null;
            });
            if (captureReply is not null)
                return captureReply;
        }
        else if (!h.Use(user, s => s.Governance.IsMember(s.Actor)))
        {
            return Refuse(MarkingRefusal.UnknownMember);
        }

        DateTimeOffset? handoffExpires = null;
        if (req.Mode is "handoff" or "both" && store is not null)
        {
            handoffExpires = now + TvHandoffStore.HandoffTtl;
            store.SetHandoff(user, new TvHandoffIntent(
                itemId,
                resolvedAtMs,
                storedRef,
                string.IsNullOrWhiteSpace(plan.Session.DeviceName) ? null : plan.Session.DeviceName,
                actor,
                now,
                handoffExpires.Value));
        }

        return Json(new JsonObject
        {
            ["status"] = status,
            ["ref"] = storedRef,
            ["itemId"] = itemId,
            ["itemName"] = video.Name,
            ["atMs"] = resolvedAtMs,
            ["author"] = actor,
            ["handoffActive"] = handoffExpires.HasValue,
            ["handoffExpiresAtUnix"] = handoffExpires?.ToUnixTimeSeconds(),
        }, httpStatus);
    });

    /// <summary>Returns this signed-in user's active TV-to-phone handoff intent, after re-verifying item visibility.</summary>
    [HttpGet("handoff")]
    public async Task<IActionResult> GetHandoff() => await Act(null, (h, user) =>
    {
        var store = handoffStore ?? HttpContext.RequestServices?.GetService(typeof(TvHandoffStore)) as TvHandoffStore;
        var now = (ClockOverride ?? (() => DateTimeOffset.UtcNow))().ToUniversalTime();
        var intent = store?.GetHandoff(user, now);
        if (intent is null)
            return Json(new JsonObject { ["active"] = false });

        if (h.IsFilteredPointer(intent.ItemId) || h.Visible(intent.ItemId, user) is not { } video)
        {
            store?.ClearHandoff(user);
            return Json(new JsonObject { ["active"] = false });
        }

        return Json(new JsonObject
        {
            ["active"] = true,
            ["itemId"] = intent.ItemId,
            ["itemName"] = video.Name,
            ["atMs"] = intent.AtMs,
            ["captureRef"] = intent.CaptureRef,
            ["deviceName"] = intent.DeviceName,
            ["author"] = intent.Author,
            ["createdAtUnix"] = intent.CreatedAtUtc.ToUnixTimeSeconds(),
            ["expiresAtUnix"] = intent.ExpiresAtUtc.ToUnixTimeSeconds(),
        });
    });

    /// <summary>Dismisses this signed-in user's active TV-to-phone handoff banner without deleting any stored capture.</summary>
    [HttpDelete("handoff")]
    public async Task<IActionResult> ClearHandoff() => await Act(null, (_, user) =>
    {
        var store = handoffStore ?? HttpContext.RequestServices?.GetService(typeof(TvHandoffStore)) as TvHandoffStore;
        store?.ClearHandoff(user);
        return NoContent();
    });

    // ---------------- review data ----------------

    /// <summary>
    /// Items with captures or marks that the caller may see, the latest press first, with how many scenes still need a
    /// check and how many decisions are not turned on yet.
    /// </summary>
    [HttpGet("items")]
    public async Task<IActionResult> Items() => await Act(null, (h, user) =>
    {
        var (work, events) = h.Use(user, s =>
        {
            var reviewer = s.Governance.MayMark(s.Actor);
            var captures = s.Store.Captures().Where(c => reviewer || c.Author == s.Actor).ToLookup(c => c.Target.ItemId);
            var marks = (reviewer ? s.Store.LatestMarks() : []).Where(m => ItemOf(m.BindingRev) is not null).ToLookup(m => ItemOf(m.BindingRev)!);
            return (captures.Select(g => g.Key).Union(marks.Select(g => g.Key), StringComparer.Ordinal)
                    .Select(id => (Id: id, Captures: captures[id].ToArray(), Marks: marks[id].ToArray())).ToArray(),
                AuditLog.Verify(s.Store.AuditLines()).Value);
        });
        var snapshots = HouseholdSnapshots.ForPlugin();
        var list = new List<(DateTimeOffset? Last, JsonObject Row)>();
        foreach (var (id, captures, marks) in work)
        {
            if (h.Visible(id, user) is not { } video)
                continue;
            // Only a title someone already worked on is compared with its file and its published snapshot.
            var bindingRev = marks.Length > 0 ? CurrentBinding(h, video)?.BindingRev : null;
            var published = marks.Length > 0 ? snapshots.Read(video.Id, events).Snapshot : null;
            var (toCheck, waiting) = SceneStates.Count(captures, marks, published, bindingRev);
            DateTimeOffset? last = captures.Length > 0 ? captures.Max(c => c.CapturedAt) : null;
            var row = TitleJson(id, video);
            row["captures"] = captures.Length;
            row["marks"] = marks.Length;
            row["toCheck"] = toCheck;
            row["waiting"] = waiting;
            row["lastPressAtUnix"] = last?.ToUnixTimeSeconds();
            list.Add((last, row));
        }
        return Json(new JsonObject
        {
            ["items"] = new JsonArray(list.OrderByDescending(x => x.Last ?? DateTimeOffset.MinValue)
                .ThenBy(x => (string?)x.Row["name"], StringComparer.OrdinalIgnoreCase).Select(x => (JsonNode)x.Row).ToArray()),
        });
    });

    private static JsonObject TitleJson(string itemId, Video video)
    {
        var episode = video as Episode;
        return new JsonObject
        {
            ["itemId"] = itemId, ["name"] = video.Name, ["year"] = video.ProductionYear,
            ["seriesName"] = episode?.SeriesName, ["season"] = episode?.ParentIndexNumber, ["episode"] = episode?.IndexNumber,
        };
    }

    /// <summary>Searches visible movies and episodes so markers can open any library title for subtitle scanning.</summary>
    [HttpGet("library")]
    public async Task<IActionResult> Library([FromQuery] string? q = null, [FromQuery] int limit = 25) =>
        await Act(null, (h, user) =>
        {
            if (!h.Use(user, s => s.Governance.MayMark(s.Actor)))
                return Refuse(MarkingRefusal.NotPermitted);
            // Run library query and media-source inspection outside the global marking lock.
            var list = new JsonArray();
            foreach (var v in h.SearchLibrary(user, q, limit))
            {
                var ep = v as Episode;
                list.Add(new JsonObject
                {
                    ["itemId"] = v.Id.ToString("N"),
                    ["name"] = v.Name,
                    ["year"] = v.ProductionYear,
                    ["seriesName"] = ep?.SeriesName,
                    ["season"] = ep?.ParentIndexNumber,
                    ["episode"] = ep?.IndexNumber,
                    ["kind"] = ep is not null ? "episode" : "movie",
                    ["hasTextSubtitles"] = SubtitleLoader.HasTextSubtitles(v),
                });
            }
            return Json(new JsonObject { ["items"] = list });
        });

    /// <summary>Lists subtitle tracks on one visible item so the reviewer can pick a text track to scan.</summary>
    [HttpGet("items/{itemId}/subtitles")]
    public async Task<IActionResult> Subtitles(string itemId) => await Act(null, (h, user) =>
    {
        if (h.Visible(itemId, user) is not { } video)
            return Refuse("UnknownItem", 404);
        return h.Use(user, s =>
        {
            if (!s.Governance.MayMark(s.Actor))
                return Refuse(MarkingRefusal.NotPermitted);
            var tracks = new JsonArray();
            foreach (var t in SubtitleLoader.ListTracks(video))
            {
                tracks.Add(new JsonObject
                {
                    ["index"] = t.Index,
                    ["language"] = t.Language,
                    ["displayTitle"] = t.DisplayTitle,
                    ["codec"] = t.Codec,
                    ["isExternal"] = t.IsExternal,
                    ["isText"] = t.IsText,
                    ["isDefault"] = t.IsDefault,
                    ["isForced"] = t.IsForced,
                });
            }
            return Json(new JsonObject { ["tracks"] = tracks });
        });
    });

    /// <summary>
    /// Read-only profanity scan of one text subtitle track or uploaded .srt/.vtt payload. Returns ephemeral cue
    /// previews for human vetting and writes nothing to disk or the audit log.
    /// </summary>
    [HttpPost("items/{itemId}/subtitle-scan")]
    public async Task<IActionResult> SubtitleScan(string itemId) =>
        await ActAsync(await Body(SubtitleParser.MaxBytes + 4096), async (h, user, body) =>
        {
            var parsed = MarkingRequests.ParseSubtitleScan(body);
            if (!parsed.Accepted)
                return Refuse(parsed.Reason!.Value);
            if (h.Visible(itemId, user) is not { } video)
                return Refuse("UnknownItem", 404);
            var allowed = h.Use(user, s => s.Governance.MayMark(s.Actor));
            if (!allowed)
                return Refuse(MarkingRefusal.NotPermitted);

            var req = parsed.Value!;
            string text;
            string source;
            if (req.SubtitleText is not null)
            {
                text = req.SubtitleText;
                source = "upload";
            }
            else
            {
                var loaded = await SubtitleLoader.LoadTextAsync(video, req.StreamIndex!.Value, subtitleEncoder,
                    HttpContext.RequestAborted).ConfigureAwait(false);
                if (loaded.Text is null)
                    return Refuse(loaded.Refusal ?? "SubtitleReadFailed", loaded.StatusCode);
                text = loaded.Text;
                source = loaded.Source ?? "track";
            }

            var existing = h.Use(user, s => s.Store.LatestMarks()
                .Where(m => ItemOf(m.BindingRev) == itemId && m.State is MarkingService.Proposed or MarkingService.Accepted)
                .Select(m => (m.StartMs, m.EndMs))
                .ToArray());

            ImmutableArray<SubtitleCue> cues;
            try
            {
                cues = SubtitleParser.Parse(text);
            }
            catch (ArgumentException)
            {
                return Refuse(MarkingRefusal.LimitExceeded);
            }
            long? durationMs = video.RunTimeTicks is { } ticks && ticks > 0 ? ticks / 10_000 : null;
            var report = ProfanityScanner.Scan(cues, req.MinSeverity, req.PadMs, durationMs, existing);

            var suggestions = new JsonArray();
            foreach (var sug in report.Suggestions)
            {
                suggestions.Add(new JsonObject
                {
                    ["cueIndex"] = sug.CueIndex,
                    ["startMs"] = sug.StartMs,
                    ["endMs"] = sug.EndMs,
                    ["severity"] = sug.Severity,
                    ["matchedTerms"] = new JsonArray(sug.MatchedTerms.Select(t => (JsonNode)t!).ToArray()),
                    ["flags"] = new JsonArray((sug.Flags.IsDefault ? ImmutableArray<string>.Empty : sug.Flags).Select(f => (JsonNode)f!).ToArray()),
                    ["previewText"] = sug.PreviewText,
                    ["alreadyCovered"] = sug.AlreadyCovered,
                });
            }
            return Json(new JsonObject
            {
                ["cueCount"] = report.CueCount,
                ["matchCount"] = report.Suggestions.Length,
                ["source"] = source,
                ["suggestions"] = suggestions,
            });
        });

    /// <summary>Creates proposed auto:subtitle marks for human-vetted subtitle suggestions on the verified edition.</summary>
    [HttpPost("items/{itemId}/subtitle-marks")]
    public async Task<IActionResult> CreateSubtitleMarks(string itemId) =>
        await Act(await Body(256 * 1024), (h, user, body) =>
        {
            var parsed = MarkingRequests.ParseSubtitleMarks(body);
            if (!parsed.Accepted)
                return Refuse(parsed.Reason!.Value);
            if (h.Visible(itemId, user) is not { } video)
                return Refuse("UnknownItem", 404);
            var binding = h.Bind(video);
            return h.Use(user, s =>
            {
                if (!s.Governance.MayMark(s.Actor))
                    return Refuse(MarkingRefusal.NotPermitted);
                // Validate every mark before saving anything so a bad entry never leaves a half-committed batch.
                foreach (var edit in parsed.Value!.Marks)
                {
                    var check = s.Service.ValidateDerived(edit, "auto:subtitle", s.Actor);
                    if (!check.Accepted)
                        return Refuse(check.Reason!.Value);
                }
                var created = new JsonArray();
                foreach (var edit in parsed.Value.Marks)
                {
                    var markRef = "mark:" + Guid.NewGuid().ToString("N");
                    var made = s.Service.ProposeFromSubtitle(markRef, binding.BindingRev, edit, s.Actor);
                    if (!made.Accepted)
                        return Refuse(made.Reason!.Value);
                    var node = JsonNode.Parse(MarkingDocuments.WriteMark(made.Value!))!.AsObject();
                    node["fileChanged"] = false;
                    created.Add(node);
                }
                return Json(new JsonObject { ["count"] = created.Count, ["marks"] = created }, 201);
            });
        });

    /// <summary>Accepts an explicit list of reviewed mark revisions on one item, preserving per-mark audit events.</summary>
    [HttpPost("items/{itemId}/accept-proposed")]
    public async Task<IActionResult> AcceptProposed(string itemId) =>
        await Act(await Body(64 * 1024), (h, user, body) =>
        {
            var parsed = MarkingRequests.ParseAcceptBatch(body);
            if (!parsed.Accepted)
                return Refuse(parsed.Reason!.Value);
            if (h.Visible(itemId, user) is not { } video)
                return Refuse("UnknownItem", 404);
            var current = CurrentBinding(h, video);
            return h.Use(user, s =>
            {
                if (!s.Governance.MayReview(s.Actor))
                    return Refuse(MarkingRefusal.NotPermitted);
                int accepted = 0, failed = 0;
                var results = new JsonArray();
                foreach (var item in parsed.Value!.Marks)
                {
                    var mark = s.Store.FindMark(item.Ref);
                    if (mark is null || ItemOf(mark.BindingRev) != itemId)
                    {
                        failed++;
                        results.Add(new JsonObject { ["ref"] = item.Ref, ["rev"] = item.Rev, ["status"] = "refused", ["refusal"] = MarkingRefusal.UnknownMark.ToString() });
                        continue;
                    }
                    var decided = s.Service.Accept(item.Ref, item.Rev, s.Actor, current);
                    if (decided.Accepted)
                    {
                        accepted++;
                        results.Add(new JsonObject { ["ref"] = item.Ref, ["rev"] = item.Rev, ["status"] = "accepted", ["seq"] = decided.Value!.Seq });
                    }
                    else
                    {
                        failed++;
                        results.Add(new JsonObject { ["ref"] = item.Ref, ["rev"] = item.Rev, ["status"] = "refused", ["refusal"] = decided.Reason!.Value.ToString() });
                    }
                }
                return Json(new JsonObject { ["accepted"] = accepted, ["failed"] = failed, ["results"] = results });
            });
        });

    /// <summary>Read-only preview of an uploaded .mcf or .edl filter file against one visible item.</summary>
    [HttpPost("items/{itemId}/import-preview")]
    public async Task<IActionResult> ImportPreview(string itemId) =>
        await Act(await Body(FilterInterop.MaxBytes + 4096), (h, user, body) =>
        {
            var parsed = MarkingRequests.ParseFilterImportPreview(body);
            if (!parsed.Accepted)
                return Refuse(parsed.Reason!.Value);
            if (h.Visible(itemId, user) is not { } video)
                return Refuse("UnknownItem", 404);
            return h.Use(user, s =>
            {
                if (!s.Governance.MayMark(s.Actor))
                    return Refuse(MarkingRefusal.NotPermitted);
                var existing = s.Store.LatestMarks()
                    .Where(m => ItemOf(m.BindingRev) == itemId && m.State is MarkingService.Proposed or MarkingService.Accepted)
                    .Select(m => (m.StartMs, m.EndMs))
                    .ToArray();
                long? durationMs = video.RunTimeTicks is { } ticks && ticks > 0 ? ticks / 10_000 : null;
                FilterImportReport report;
                try
                {
                    report = FilterInterop.Parse(parsed.Value!.Content, parsed.Value.Format, durationMs, existing);
                }
                catch (ArgumentException)
                {
                    return Refuse(MarkingRefusal.LimitExceeded);
                }
                var entries = new JsonArray();
                foreach (var e in report.Entries)
                {
                    // Drop subcategories unknown to this household's taxonomy so import-marks never fails on previewed rows.
                    var sub = e.Subcategory is { } sc &&
                        s.Service.ValidateDerived(new(e.StartMs, e.EndMs, e.Category, sc, e.Severity, e.Action), "import:" + report.Format, s.Actor).Accepted
                        ? sc : null;
                    entries.Add(new JsonObject
                    {
                        ["index"] = e.Index,
                        ["startMs"] = e.StartMs,
                        ["endMs"] = e.EndMs,
                        ["category"] = e.Category,
                        ["severity"] = e.Severity,
                        ["action"] = e.Action,
                        ["subcategory"] = sub,
                        ["rawLabel"] = e.RawLabel,
                        ["alreadyCovered"] = e.AlreadyCovered,
                    });
                }
                return Json(new JsonObject
                {
                    ["format"] = report.Format,
                    ["totalEntries"] = report.TotalEntries,
                    ["skippedLines"] = report.SkippedLines,
                    ["entries"] = entries,
                });
            });
        });

    /// <summary>Creates proposed marks from human-vetted .mcf or .edl entries on the verified edition.</summary>
    [HttpPost("items/{itemId}/import-marks")]
    public async Task<IActionResult> ImportMarks(string itemId) =>
        await Act(await Body(256 * 1024), (h, user, body) =>
        {
            var parsed = MarkingRequests.ParseFilterImportMarks(body);
            if (!parsed.Accepted)
                return Refuse(parsed.Reason!.Value);
            if (h.Visible(itemId, user) is not { } video)
                return Refuse("UnknownItem", 404);
            var binding = h.Bind(video);
            var method = parsed.Value!.Format == "mcf" ? "import:mcf" : "import:edl";
            return h.Use(user, s =>
            {
                if (!s.Governance.MayMark(s.Actor))
                    return Refuse(MarkingRefusal.NotPermitted);
                // Validate every entry up front so a refusal never half-commits earlier marks.
                foreach (var edit in parsed.Value.Marks)
                {
                    var check = s.Service.ValidateDerived(edit, method, s.Actor);
                    if (!check.Accepted)
                        return Refuse(check.Reason!.Value);
                }
                var created = new JsonArray();
                foreach (var edit in parsed.Value.Marks)
                {
                    var markRef = "mark:" + Guid.NewGuid().ToString("N");
                    var made = s.Service.ProposeFromImport(markRef, binding.BindingRev, edit, method, s.Actor, parsed.Value.Origin);
                    if (!made.Accepted)
                        return Refuse(made.Reason!.Value);
                    var node = JsonNode.Parse(MarkingDocuments.WriteMark(made.Value!))!.AsObject();
                    node["fileChanged"] = false;
                    node["externalImport"] = HubShare.IsExternalImport(made.Value!, s.Store);
                    created.Add(node);
                }
                return Json(new JsonObject { ["count"] = created.Count, ["marks"] = created }, 201);
            });
        });

    /// <summary>Exports reviewed marks for one item as upstream MovieContentFilter 1.1.0 (.mcf) or Kodi/MPlayer (.edl).</summary>
    [HttpGet("items/{itemId}/export")]
    public async Task<IActionResult> Export(string itemId, [FromQuery] string format = "mcf", [FromQuery] string scope = "accepted") =>
        await Act(null, (h, user) =>
        {
            var fmt = (format ?? "mcf").Trim().ToLowerInvariant();
            if (fmt is not ("mcf" or "edl"))
                return Refuse(MarkingRefusal.InvalidValue);
            var sc = (scope ?? "accepted").Trim().ToLowerInvariant();
            if (sc is not ("accepted" or "all"))
                return Refuse(MarkingRefusal.InvalidValue);
            if (h.Visible(itemId, user) is not { } video)
                return Refuse("UnknownItem", 404);
            return h.Use(user, s =>
            {
                if (!s.Governance.MayMark(s.Actor))
                    return Refuse(MarkingRefusal.NotPermitted);
                var marks = s.Store.LatestMarks()
                    .Where(m => ItemOf(m.BindingRev) == itemId && m.IsComplete &&
                        (sc == "all" ? m.State is MarkingService.Accepted or MarkingService.Proposed : m.State == MarkingService.Accepted))
                    .ToArray();
                long? durationMs = video.RunTimeTicks is > 0 ? video.RunTimeTicks.Value / 10_000 : null;
                var payload = fmt == "mcf" ? FilterInterop.ExportMcf(marks, durationMs) : FilterInterop.ExportEdl(marks);
                var safeName = SafeAsciiFilename(video.Name, itemId);
                Response.Headers["Content-Disposition"] = $"attachment; filename=\"{safeName}.{fmt}\"";
                return Content(payload, fmt == "mcf" ? "text/vtt; charset=utf-8" : "text/plain; charset=utf-8");
            });
        });

    internal static string SafeAsciiFilename(string? name, string fallback)
    {
        var safe = new string((name ?? string.Empty).Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or ' ').ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(safe))
            safe = new string(fallback.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_').ToArray());
        return (string.IsNullOrWhiteSpace(safe) ? "cleanyfin" : safe).Replace(' ', '_');
    }

    /// <summary>
    /// Captures and current marks for one item, its verified binding and frame rate. Markers and reviewers see the whole
    /// household's work on the item; anyone else sees only their own captures.
    /// </summary>
    [HttpGet("items/{itemId}")]
    public async Task<IActionResult> Item(string itemId) => await Act(null, (h, user) =>
    {
        if (h.Visible(itemId, user) is not { } video)
            return Refuse("UnknownItem", 404);
        SourceBinding? binding = null;
        string? bindingRefusal = null;
        try { binding = h.Bind(video); }
        catch (Refused r) { bindingRefusal = r.Reason.ToString(); }
        var edition = h.EditionStatus(video);
        var stream = video.GetMediaSources(false).FirstOrDefault()?.MediaStreams.FirstOrDefault(m => m.Type == MediaStreamType.Video);
        return h.Use(user, s =>
        {
            var team = s.Governance.MayMark(s.Actor);
            var captures = new JsonArray(s.Store.Captures().Where(c => c.Target.ItemId == itemId && (team || c.Author == s.Actor))
                .Select(c => JsonNode.Parse(MarkingDocuments.WriteCapture(c))).ToArray());
            var marks = new JsonArray();
            if (team)
            {
                var published = HouseholdSnapshots.ForPlugin().Read(video.Id, AuditLog.Verify(s.Store.AuditLines()).Value).Snapshot;
                foreach (var m in s.Store.LatestMarks().Where(m => ItemOf(m.BindingRev) == itemId))
                {
                    var node = JsonNode.Parse(MarkingDocuments.WriteMark(m))!.AsObject();
                    // Marks stay with the exact file they were made on. A changed file is shown, never carried over.
                    node["fileChanged"] = binding == null || m.BindingRev != binding.BindingRev;
                    node["externalImport"] = HubShare.IsExternalImport(m, s.Store);
                    // Whether the published snapshot carries this mark: "current", "older" (edited since) or null.
                    node["turnedOn"] = SceneStates.TurnedOn(m, published);
                    marks.Add(node);
                }
            }
            var item = TitleJson(itemId, video);
            item["mediaSourceId"] = itemId;
            item["runtimeMs"] = (video.RunTimeTicks ?? 0) / 10_000;
            item["frameRate"] = stream?.RealFrameRate is { } fps ? JsonValue.Create((double)fps) : null;
            return Json(new JsonObject
            {
                ["item"] = item,
                ["binding"] = binding == null ? null : JsonNode.Parse(MarkingDocuments.WriteBinding(binding)),
                ["bindingRefusal"] = bindingRefusal,
                // The file check: queued / verifying (with bytes done of total) / verified / refused.
                ["edition"] = new JsonObject
                {
                    ["state"] = edition.State, ["bytesDone"] = edition.Done, ["bytesTotal"] = edition.Total, ["reason"] = edition.Reason,
                },
                // Open marks made on another edition of this item: they stay, never move, and block publishing.
                ["reviewAgain"] = team && binding != null ? s.Service.StaleMarks(binding).Count() : 0,
                ["captures"] = captures,
                ["marks"] = marks,
            });
        });
    });

    // ---------------- marks ----------------

    /// <summary>A draft over a capture's search window, or a mark placed at exact values the caller supplies.</summary>
    [HttpPost("marks")]
    public async Task<IActionResult> CreateMark() => await Act(await Body(), (h, user, body) =>
    {
        var parsed = MarkingRequests.ParseDraft(body);
        if (!parsed.Accepted)
            return Refuse(parsed.Reason!.Value);
        var request = parsed.Value!;
        var target = h.Use(user, s => s.Store.FindCapture(request.CaptureRef)?.Target.ItemId);
        if (target == null || h.Visible(target, user) is not { } video)
            return Refuse(MarkingRefusal.UnknownCapture);
        var binding = h.Bind(video);
        return h.Use(user, s =>
        {
            var markRef = "mark:" + Guid.NewGuid().ToString("N");
            var made = request.Exact is { } exact
                ? s.Service.PlaceFromCapture(request.CaptureRef, markRef, binding.BindingRev, exact, s.Actor, request.Seen)
                : s.Service.CaptureToDraftMark(request.CaptureRef, markRef, binding.BindingRev, s.Actor, request.Seen);
            return made.Accepted ? MarkJson(made.Value!, binding, s.Store, 201) : Refuse(made.Reason!.Value);
        });
    });

    /// <summary>Exact bounds and classification as a new revision; the caller names the revision they edited.</summary>
    [HttpPut("marks/{markRef}")]
    public async Task<IActionResult> EditMark(string markRef) => await Act(await Body(), (h, user, body) =>
    {
        var parsed = MarkingRequests.ParseEdit(body);
        if (!parsed.Accepted)
            return Refuse(parsed.Reason!.Value);
        return OnMark(h, user, markRef, (s, _) =>
        {
            var edited = s.Service.Edit(markRef, parsed.Value!.Rev, parsed.Value.Edit, s.Actor, parsed.Value.ExpectedState);
            return edited.Accepted ? MarkJson(edited.Value!, null, s.Store) : Refuse(edited.Reason!.Value);
        });
    });

    [HttpPost("marks/{markRef}/accept")]
    public Task<IActionResult> Accept(string markRef) => Decide(markRef,
        (s, request, current) => s.Service.Accept(markRef, request.Rev, s.Actor, current, request.Replaces), accept: true);

    [HttpPost("marks/{markRef}/reject")]
    public Task<IActionResult> Reject(string markRef) => Decide(markRef, (s, request, _) => s.Service.Reject(markRef, request.Rev, s.Actor));

    [HttpPost("marks/{markRef}/withdraw")]
    public Task<IActionResult> Withdraw(string markRef) => Decide(markRef, (s, request, _) => s.Service.Withdraw(markRef, request.Rev, s.Actor));

    private async Task<IActionResult> Decide(string markRef,
        Func<MarkingSession, RevisionRequest, SourceBinding?, MarkingResult<AuditEvent>> decide, bool accept = false) =>
        await Act(await Body(), (h, user, body) =>
        {
            var parsed = accept ? MarkingRequests.ParseAccept(body) : MarkingRequests.ParseRevision(body);
            if (!parsed.Accepted)
                return Refuse(parsed.Reason!.Value);
            return OnMark(h, user, markRef, (s, current) =>
            {
                var decided = decide(s, parsed.Value!, current);
                return decided.Accepted ? Json(EventJson(decided.Value!)) : Refuse(decided.Reason!.Value);
            }, bind: accept);
        });

    private IActionResult OnMark(HouseholdMarking h, Guid user, string markRef, Func<MarkingSession, SourceBinding?, IActionResult> body,
        bool bind = false)
    {
        var item = h.Use(user, s => s.Store.FindMark(markRef) is { } m ? ItemOf(m.BindingRev) : null);
        if (item == null || h.Visible(item, user) is not { } video)
            return Refuse(MarkingRefusal.UnknownMark);
        var current = bind ? CurrentBinding(h, video) : null;
        return h.Use(user, s => body(s, current));
    }

    /// <summary>The file's verified edition, or null while it is being checked or cannot be bound.</summary>
    private static SourceBinding? CurrentBinding(HouseholdMarking h, Video video)
    {
        try { return h.Bind(video); }
        catch (Refused) { return null; }
    }

    // ---------------- publish and audit ----------------

    /// <summary>
    /// Accepted marks for the item's current binding become annotation-snapshot-v1, written to the shelf's
    /// <c>snapshots/&lt;item&gt;.json</c>, where the existing resolver reads it. Reviewers only. Afterwards Jellyfin is
    /// asked to re-read the segment providers for that video (never overwriting other providers' segments), and the
    /// reply says how many marks became native skips, of which type, and whether the refresh ran. A failed refresh
    /// leaves the publish in place.
    /// </summary>
    [HttpPost("items/{itemId}/publish")]
    public async Task<IActionResult> Publish(string itemId)
    {
        Video? published = null;
        JsonObject? result = null;
        AcceptedAnnotationSnapshot? snapshot = null;
        var response = await Act(await Body(), (h, user, body) =>
        {
            var parsed = MarkingRequests.ParsePublish(body);
            if (!parsed.Accepted)
                return Refuse(parsed.Reason!.Value);
            if (h.Visible(itemId, user) is not { } video)
                return Refuse("UnknownItem", 404);
            var binding = h.Bind(video);
            return h.Use(user, s =>
            {
                var rev = "home:snap:" + DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfffffff", CultureInfo.InvariantCulture);
                // Staged before the snapshot.publish event and renamed into place after it; a failed write is a 503 and
                // the audit record does not end on a publish that did not happen.
                var done = s.Service.Publish(binding, s.Actor, rev, parsed.Value!.ExpiresAt,
                    HouseholdMarking.SnapshotTarget(itemId));
                if (!done.Accepted)
                    return Refuse(done.Reason!.Value);
                (published, snapshot) = (video, done.Value!.Snapshot);
                result = new JsonObject
                {
                    ["snapshotRev"] = rev,
                    ["annotations"] = snapshot.Annotations.Length,
                    ["sha256"] = done.Value.Event.Digest,
                    ["auditSeq"] = done.Value.Event.Seq,
                    ["bindingRev"] = binding.BindingRev,
                };
                return Json(result);
            });
        });
        if (published is null || result is null || snapshot is null)
            return response;
        // Outside the marking lock: the providers (this plugin's included) read the record while they run.
        var refreshed = await SegmentRefresh.RunAsync(segments, library, published, logger, HttpContext.RequestAborted);
        if (!refreshed)
        {
            // Drop any stale cached index when segment providers did not re-run so per-viewer skips and live Web mutes
            // immediately reflect the freshly published household snapshot.
            (segmentIndex ?? (CleanyfinSegmentIndex?)HttpContext.RequestServices?.GetService(typeof(CleanyfinSegmentIndex)))?.Remove(published.Id);
        }
        SegmentRefresh.Describe(result, snapshot, published.RunTimeTicks, Plugin.Instance?.Configuration, refreshed);
        return Json(result);
    }

    /// <summary>
    /// Explicitly shares accepted household marks for the item's current binding to the configured cleanyfin hub,
    /// signed per-segment with the signed-in reviewer's Ed25519 key (<c>cleanyfin-request-v1</c>). Never automatic,
    /// never sends household subcategories or free text (R01), and stops early on read-only mirrors or rate limits.
    /// </summary>
    [HttpPost("items/{itemId}/share-hub")]
    public async Task<IActionResult> ShareHub(string itemId) =>
        await ActAsync(await Body(), async (h, user, body) =>
        {
            if (!HasCc0Confirmation(body))
                return Refuse("Cc0ConfirmationRequired", 400);
            var apiBase = ConfiguredHubUrl();
            if (apiBase.Length == 0)
                return Refuse("HubNotConfigured", 409);
            if (h.Visible(itemId, user) is not { } video)
                return Refuse("UnknownItem", 404);
            var binding = h.Bind(video);
            Mark[] accepted = [];
            int excludedExternal = 0;
            var permitted = h.Use(user, s =>
            {
                var selected = HubShare.SelectShareableMarks(s.Governance, s.Actor, binding.BindingRev, s.Store.LatestMarks(), s.Store);
                accepted = selected.Marks;
                excludedExternal = selected.ExcludedExternal;
                return selected.Permitted;
            });
            if (!permitted)
                return Refuse(MarkingRefusal.NotPermitted);
            if (accepted.Length == 0)
            {
                if (excludedExternal > 0)
                {
                    Response.Headers["X-Cleanyfin-Refusal"] = "NothingToShare";
                    return Json(new JsonObject { ["refusal"] = "NothingToShare", ["excludedExternal"] = excludedExternal }, 409);
                }
                return Refuse("NothingToShare", 409);
            }

            HubSigningKey? key = null;
            if (signingKeys is not null)
            {
                try { key = signingKeys.For(user); }
                catch (Exception) { key = null; }
            }
            if (key is null || httpClientFactory is null)
                return Refuse("SigningKeyUnavailable", 500);

            var durationMs = video.RunTimeTicks is > 0 ? video.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond : 0L;
            if (durationMs <= 0)
                return Refuse("UnknownDuration", 409);
            var fingerprint = Moviehash.Fingerprint(video.Path, video.Id);
            var cacheKey = (user, apiBase, fingerprint);
            if (ConfirmedHubShares.Count > 512 && !ConfirmedHubShares.ContainsKey(cacheKey))
                ConfirmedHubShares.Clear();
            var sharedSet = ConfirmedHubShares.GetOrAdd(cacheKey, _ => []);
            HashSet<HubShare.SegmentKey> workingConfirmed;
            lock (sharedSet)
                workingConfirmed = new HashSet<HubShare.SegmentKey>(sharedSet);

            var client = httpClientFactory.CreateClient(NamedClient.Default);
            var shared = await HubShare.ShareAsync(
                client,
                apiBase,
                key,
                fingerprint,
                durationMs,
                accepted,
                ClockOverride ?? (() => DateTimeOffset.UtcNow),
                NonceOverride ?? HubRequestSigning.NewNonce,
                HttpContext.RequestAborted,
                confirmedKeys: workingConfirmed).ConfigureAwait(false);

            lock (sharedSet)
                sharedSet.UnionWith(workingConfirmed);

            var replyObj = new JsonObject
            {
                ["keyId"] = shared.KeyId,
                ["fingerprint"] = shared.Fingerprint,
                ["submitted"] = shared.Submitted,
                ["alreadyShared"] = shared.AlreadyShared,
                ["skipped"] = shared.Skipped,
                ["failed"] = shared.Failed,
                ["excludedExternal"] = excludedExternal + shared.ExcludedExternal,
                ["stoppedReason"] = shared.StoppedReason,
            };
            if (!string.IsNullOrEmpty(shared.RejectionSummary))
                replyObj["rejectionSummary"] = shared.RejectionSummary;
            return Json(replyObj);
        });

    private static bool HasCc0Confirmation(byte[] body)
    {
        if (body.Length == 0)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            return doc.RootElement.TryGetProperty("cc0", out var el) && el.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The production resolver always goes through Visible and the current household governance. No Hub
    // request, media read or key creation happens inside the household lock.
    internal Func<string, Guid, (Video? Video, Governance Governance)>? FeedbackAccessOverride { get; init; }
    internal HubCatalog? HubCatalogOverride { get; init; }

    private HubCatalog Catalog => HubCatalogOverride
        ?? HttpContext.RequestServices?.GetService(typeof(HubCatalog)) as HubCatalog
        ?? HubCatalog.Shared;

    private Task<IActionResult> Feedback(string itemId, byte[]? body,
        Func<Video, HubFeedback.Review, string, byte[], Task<IActionResult>> run) =>
        ActAsync(body, async (h, user, bytes) =>
        {
            var apiBase = ConfiguredHubUrl();
            if (!Uri.TryCreate(apiBase, UriKind.Absolute, out var hub) || hub.Scheme is not ("http" or "https")
                || hub.Query.Length != 0 || hub.Fragment.Length != 0) return Refuse("HubNotConfigured", 409);
            var (video, governance) = FeedbackAccessOverride is { } resolve
                ? resolve(itemId, user) : (h.Visible(itemId, user), h.Use(user, s => s.Governance));
            if (video is null) return Refuse("UnknownItem", 404);
            if (!governance.MayReview(HouseholdMarking.UserRef(user))) return Refuse(MarkingRefusal.NotPermitted);
            var review = new HubFeedback.Review(user, video.Id, Moviehash.Fingerprint(video.Path, video.Id),
                video.RunTimeTicks.GetValueOrDefault() / TimeSpan.TicksPerMillisecond);
            try { return await run(video, review, apiBase, bytes).ConfigureAwait(false); }
            catch (HubFeedback.Failure e) { return Refuse(e.Message, e.Status); }
            catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
            { return Refuse("UpstreamUnavailable", 502); }
            catch (Exception e) when (e is HttpRequestException or UriFormatException or InvalidDataException or JsonException)
            { return Refuse("UpstreamUnavailable", 502); }
        });

    private async Task<HubFeedback.Segment[]> ReviewSegments(HttpClient client, string apiBase, HubFeedback.Review review)
    {
        var cfg = ConfigurationOverride is not null ? ConfigurationOverride() : Plugin.Instance?.Configuration;
        if (!CleanyfinSegmentProvider.TryParseCurators(cfg?.SubscribedCurators, out var curators, out _))
            throw new HubFeedback.Failure("InvalidCurators", 409);
        var query = CleanyfinSegmentProvider.BuildCuratorQueryString(curators, false);
        var rows = await HubFeedback.LookupAsync(client, apiBase, review.Fingerprint, query, HttpContext.RequestAborted);
        return rows.Where(s => s.EndMs <= review.DurationMs).ToArray();
    }

    [HttpGet("items/{itemId}/hub-segments")]
    public Task<IActionResult> HubSegments(string itemId) => Feedback(itemId, [], async (_, review, apiBase, _) =>
    {
        if (httpClientFactory is null) return Refuse("UpstreamUnavailable", 502);
        using var client = httpClientFactory.CreateClient(NamedClient.Default);
        var rows = await ReviewSegments(client, apiBase, review);
        return Json(JsonSerializer.SerializeToNode(new
        {
            segments = rows.Select(s => new
            {
                id = s.Id, startMs = s.StartMs, endMs = s.EndMs, category = s.Category, action = s.Action,
                votes = s.Votes, endorsedBy = s.EndorsedBy ?? [], curatorLocked = s.CuratorLocked,
            }),
        })!);
    });

    /// <summary>
    /// Discovers other Hub copies of this title strictly locally against the cached full Hub catalog so no
    /// title-specific lookup ever leaves Jellyfin.
    /// </summary>
    [HttpGet("items/{itemId}/hub-candidates")]
    public Task<IActionResult> HubCandidates(string itemId, [FromQuery] bool refresh = false) =>
        ActAsync([], async (h, user, _) =>
        {
            var apiBases = ConfiguredHubUrls();
            if (apiBases.Count == 0)
                return Refuse("HubNotConfigured", 409);

            var (video, governance) = FeedbackAccessOverride is { } resolve
                ? resolve(itemId, user) : (h.Visible(itemId, user), h.Use(user, s => s.Governance));
            if (video is null)
                return Refuse("UnknownItem", 404);

            var actor = HouseholdMarking.UserRef(user);
            if (!governance.MayMark(actor))
                return Refuse(MarkingRefusal.NotPermitted);

            var fingerprint = Moviehash.Fingerprint(video.Path, video.Id);
            long? durationMs = video.RunTimeTicks is > 0 ? video.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond : null;
            var localIds = HubCatalog.ExtractExternalIds(video);
            bool canPublishTitle = governance.MayReview(actor)
                && HubFeedback.IsOsh(fingerprint)
                && durationMs is > 0 and <= HubShare.MaxDurationMs
                && localIds.Count > 0;

            if (httpClientFactory is null)
                return Refuse("UpstreamUnavailable", 502);

            CatalogSnapshot snapshot;
            try
            {
                using var client = httpClientFactory.CreateClient(NamedClient.Default);
                snapshot = await Catalog.GetAsync(client, apiBases, HttpContext.RequestAborted, forceRefresh: refresh)
                    .ConfigureAwait(false);
            }
            catch (HubFeedback.Failure e) { return Refuse(e.Message, e.Status); }
            catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
            { return Refuse("UpstreamUnavailable", 502); }
            catch (Exception e) when (e is HttpRequestException or UriFormatException or InvalidDataException or JsonException)
            { return Refuse("UpstreamUnavailable", 502); }

            var matches = snapshot.Supported
                ? HubCatalog.MatchCandidates(snapshot, localIds, fingerprint, durationMs)
                : [];

            var localIdNodes = new JsonArray();
            foreach (var ext in localIds)
                localIdNodes.Add(new JsonObject { ["scheme"] = ext.Scheme, ["id"] = ext.Id });

            var candidateNodes = new JsonArray();
            foreach (var c in matches)
            {
                var cats = new JsonObject();
                foreach (var kv in c.Categories)
                    cats[kv.Key] = kv.Value;
                candidateNodes.Add(new JsonObject
                {
                    ["fingerprint"] = c.Fingerprint,
                    ["durationMs"] = c.DurationMs,
                    ["durationDeltaMs"] = c.DurationDeltaMs,
                    ["segmentCount"] = c.SegmentCount,
                    ["categories"] = cats,
                });
            }

            return Json(new JsonObject
            {
                ["catalogSupported"] = snapshot.Supported,
                ["fingerprint"] = fingerprint,
                ["canPublishTitle"] = canPublishTitle,
                ["localExternalIds"] = localIdNodes,
                ["candidates"] = candidateNodes,
            });
        });

    /// <summary>
    /// Opt-in signed publication of this copy's public TMDB and/or IMDb ID to the primary Hub so other households
    /// with a different rip can discover these marks locally through the Hub catalog.
    /// </summary>
    [HttpPost("items/{itemId}/publish-title")]
    public async Task<IActionResult> PublishTitle(string itemId) =>
        await Feedback(itemId, await Body(), async (video, review, apiBase, _) =>
        {
            if (!HubFeedback.IsOsh(review.Fingerprint))
                return Refuse("MoviehashUnavailable", 409);
            if (review.DurationMs is <= 0 or > HubShare.MaxDurationMs)
                return Refuse("UnknownDuration", 409);
            var localIds = HubCatalog.ExtractExternalIds(video);
            if (localIds.Count == 0)
                return Refuse("MissingExternalId", 409);
            if (httpClientFactory is null)
                return Refuse("UpstreamUnavailable", 502);

            HubSigningKey? key;
            try { key = signingKeys?.For(review.User); }
            catch (Exception) { key = null; }
            if (key is null)
                return Refuse("SigningKeyUnavailable", 500);

            using var client = httpClientFactory.CreateClient(NamedClient.Default);
            int submitted = 0;
            int deduplicated = 0;
            int failed = 0;
            HubFeedback.Failure? firstFailure = null;
            var links = new JsonArray();
            foreach (var ext in localIds)
            {
                try
                {
                    var res = await HubFeedback.PublishTitleAsync(
                        client,
                        apiBase,
                        key,
                        review.Fingerprint,
                        ext.Scheme,
                        ext.Id,
                        review.DurationMs,
                        ClockOverride?.Invoke() ?? DateTimeOffset.UtcNow,
                        NonceOverride?.Invoke() ?? HubRequestSigning.NewNonce(),
                        HttpContext.RequestAborted).ConfigureAwait(false);
                    if (res.Status == "deduplicated")
                        deduplicated++;
                    else
                        submitted++;
                    links.Add(new JsonObject
                    {
                        ["scheme"] = res.Scheme,
                        ["id"] = res.Id,
                        ["status"] = res.Status,
                    });
                }
                catch (HubFeedback.Failure ex)
                {
                    failed++;
                    firstFailure ??= ex;
                    links.Add(new JsonObject
                    {
                        ["scheme"] = ext.Scheme,
                        ["id"] = ext.Id,
                        ["status"] = "failed",
                        ["reason"] = ex.Message,
                    });
                }
            }

            if (submitted == 0 && deduplicated == 0 && firstFailure is not null)
                return Refuse(firstFailure.Message, firstFailure.Status);

            var payload = new JsonObject
            {
                ["fingerprint"] = review.Fingerprint,
                ["submitted"] = submitted,
                ["deduplicated"] = deduplicated,
                ["failed"] = failed,
                ["links"] = links,
            };
            if (firstFailure is not null)
                payload["failedReason"] = firstFailure.Message;
            return Json(payload);
        });

    private async Task<IActionResult> SignedFeedback(HttpClient client, string apiBase, Guid user, string path,
        Func<string, object> payload)
    {
        HubSigningKey? key;
        try { key = signingKeys?.For(user); }
        catch (Exception) { key = null; }
        if (key is null) return Refuse("SigningKeyUnavailable", 500);
        int status = await HubFeedback.PostAsync(client, apiBase, key, path, payload(key.KeyId),
            ClockOverride?.Invoke() ?? DateTimeOffset.UtcNow, NonceOverride?.Invoke() ?? HubRequestSigning.NewNonce(),
            HttpContext.RequestAborted);
        return Json(new JsonObject { ["hubStatus"] = status });
    }

    [HttpPost("items/{itemId}/hub-vote")]
    public async Task<IActionResult> HubVote(string itemId) =>
        await Feedback(itemId, await Body(), async (_, review, apiBase, body) =>
        {
            var req = HubFeedback.Read<HubFeedback.VoteRequest>(body);
            if (req is null || !HubFeedback.IsSegmentId(req.SegmentId) || req.Vote is not (1 or -1))
                return Refuse("InvalidVote", 400);
            if (httpClientFactory is null) return Refuse("UpstreamUnavailable", 502);
            using var client = httpClientFactory.CreateClient(NamedClient.Default);
            // A visible item must not be a way to sign a vote for an unrelated or pending segment.
            var rows = await ReviewSegments(client, apiBase, review);
            if (!rows.Any(s => s.Id == req.SegmentId)) return Refuse("UnknownHubSegment", 404);
            return await SignedFeedback(client, apiBase, review.User, $"{HubRequestSigning.SegmentsPath}/{req.SegmentId}/vote",
                keyId => new { value = req.Vote, submitterId = keyId });
        });

    private static JsonArray SerializeTimelineIntervals(IReadOnlyList<TimelineInterval> intervals)
    {
        var arr = new JsonArray();
        foreach (var iv in intervals)
        {
            arr.Add(new JsonObject
            {
                ["refStartMs"] = iv.RefStartMs,
                ["refEndMs"] = iv.RefEndMs,
                ["scalePpm"] = iv.ScalePpm,
                ["offsetMs"] = iv.OffsetMs,
                ["anchorCount"] = iv.AnchorCount,
                ["maxResidualMs"] = iv.MaxResidualMs,
            });
        }

        return arr;
    }

    /// <summary>
    /// Zero-second-SRT auto-alignment: compares local subtitle profanity cue start times against a target Hub
    /// release's approved profanity segment start times, caches the bound TimelineMap preview, and returns how many
    /// approved target segments map cleanly vs. are withheld.
    /// </summary>
    [HttpPost("items/{itemId}/hub-align-auto")]
    public async Task<IActionResult> HubAlignAuto(string itemId) =>
        await Feedback(itemId, await Body(), async (video, review, apiBase, body) =>
        {
            review.Clear();
            var req = HubFeedback.Read<HubFeedback.AutoAlignRequest>(body);
            if (req is null || !HubFeedback.IsOsh(req.TargetFingerprint) || req.TargetFingerprint == review.Fingerprint
                || req.StreamIndex < 0)
                return Refuse("InvalidCalibration", 400);
            if (review.DurationMs is <= 0 or > HubShare.MaxDurationMs)
                return Refuse("UnknownDuration", 409);

            var index = req.StreamIndex ?? SubtitleLoader.ListTracks(video).Where(t => t.IsText)
                .OrderByDescending(t => t.IsDefault).FirstOrDefault()?.Index;
            if (index is null) return Refuse("NoLocalSubtitles", 422);

            var loaded = await SubtitleLoader.LoadTextAsync(video, index.Value, subtitleEncoder, HttpContext.RequestAborted);
            if (loaded.Text is null) return Refuse(loaded.Refusal ?? "SubtitleReadFailed", loaded.StatusCode);

            ImmutableArray<SubtitleCue> cues;
            try { cues = SubtitleParser.Parse(loaded.Text); }
            catch (ArgumentException) { return Refuse(MarkingRefusal.LimitExceeded); }
            catch (FormatException) { return Refuse("InvalidSubtitles", 422); }

            var localReport = ProfanityScanner.Scan(cues, minSeverity: 1, padMs: 0, durationMs: review.DurationMs);
            var localSpans = localReport.Suggestions.Select(s => (s.StartMs, s.EndMs)).ToArray();

            if (httpClientFactory is null) return Refuse("UpstreamUnavailable", 502);
            using var client = httpClientFactory.CreateClient(NamedClient.Default);
            var rows = await HubFeedback.LookupAsync(client, apiBase, req.TargetFingerprint, "", HttpContext.RequestAborted);
            var durations = rows.Select(s => s.DurationMs).Distinct().ToArray();
            if (durations.Length != 1) return Refuse("TargetDurationUnknown", 422);
            long targetDurationMs = durations[0];

            var refProfanitySpans = rows
                .Where(s => string.Equals(s.Category, "profanity", StringComparison.OrdinalIgnoreCase))
                .Select(s => (s.StartMs, s.EndMs))
                .ToArray();
            if (refProfanitySpans.Length == 0) return Refuse("NoTargetProfanitySegments", 422);

            var result = SubtitleAlignment.EstimateFromSpans(localSpans, refProfanitySpans, review.DurationMs, targetDurationMs);
            if (result is AlignmentResult.Refused refusal) return Refuse(refusal.Reason.ToString(), 422);

            var match = (AlignmentResult.Matched)result;
            var map = match.Map!;
            int mappedCount = 0;
            int withheldCount = 0;
            foreach (var seg in rows)
            {
                if (map.TryMapSegment(seg.StartMs, seg.EndMs, review.DurationMs, out _, out _))
                    mappedCount++;
                else
                    withheldCount++;
            }

            var protocol = map.IsPureV1ConstantOffset(review.DurationMs, targetDurationMs, out _) ? "v1" : "v2";
            review.Remember(new HubFeedback.PreviewRecord(req.TargetFingerprint, targetDurationMs, match, map));

            return Json(new JsonObject
            {
                ["matched"] = true,
                ["targetFingerprint"] = req.TargetFingerprint,
                ["method"] = map.Method,
                ["scalePpm"] = match.ScalePpm,
                ["offsetMs"] = match.OffsetMs,
                ["intervals"] = SerializeTimelineIntervals(map.Intervals),
                ["matchedCues"] = match.MatchedCues,
                ["confidence"] = match.Confidence,
                ["spreadMs"] = match.SpreadMs,
                ["mappedSegmentCount"] = mappedCount,
                ["withheldSegmentCount"] = withheldCount,
                ["protocol"] = protocol,
            });
        });

    [HttpPost("items/{itemId}/hub-calibrate-preview")]
    public async Task<IActionResult> HubCalibratePreview(string itemId) =>
        await Feedback(itemId, await Body(SubtitleParser.MaxBytes + 4096), async (video, review, _, body) =>
        {
            review.Clear();
            var req = HubFeedback.Read<HubFeedback.Preview>(body);
            if (req is null || req.StreamIndex < 0) return Refuse("InvalidPreview", 400);
            if (req.TargetFingerprint is not null && (!HubFeedback.IsOsh(req.TargetFingerprint) || req.TargetFingerprint == review.Fingerprint))
                return Refuse("InvalidPreview", 400);
            if (Encoding.UTF8.GetByteCount(req.ReferenceSubtitleText) > SubtitleParser.MaxBytes)
                return Refuse(MarkingRefusal.LimitExceeded);
            var index = req.StreamIndex ?? SubtitleLoader.ListTracks(video).Where(t => t.IsText)
                .OrderByDescending(t => t.IsDefault).FirstOrDefault()?.Index;
            if (index is null) return Refuse("NoTextSubtitles", 422);
            var loaded = await SubtitleLoader.LoadTextAsync(video, index.Value, subtitleEncoder, HttpContext.RequestAborted);
            if (loaded.Text is null) return Refuse(loaded.Refusal ?? "SubtitleReadFailed", loaded.StatusCode);
            AlignmentResult result;
            try { result = SubtitleAlignment.Estimate(loaded.Text, req.ReferenceSubtitleText, review.DurationMs > 0 ? review.DurationMs : null); }
            catch (ArgumentException) { return Refuse(MarkingRefusal.LimitExceeded); }
            catch (FormatException) { return Refuse("InvalidSubtitles", 422); }
            if (result is AlignmentResult.Refused refusal) return Refuse(refusal.Reason.ToString(), 422);
            var match = (AlignmentResult.Matched)result;
            var map = match.Map!;
            review.Remember(new HubFeedback.PreviewRecord(req.TargetFingerprint, null, match, map));
            var protocol = review.DurationMs > 0
                && map.Intervals.Count == 1
                && map.IsPureV1ConstantOffset(review.DurationMs, map.Intervals[0].RefEndMs, out long _)
                && map.Intervals[0].RefStartMs == 0
                ? "v1"
                : "v2";
            return Json(new JsonObject
            {
                ["offsetMs"] = match.OffsetMs,
                ["confidence"] = match.Confidence,
                ["matchedCues"] = match.MatchedCues,
                ["spreadMs"] = match.SpreadMs,
                ["driftMsPerHour"] = match.DriftMsPerHour,
                ["scalePpm"] = match.ScalePpm,
                ["intervals"] = SerializeTimelineIntervals(map.Intervals),
                ["method"] = map.Method,
                ["protocol"] = protocol,
            });
        });

    [HttpPost("items/{itemId}/hub-calibrate")]
    public async Task<IActionResult> HubCalibrate(string itemId) =>
        await Feedback(itemId, await Body(), async (_, review, apiBase, body) =>
        {
            var req = HubFeedback.Read<HubFeedback.Calibration>(body);
            if (req is null || !HubFeedback.IsOsh(req.TargetFingerprint) || req.TargetFingerprint == review.Fingerprint
                || req.OffsetMs is < -TimelineMap.MaxOffsetMs or > TimelineMap.MaxOffsetMs || req.Note?.Length > 256)
                return Refuse("InvalidCalibration", 400);
            if (!HubFeedback.IsOsh(review.Fingerprint)) return Refuse("MoviehashUnavailable", 409);
            if (review.DurationMs is <= 0 or > HubShare.MaxDurationMs) return Refuse("UnknownDuration", 409);
            if (review.LastPreview is not { } preview || preview.Match.OffsetMs != req.OffsetMs)
                return Refuse("PreviewRequired", 409);
            if (preview.TargetFingerprint is not null
                && !string.Equals(preview.TargetFingerprint, req.TargetFingerprint, StringComparison.Ordinal))
                return Refuse("PreviewRequired", 409);
            if (httpClientFactory is null) return Refuse("UpstreamUnavailable", 502);
            using var client = httpClientFactory.CreateClient(NamedClient.Default);
            // A subtitle's last cue is not the runtime. Use only consistent, approved target metadata.
            var rows = await HubFeedback.LookupAsync(client, apiBase, req.TargetFingerprint, "", HttpContext.RequestAborted);
            var durations = rows.Select(s => s.DurationMs).Distinct().ToArray();
            if (durations.Length != 1) return Refuse("TargetDurationUnknown", 409);
            long targetDurationMs = durations[0];
            if (preview.TargetDurationMs is { } prevDur && prevDur != targetDurationMs)
                return Refuse("PreviewRequired", 409);
            if (Math.Abs(targetDurationMs - review.DurationMs) > TimelineMap.MaxDurationDeltaMs)
                return Refuse("SpeedOrCutMismatch", 422);

            // Never widen a preview's verified interval bounds to [0, targetDurationMs]: doing so would extrapolate past unverified cuts.
            TimelineMap finalMap = preview.Map;
            if (!finalMap.Validate(review.DurationMs, targetDurationMs))
                return Refuse("SpeedOrCutMismatch", 422);

            if (finalMap.IsPureV1ConstantOffset(review.DurationMs, targetDurationMs, out long v1Offset))
            {
                return await SignedFeedback(client, apiBase, review.User, HubRequestSigning.CalibrationsPath, keyId => new
                {
                    sourceFingerprint = review.Fingerprint,
                    sourceDurationMs = review.DurationMs,
                    targetFingerprint = req.TargetFingerprint,
                    targetDurationMs,
                    offsetMs = v1Offset,
                    anchorCount = Math.Min(preview.Match.MatchedCues, TimelineMap.MaxAnchorsPerInterval),
                    submitterId = keyId,
                });
            }

            HubSigningKey? key;
            try { key = signingKeys?.For(review.User); }
            catch (Exception) { key = null; }
            if (key is null) return Refuse("SigningKeyUnavailable", 500);

            int status = await HubFeedback.SubmitCalibrationV2Async(
                client,
                apiBase,
                key,
                new
                {
                    sourceFingerprint = review.Fingerprint,
                    targetFingerprint = req.TargetFingerprint,
                    sourceDurationMs = review.DurationMs,
                    targetDurationMs,
                    method = finalMap.Method,
                    intervals = finalMap.Intervals.Select(iv => new
                    {
                        refStartMs = iv.RefStartMs,
                        refEndMs = iv.RefEndMs,
                        scalePpm = iv.ScalePpm,
                        offsetMs = iv.OffsetMs,
                        anchorCount = iv.AnchorCount,
                        maxResidualMs = iv.MaxResidualMs,
                    }).ToArray(),
                    submitterId = key.KeyId,
                },
                ClockOverride?.Invoke() ?? DateTimeOffset.UtcNow,
                NonceOverride?.Invoke() ?? HubRequestSigning.NewNonce(),
                HttpContext.RequestAborted);
            return Json(new JsonObject { ["hubStatus"] = status });
        });

    /// <summary>
    /// Streams a bounded, browser-safe 24 kHz mono PCM WAV clip (up to 15 seconds) directly from Jellyfin's FFmpeg
    /// stdout with zero temporary files on disk, so reviewers can audition audio even on MKV/HEVC/AC-3 files that
    /// browsers cannot natively decode.
    /// </summary>
    [HttpGet("items/{itemId}/audio-preview")]
    public Task<IActionResult> AudioPreview(string itemId, [FromQuery] long? startMs = null, [FromQuery] long? endMs = null) =>
        ActAsync([], async (h, user, _) =>
        {
            Video? video;
            bool mayMark;
            if (AudioPreviewAccessOverride is { } resolve)
            {
                var (v, gov) = resolve(itemId, user);
                video = v;
                mayMark = gov.MayMark(HouseholdMarking.UserRef(user));
            }
            else
            {
                video = h.Visible(itemId, user);
                mayMark = h.Use(user, s => s.Governance.MayMark(s.Actor));
            }

            if (!mayMark)
                return Refuse(MarkingRefusal.NotPermitted);
            if (startMs is null || endMs is null || startMs < 0 || endMs <= startMs || (endMs.Value - startMs.Value) > MaxAudioPreviewMs)
                return Refuse("InvalidSpan", 400);
            if (video is null || string.IsNullOrWhiteSpace(video.Path))
                return Refuse("UnknownItem", 404);

            long effectiveEndMs = endMs.Value;
            if (video.RunTimeTicks is > 0)
            {
                long runtimeMs = video.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond;
                if (startMs.Value >= runtimeMs)
                    return Refuse("InvalidSpan", 400);
                effectiveEndMs = Math.Min(effectiveEndMs, runtimeMs);
                if (effectiveEndMs <= startMs.Value)
                    return Refuse("InvalidSpan", 400);
            }

            Stream? audioStream;
            if (AudioPreviewProviderOverride is { } provider)
            {
                audioStream = await provider(video.Path, startMs.Value, effectiveEndMs, HttpContext.RequestAborted).ConfigureAwait(false);
                if (audioStream is null)
                    return Refuse("AudioPreviewUnavailable", 502);
            }
            else
            {
                if (!Path.IsPathFullyQualified(video.Path) || video.Path.Any(char.IsControl) || !System.IO.File.Exists(video.Path))
                    return Refuse("UnknownItem", 404);
                var encoder = mediaEncoder ?? HttpContext.RequestServices?.GetService(typeof(IMediaEncoder)) as IMediaEncoder;
                var ffmpegPath = encoder?.EncoderPath?.Trim();
                bool validFfmpeg = !string.IsNullOrWhiteSpace(ffmpegPath) && !ffmpegPath.Any(char.IsControl) &&
                    (Path.IsPathFullyQualified(ffmpegPath) ||
                     string.Equals(ffmpegPath, "ffmpeg", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(ffmpegPath, "ffmpeg.exe", StringComparison.OrdinalIgnoreCase));
                if (!validFfmpeg)
                    return Refuse("AudioPreviewUnavailable", 503);
                audioStream = await RenderAudioPreviewWavAsync(ffmpegPath!, video.Path, startMs.Value, effectiveEndMs, HttpContext.RequestAborted).ConfigureAwait(false);
                if (audioStream is null)
                    return Refuse("AudioPreviewFailed", 502);
            }

            Response.Headers.CacheControl = "no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(audioStream, "audio/wav");
        });

    /// <summary>
    /// One small picture of a moment, for the review pages to show while their video is still loading (R16). Made on the
    /// spot for someone who may mark, never written to disk and not kept by the browser.
    /// </summary>
    [HttpGet("items/{itemId}/still")]
    public Task<IActionResult> Still(string itemId, [FromQuery] long? atMs = null) =>
        ActAsync([], async (h, user, _) =>
        {
            Video? video;
            bool mayMark;
            if (AudioPreviewAccessOverride is { } resolve)
            {
                var (v, gov) = resolve(itemId, user);
                video = v;
                mayMark = gov.MayMark(HouseholdMarking.UserRef(user));
            }
            else
            {
                video = h.Visible(itemId, user);
                mayMark = h.Use(user, s => s.Governance.MayMark(s.Actor));
            }

            if (!mayMark)
                return Refuse(MarkingRefusal.NotPermitted);
            if (atMs is null or < 0)
                return Refuse("InvalidSpan", 400);
            if (video is null || string.IsNullOrWhiteSpace(video.Path))
                return Refuse("UnknownItem", 404);
            if (video.RunTimeTicks is > 0 && atMs.Value >= video.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond)
                return Refuse("InvalidSpan", 400);

            byte[]? jpeg;
            if (StillProviderOverride is { } provider)
            {
                jpeg = await provider(video.Path, atMs.Value, HttpContext.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                if (!Path.IsPathFullyQualified(video.Path) || video.Path.Any(char.IsControl) || !System.IO.File.Exists(video.Path))
                    return Refuse("UnknownItem", 404);
                var encoder = mediaEncoder ?? HttpContext.RequestServices?.GetService(typeof(IMediaEncoder)) as IMediaEncoder;
                var ffmpegPath = encoder?.EncoderPath?.Trim();
                if (!FfmpegEdgeFinderMedia.IsValidFfmpegPath(ffmpegPath))
                    return Refuse("StillUnavailable", 503);
                if (!await StillSlots.WaitAsync(TimeSpan.FromSeconds(5), HttpContext.RequestAborted).ConfigureAwait(false))
                    return Refuse("StillUnavailable", 503);
                try
                {
                    jpeg = await FfmpegEdgeFinderMedia.ExtractPreviewStillAsync(ffmpegPath!, video.Path, atMs.Value, HttpContext.RequestAborted).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
                {
                    // Dragging on gives up on the last still all the time. That is not an error for Jellyfin's log.
                    return new EmptyResult();
                }
                finally
                {
                    StillSlots.Release();
                }
            }
            if (jpeg is null)
                return Refuse("StillFailed", 502);

            Response.Headers.CacheControl = "no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(jpeg, "image/jpeg");
        });

    internal static IReadOnlyList<string> BuildAudioPreviewArguments(string path, long startMs, long endMs)
    {
        const long HybridLeadMs = 5_000;
        long preSeekMs = startMs > HybridLeadMs ? startMs - HybridLeadMs : 0;
        long remSeekMs = startMs - preSeekMs;
        long durationMs = endMs - startMs;

        var args = new List<string>(20)
        {
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
        };
        if (preSeekMs > 0)
        {
            args.Add("-ss");
            args.Add(FormatFfmpegSeconds(preSeekMs));
        }
        args.Add("-protocol_whitelist");
        args.Add("file");
        args.Add("-i");
        args.Add("file:" + path);
        if (remSeekMs > 0)
        {
            args.Add("-ss");
            args.Add(FormatFfmpegSeconds(remSeekMs));
        }
        args.Add("-t");
        args.Add(FormatFfmpegSeconds(durationMs));
        args.Add("-vn");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-ac");
        args.Add("1");
        args.Add("-ar");
        args.Add("24000");
        args.Add("-f");
        args.Add("wav");
        args.Add("pipe:1");
        return args;
    }

    internal static void PatchWavHeaderSizes(byte[] wav)
    {
        if (wav.Length < 44)
            return;
        if (wav[0] != (byte)'R' || wav[1] != (byte)'I' || wav[2] != (byte)'F' || wav[3] != (byte)'F' ||
            wav[8] != (byte)'W' || wav[9] != (byte)'A' || wav[10] != (byte)'V' || wav[11] != (byte)'E')
            return;
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(wav.Length - 8));
        int pos = 12;
        while (pos + 8 <= wav.Length)
        {
            bool isData = wav[pos] == (byte)'d' && wav[pos + 1] == (byte)'a' && wav[pos + 2] == (byte)'t' && wav[pos + 3] == (byte)'a';
            if (isData)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(pos + 4, 4), (uint)(wav.Length - (pos + 8)));
                return;
            }
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(pos + 4, 4));
            if (chunkSize == uint.MaxValue)
                return;
            long next = (long)pos + 8L + chunkSize + (chunkSize & 1U);
            if (next <= pos || next > wav.Length)
                return;
            pos = (int)next;
        }
    }

    private static string FormatFfmpegSeconds(long ms) =>
        (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);

    private static async Task<Stream?> RenderAudioPreviewWavAsync(string ffmpegPath, string mediaPath, long startMs, long endMs,
        CancellationToken cancellationToken)
    {
        if (!await AudioPreviewSlots.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
            return null;
        try
        {
            var info = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var arg in BuildAudioPreviewArguments(mediaPath, startMs, endMs))
                info.ArgumentList.Add(arg);

            using var process = Process.Start(info);
            if (process is null)
                return null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var output = new MemoryStream();
            var stderrDrain = process.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                var buffer = new byte[16 * 1024];
                int read;
                while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
                {
                    if (output.Length + read > MaxAudioPreviewBytes)
                        return null;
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

            if (process.ExitCode != 0 || output.Length < 44)
                return null;
            var bytes = output.ToArray();
            PatchWavHeaderSizes(bytes);
            return new MemoryStream(bytes, writable: false);
        }
        finally
        {
            AudioPreviewSlots.Release();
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
            // Ignore race if process already exited.
        }
    }

    /// <summary>The audit log's length and head digest, after verifying the whole chain and its recorded head.</summary>
    [HttpGet("audit")]
    public async Task<IActionResult> Audit() => await Act(null, (h, user) => h.Use(user, s =>
    {
        if (!s.Governance.MayMark(s.Actor))
            return Refuse(MarkingRefusal.NotPermitted);
        var lines = s.Store.AuditLines();
        return Json(new JsonObject { ["verified"] = true, ["count"] = lines.Count, ["head"] = PluginMarkingStore.Head(lines) });
    }));

    /// <summary>Which browsers have a measured frame-accurate timing result for the review page.</summary>
    [HttpGet("timing")]
    public async Task<IActionResult> Timing() => await Act(null, (_, _) =>
    {
        GrantPipeline.Private(HttpContext);
        return File(HouseholdMarking.TimingRegister(), "application/json");
    });

    // ---------------- edge finder ----------------

    /// <summary>Returns administrator settings for the edge finder without exposing any saved API key.</summary>
    [HttpGet("edge-finder/settings")]
    public async Task<IActionResult> GetEdgeFinderSettings() => await Act(null, (h, user) =>
    {
        if (!ResolveEdgeFinderAdmin(h, user))
            return Refuse(MarkingRefusal.NotPermitted);
        var (settings, hasKey) = EdgeSettings.Load();
        return Json(BuildEdgeFinderSettingsJson(settings, hasKey));
    });

    /// <summary>Updates administrator settings (and optional write-only API key) for the edge finder.</summary>
    [HttpPut("edge-finder/settings")]
    public async Task<IActionResult> PutEdgeFinderSettings() => await Act(await Body(), (h, user, body) =>
    {
        if (!ResolveEdgeFinderAdmin(h, user))
            return Refuse(MarkingRefusal.NotPermitted);
        var parsed = MarkingRequests.ParseEdgeFinderSettings(body);
        if (!parsed.Accepted)
            return Refuse(parsed.Reason!.Value);
        var (settings, hasKey) = EdgeSettings.Save(parsed.Value!);
        return Json(BuildEdgeFinderSettingsJson(settings, hasKey));
    });

    /// <summary>
    /// Describes how an edge search on <paramref name="itemId"/> will run: whether a picture model is set up,
    /// whether its resolved address is at home or outside, the host name, the outside rule, and the still cap.
    /// Never returns the API key, URL path, or media path.
    /// </summary>
    [HttpGet("items/{itemId}/find-edges/plan")]
    public Task<IActionResult> FindEdgesPlan(string itemId) => ActAsync([], async (h, user, _) =>
    {
        var (video, mayMark, isFiltered) = ResolveEdgeFinderAccess(h, itemId, user);
        if (!mayMark)
            return Refuse(MarkingRefusal.NotPermitted);
        if (isFiltered)
            return Refuse("FilteredItemNotSupported", 422);
        if (video is null)
            return Refuse("UnknownItem", 404);

        var plan = await EdgeFinder.GetPlanAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return Json(new JsonObject
        {
            ["configured"] = plan.Configured,
            ["isOutside"] = plan.IsOutside,
            ["host"] = plan.Host,
            ["outsideRule"] = plan.OutsideRule,
            ["maxStills"] = plan.MaxStills,
            ["insecureOutsideKey"] = plan.InsecureOutsideKey,
        });
    });

    /// <summary>
    /// Suggests scene start and end timestamps on camera cuts around a saved press. Saves no marks.
    /// </summary>
    [HttpPost("items/{itemId}/find-edges")]
    public async Task<IActionResult> FindEdges(string itemId) => await ActAsync(await Body(), async (h, user, body) =>
    {
        var parsed = MarkingRequests.ParseFindEdges(body);
        if (!parsed.Accepted)
            return Refuse(parsed.Reason!.Value);

        var (video, mayMark, isFiltered) = ResolveEdgeFinderAccess(h, itemId, user);
        if (!mayMark)
            return Refuse(MarkingRefusal.NotPermitted);
        if (isFiltered)
            return Refuse("FilteredItemNotSupported", 422);
        if (video is null || string.IsNullOrWhiteSpace(video.Path))
            return Refuse("UnknownItem", 404);
        if (!Path.IsPathFullyQualified(video.Path) || video.Path.Any(char.IsControl) ||
            (!EdgeFinderSkipFileExistsCheck && !System.IO.File.Exists(video.Path)))
            return Refuse("UnknownItem", 404);

        var encoder = mediaEncoder ?? HttpContext.RequestServices?.GetService(typeof(IMediaEncoder)) as IMediaEncoder;
        var ffmpegPath = EdgeFinderFfmpegOverride is not null ? EdgeFinderFfmpegOverride() : encoder?.EncoderPath;
        long? durationMs = video.RunTimeTicks is > 0 ? video.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond : null;

        var outcome = await EdgeFinder.FindEdgesAsync(
            HouseholdMarking.UserRef(user),
            itemId,
            video.Path,
            durationMs,
            ffmpegPath,
            parsed.Value!,
            HttpContext.RequestAborted).ConfigureAwait(false);

        if (outcome.Refusal is not null || outcome.Suggestion is null)
        {
            // Say how many stills had already gone out, so a failed search never looks like nothing was sent.
            var refusal = outcome.Refusal ?? "EdgeFinderFailed";
            Response.Headers["X-Cleanyfin-Refusal"] = refusal;
            return Json(new JsonObject { ["refusal"] = refusal, ["sentStills"] = outcome.SentStills, ["host"] = outcome.Host }, outcome.StatusCode);
        }

        var s = outcome.Suggestion;
        var shotsArray = new JsonArray();
        for (var i = 0; i < s.Shots.Length; i++)
        {
            var shot = s.Shots[i];
            shotsArray.Add(new JsonObject
            {
                ["startMs"] = shot.StartMs,
                ["endMs"] = shot.EndMs,
                ["verdict"] = EdgeFinderSpan.VerdictName(shot.Verdict),
                // Whether this shot begins on a camera cut. The first one only begins where the search did, and pieces of
                // a long shot begin every few seconds, so neither is a cut.
                ["cutStart"] = i > 0 && shot.CutStart,
            });
        }

        return Json(new JsonObject
        {
            ["startMs"] = s.StartMs,
            ["endMs"] = s.EndMs,
            ["basis"] = s.Basis,
            ["found"] = s.Found,
            ["mayContinueBefore"] = s.MayContinueBefore,
            ["mayContinueAfter"] = s.MayContinueAfter,
            ["uncertain"] = s.Uncertain,
            ["estimatedStart"] = s.EstimatedStart,
            ["estimatedEnd"] = s.EstimatedEnd,
            ["shots"] = shotsArray,
            ["stoppedEarly"] = outcome.StoppedEarly,
            ["sentStills"] = outcome.SentStills,
            ["host"] = outcome.Host,
        });
    });

    private bool ResolveEdgeFinderAdmin(HouseholdMarking? h, Guid user)
    {
        if (EdgeFinderAdminOverride is not null)
            return EdgeFinderAdminOverride(user);
        if (ProfileAccessOverride is not null)
            return ProfileAccessOverride(user).IsAdmin;
        return h!.Use(user, s => s.Roles.Contains(Roles.Admin));
    }

    private (Video? Video, bool MayMark, bool IsFilteredPointer) ResolveEdgeFinderAccess(HouseholdMarking? h, string itemId, Guid user)
    {
        if (EdgeFinderAccessOverride is not null)
        {
            var (video, gov, filtered) = EdgeFinderAccessOverride(itemId, user);
            return (video, gov.MayMark(HouseholdMarking.UserRef(user)), filtered);
        }

        var mayMark = h!.Use(user, s => s.Governance.MayMark(s.Actor));
        if (!mayMark)
            return (null, false, false);
        if (h.IsFilteredPointer(itemId))
            return (null, true, true);
        return (h.Visible(itemId, user), true, false);
    }

    private static JsonObject BuildEdgeFinderSettingsJson(EdgeFinderSettingsDocument settings, bool hasKey) => new()
    {
        ["jobs"] = new JsonObject
        {
            ["pictures"] = new JsonObject
            {
                ["enabled"] = settings.Pictures.Enabled,
                ["address"] = settings.Pictures.Address,
                ["model"] = settings.Pictures.Model,
                ["outsideRule"] = settings.Pictures.OutsideRule,
                ["hasKey"] = hasKey,
            },
        },
    };

    // ---------------- per-viewer profiles ----------------

    internal const string ProfileRevisionHeader = "X-Cleanyfin-Profiles-Rev";

    /// <summary>
    /// Returns the caller's own effective filter profile. Household admins also receive the full editable profile
    /// configuration, optimistic-concurrency revision, and Jellyfin user list; non-admin callers never see other
    /// household accounts.
    /// </summary>
    [HttpGet("profiles/state")]
    public async Task<IActionResult> GetProfilesState() => await Act(null, (h, user) =>
    {
        var (isAdmin, usersList) = ResolveProfileAccess(h, user);
        var (config, revision) = Profiles.LoadStrictWithRevision();
        return Json(BuildProfilesStateJson(config, revision, user, isAdmin, usersList));
    });

    /// <summary>Updates per-viewer profiles, presets, and parental-rating fallback settings. Household admins only.</summary>
    [HttpPut("profiles/config")]
    public async Task<IActionResult> PutProfilesConfig() => await Act(await Body(ViewerProfileStore.MaxConfigBytes), (h, user, body) =>
    {
        var expectedRev = Request.Headers[ProfileRevisionHeader].FirstOrDefault();
        return MutateProfiles(h, user, expectedRev, _ =>
        {
            var (parsed, parseErr) = ViewerProfileResolver.ParseJson(body);
            return parsed is null
                ? (null, parseErr ?? "InvalidConfig", parseErr == "InvalidJson" ? 400 : 422)
                : (parsed, null, 200);
        });
    });

    /// <summary>Resets the four built-in presets back to defaults while preserving custom profiles and user assignments.</summary>
    [HttpPost("profiles/reset-presets")]
    public async Task<IActionResult> ResetProfilePresets() => await Act(null, (h, user) =>
    {
        var expectedRev = Request.Headers[ProfileRevisionHeader].FirstOrDefault();
        return MutateProfiles(h, user, expectedRev, current => (ViewerProfileResolver.ResetBuiltInPresets(current), null, 200));
    });

    private IActionResult MutateProfiles(
        HouseholdMarking? h,
        Guid user,
        string? expectedRevision,
        Func<ViewerProfilesConfig, (ViewerProfilesConfig? Config, string? Error, int Status)> buildNext)
    {
        IActionResult Apply(bool isAdmin, IReadOnlyList<ProfileUserInfo> usersList, string actor, Action<DateTimeOffset, string, string, string, string> appendAudit)
        {
            if (!isAdmin)
                return Refuse(MarkingRefusal.NotPermitted);

            var (current, currentRev) = Profiles.LoadStrictWithRevision();
            if (!string.IsNullOrEmpty(expectedRevision) && !string.Equals(expectedRevision, currentRev, StringComparison.Ordinal))
                return Refuse(MarkingRefusal.StaleRevision);

            var (candidate, buildErr, buildStatus) = buildNext(current);
            if (candidate is null)
                return Refuse(buildErr ?? "InvalidConfig", buildStatus);

            var (staged, stageErr) = Profiles.StageSave(candidate);
            if (staged is null)
                return Refuse(stageErr ?? "InvalidConfig", 422);

            using (staged)
            {
                var now = ClockOverride is not null ? ClockOverride() : DateTimeOffset.UtcNow;
                // Stage -> record audit event -> commit rename so new rules never become active without an audit record.
                appendAudit(now, actor, AuditTypes.GovernanceChange, "viewer-profiles-v1", staged.Digest);
                staged.Commit();
                return Json(BuildProfilesStateJson(staged.Config, staged.Digest, user, isAdmin: true, usersList));
            }
        }

        if (ProfileAccessOverride is not null)
        {
            lock (HouseholdMarking.Lock)
            {
                var (isAdmin, usersList) = ProfileAccessOverride(user);
                var audit = ProfileAuditOverride ?? ((_, _, _, _, _) => { });
                return Apply(isAdmin, usersList, HouseholdMarking.UserRef(user), audit);
            }
        }

        return h!.Use(user, s =>
        {
            var isAdmin = s.Roles.Contains(Roles.Admin);
            var usersList = isAdmin ? AllProfileUsers(h) : [];
            return Apply(isAdmin, usersList, s.Actor, (at, actor, type, subject, digest) =>
                s.Store.AppendAudit(at, actor, type, subject, digest));
        });
    }

    private bool IsHouseholdAdmin(HouseholdMarking? h, Guid user) =>
        ProfileAccessOverride?.Invoke(user).IsAdmin ?? h!.IsAdmin(user);

    private (bool IsAdmin, IReadOnlyList<ProfileUserInfo> Users) ResolveProfileAccess(HouseholdMarking? h, Guid user)
    {
        if (ProfileAccessOverride is not null)
            return ProfileAccessOverride(user);

        var isAdmin = h!.Use(user, s => s.Roles.Contains(Roles.Admin));
        if (!isAdmin)
        {
            var self = h.FindUser(user);
            var selfInfo = new ProfileUserInfo(
                user,
                self?.Username ?? "You",
                IsAdmin: false,
                self?.MaxParentalRatingScore);
            return (false, [selfInfo]);
        }

        return (true, AllProfileUsers(h));
    }

    private static IReadOnlyList<ProfileUserInfo> AllProfileUsers(HouseholdMarking h) =>
        h.AllUsers().Select(u => new ProfileUserInfo(
            u.Id,
            u.Username,
            u.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsAdministrator),
            u.MaxParentalRatingScore)).ToArray();

    private static JsonObject BuildProfilesStateJson(
        ViewerProfilesConfig config,
        string revision,
        Guid callerId,
        bool isAdmin,
        IReadOnlyList<ProfileUserInfo> usersList)
    {
        var caller = usersList.FirstOrDefault(u => u.UserId == callerId)
            ?? new ProfileUserInfo(callerId, "You", isAdmin, null);
        var callerResolved = ViewerProfileResolver.Resolve(config, caller.UserId, caller.MaxParentalRatingScore);

        var root = new JsonObject
        {
            ["isAdmin"] = isAdmin,
            ["categories"] = new JsonArray(CoreCategories.All.Select(c => (JsonNode)c).ToArray()),
            ["me"] = BuildUserProfileSummaryJson(caller, callerResolved, assignment: null, includeAssignment: false),
        };

        if (!isAdmin)
            return root;

        root["revision"] = revision;
        root["config"] = JsonNode.Parse(ViewerProfileResolver.Serialize(config));
        var usersArray = new JsonArray();
        foreach (var u in usersList)
        {
            var key = ViewerProfileResolver.UserKey(u.UserId);
            config.Users.TryGetValue(key, out var assignment);
            var resolved = ViewerProfileResolver.Resolve(config, u.UserId, u.MaxParentalRatingScore);
            usersArray.Add(BuildUserProfileSummaryJson(u, resolved, assignment, includeAssignment: true));
        }
        root["users"] = usersArray;
        return root;
    }

    private static JsonObject BuildUserProfileSummaryJson(
        ProfileUserInfo user,
        ResolvedViewerProfile resolved,
        UserProfileAssignment? assignment,
        bool includeAssignment)
    {
        var rulesArr = new JsonArray();
        foreach (var cat in CoreCategories.All)
        {
            var r = resolved.Rules.TryGetValue(cat, out var found) ? found : new ViewerProfileRule(cat, false, 3);
            rulesArr.Add(new JsonObject
            {
                ["category"] = r.Category,
                ["filter"] = r.Filter,
                ["minimumSeverity"] = r.MinimumSeverity,
            });
        }

        var obj = new JsonObject
        {
            ["userId"] = ViewerProfileResolver.UserKey(user.UserId),
            ["name"] = user.Name,
            ["isAdmin"] = user.IsAdmin,
            ["maxParentalRatingScore"] = user.MaxParentalRatingScore is int score ? score : null,
            ["effective"] = new JsonObject
            {
                ["profileId"] = resolved.EffectiveProfileId,
                ["profileName"] = resolved.EffectiveProfileName,
                ["source"] = resolved.Source,
                ["sourceDetail"] = resolved.SourceDetail,
                ["isUnfiltered"] = resolved.IsUnfiltered,
                ["rules"] = rulesArr,
            },
        };

        if (includeAssignment)
        {
            var effectiveAssignment = assignment ?? new UserProfileAssignment(ViewerProfileResolver.ModeAuto);
            obj["assignment"] = JsonNode.Parse(JsonSerializer.SerializeToUtf8Bytes(effectiveAssignment, ViewerProfileResolver.JsonOptions));
        }

        return obj;
    }

    // ---------------- live per-viewer Web muting ----------------

    /// <summary>
    /// Returns the disjoint, sorted millisecond spans that should be muted live in Jellyfin Web for the signed-in
    /// viewer on <paramref name="itemId"/>. Strictly per-user, whole-item visibility checked, and <c>no-store</c>.
    /// An administrator may pass <paramref name="viewer"/> to get another person's spans, so that a TV signed in once
    /// can apply the rules of whoever is watching.
    /// </summary>
    [HttpGet("items/{itemId}/mutes")]
    public async Task<IActionResult> GetItemMutes(string itemId, [FromQuery] string? viewer = null) => await Act(null, (h, caller) =>
    {
        var user = caller;
        if (!string.IsNullOrWhiteSpace(viewer))
        {
            if (!Guid.TryParse(viewer, out user) || user == Guid.Empty)
                return Refuse("UnknownViewer", 400);
            if (user != caller && !IsHouseholdAdmin(h, caller))
                return Refuse("AdminRequired", 403);
        }

        if (!Guid.TryParse(itemId, out var guid) || guid == Guid.Empty)
            return Refuse("UnknownItem", 404);

        var normalizedId = guid.ToString("N");
        Video? video;
        int? maxParentalRatingScore;
        if (MuteAccessOverride is not null)
        {
            (video, maxParentalRatingScore) = MuteAccessOverride(user, guid);
        }
        else
        {
            video = h.Visible(normalizedId, user);
            maxParentalRatingScore = h.FindUser(user)?.MaxParentalRatingScore;
        }

        if (video is null)
            return Refuse("UnknownItem", 404);

        var profileConfig = Profiles.TryLoadForPlayback();
        var resolved = profileConfig is null
            ? null
            : ViewerProfileResolver.Resolve(profileConfig, user, maxParentalRatingScore);

        var pluginConfig = ConfigurationOverride is not null ? ConfigurationOverride() : Plugin.Instance?.Configuration;
        var classified = SegmentIndex.GetForItem(guid, video, pluginConfig);
        long? durationMs = video.RunTimeTicks is > 0 ? video.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond : null;

        var rawSpans = new List<(long StartMs, long EndMs)>();
        if (classified is { Count: > 0 } && (resolved is null || !resolved.IsUnfiltered))
        {
            foreach (var entry in classified)
            {
                if (!string.Equals(entry.Action, CleanyfinSegmentProvider.MuteAction, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (resolved is not null && !ViewerProfileResolver.ShouldFilter(resolved, entry.Category, entry.Severity))
                    continue;

                var startMs = Math.Max(0, entry.StartTicks / TimeSpan.TicksPerMillisecond);
                var endMs = entry.EndTicks / TimeSpan.TicksPerMillisecond;
                if (durationMs is { } dur && endMs > dur)
                    endMs = dur;
                if (endMs > startMs)
                    rawSpans.Add((startMs, endMs));
            }
        }

        var merged = MergeMuteSpans(rawSpans);
        var mutesArray = new JsonArray();
        foreach (var (startMs, endMs) in merged)
        {
            mutesArray.Add(new JsonObject
            {
                ["startMs"] = startMs,
                ["endMs"] = endMs,
            });
        }

        return Json(new JsonObject
        {
            ["itemId"] = normalizedId,
            ["profile"] = resolved?.EffectiveProfileName ?? "Fail-safe default",
            ["isUnfiltered"] = resolved?.IsUnfiltered ?? false,
            ["mutes"] = mutesArray,
        });
    });

    /// <summary>
    /// Millisecond-precision playback clock for the Google TV companion's live muting controller.
    /// Uses non-automated <see cref="ISessionManager.PlaybackProgress"/> samples recorded by <see cref="TvPlaybackClock"/>
    /// (avoiding Jellyfin's synthetic +1 s/s <c>PositionTicks</c> double-count and whole-second HTTP <c>Date</c> headers)
    /// and strictly requires matching <paramref name="deviceName"/> so playback on another device never mutes the TV.
    /// With <c>viewers=anyone</c>, an administrator follows whoever is watching there; <c>viewerId</c> says who it is.
    /// </summary>
    [HttpGet("tv-clock")]
    public async Task<IActionResult> GetTvClock([FromQuery] string? deviceName = null, [FromQuery] string? viewers = null) => await Act(null, (h, user) =>
    {
        var now = ClockOverride is not null ? ClockOverride() : DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();
        var targetDevice = deviceName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(targetDevice))
            return Refuse("DeviceNameRequired", 400);

        if (sessionManager is null)
            return Refuse("NoActiveSession", 404);

        var playing = sessionManager.Sessions.Where(s => s is not null && s.NowPlayingItem is not null).ToArray();
        var snapshots = playing.Select(s => new PlayingSessionSnapshot(
            s.Id ?? string.Empty, s.UserId, s.DeviceId ?? string.Empty, s.DeviceName ?? string.Empty,
            s.NowPlayingItem!.Id.ToString("N"), string.Empty, 0, 0, s.PlayState?.IsPaused == true,
            s.LastPlaybackCheckIn == default ? null
                : new DateTimeOffset(DateTime.SpecifyKind(s.LastPlaybackCheckIn, DateTimeKind.Utc)))).ToArray();
        var (refusal, matches) = QuickCapture.Candidates(snapshots, user, null, targetDevice,
            string.Equals(viewers, "anyone", StringComparison.Ordinal), () => IsHouseholdAdmin(h, user), now);
        if (refusal is not null)
            return Refuse(refusal, refusal == "NoActiveSession" ? 404 : 409);
        if (matches.Count > 1)
            return Refuse("AmbiguousSession", 409);

        var active = playing[Array.IndexOf(snapshots, matches[0])];
        var item = active.NowPlayingItem!;
        var itemId = item.Id;
        var runtimeMs = item.RunTimeTicks is > 0 ? item.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond : 0L;
        var paused = active.PlayState?.IsPaused == true;

        var progressSample = PlaybackClock?.TryGetLatestForSession(active.Id, active.UserId, itemId);
        long positionMs;
        long reportedAtMs;
        string clockSource;
        if (progressSample is not null)
        {
            var elapsedSinceReport = paused ? 0L : Math.Max(0L, nowMs - progressSample.ReportedAtMs);
            if (!paused && elapsedSinceReport > 60_000L)
                return Refuse("StaleSession", 409);
            positionMs = progressSample.PositionMs + elapsedSinceReport;
            reportedAtMs = progressSample.ReportedAtMs;
            clockSource = "progress";
        }
        else
        {
            // Jellyfin advances PlayState.PositionTicks by +1s/s internally without updating LastPlaybackCheckIn,
            // so never add (now - LastPlaybackCheckIn) on top of PlayState.PositionTicks.
            var checkIn = active.LastPlaybackCheckIn;
            var checkInMs = new DateTimeOffset(DateTime.SpecifyKind(checkIn, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            if (!paused && checkInMs > 0 && nowMs - checkInMs > 60_000L)
                return Refuse("StaleSession", 409);
            positionMs = Math.Max(0L, (active.PlayState?.PositionTicks ?? 0L) / TimeSpan.TicksPerMillisecond);
            reportedAtMs = nowMs;
            clockSource = "session";
        }

        if (runtimeMs > 0 && positionMs > runtimeMs)
            positionMs = runtimeMs;

        return Json(new JsonObject
        {
            ["serverNowMs"] = nowMs,
            ["itemId"] = itemId.ToString("N"),
            ["itemName"] = string.IsNullOrWhiteSpace(item.Name) ? "current video" : item.Name,
            ["positionMs"] = positionMs,
            ["reportedAtMs"] = reportedAtMs,
            ["paused"] = paused,
            ["runtimeMs"] = runtimeMs,
            ["deviceName"] = active.DeviceName ?? targetDevice,
            ["viewerId"] = active.UserId.ToString("N"),
            ["clockSource"] = clockSource,
        });
    });

    internal static List<(long StartMs, long EndMs)> MergeMuteSpans(List<(long StartMs, long EndMs)> spans)
    {
        if (spans.Count <= 1)
            return spans;

        spans.Sort(static (a, b) =>
        {
            var cmp = a.StartMs.CompareTo(b.StartMs);
            return cmp != 0 ? cmp : a.EndMs.CompareTo(b.EndMs);
        });

        var merged = new List<(long StartMs, long EndMs)>(spans.Count);
        var current = spans[0];
        for (int i = 1; i < spans.Count; i++)
        {
            var next = spans[i];
            if (next.StartMs <= current.EndMs)
            {
                if (next.EndMs > current.EndMs)
                    current = (current.StartMs, next.EndMs);
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }
        merged.Add(current);
        return merged;
    }

    // ---------------- plumbing ----------------

    private async Task<byte[]?> Body(int maxBytes = MaxBody)
    {
        using var m = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await Request.Body.ReadAsync(buffer, HttpContext.RequestAborted)) > 0)
        {
            if (m.Length + read > maxBytes)
                return null;
            m.Write(buffer, 0, read);
        }
        return m.ToArray();
    }

    private Task<IActionResult> Act(byte[]? body, Func<HouseholdMarking, Guid, IActionResult> run) =>
        Act(body ?? [], (h, u, _) => run(h, u));

    private Task<IActionResult> Act(byte[]? body, Func<HouseholdMarking, Guid, byte[], IActionResult> run) =>
        ActAsync(body, (h, u, b) => Task.FromResult(run(h, u, b)));

    private async Task<IActionResult> ActAsync(byte[]? body, Func<HouseholdMarking, Guid, byte[], Task<IActionResult>> run)
    {
        GrantPipeline.Private(HttpContext);
        var a = await auth.GetAuthorizationInfo(HttpContext);
        if (!a.IsAuthenticated || a.IsApiKey || a.User == null || a.UserId == Guid.Empty)
            return Refuse("NotAPerson", 403);
        if (body == null)
            return Refuse(MarkingRefusal.LimitExceeded);
        try
        {
            return await run(Household, a.UserId, body).ConfigureAwait(false);
        }
        catch (StoreUnreadable e)
        {
            var o = new JsonObject { ["refusal"] = e.Message };
            if (e.Line is { } line)
                o["line"] = line;
            Response.Headers["X-Cleanyfin-Refusal"] = e.Message;
            return Json(o, 409);
        }
        catch (Refused r)
        {
            return Refuse(r.Reason.ToString(), 422);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Refuse("StoreUnavailable", 503);
        }
    }

    private static string? ItemOf(string bindingRev)
    {
        var parts = bindingRev.Split(':');
        return parts.Length == 3 && parts[0] == "bind" && GrantTable<Binding>.IsHandle(parts[1]) ? parts[1] : null;
    }

    private IActionResult MarkJson(Mark m, SourceBinding? binding, IMarkingStore? store = null, int status = 200)
    {
        var node = JsonNode.Parse(MarkingDocuments.WriteMark(m))!.AsObject();
        if (binding != null)
            node["fileChanged"] = m.BindingRev != binding.BindingRev;
        node["externalImport"] = HubShare.IsExternalImport(m, store);
        return Json(node, status);
    }

    private static JsonObject EventJson(AuditEvent e) => new()
    {
        ["seq"] = e.Seq, ["type"] = e.Type, ["subject"] = e.Subject, ["actor"] = e.Actor, ["digest"] = e.Digest,
    };

    private IActionResult Refuse(MarkingRefusal reason) => Refuse(reason.ToString(), reason switch
    {
        MarkingRefusal.NotPermitted or MarkingRefusal.UnknownMember or MarkingRefusal.SecondReviewerRequired => 403,
        MarkingRefusal.UnknownCapture or MarkingRefusal.UnknownMark => 404,
        MarkingRefusal.StaleRevision or MarkingRefusal.DuplicateReference or MarkingRefusal.NotProposed => 409,
        MarkingRefusal.AuditChainBroken => 409,
        MarkingRefusal.LimitExceeded => 413,
        MarkingRefusal.InvalidJson or MarkingRefusal.DuplicateKey or MarkingRefusal.UnknownField or
            MarkingRefusal.MissingField or MarkingRefusal.UnsupportedVersion => 400,
        _ => 422,
    });

    private IActionResult Refuse(string reason, int status)
    {
        Response.Headers["X-Cleanyfin-Refusal"] = reason;
        return Json(new JsonObject { ["refusal"] = reason }, status);
    }

    private static ContentResult Json(JsonNode node, int status = 200) => new()
    {
        Content = node.ToJsonString(), ContentType = "application/json; charset=utf-8", StatusCode = status,
    };
}
