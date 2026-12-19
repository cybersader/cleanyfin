using System;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Cleanyfin;

/// <summary>
/// Exposes the release fingerprint of a library item to the marking PWA. The
/// browser can't read file bytes, so the plugin (server-side, has the path)
/// resolves the moviehash on its behalf so the PWA submits under the SAME
/// fingerprint the provider later queries (decision R04). Only items the signed-in
/// user may see resolve; anything else is a plain 404.
/// </summary>
[ApiController]
[Authorize]
[Route("Cleanyfin")]
[Produces("application/json")]
public class FingerprintController : ControllerBase
{
    private readonly ILibraryManager _libraryManager;
    private readonly IAuthorizationContext _auth;

    public FingerprintController(ILibraryManager libraryManager, IAuthorizationContext auth)
    {
        _libraryManager = libraryManager;
        _auth = auth;
    }

    /// <summary>GET /Cleanyfin/Fingerprint?itemId=... -> the item's fingerprint.</summary>
    [HttpGet("Fingerprint")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetFingerprint([FromQuery] Guid itemId)
    {
        var user = await UserItems.PersonAsync(_auth, HttpContext).ConfigureAwait(false);
        if (user is null)
        {
            return UserItems.Error(StatusCodes.Status403Forbidden, "NotAPerson");
        }

        var item = UserItems.Visible(_libraryManager, user, itemId);
        if (item is null)
        {
            return UserItems.Error(StatusCodes.Status404NotFound, "NotFound");
        }

        return UserItems.Json(new FingerprintResult
        {
            ItemId = itemId,
            Fingerprint = Moviehash.Fingerprint(item.Path, itemId),
        });
    }
}

/// <summary>Fingerprint lookup response.</summary>
public class FingerprintResult
{
    public Guid ItemId { get; set; }

    public string Fingerprint { get; set; } = string.Empty;
}
