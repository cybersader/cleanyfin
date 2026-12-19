using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Cleanyfin;

/// <summary>
/// The per-user trust boundary shared by the fingerprint and segment routes: who is asking, which items that
/// person may see, and the fixed JSON shape every refusal takes.
/// </summary>
internal static class UserItems
{
    /// <summary>The authenticated Jellyfin user, or null for anonymous callers and API keys (no person to scope to).</summary>
    internal static async Task<User?> PersonAsync(IAuthorizationContext auth, HttpContext context)
    {
        var a = await auth.GetAuthorizationInfo(context).ConfigureAwait(false);
        return a.IsAuthenticated && !a.IsApiKey && a.UserId != Guid.Empty ? a.User : null;
    }

    /// <summary>
    /// The video this user may see, or null. Same rule as household marking: the user-scoped lookup plus
    /// <see cref="BaseItem.IsVisibleStandalone"/>, so library and parental limits apply. Shelf pointers are excluded.
    /// </summary>
    internal static Video? Visible(ILibraryManager library, User user, Guid itemId)
    {
        if (itemId == Guid.Empty)
        {
            return null;
        }

        var item = library.GetItemById<Video>(itemId, user);
        return item is not null && item.IsVisibleStandalone(user) && Plugin.Instance?.IsShelfPath(item.Path) != true ? item : null;
    }

    /// <summary>
    /// The submitter forwarded to the hub: the admin-configured id, else a stable per-user pseudonym. Never a
    /// value from the request, so a caller cannot speak as another household or user.
    /// </summary>
    internal static string Submitter(PluginConfiguration? config, Guid userId)
    {
        var configured = config?.SubmitterId?.Trim();
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes("cleanyfin-submitter-v1:" + userId.ToString("N")));
        return "jfu-" + Convert.ToHexString(digest, 0, 12).ToLowerInvariant();
    }

    /// <summary>The one content type these routes answer with, whatever the hub sent.</summary>
    internal const string JsonContentType = "application/json; charset=utf-8";

    /// <summary>Property names as declared, independent of the host's MVC JSON settings.</summary>
    internal static readonly JsonSerializerOptions DeclaredNames = new();

    /// <summary>A JSON response with a fixed content type and declared property names.</summary>
    internal static JsonResult Json(object value, int status = StatusCodes.Status200OK) => new(value, DeclaredNames)
    {
        StatusCode = status,
        ContentType = JsonContentType,
    };

    /// <summary>A refusal with a fixed code and nothing else: no exception text, no upstream detail.</summary>
    internal static JsonResult Error(int status, string code) => Json(new ErrorBody(code), status);

    /// <summary>Body of every refusal.</summary>
    internal sealed record ErrorBody([property: JsonPropertyName("error")] string Error);
}
