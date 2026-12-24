using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Cleanyfin.AuthRange;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Cleanyfin.Profiles;

/// <summary>
/// In-process ASP.NET Core action filter on Jellyfin's native <c>GET /MediaSegments/{itemId}</c> route
/// (<c>Jellyfin.Api.Controllers.MediaSegmentsController.GetItemSegments</c>). Runs after Jellyfin's own authorization
/// and whole-item visibility check, looks up the signed-in viewer's resolved Cleanyfin profile, and keeps only the
/// Cleanyfin segments that match that viewer's category and severity thresholds while leaving segments from other
/// providers (such as Intro Skipper) untouched. Always marks responses <c>Cache-Control: private, no-store</c>.
/// </summary>
internal sealed class MediaSegmentsActionFilter : IAsyncActionFilter
{
    internal const string TargetControllerFullName = "Jellyfin.Api.Controllers.MediaSegmentsController";
    internal const string TargetActionName = "GetItemSegments";

    private readonly Func<PluginConfiguration?> _configuration;

    public MediaSegmentsActionFilter()
        : this(() => Plugin.Instance?.Configuration)
    {
    }

    internal MediaSegmentsActionFilter(Func<PluginConfiguration?> configuration)
    {
        _configuration = configuration;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext action, ActionExecutionDelegate next)
    {
        if (action.ActionDescriptor is not ControllerActionDescriptor cad
            || !string.Equals(cad.ControllerTypeInfo.FullName, TargetControllerFullName, StringComparison.Ordinal)
            || !string.Equals(cad.MethodInfo.Name, TargetActionName, StringComparison.Ordinal)
            || !action.ActionArguments.TryGetValue("itemId", out var raw)
            || raw is not Guid itemId
            || itemId == Guid.Empty)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Run Jellyfin's own GetItemSegments first so native auth, parental item-visibility, and includeSegmentTypes apply.
        var executed = await next().ConfigureAwait(false);
        var ctx = action.HttpContext;

        // Per-viewer segment lists must never be cached across users or proxies.
        GrantPipeline.Private(ctx);

        if (executed.Exception is not null
            || executed.Result is not ObjectResult obj
            || obj.Value is not QueryResult<MediaSegmentDto> qr
            || qr.Items is not { Count: > 0 })
        {
            return;
        }

        var services = ctx.RequestServices;
        var auth = services.GetService<IAuthorizationContext>();
        var profileStore = services.GetService<ViewerProfileStore>();
        var segmentIndex = services.GetService<CleanyfinSegmentIndex>();
        if (auth is null || profileStore is null || segmentIndex is null)
            return;

        try
        {
            var info = await auth.GetAuthorizationInfo(ctx).ConfigureAwait(false);
            if (!info.IsAuthenticated || info.IsApiKey || info.UserId == Guid.Empty)
                return;

            var config = profileStore.TryLoadForPlayback();
            if (config is null)
                return; // Fail safe on corrupt/unreadable profiles file: keep all segments.

            var user = info.User ?? services.GetService<IUserManager>()?.GetUserById(info.UserId);
            var profile = ViewerProfileResolver.Resolve(config, info.UserId, user?.MaxParentalRatingScore);

            var library = services.GetService<ILibraryManager>();
            var item = library?.GetItemById(itemId);
            var classified = segmentIndex.GetForItem(itemId, item, _configuration());
            if (classified is null || classified.Count == 0)
                return;

            var filtered = FilterSegments(qr.Items, classified, profile);
            if (filtered.Count == qr.Items.Count)
                return;

            obj.Value = new QueryResult<MediaSegmentDto>
            {
                Items = filtered,
                StartIndex = qr.StartIndex,
                TotalRecordCount = filtered.Count,
            };
        }
        catch (Exception ex)
        {
            // Never break playback or drop skips on an unexpected error: fail safe by returning the unfiltered segment list.
            services.GetService<ILogger<MediaSegmentsActionFilter>>()
                ?.LogWarning(ex, "cleanyfin: per-viewer segment filtering failed for {ItemId}; failing safe", itemId);
        }
    }

    /// <summary>
    /// Filters Jellyfin's returned segments for one viewer. Segments that do not match any Cleanyfin-indexed
    /// <c>(StartTicks, EndTicks, Type)</c> belong to other providers (for example Intro Skipper) and are always kept.
    /// Cleanyfin segments are kept if at least one matching classified entry satisfies <paramref name="profile"/>.
    /// Note: Jellyfin's <c>MediaSegmentDto</c> carries no provider identifier, so if another provider emitted a segment
    /// with the exact same tick start, tick end, and <see cref="MediaSegmentType"/> as a Cleanyfin segment, both share
    /// that key and follow the viewer's Cleanyfin rule.
    /// </summary>
    internal static List<MediaSegmentDto> FilterSegments(
        IReadOnlyList<MediaSegmentDto> items,
        IReadOnlyList<ClassifiedSegment> classified,
        ResolvedViewerProfile profile)
    {
        var byKey = new Dictionary<(long StartTicks, long EndTicks, MediaSegmentType Type), List<ClassifiedSegment>>();
        foreach (var entry in classified)
        {
            // Mute entries are served exclusively via the browser live-muting endpoint and never map to MediaSegmentDto skips.
            if (string.Equals(entry.Action, CleanyfinSegmentProvider.MuteAction, StringComparison.OrdinalIgnoreCase))
                continue;
            var key = (entry.StartTicks, entry.EndTicks, entry.Type);
            if (!byKey.TryGetValue(key, out var list))
            {
                list = [];
                byKey[key] = list;
            }
            list.Add(entry);
        }

        var result = new List<MediaSegmentDto>(items.Count);
        foreach (var seg in items)
        {
            var key = (seg.StartTicks, seg.EndTicks, seg.Type);
            if (!byKey.TryGetValue(key, out var matches))
            {
                // Not produced by Cleanyfin (e.g. Intro Skipper): leave completely untouched.
                result.Add(seg);
                continue;
            }

            if (matches.Any(m => ViewerProfileResolver.ShouldFilter(profile, m.Category, m.Severity)))
            {
                result.Add(seg);
            }
        }

        return result;
    }
}
