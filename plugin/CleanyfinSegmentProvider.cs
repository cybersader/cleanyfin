using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Cleanyfin;

/// <summary>
/// A Media Segment provider that fetches community-tagged segments from the
/// cleanyfin API instead of analyzing media locally (the Intro Skipper pattern,
/// decision R02). Output is global per item — Jellyfin has no per-user segment
/// context (Spike A / R13), so per-profile enforcement is NOT done here.
/// </summary>
/// <remarks>
/// Privacy (R08): the hub only ever sees the first <see cref="HashPrefixLength"/> hex characters of
/// SHA-256(fingerprint). It answers with every fingerprint sharing that prefix and the exact match is
/// picked here, so neither the fingerprint nor its full hash leaves the server.
/// Trust: the hub is a third party, so every returned segment is checked against the item's own runtime
/// and a span cap before it can become a skip, and only actions Jellyfin can honour are emitted.
/// </remarks>
public class CleanyfinSegmentProvider : IMediaSegmentProvider
{
    /// <summary>Hex characters of SHA-256(fingerprint) sent to the hub (server accepts 4-16).</summary>
    internal const int HashPrefixLength = 5;

    /// <summary>No single hub segment may cover more than this, whatever the runtime.</summary>
    internal const long MaxSpanMs = 10 * 60 * 1000;

    /// <summary>No single hub segment may cover more than this share of a known runtime.</summary>
    internal const int MaxSpanRuntimePercent = 20;

    /// <summary>Largest hub response read; a prefix bucket larger than this is refused, not truncated.</summary>
    internal const int MaxResponseBytes = 4 * 1024 * 1024;

    /// <summary>The only action emitted. <c>mark</c> is annotation-only and <c>mute</c> has no Jellyfin segment form yet.</summary>
    internal const string SkipAction = "skip";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<CleanyfinSegmentProvider> _logger;
    private readonly Func<PluginConfiguration?> _configuration;

    public CleanyfinSegmentProvider(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        ILogger<CleanyfinSegmentProvider> logger)
        : this(httpClientFactory, libraryManager, logger, () => Plugin.Instance?.Configuration)
    {
    }

