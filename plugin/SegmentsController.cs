using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Signing;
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
/// The caller is the signed-in Jellyfin user and may only submit for items they can see. Every write is signed
/// with that user's own Ed25519 key (<c>cleanyfin-request-v1</c>, <see cref="HubSigningKeys"/>), and the submitter
/// sent to the hub is that key's id, never a value from the body. The hub is a third party, so its reply is only
/// relayed when it is JSON, always as <c>application/json</c>, and failures return a fixed code rather than
/// exception text.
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

    /// <summary>The exact shape of the body sent to the hub: declared camelCase names, nothing host-configured.</summary>
    internal static readonly JsonSerializerOptions HubJson = new();

    private readonly ILibraryManager _libraryManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAuthorizationContext _auth;
    private readonly Func<PluginConfiguration?> _configuration;
    private readonly Func<Guid, HubSigningKey> _keyFor;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string> _nonce;

    public SegmentsController(
        ILibraryManager libraryManager,
        IHttpClientFactory httpClientFactory,
        IAuthorizationContext auth,
        HubSigningKeys keys)
        : this(libraryManager, httpClientFactory, auth, () => Plugin.Instance?.Configuration, keys.For, () => DateTimeOffset.UtcNow, HubRequestSigning.NewNonce)
    {
    }

    /// <summary>Test seam: configuration, the per-user key lookup, the clock and the nonce source are injected.</summary>
    internal SegmentsController(
        ILibraryManager libraryManager,
        IHttpClientFactory httpClientFactory,
        IAuthorizationContext auth,
        Func<PluginConfiguration?> configuration,
        Func<Guid, HubSigningKey> keyFor,
        Func<DateTimeOffset> clock,
        Func<string> nonce)
    {
        _libraryManager = libraryManager;
        _httpClientFactory = httpClientFactory;
        _auth = auth;
        _configuration = configuration;
        _keyFor = keyFor;
        _clock = clock;
        _nonce = nonce;
    }

    /// <summary>
    /// GET /Cleanyfin/SigningIdentity -> the signed-in person's hub key id and public key, so an operator can look the
    /// key up or set its trust with <c>hubctl</c>. Never any private material; API keys get 403 (no person).
    /// </summary>
    [HttpGet("SigningIdentity")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetSigningIdentity()
    {
        var user = await UserItems.PersonAsync(_auth, HttpContext).ConfigureAwait(false);
        if (user is null)
        {
            return UserItems.Error(StatusCodes.Status403Forbidden, "NotAPerson");
        }

        var key = KeyFor(user.Id);
        return key is null
            ? UserItems.Error(StatusCodes.Status500InternalServerError, "SigningKeyUnavailable")
            : UserItems.Json(new SigningIdentity(key.KeyId, key.PublicKeyBase64));
    }

    private HubSigningKey? KeyFor(Guid userId)
    {
        try
        {
            return _keyFor(userId);
        }
        catch (Exception)
        {
            // The secret file is unreadable or malformed; say so with a fixed code and never with its path.
            return null;
        }
    }

    /// <summary>
    /// POST /Cleanyfin/Segments -> resolves the item's fingerprint, signs the mark as the
    /// signed-in user and sends it to {ApiBaseUrl}/api/v1/segments, returning the
    /// cleanyfin API's status and JSON body.
    /// </summary>
    [HttpPost("Segments")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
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

        var key = KeyFor(user.Id);
        if (key is null)
        {
            return UserItems.Error(StatusCodes.Status500InternalServerError, "SigningKeyUnavailable");
        }

        var config = _configuration();
        var apiBase = (config is null ? "http://localhost:8080" : config.ApiBaseUrl?.Trim() ?? string.Empty).TrimEnd('/');
        if (apiBase.Length == 0)
        {
            // Household-only mode: no hub is configured, so there is nowhere to send a community mark.
            return UserItems.Error(StatusCodes.Status409Conflict, "HubNotConfigured");
        }

        var url = apiBase + HubRequestSigning.SegmentsPath;

        var payload = new SubmitSegmentPayload
        {
            Fingerprint = Moviehash.Fingerprint(item.Path, request.ItemId),
            DurationMs = durationMs,
            StartMs = request.StartMs,
            EndMs = request.EndMs,
            Category = request.Category ?? string.Empty,
            Severity = request.Severity,
            Action = request.Action ?? string.Empty,
            // The signing key's id; request.SubmitterId is deliberately never read.
            SubmitterId = key.KeyId,
        };

        // Serialize once: the bytes that are hashed into the signature are the bytes that are sent.
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, HubJson);

        int status;
        string reply;
        try
        {
            var client = _httpClientFactory.CreateClient(NamedClient.Default);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            // The hub routes /api/v1/segments whatever prefix a reverse proxy adds in front of it.
            HubRequestSigning.Sign(message, key, HubRequestSigning.SegmentsPath, body, _clock(), _nonce());

            using var resp = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            status = (int)resp.StatusCode;
            var bytes = await CleanyfinSegmentProvider.ReadBoundedAsync(resp.Content, MaxUpstreamBytes, cts.Token).ConfigureAwait(false);
            reply = Encoding.UTF8.GetString(bytes);
        }
        catch (Exception)
        {
            // Never throw unhandled, and never echo why: the upstream may be down, slow, timed out or oversized.
            return UserItems.Error(StatusCodes.Status502BadGateway, "UpstreamUnavailable");
        }

        // Relay only a JSON reply with an ordinary success or client-error status; anything else from the hub
        // (HTML, redirects, server errors) becomes a fixed code, so nothing it sends renders on Jellyfin's origin.
        if (status is < 200 or >= 500 || (status is >= 300 and < 400) || !IsJson(reply))
        {
            return UserItems.Error(StatusCodes.Status502BadGateway, "UpstreamInvalid");
        }

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return new ContentResult
        {
            StatusCode = status,
            Content = reply,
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

/// <summary>
/// What the plugin sends to the cleanyfin API (fingerprint-keyed). The hub decodes strictly (unknown fields are
/// refused), so the wire names are declared here rather than left to a naming policy.
/// </summary>
public class SubmitSegmentPayload
{
    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; set; } = string.Empty;

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("startMs")]
    public long StartMs { get; set; }

    [JsonPropertyName("endMs")]
    public long EndMs { get; set; }

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("severity")]
    public int Severity { get; set; }

    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    /// <summary>The signing key's id (<c>ed25519:</c> + 32 hex); the hub refuses any other value.</summary>
    [JsonPropertyName("submitterId")]
    public string SubmitterId { get; set; } = string.Empty;
}

/// <summary>A user's public hub identity: never any private key material.</summary>
public sealed record SigningIdentity(
    [property: JsonPropertyName("keyId")] string KeyId,
    [property: JsonPropertyName("publicKey")] string PublicKey);
