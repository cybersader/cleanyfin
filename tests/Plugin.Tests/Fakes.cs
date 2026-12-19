using System.Net;
using System.Reflection;
using System.Text;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace PluginTests;

/// <summary>One outgoing request as it would reach the wire: method, URI, exact body bytes and every header.</summary>
internal sealed record SentRequest(HttpMethod Method, Uri Uri, byte[] Bytes, string? ContentType, Dictionary<string, string> Headers)
{
    public string Body => Encoding.UTF8.GetString(Bytes);

    public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : throw new KeyNotFoundException(name);

    public static async Task<SentRequest> Capture(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        return new(request.Method, request.RequestUri!, bytes, request.Content?.Headers.ContentType?.ToString(), headers);
    }
}

/// <summary>Records every outgoing request and answers from a script; nothing leaves the process.</summary>
internal sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<SentRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(await SentRequest.Capture(request, cancellationToken));
        return respond(request);
    }

    public static HttpResponseMessage Reply(HttpStatusCode status, string body, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
}

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary>A video whose visibility to a user is decided by the test (library and parental limits).</summary>
internal sealed class TestVideo : Video
{
    public HashSet<Guid> VisibleTo { get; } = [];

    public override bool IsVisibleStandalone(User user) => VisibleTo.Contains(user.Id);
}

/// <summary>
/// An <see cref="ILibraryManager"/> holding a few videos. The plain lookup returns any of them; the user-scoped
/// lookup returns them unless <see cref="HiddenFrom"/> says the server itself would refuse, so tests cover both the
/// server-side and the <c>IsVisibleStandalone</c> refusal. Every other member throws.
/// </summary>
internal class FakeLibrary : DispatchProxy
{
    public Dictionary<Guid, BaseItem> Items { get; } = [];

    public HashSet<(Guid Item, Guid User)> HiddenFrom { get; } = [];

    public static (ILibraryManager Library, FakeLibrary State) Create()
    {
        var proxy = Create<ILibraryManager, FakeLibrary>();
        return (proxy, (FakeLibrary)(object)proxy);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "GetItemById" && args is { Length: >= 1 } && args[0] is Guid id)
        {
            Items.TryGetValue(id, out var item);
            if (args.Length == 2 && args[1] is User user && HiddenFrom.Contains((id, user.Id)))
            {
                item = null;
            }

            var want = targetMethod.ReturnType;
            return item is not null && want.IsInstanceOfType(item) ? item : null;
        }

        if (targetMethod?.Name == "GetLibraryOptions")
        {
            return new MediaBrowser.Model.Configuration.LibraryOptions();
        }

        throw new NotSupportedException(targetMethod?.Name);
    }
}

/// <summary>An <see cref="MediaBrowser.Controller.MediaSegments.IMediaSegmentManager"/> that records each provider refresh.</summary>
internal class FakeSegmentManager : DispatchProxy
{
    public List<(BaseItem Item, bool ForceOverwrite)> Refreshes { get; } = [];

    public Exception? Fail { get; set; }

    public static (MediaBrowser.Controller.MediaSegments.IMediaSegmentManager Manager, FakeSegmentManager State) Create()
    {
        var proxy = Create<MediaBrowser.Controller.MediaSegments.IMediaSegmentManager, FakeSegmentManager>();
        return (proxy, (FakeSegmentManager)(object)proxy);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "RunSegmentPluginProviders" && args is { Length: 4 })
        {
            Refreshes.Add(((BaseItem)args[0]!, (bool)args[2]!));
            return Fail is null ? Task.CompletedTask : Task.FromException(Fail);
        }

        throw new NotSupportedException(targetMethod?.Name);
    }
}

internal sealed class FakeAuth(AuthorizationInfo info) : IAuthorizationContext
{
    public Task<AuthorizationInfo> GetAuthorizationInfo(HttpContext requestContext) => Task.FromResult(info);

    public Task<AuthorizationInfo> GetAuthorizationInfo(HttpRequest requestContext) => Task.FromResult(info);

    public static FakeAuth Person(User user) => new(new AuthorizationInfo { User = user, IsAuthenticated = true });

    public static FakeAuth ApiKey() => new(new AuthorizationInfo { IsAuthenticated = true, IsApiKey = true });
}

internal static class Results
{
    private static readonly IServiceProvider Services =
        new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();

    public static HttpContext NewContext() => new DefaultHttpContext { RequestServices = Services };

    /// <summary>Executes a result the way MVC would and returns what reaches the wire.</summary>
    public static async Task<(int Status, string? ContentType, string Body, IHeaderDictionary Headers)> Run(IActionResult result, HttpContext context)
    {
        context.Response.Body = new MemoryStream();
        await result.ExecuteResultAsync(new ActionContext(context, new RouteData(), new ActionDescriptor()));
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, context.Response.ContentType, body, context.Response.Headers);
    }

    public static User NewUser(string name) => new(name, "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
}
