using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>
/// Injects Cleanyfin's external Web OSD marking script and stylesheet into Jellyfin Web's entry HTML
/// (<c>/web/index.html</c>, <c>/web/</c>, <c>/index.html</c>) in memory. Modifies no files on disk, uses no inline
/// scripts or styles, handles Kestrel's <c>SendFileAsync</c> static-file fast path, and computes a deterministic ETag.
/// </summary>
internal sealed class WebOsdPipeline : IStartupFilter
{
    internal const string MarkerAttribute = "data-cleanyfin-osd=\"1\"";
    private const int MaxHtmlBytes = 512 * 1024;
    private static readonly Lazy<string> AssetVersion = new(ComputeAssetVersion);

    internal Func<bool>? EnabledOverride { get; init; }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InvokeAsync);
        next(app);
    };

    internal bool IsEnabled() => EnabledOverride is not null
        ? EnabledOverride()
        : Plugin.Instance?.Configuration?.EnableWebOsdMarking ?? true;

    internal static bool IsWebEntryPath(string path, out bool underWebDirectory)
    {
        underWebDirectory = false;
        if (string.IsNullOrEmpty(path) || path.StartsWith("/Cleanyfin/", StringComparison.OrdinalIgnoreCase))
            return false;

        if (path.Equals("/web/index.html", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/web/", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase))
        {
            underWebDirectory = true;
            return true;
        }

        return path.Equals("/index.html", StringComparison.OrdinalIgnoreCase);
    }

    internal static string BuildInjectionMarkup(bool underWebDirectory)
    {
        var prefix = underWebDirectory ? "../Cleanyfin/marking/assets/" : "Cleanyfin/marking/assets/";
        var v = AssetVersion.Value;
        return $"<link rel=\"stylesheet\" href=\"{prefix}osd.css?v={v}\" {MarkerAttribute} />"
            + $"<script defer src=\"{prefix}osd.js?v={v}\" {MarkerAttribute}></script>";
    }

    internal async Task InvokeAsync(HttpContext ctx, RequestDelegate next)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method) || !IsEnabled())
        {
            await next(ctx).ConfigureAwait(false);
            return;
        }

        var path = ctx.Request.Path.Value ?? string.Empty;
        if (!IsWebEntryPath(path, out var underWebDirectory))
        {
            await next(ctx).ConfigureAwait(false);
            return;
        }

        // Ask downstream (StaticFiles, FileTransformation, compression) for an uncompressed 200 HTML document so we
        // can inspect and inject cleanly. Client conditional validation is re-evaluated against the final ETag below.
        var clientIfNoneMatch = ctx.Request.Headers.IfNoneMatch;
        var savedAcceptEncoding = ctx.Request.Headers.AcceptEncoding;
        var savedIfModifiedSince = ctx.Request.Headers.IfModifiedSince;
        ctx.Request.Headers.Remove(HeaderNames.AcceptEncoding);
        ctx.Request.Headers.Remove(HeaderNames.IfNoneMatch);
        ctx.Request.Headers.Remove(HeaderNames.IfModifiedSince);

        var originalBody = ctx.Response.Body;
        var originalBodyFeature = ctx.Features.Get<IHttpResponseBodyFeature>();
        using var buffer = new MemoryStream();
        // Replace IHttpResponseBodyFeature so StaticFileMiddleware's SendFileAsync writes into our buffer instead of
        // bypassing Response.Body straight to the socket.
        ctx.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(buffer));

        try
        {
            await next(ctx).ConfigureAwait(false);
        }
        finally
        {
            if (originalBodyFeature is not null)
                ctx.Features.Set(originalBodyFeature);
            else
                ctx.Response.Body = originalBody;

            if (savedAcceptEncoding.Count > 0)
                ctx.Request.Headers.AcceptEncoding = savedAcceptEncoding;
            if (clientIfNoneMatch.Count > 0)
                ctx.Request.Headers.IfNoneMatch = clientIfNoneMatch;
            if (savedIfModifiedSince.Count > 0)
                ctx.Request.Headers.IfModifiedSince = savedIfModifiedSince;
        }

        var rawBytes = buffer.ToArray();
        if (!CanInject(ctx, rawBytes))
        {
            await WriteRawAsync(ctx, originalBody, rawBytes).ConfigureAwait(false);
            return;
        }

        var html = Encoding.UTF8.GetString(rawBytes);
        if (html.Contains(MarkerAttribute, StringComparison.OrdinalIgnoreCase))
        {
            await WriteRawAsync(ctx, originalBody, rawBytes).ConfigureAwait(false);
            return;
        }

        var closeBodyIndex = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (closeBodyIndex < 0)
        {
            await WriteRawAsync(ctx, originalBody, rawBytes).ConfigureAwait(false);
            return;
        }

        var updatedHtml = html.Insert(closeBodyIndex, BuildInjectionMarkup(underWebDirectory));
        var outBytes = Encoding.UTF8.GetBytes(updatedHtml);
        var etag = ComputeEtag(outBytes);

        ctx.Response.Headers.ETag = etag;
        if (EtagMatches(clientIfNoneMatch.ToString(), etag))
        {
            ctx.Response.StatusCode = StatusCodes.Status304NotModified;
            ctx.Response.Headers.Remove(HeaderNames.ContentLength);
            ctx.Response.Headers.Remove(HeaderNames.ContentType);
            return;
        }

        ctx.Response.Headers.ContentLength = outBytes.Length;
        await originalBody.WriteAsync(outBytes, ctx.RequestAborted).ConfigureAwait(false);
    }

    private static bool CanInject(HttpContext ctx, byte[] rawBytes)
    {
        if (ctx.Response.StatusCode != StatusCodes.Status200OK)
            return false;
        if (rawBytes.Length == 0 || rawBytes.Length > MaxHtmlBytes)
            return false;
        if (!string.IsNullOrEmpty(ctx.Response.Headers.ContentEncoding.ToString()))
            return false;
        var contentType = ctx.Response.ContentType;
        return !string.IsNullOrEmpty(contentType)
            && contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WriteRawAsync(HttpContext ctx, Stream originalBody, byte[] rawBytes)
    {
        if (rawBytes.Length == 0)
            return;
        ctx.Response.Headers.ContentLength = rawBytes.Length;
        await originalBody.WriteAsync(rawBytes, ctx.RequestAborted).ConfigureAwait(false);
    }

    private static string ComputeEtag(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return "\"cf-" + Convert.ToHexString(hash).ToLowerInvariant()[..16] + "\"";
    }

    private static bool EtagMatches(string ifNoneMatch, string currentEtag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatch))
            return false;
        var normalizedCurrent = StripWeakPrefix(currentEtag);
        foreach (var part in ifNoneMatch.Split(','))
        {
            var token = part.Trim();
            if (token == "*" || string.Equals(StripWeakPrefix(token), normalizedCurrent, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string StripWeakPrefix(string tag) =>
        tag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? tag[2..].Trim() : tag;

    private static string ComputeAssetVersion()
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var asm = typeof(WebOsdPipeline).Assembly;
        foreach (var name in new[] { "Cleanyfin.Marking.Web.osd.js", "Cleanyfin.Marking.Web.osd.css" })
        {
            using var s = asm.GetManifestResourceStream(name);
            if (s is null)
                continue;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            sha.AppendData(ms.ToArray());
        }
        var digest = sha.GetHashAndReset();
        return Convert.ToHexString(digest).ToLowerInvariant()[..12];
    }
}