    internal CleanyfinSegmentProvider(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        ILogger<CleanyfinSegmentProvider> logger,
        Func<PluginConfiguration?> configuration)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _logger = logger;
        _configuration = configuration;
    }

    /// <inheritdoc />
    public string Name => "Cleanyfin";

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(item is Video && Plugin.Instance?.IsShelfPath(item.Path)!=true);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(
        MediaSegmentGenerationRequest request,
        CancellationToken cancellationToken)
    {
        var config = _configuration();
        var apiBase = (config?.ApiBaseUrl ?? "http://localhost:8080").TrimEnd('/');

        // Release fingerprint = moviehash of the file, "jf:" + ItemId fallback
        // (decision R04). Same scheme the PWA resolves via /Cleanyfin/Fingerprint,
        // so a mark submitted from the PWA lines up with what we query here.
        var item = _libraryManager.GetItemById(request.ItemId);
        if (item is null || Plugin.Instance?.IsShelfPath(item.Path) == true)
        {
            return Array.Empty<MediaSegmentDto>();
        }

        var fp = Moviehash.Fingerprint(item.Path, request.ItemId);
        var url = $"{apiBase}/api/v1/segments/hash/{HashFingerprint(fp)[..HashPrefixLength]}";

        try
        {
            var client = _httpClientFactory.CreateClient(NamedClient.Default);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var body = await ReadBoundedAsync(resp.Content, MaxResponseBytes, cts.Token).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<HashPrefixResponse>(body, JsonOptions);

            // Only the exact release counts; everything else in the bucket is other people's titles.
            List<ApiSegment>? mine = null;
            parsed?.ByFingerprint?.TryGetValue(fp, out mine);
            return Accept(request.ItemId, mine, item.RunTimeTicks, ParseCategories(config?.SegmentCategories));
        }
        catch (Exception ex)
        {
            // Never throw into the scan — degrade to "no segments" on any failure.
            _logger.LogWarning(ex, "cleanyfin: failed to fetch segments for {ItemId}", request.ItemId);
            return Array.Empty<MediaSegmentDto>();
        }
    }

    /// <summary>
    /// Required by <see cref="IMediaSegmentProvider"/> from Jellyfin 12.x: discard anything this
    /// provider extracted for the item. Cleanyfin extracts and stores nothing per item (segments are
    /// fetched on demand), so there is nothing to clean up. On 10.11 this is an unused public method.
    /// </summary>
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Lowercase hex SHA-256 of the fingerprint, identical to the hub's <c>HashFingerprint</c>.</summary>
    internal static string HashFingerprint(string fingerprint) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint))).ToLowerInvariant();

    /// <summary>Comma-separated category allow-list; empty means every category.</summary>
    internal static HashSet<string>? ParseCategories(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(c);
        }

        return set.Count == 0 ? null : set;
    }

    /// <summary>
    /// Turns hub segments into Jellyfin segments, keeping only skips that fit the item: a non-negative start,
    /// an end after the start and within the runtime, and a span no longer than <see cref="MaxSpanMs"/> nor
    /// <see cref="MaxSpanRuntimePercent"/>% of a known runtime. All comparisons are in milliseconds, so no
    /// tick conversion happens until a value is known to fit in a tick count.
    /// </summary>
    internal static IReadOnlyList<MediaSegmentDto> Accept(
        Guid itemId,
        IEnumerable<ApiSegment>? segments,
        long? runTimeTicks,
        IReadOnlySet<string>? categories)
    {
        var result = new List<MediaSegmentDto>();
        if (segments is null)
        {
            return result;
        }

        long? runtimeMs = runTimeTicks is > 0 ? runTimeTicks.Value / TimeSpan.TicksPerMillisecond : null;
        const long maxTickableMs = long.MaxValue / TimeSpan.TicksPerMillisecond;

        foreach (var s in segments)
        {
            if (s is null
                || !string.Equals(s.Action, SkipAction, StringComparison.OrdinalIgnoreCase)
                || (categories is not null && (s.Category is null || !categories.Contains(s.Category))))
            {
                continue;
            }

            if (s.StartMs < 0 || s.EndMs <= s.StartMs || s.EndMs > maxTickableMs)
            {
                continue;
            }

            // Safe: 0 <= StartMs < EndMs, so the difference cannot overflow.
            var spanMs = s.EndMs - s.StartMs;
            if (spanMs > MaxSpanMs)
            {
                continue;
            }

            if (runtimeMs is { } rt && (s.EndMs > rt || spanMs * 100 > rt * MaxSpanRuntimePercent))
            {
                continue;
            }

            result.Add(new MediaSegmentDto
            {
                ItemId = itemId,
                // No content-filter segment type exists; overload Unknown
                // and carry the real category in cleanyfin's own DB (R14).
                Type = MediaSegmentType.Unknown,
                StartTicks = s.StartMs * TimeSpan.TicksPerMillisecond,
                EndTicks = s.EndMs * TimeSpan.TicksPerMillisecond,
            });
        }

        return result;
    }

    /// <summary>Reads at most <paramref name="limit"/> bytes, throwing rather than truncating.</summary>
    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > 0 and var declared && declared > limit)
        {
            throw new InvalidDataException("response too large");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                throw new InvalidDataException("response too large");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private sealed class HashPrefixResponse
    {
        [JsonPropertyName("byFingerprint")]
        public Dictionary<string, List<ApiSegment>>? ByFingerprint { get; set; }
    }

    internal sealed class ApiSegment
    {
        [JsonPropertyName("startMs")]
        public long StartMs { get; set; }

        [JsonPropertyName("endMs")]
        public long EndMs { get; set; }

        [JsonPropertyName("category")]
        public string? Category { get; set; }

        [JsonPropertyName("action")]
        public string? Action { get; set; }
    }
}
