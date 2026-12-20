using System.Net;
using System.Text;
using System.Xml.Serialization;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace PluginTests;

/// <summary>
/// In-memory Jellyfin Web OSD injection (<see cref="WebOsdPipeline"/>) and embedded OSD assets
/// (<c>osd.js</c>, <c>osd.css</c>), tested through real loopback Kestrel including <c>UseStaticFiles</c>
/// (<c>SendFileAsync</c> fast path), ETag / 304 validation, reverse-proxy prefixes, and safety bypasses.
/// </summary>
[Trait("Category", "Plugin")]
public class WebOsdTests
{
    private const string SampleJellyfinHtml =
        "<!doctype html><html><head><title>Jellyfin</title></head><body><div id=\"reactRoot\"></div></body></html>";

    [Theory]
    [InlineData("/web/index.html", true, true)]
    [InlineData("/web/", true, true)]
    [InlineData("/jellyfin/web/index.html", true, true)]
    [InlineData("/jellyfin/web/", true, true)]
    [InlineData("/index.html", true, false)]
    [InlineData("/web/main.jellyfin.bundle.js", false, false)]
    [InlineData("/Cleanyfin/marking/capture", false, false)]
    [InlineData("/Cleanyfin/web/index.html", false, false)]
    [InlineData("/Sessions", false, false)]
    public void WebEntryPathMatchingIsStrict(string path, bool expectedMatch, bool expectedUnderWeb)
    {
        var matched = WebOsdPipeline.IsWebEntryPath(path, out var underWeb);
        Assert.Equal(expectedMatch, matched);
        if (expectedMatch)
            Assert.Equal(expectedUnderWeb, underWeb);
    }

    [Fact]
    public async Task InjectsIntoRealStaticFilesOverKestrelAndSupports304()
    {
        var tempDir = Directory.CreateTempSubdirectory("cleanyfin-webosd-");
        try
        {
            var webDir = Path.Combine(tempDir.FullName, "web");
            Directory.CreateDirectory(webDir);
            await File.WriteAllTextAsync(Path.Combine(webDir, "index.html"), SampleJellyfinHtml, Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(webDir, "app.js"), "console.log('ok');", Encoding.UTF8);

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton<IStartupFilter>(_ => new WebOsdPipeline { EnabledOverride = () => true });
            await using var app = builder.Build();
            app.UseDefaultFiles(new DefaultFilesOptions
            {
                FileProvider = new PhysicalFileProvider(tempDir.FullName),
            });
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(tempDir.FullName),
            });
            await app.StartAsync();
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

                // 1. Real StaticFiles /web/index.html (exercises Kestrel SendFileAsync via StreamResponseBodyFeature).
                using var req1 = new HttpRequestMessage(HttpMethod.Get, "/web/index.html");
                req1.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br");
                using var res1 = await http.SendAsync(req1);
                Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
                var body1 = await res1.Content.ReadAsStringAsync();
                Assert.Contains("href=\"../Cleanyfin/marking/assets/osd.css?v=", body1, StringComparison.Ordinal);
                Assert.Contains("src=\"../Cleanyfin/marking/assets/osd.js?v=", body1, StringComparison.Ordinal);
                Assert.Contains(WebOsdPipeline.MarkerAttribute, body1, StringComparison.Ordinal);
                Assert.EndsWith("</body></html>", body1, StringComparison.Ordinal);
                Assert.True(res1.Headers.ETag is not null);
                var etag = res1.Headers.ETag!.ToString();

                // 2. Conditional GET with matching ETag returns 304 Not Modified with empty body.
                using var req304 = new HttpRequestMessage(HttpMethod.Get, "/web/index.html");
                req304.Headers.TryAddWithoutValidation("If-None-Match", etag);
                using var res304 = await http.SendAsync(req304);
                Assert.Equal(HttpStatusCode.NotModified, res304.StatusCode);
                Assert.Empty(await res304.Content.ReadAsByteArrayAsync());

                // 3. Directory default /web/ also gets injected.
                using var resDir = await http.GetAsync("/web/");
                Assert.Equal(HttpStatusCode.OK, resDir.StatusCode);
                Assert.Contains(WebOsdPipeline.MarkerAttribute, await resDir.Content.ReadAsStringAsync(), StringComparison.Ordinal);

                // 4. HEAD requests pass through without injecting a body.
                using var headReq = new HttpRequestMessage(HttpMethod.Head, "/web/index.html");
                using var headRes = await http.SendAsync(headReq);
                Assert.Equal(HttpStatusCode.OK, headRes.StatusCode);
                Assert.Empty(await headRes.Content.ReadAsByteArrayAsync());

