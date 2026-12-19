using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Cleanyfin;

/// <summary>
/// The write path (decision R14, live-insert): accepts a segment marked from the
/// PWA and forwards it to the cleanyfin API keyed on the SAME release fingerprint
/// the provider later queries (R04). The browser can't read file bytes, so the
/// plugin (server-side, has the path) resolves the moviehash on its behalf.
/// </summary>
/// <remarks>
/// The caller is the signed-in Jellyfin user and may only submit for items they can see. The submitter sent
/// to the hub is chosen here (<see cref="UserItems.Submitter"/>), never taken from the body. The hub is a third
/// party, so its reply is only relayed when it is JSON, always as <c>application/json</c>, and failures return
/// a fixed code rather than exception text.
/// </remarks>
[ApiController]
[Authorize]
[Route("Cleanyfin")]
[Produces("application/json")]
public class SegmentsController : ControllerBase
{
    /// <summary>Largest hub reply relayed to the caller.</summary>
    internal const int MaxUpstreamBytes = 64 * 1024;

    /// <summary>Longest category or action string forwarded.</summary>
    internal const int MaxTokenLength = 64;

    private readonly ILibraryManager _libraryManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAuthorizationContext _auth;
    private readonly Func<PluginConfiguration?> _configuration;

    public SegmentsController(
        ILibraryManager libraryManager,
        IHttpClientFactory httpClientFactory,
        IAuthorizationContext auth)
        : this(libraryManager, httpClientFactory, auth, () => Plugin.Instance?.Configuration)
    {
    }

    internal SegmentsController(
        ILibraryManager libraryManager,
        IHttpClientFactory httpClientFactory,
        IAuthorizationContext auth,
        Func<PluginConfiguration?> configuration)
    {
        _libraryManager = libraryManager;
        _httpClientFactory = httpClientFactory;
        _auth = auth;
        _configuration = configuration;
    }

    /// <summary>
    /// POST /Cleanyfin/Segments -> resolves the item's fingerprint and proxies the
    /// mark to {ApiBaseUrl}/api/v1/segments, returning the cleanyfin API's status
    /// and JSON body.
    /// </summary>
    [HttpPost("Segments")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> PostSegment(
        [FromBody] SubmitSegmentRequest request,
        CancellationToken cancellationToken)
    {
        var user = await UserItems.PersonAsync(_auth, HttpContext).ConfigureAwait(false);
        if (user is null)
        {
            return UserItems.Error(StatusCodes.Status403Forbidden, "NotAPerson");
        }

        if (request is null)
        {
            return UserItems.Error(StatusCodes.Status400BadRequest, "InvalidRequest");
        }

        var item = UserItems.Visible(_libraryManager, user, request.ItemId);
        if (item is null)
        {
            return UserItems.Error(StatusCodes.Status404NotFound, "NotFound");
        }

        var durationMs = item.RunTimeTicks is > 0 ? item.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond : 0L;
        if (request.StartMs < 0 || request.EndMs <= request.StartMs || (durationMs > 0 && request.EndMs > durationMs))
        {
            return UserItems.Error(StatusCodes.Status400BadRequest, "InvalidSpan");
        }

        if ((request.Category?.Length ?? 0) > MaxTokenLength || (request.Action?.Length ?? 0) > MaxTokenLength)
        {
            return UserItems.Error(StatusCodes.Status400BadRequest, "InvalidRequest");
        }

        var config = _configuration();
        var apiBase = (config?.ApiBaseUrl ?? "http://localhost:8080").TrimEnd('/');
        var url = $"{apiBase}/api/v1/segments";

        var payload = new SubmitSegmentPayload
        {
            Fingerprint = Moviehash.Fingerprint(item.Path, request.ItemId),
            DurationMs = durationMs,
            StartMs = request.StartMs,
            EndMs = request.EndMs,
            Category = request.Category ?? string.Empty,
            Severity = request.Severity,
            Action = request.Action ?? string.Empty,
            // Configured or derived here; request.SubmitterId is deliberately never read.
            SubmitterId = UserItems.Submitter(config, user.Id),
        };

        int status;
        string body;
        try
        {
            var client = _httpClientFactory.CreateClient(NamedClient.Default);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var resp = await client.PostAsJsonAsync(url, payload, cts.Token).ConfigureAwait(false);
            status = (int)resp.StatusCode;
            var bytes = await CleanyfinSegmentProvider.ReadBoundedAsync(resp.Content, MaxUpstreamBytes, cts.Token).ConfigureAwait(false);
            body = Encoding.UTF8.GetString(bytes);
        }
        catch (Exception)
        {
            // Never throw unhandled, and never echo why: the upstream may be down, slow, timed out or oversized.
            return UserItems.Error(StatusCodes.Status502BadGateway, "UpstreamUnavailable");
        }

        // Relay only a JSON reply with an ordinary success or client-error status; anything else from the hub
        // (HTML, redirects, server errors) becomes a fixed code, so nothing it sends renders on Jellyfin's origin.
        if (status is < 200 or >= 500 || (status is >= 300 and < 400) || !IsJson(body))
        {
            return UserItems.Error(StatusCodes.Status502BadGateway, "UpstreamInvalid");
        }

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return new ContentResult
        {
            StatusCode = status,
            Content = body,
            ContentType = UserItems.JsonContentType,
        };
    }

    private static bool IsJson(string body)
    {
        try
        {
            using var _ = JsonDocument.Parse(body);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>Body of a segment mark submitted from the PWA (decision R14).</summary>
public class SubmitSegmentRequest
{
    public Guid ItemId { get; set; }

    public long StartMs { get; set; }

    public long EndMs { get; set; }

    public string Category { get; set; } = string.Empty;

    public int Severity { get; set; }

    public string Action { get; set; } = string.Empty;

    /// <summary>Ignored. Accepted so older clients still bind; the plugin chooses the submitter.</summary>
    public string SubmitterId { get; set; } = string.Empty;
}

/// <summary>What the plugin forwards to the cleanyfin API (fingerprint-keyed).</summary>
public class SubmitSegmentPayload
{
    public string Fingerprint { get; set; } = string.Empty;

    public long DurationMs { get; set; }

    public long StartMs { get; set; }

    public long EndMs { get; set; }

    public string Category { get; set; } = string.Empty;

    public int Severity { get; set; }

    public string Action { get; set; } = string.Empty;

    public string SubmitterId { get; set; } = string.Empty;
}
