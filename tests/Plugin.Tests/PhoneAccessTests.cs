using System.Text.Json;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace PluginTests;

/// <summary>Short addresses, the home-screen app files and the sidebar entry: everything a person needs without remembering a path.</summary>
[Trait("Category", "Plugin")]
public class PhoneAccessTests
{
    private static MarkingController Controller(string pathBase = "")
    {
        var context = Results.NewContext();
        context.Request.PathBase = new PathString(pathBase);
        return new MarkingController(FakeAuth.ApiKey()) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    [Theory]
    [InlineData("", "/Cleanyfin/marking/capture", "/Cleanyfin/marking/review", "/Cleanyfin/marking/tools", "/Cleanyfin/marking/profiles")]
    [InlineData("/jellyfin", "/jellyfin/Cleanyfin/marking/capture", "/jellyfin/Cleanyfin/marking/review", "/jellyfin/Cleanyfin/marking/tools", "/jellyfin/Cleanyfin/marking/profiles")]
    public async Task ShortAddressesRedirectAndKeepTheProxyBase(string pathBase, string capture, string review, string tools, string profiles)
    {
        var c = Controller(pathBase);
        var toCapture = await Results.Run(c.ShortCapture(), c.HttpContext);
        Assert.Equal(302, toCapture.Status);
        Assert.Equal(capture, toCapture.Headers.Location.ToString());

        c = Controller(pathBase);
        var toReview = await Results.Run(c.ShortReview(), c.HttpContext);
        Assert.Equal(302, toReview.Status);
        Assert.Equal(review, toReview.Headers.Location.ToString());

        c = Controller(pathBase);
        var toTools = await Results.Run(c.ShortTools(), c.HttpContext);
        Assert.Equal(302, toTools.Status);
        Assert.Equal(tools, toTools.Headers.Location.ToString());

        c = Controller(pathBase);
        var toProfiles = await Results.Run(c.ShortProfiles(), c.HttpContext);
        Assert.Equal(302, toProfiles.Status);
        Assert.Equal(profiles, toProfiles.Headers.Location.ToString());
    }

    /// <summary>Real ASP.NET Core routing (loopback Kestrel), the way Jellyfin mounts plugin controllers, with an optional base path.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("/jellyfin")]
    public async Task ShortAddressesRouteThroughRealMvc(string pathBase)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<MediaBrowser.Controller.Net.IAuthorizationContext>(FakeAuth.ApiKey());
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(MarkingController).Assembly);
        await using var app = builder.Build();
        if (pathBase.Length > 0)
            app.UsePathBase(pathBase);
        app.UseRouting();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            var address = app.Urls.Single();
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(address) };
            foreach (var (path, target) in new[]
            {
                ("/cleanyfin", "/Cleanyfin/marking/capture"),
                ("/cleanyfin/review", "/Cleanyfin/marking/review"),
                ("/cleanyfin/tools", "/Cleanyfin/marking/tools"),
                ("/cleanyfin/profiles", "/Cleanyfin/marking/profiles"),
                ("/Cleanyfin", "/Cleanyfin/marking/capture"),
            })
            {
                using var r = await http.GetAsync(pathBase + path);
                Assert.Equal(System.Net.HttpStatusCode.Redirect, r.StatusCode);
                Assert.Equal(pathBase + target, r.Headers.Location!.OriginalString);
            }

            using var manifest = await http.GetAsync(pathBase + "/Cleanyfin/marking/manifest.webmanifest");
            Assert.Equal(System.Net.HttpStatusCode.OK, manifest.StatusCode);
            Assert.Equal("application/manifest+json", manifest.Content.Headers.ContentType!.MediaType);
            foreach (var (icon, type) in new[] { ("icon.svg", "image/svg+xml"), ("icon-192.png", "image/png"), ("icon-512.png", "image/png") })
            {
                using var r = await http.GetAsync(pathBase + "/Cleanyfin/marking/assets/" + icon);
                Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode);
                Assert.Equal(type, r.Content.Headers.ContentType!.MediaType);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData(nameof(MarkingController.ShortCapture), "~/cleanyfin")]
    [InlineData(nameof(MarkingController.ShortReview), "~/cleanyfin/review")]
    [InlineData(nameof(MarkingController.ShortTools), "~/cleanyfin/tools")]
    [InlineData(nameof(MarkingController.ShortProfiles), "~/cleanyfin/profiles")]
    [InlineData(nameof(MarkingController.Manifest), "manifest.webmanifest")]
    public void ShortAddressesAreRootedAndNeedNoLogin(string action, string template)
    {
        var method = typeof(MarkingController).GetMethod(action)!;
        Assert.Equal(template, Assert.Single(method.GetCustomAttributes(typeof(HttpGetAttribute), false).Cast<HttpGetAttribute>()).Template);
        Assert.NotEmpty(method.GetCustomAttributes(typeof(AllowAnonymousAttribute), false));
    }

    [Fact]
    public void ManifestIsAValidHomeScreenApp()
    {
        var file = Assert.IsType<FileContentResult>(Controller().Manifest());
        Assert.Equal("application/manifest+json; charset=utf-8", file.ContentType);
        var root = JsonDocument.Parse(file.FileContents).RootElement;
        Assert.Equal("Cleanyfin", root.GetProperty("name").GetString());
        Assert.Equal("Cleanyfin", root.GetProperty("short_name").GetString());
        Assert.Equal("capture", root.GetProperty("start_url").GetString());
        Assert.Equal("./", root.GetProperty("scope").GetString());
        Assert.Equal("standalone", root.GetProperty("display").GetString());
        Assert.Equal("#100f0d", root.GetProperty("background_color").GetString());
        Assert.Equal("#100f0d", root.GetProperty("theme_color").GetString());
        var icons = root.GetProperty("icons").EnumerateArray().Select(i => i.GetProperty("src").GetString()!).ToArray();
        Assert.Equal(["assets/icon-192.png", "assets/icon-512.png", "assets/icon.svg"], icons);
        // Every icon the manifest names is actually served.
        foreach (var icon in icons)
            Assert.IsType<FileContentResult>(Controller().Asset(icon["assets/".Length..]));
    }

    [Theory]
    [InlineData("icon-192.png", 192)]
    [InlineData("icon-512.png", 512)]
    public void PngIconsAreRealPngsOfTheRightSize(string name, int size)
    {
        var file = Assert.IsType<FileContentResult>(Controller().Asset(name));
        Assert.Equal("image/png", file.ContentType);
        var b = file.FileContents;
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, b[..8]);
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(b, 12, 4));
        Assert.Equal(size, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(16)));
        Assert.Equal(size, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(20)));
        Assert.Equal("IEND", System.Text.Encoding.ASCII.GetString(b, b.Length - 8, 4));
    }

    [Fact]
    public async Task SvgIconIsServedAsSvg()
    {
        var c = Controller();
        var r = await Results.Run(c.Asset("icon.svg"), c.HttpContext);
        Assert.Equal(200, r.Status);
        Assert.Equal("image/svg+xml", r.ContentType);
        Assert.Equal("nosniff", r.Headers["X-Content-Type-Options"].ToString());
        Assert.StartsWith("<svg", r.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PagesAndModulesIncludeContentHashCacheBusters()
    {
        var c1 = Controller();
        var cap = await Results.Run(c1.CapturePage(), c1.HttpContext);
        Assert.Equal(200, cap.Status);
        Assert.Equal("no-store", cap.Headers.CacheControl.ToString());
        Assert.Matches(@"href=""assets/marking\.css\?v=[0-9a-f]{12}""", cap.Body);
        Assert.Matches(@"src=""assets/capture\.js\?v=[0-9a-f]{12}""", cap.Body);

        var c2 = Controller();
        var rev = await Results.Run(c2.ReviewPage(), c2.HttpContext);
        Assert.Equal(200, rev.Status);
        Assert.Equal("no-store", rev.Headers.CacheControl.ToString());
        Assert.Matches(@"href=""assets/marking\.css\?v=[0-9a-f]{12}""", rev.Body);
        Assert.Matches(@"href=""assets/scenes\.css\?v=[0-9a-f]{12}""", rev.Body);
        Assert.Matches(@"src=""assets/scenes\.js\?v=[0-9a-f]{12}""", rev.Body);

        var c3 = Controller();
        var revJs = await Results.Run(c3.Asset("scenes.js"), c3.HttpContext);
        Assert.Equal(200, revJs.Status);
        Assert.Matches(@"from '\./common\.js\?v=[0-9a-f]{12}';", revJs.Body);
        Assert.Matches(@"from '\./scenes-core\.js\?v=[0-9a-f]{12}';", revJs.Body);

        var t1 = Controller();
        var tools = await Results.Run(t1.ToolsPage(), t1.HttpContext);
        Assert.Equal(200, tools.Status);
        Assert.Equal("no-store", tools.Headers.CacheControl.ToString());
        Assert.Matches(@"href=""assets/marking\.css\?v=[0-9a-f]{12}""", tools.Body);
        Assert.Matches(@"src=""assets/tools\.js\?v=[0-9a-f]{12}""", tools.Body);

        var t2 = Controller();
        var toolsJs = await Results.Run(t2.Asset("tools.js"), t2.HttpContext);
        Assert.Equal(200, toolsJs.Status);
        Assert.Matches(@"from '\./common\.js\?v=[0-9a-f]{12}';", toolsJs.Body);
        Assert.Matches(@"from '\./tools-core\.js\?v=[0-9a-f]{12}';", toolsJs.Body);

        var c4 = Controller();
        var capJs = await Results.Run(c4.Asset("capture.js"), c4.HttpContext);
        Assert.Equal(200, capJs.Status);
        Assert.Matches(@"from '\./common\.js\?v=[0-9a-f]{12}';", capJs.Body);
        Assert.Matches(@"from '\./capture-core\.js\?v=[0-9a-f]{12}';", capJs.Body);

        var c5 = Controller();
        var prof = await Results.Run(c5.ProfilesPage(), c5.HttpContext);
        Assert.Equal(200, prof.Status);
        Assert.Equal("no-store", prof.Headers.CacheControl.ToString());
        Assert.Matches(@"href=""assets/marking\.css\?v=[0-9a-f]{12}""", prof.Body);
        Assert.Matches(@"src=""assets/profiles\.js\?v=[0-9a-f]{12}""", prof.Body);

        var c6 = Controller();
        var profJs = await Results.Run(c6.Asset("profiles.js"), c6.HttpContext);
        Assert.Equal(200, profJs.Status);
        Assert.Matches(@"from '\./common\.js\?v=[0-9a-f]{12}';", profJs.Body);
        Assert.Matches(@"from '\./profiles-core\.js\?v=[0-9a-f]{12}';", profJs.Body);
    }

    [Theory]
    [InlineData("manifest.webmanifest")]
    [InlineData("../configPage.html")]
    [InlineData("icon.png")]
    public void UnlistedAssetsAreNotServed(string name) => Assert.IsType<NotFoundResult>(Controller().Asset(name));

    [Theory]
    [InlineData("capture.html")]
    [InlineData("scenes.html")]
    [InlineData("tools.html")]
    [InlineData("profiles.html")]
    public void EveryPageLinkTheManifestAndIcons(string page)
    {
        using var s = typeof(MarkingController).Assembly.GetManifestResourceStream("Cleanyfin.Marking.Web." + page)!;
        var html = new StreamReader(s).ReadToEnd();
        Assert.Contains("<link rel=\"manifest\" href=\"manifest.webmanifest\" />", html, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"icon\" href=\"assets/icon.svg\" type=\"image/svg+xml\" />", html, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"apple-touch-icon\" href=\"assets/icon-192.png\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"apple-mobile-web-app-capable\" content=\"yes\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"mobile-web-app-capable\" content=\"yes\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"apple-mobile-web-app-title\" content=\"Cleanyfin\" />", html, StringComparison.Ordinal);
        // The browser chrome matches the manifest and the page background.
        Assert.Contains("<meta name=\"theme-color\" content=\"#100f0d\" />", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("capture.html", "capture")]
    [InlineData("scenes.html", "review")]
    [InlineData("tools.html", "tools")]
    [InlineData("profiles.html", "profiles")]
    public void EveryPageSharesOneNavAndWorksUnderTheStrictPolicy(string page, string current)
    {
        using var s = typeof(MarkingController).Assembly.GetManifestResourceStream("Cleanyfin.Marking.Web." + page)!;
        var html = new StreamReader(s).ReadToEnd();
        var links = System.Text.RegularExpressions.Regex.Matches(html, @"<a href=""(capture|review|profiles|tools)""( aria-current=""page"")?>(\w+)</a>");
        Assert.Equal(["capture", "review", "profiles", "tools"], links.Select(m => m.Groups[1].Value));
        Assert.Equal(["Mark", "Review", "Profiles", "Tools"], links.Select(m => m.Groups[3].Value));
        Assert.Equal(current, Assert.Single(links, m => m.Groups[2].Success).Groups[1].Value);
        // The pages' policy blocks inline styles and scripts, and nothing hides behind a fold-out triangle.
        Assert.DoesNotContain(" style=", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<style", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"<script(?![^>]*\bsrc=)", html);
        Assert.DoesNotContain("<details", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsPageIsInTheDashboardSidebar()
    {
        // Uninitialized on purpose: the constructor would set the shared Plugin.Instance other tests read.
        var plugin = (Plugin)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        var page = Assert.Single(plugin.GetPages());
        Assert.True(page.EnableInMainMenu);
        Assert.Equal("server", page.MenuSection);
        Assert.Equal("content_cut", page.MenuIcon);
        Assert.Equal("Cleanyfin", page.Name);

        // Regression: Jellyfin 12.4 aborts viewshow when data-controller points at an unregistered JS file.
        using var s = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath)!;
        var html = new StreamReader(s).ReadToEnd();
        Assert.DoesNotContain("data-controller=", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cleanyfinShowPhoneLink();", html, StringComparison.Ordinal);
        Assert.Contains("SubscribedCurators", html, StringComparison.Ordinal);
    }
}