                // 5. Non-HTML assets are untouched.
                using var jsRes = await http.GetAsync("/web/app.js");
                Assert.Equal(HttpStatusCode.OK, jsRes.StatusCode);
                Assert.Equal("console.log('ok');", await jsRes.Content.ReadAsStringAsync());
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DisabledConfigOrAlreadyInjectedOrNonHtmlIsNeverModified()
    {
        var enabled = false;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IStartupFilter>(_ => new WebOsdPipeline { EnabledOverride = () => enabled });
        await using var app = builder.Build();
        app.MapGet("/web/index.html", (HttpContext ctx) =>
        {
            if (ctx.Request.Query.ContainsKey("preinjected"))
                return Microsoft.AspNetCore.Http.Results.Content(
                    "<html><body><script data-cleanyfin-osd=\"1\"></script></body></html>", "text/html");
            if (ctx.Request.Query.ContainsKey("json"))
                return Microsoft.AspNetCore.Http.Results.Content("{\"ok\":true}", "application/json");
            if (ctx.Request.Query.ContainsKey("compressed"))
            {
                ctx.Response.Headers.ContentEncoding = "gzip";
                return Microsoft.AspNetCore.Http.Results.Bytes(new byte[] { 0x1f, 0x8b, 0x08, 0x00 }, "text/html");
            }
            return Microsoft.AspNetCore.Http.Results.Content(SampleJellyfinHtml, "text/html");
        });
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            // Disabled: untouched.
            var disabledBody = await http.GetStringAsync("/web/index.html");
            Assert.Equal(SampleJellyfinHtml, disabledBody);

            // Re-enable for remaining checks.
            enabled = true;

            // Already contains marker: idempotent (only one marker).
            var pre = await http.GetStringAsync("/web/index.html?preinjected=1");
            Assert.Equal(1, pre.Split(WebOsdPipeline.MarkerAttribute).Length - 1);

            // Non-HTML content type: untouched.
            var json = await http.GetStringAsync("/web/index.html?json=1");
            Assert.Equal("{\"ok\":true}", json);

            // Pre-compressed response: raw bytes untouched, not corrupted.
            using var compRes = await http.GetAsync("/web/index.html?compressed=1");
            Assert.Equal(new byte[] { 0x1f, 0x8b, 0x08, 0x00 }, await compRes.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData("osd.js", "text/javascript; charset=utf-8", "cleanyfinOsdGroup")]
    [InlineData("osd.css", "text/css; charset=utf-8", ".cleanyfin-osd-toast")]
    public async Task EmbeddedOsdAssetsAreServedWithStrictHeaders(string asset, string contentType, string marker)
    {
        var context = Results.NewContext();
        var controller = new MarkingController(FakeAuth.ApiKey()) { ControllerContext = new ControllerContext { HttpContext = context } };
        var res = await Results.Run(controller.Asset(asset), context);
        Assert.Equal(200, res.Status);
        Assert.Equal(contentType, res.ContentType);
        Assert.Equal("nosniff", res.Headers["X-Content-Type-Options"].ToString());
        Assert.Contains(marker, res.Body, StringComparison.Ordinal);
        // Never use middle-dot separators in user-facing UI assets.
        Assert.DoesNotContain('·', res.Body);
        if (asset == "osd.js")
        {
            Assert.Contains("res.headers.get('Date')", res.Body, StringComparison.Ordinal);
            Assert.Contains("api.deviceName", res.Body, StringComparison.Ordinal);
            Assert.Contains("e.key", res.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LegacyXmlConfigurationDefaultsWebOsdMarkingToEnabled()
    {
        var xml = "<PluginConfiguration><ApiBaseUrl>http://localhost:8080</ApiBaseUrl></PluginConfiguration>";
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var reader = new StringReader(xml);
        var cfg = Assert.IsType<PluginConfiguration>(serializer.Deserialize(reader));
        Assert.True(cfg.EnableWebOsdMarking);
    }

    [Fact]
    public void ConfigPageIncludesWebOsdToggleAndClientAgnosticCopy()
    {
        using var s = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Cleanyfin.Configuration.configPage.html")!;
        var html = new StreamReader(s).ReadToEnd();
        Assert.Contains("id=\"EnableWebOsdMarking\"", html, StringComparison.Ordinal);
        Assert.Contains("config.EnableWebOsdMarking", html, StringComparison.Ordinal);
        Assert.Contains("Jellyfin TV, Wholphin, or Web", html, StringComparison.Ordinal);
    }
}
