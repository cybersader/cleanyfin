using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Cleanyfin.Delivery;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>
/// After a household publish: what the snapshot means for native Jellyfin skips, and asking Jellyfin to re-read the
/// segment providers for that one video so the new marks apply without a library scan.
/// </summary>
internal static class SegmentRefresh
{
    /// <summary>Longest a publish waits for the segment refresh before reporting it as not refreshed.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Re-runs every enabled segment provider for <paramref name="video"/> with <c>forceOverwrite: false</c>, so
    /// Jellyfin replaces only segments a provider changed and never wipes another provider's (Intro Skipper's) segments.
    /// True when the refresh ran; false when it could not (no segment manager, an error, a timeout). Never throws: the
    /// snapshot is already published and a failed refresh must not undo it.
    /// </summary>
    internal static async Task<bool> RunAsync(IMediaSegmentManager? segments, ILibraryManager? library, Video video,
        ILogger? logger, CancellationToken cancellationToken)
    {
        if (segments is null || library is null)
            return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Timeout);
            await segments.RunSegmentPluginProviders(video, library.GetLibraryOptions(video), false, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            logger?.LogWarning(e, "cleanyfin: segment refresh after publish failed for {ItemId}", video.Id);
            return false;
        }
    }

    /// <summary>The extra fields a publish reports about native skips.</summary>
    internal static void Describe(JsonObject result, AcceptedAnnotationSnapshot snapshot, long? runTimeTicks,
        PluginConfiguration? config, bool refreshed)
    {
        var categories = CleanyfinSegmentProvider.ParseCategories(config?.SegmentCategories);
        var effectiveTicks = CleanyfinSegmentProvider.HouseholdRunTimeTicks(runTimeTicks, snapshot.Binding.DurationMs);
        result["emittedSkipSegments"] = CleanyfinSegmentProvider.NativeSkipCount(snapshot.Annotations, effectiveTicks, categories);
        result["notNativelySkippable"] = snapshot.Annotations.Count(a => !CleanyfinSegmentProvider.LocalSkipActions.Contains(a.Action));
        result["emittedMutes"] = CleanyfinSegmentProvider.LiveMuteCount(snapshot.Annotations, effectiveTicks, categories);
        result["notes"] = snapshot.Annotations.Count(a => string.Equals(a.Action, "mark", StringComparison.OrdinalIgnoreCase));
        result["segmentType"] = CleanyfinSegmentProvider.EffectiveSegmentType(config?.SegmentType).ToString();
        result["segmentsRefreshed"] = refreshed;
    }
}
