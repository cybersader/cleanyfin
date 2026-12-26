using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cleanyfin.Marking;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

internal interface IEdgeFinderDnsResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

internal sealed class SystemEdgeFinderDnsResolver : IEdgeFinderDnsResolver
{
    public static SystemEdgeFinderDnsResolver Shared { get; } = new();

    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return [literal];
        return await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class EdgeFinderModelFailure(string refusal, int statusCode) : Exception(refusal)
{
    internal string Refusal { get; } = refusal;
    internal int StatusCode { get; } = statusCode;
}

/// <summary>
/// Network classification, DNS-pinned HTTP client construction, and strict OpenAI-compatible vision calls for the
/// edge finder. Never follows redirects, never uses environment proxies, never sends an API key over plain HTTP to
/// an outside address, and never echoes upstream error text.
/// </summary>
internal static class EdgeFinderNetwork
{
    internal const int MaxResponseBytes = 64 * 1024;
    internal static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(60); // a home server may load the model first

    /// <summary>
    /// Returns true only when <paramref name="address"/> is in an at-home range:
    /// loopback (127.0.0.0/8, ::1), RFC 1918 (10/8, 172.16/12, 192.168/16), link-local (169.254/16, fe80::/10),
    /// IPv6 ULA (fc00::/7), or CGNAT / Tailscale shared range (100.64.0.0/10), including IPv4-mapped IPv6 forms.
    /// </summary>
    internal static bool IsAtHomeAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out int written) || written != 4)
                return false;

            // 127.0.0.0/8 loopback
            if (b[0] == 127)
                return true;
            // 10.0.0.0/8 RFC 1918
            if (b[0] == 10)
                return true;
            // 172.16.0.0/12 RFC 1918
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                return true;
            // 192.168.0.0/16 RFC 1918
            if (b[0] == 192 && b[1] == 168)
                return true;
            // 169.254.0.0/16 link-local
            if (b[0] == 169 && b[1] == 254)
                return true;
            // 100.64.0.0/10 shared address space (Tailscale / CGNAT)
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                return true;

            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(address))
                return true;

            Span<byte> b = stackalloc byte[16];
            if (!address.TryWriteBytes(b, out int written) || written != 16)
                return false;

            // fe80::/10 link-local
            if (b[0] == 0xfe && (b[1] & 0xc0) == 0x80)
                return true;
            // fc00::/7 Unique Local Address (fc00::/8 and fd00::/8)
            if ((b[0] & 0xfe) == 0xfc)
                return true;

            return false;
        }

        return false;
    }

    /// <summary>True only when at least one address resolved and EVERY resolved address is at home.</summary>
    internal static bool AllAtHome(IReadOnlyList<IPAddress> addresses) =>
        addresses.Count > 0 && addresses.All(IsAtHomeAddress);

    /// <summary>
    /// Creates an <see cref="HttpClient"/> pinned to the exact <paramref name="checkedAddresses"/> resolved before the
    /// policy check, with redirects and environment proxies disabled so a DNS change between check and connect cannot
    /// bypass the at-home/outside rule.
    /// </summary>
    internal static HttpClient CreatePinnedClient(
        IReadOnlyList<IPAddress> checkedAddresses,
        TimeSpan requestTimeout,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? connectOverride = null)
    {
        var pinned = checkedAddresses.ToArray();
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = DefaultConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                Exception? lastError = null;
                foreach (var ip in pinned)
                {
                    var endpoint = new IPEndPoint(ip, context.DnsEndPoint.Port);
                    if (connectOverride is not null)
                    {
                        try
                        {
                            return await connectOverride(endpoint, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            lastError = ex;
                            continue;
                        }
                    }

                    var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true,
                    };
                    try
                    {
                        await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        if (ex is OperationCanceledException)
                            throw;
                        lastError = ex;
                    }
                }

                throw lastError ?? new SocketException((int)SocketError.HostNotFound);
            },
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = requestTimeout,
        };
    }

    /// <summary>Neutral yes/no question for each supported picture category.</summary>
    internal static string PromptForCategory(string category) => category switch
    {
        // One question for both: the remote has a single "Sex / Nudity" button, and one scene often has both.
        // It is broad on purpose: asked only about "nudity or sexual activity", a real model missed two of three marked scenes.
        "nudity" or "sex_scene" => "Does this film still show nudity, partial nudity, very revealing clothing, or sexual or suggestive behavior? Answer with a single word: yes or no.",
        "violence" => "Does this film still show physical violence, fighting, or weapon harm? Answer with a single word: yes or no.",
        "gore" => "Does this film still show gore, severe wounds, or graphic blood? Answer with a single word: yes or no.",
        "disturbing" => "Does this film still show disturbing, frightening, or horrific imagery? Answer with a single word: yes or no.",
        "substance_use" => "Does this film still show alcohol, tobacco, or drug use? Answer with a single word: yes or no.",
        _ => throw new ArgumentOutOfRangeException(nameof(category)),
    };

    /// <summary>
    /// Strict yes/no parser: accepts only a single word "yes" or "no" (case-insensitive, optional single trailing
    /// period or exclamation mark). Refusals, hedges, multi-word replies, or garbage become <see cref="ShotVerdict.Unknown"/>.
    /// </summary>
    internal static ShotVerdict ParseYesNoVerdict(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ShotVerdict.Unknown;

        var trimmed = raw.Trim();
        if (trimmed.Length > 1 && (trimmed[^1] == '.' || trimmed[^1] == '!'))
            trimmed = trimmed[..^1].TrimEnd();

        if (string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase))
            return ShotVerdict.Match;
        if (string.Equals(trimmed, "no", StringComparison.OrdinalIgnoreCase))
            return ShotVerdict.No;
        return ShotVerdict.Unknown;
    }

    /// <summary>
    /// Sends one JPEG still to POST {base}/chat/completions and returns the strict parsed verdict.
    /// Never echoes upstream error text or keys in thrown <see cref="EdgeFinderModelFailure"/>.
    /// </summary>
    internal static async Task<ShotVerdict> ClassifyStillAsync(
        HttpClient client,
        Uri baseUri,
        bool isAtHome,
        string model,
        string? apiKey,
        string category,
        byte[] jpegBytes,
        CancellationToken cancellationToken)
    {
        if (!isAtHome && !string.IsNullOrEmpty(apiKey) && string.Equals(baseUri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
            throw new EdgeFinderModelFailure("InsecureOutsideKey", 422);

        var endpoint = baseUri.AbsoluteUri.TrimEnd('/') + "/chat/completions";
        var payload = BuildChatRequestPayload(model, PromptForCategory(category), jpegBytes);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(payload),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            throw new EdgeFinderModelFailure("ModelTimeout", 504);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            throw new EdgeFinderModelFailure("ModelUnavailable", 502);
        }

        using (response)
        {
            int status = (int)response.StatusCode;
            if (status is >= 300 and <= 399)
                throw new EdgeFinderModelFailure("ModelRedirectRefused", 502);
            if (!response.IsSuccessStatusCode)
                throw new EdgeFinderModelFailure("ModelUnavailable", 502);

            if (response.Content.Headers.ContentLength is { } len && len > MaxResponseBytes)
                throw new EdgeFinderModelFailure("ModelResponseTooLarge", 502);

            byte[] body;
            try
            {
                body = await ReadBoundedAsync(response.Content, MaxResponseBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (EdgeFinderModelFailure)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException)
            {
                throw new EdgeFinderModelFailure("ModelTimeout", 504);
            }
            catch (Exception)
            {
                throw new EdgeFinderModelFailure("ModelUnavailable", 502);
            }

            return ParseChatResponse(body);
        }
    }

    internal static byte[] BuildChatRequestPayload(string model, string question, byte[] jpegBytes)
    {
        var dataUri = "data:image/jpeg;base64," + Convert.ToBase64String(jpegBytes);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteString("model", model);
            w.WriteNumber("temperature", 0);
            // Many vision models reason before they answer. A small limit cuts them off and leaves the answer empty.
            w.WriteNumber("max_tokens", 1024);
            w.WriteStartArray("messages");
            w.WriteStartObject();
            w.WriteString("role", "user");
            w.WriteStartArray("content");

            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", question);
            w.WriteEndObject();

            w.WriteStartObject();
            w.WriteString("type", "image_url");
            w.WriteStartObject("image_url");
            w.WriteString("url", dataUri);
            w.WriteEndObject();
            w.WriteEndObject();

            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    internal static ShotVerdict ParseChatResponse(byte[] utf8)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
                return ShotVerdict.Unknown;

            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object ||
                !first.TryGetProperty("message", out var msg) ||
                msg.ValueKind != JsonValueKind.Object)
                return ShotVerdict.Unknown;

            if (msg.TryGetProperty("refusal", out var refusal) &&
                refusal.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(refusal.GetString()))
                return ShotVerdict.Unknown;

            if (!msg.TryGetProperty("content", out var content))
                return ShotVerdict.Unknown;

            if (content.ValueKind == JsonValueKind.String)
                return ParseYesNoVerdict(content.GetString());

            if (content.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("text", out var t) &&
                        t.ValueKind == JsonValueKind.String)
                    {
                        if (sb.Length > 0)
                            sb.Append(' ');
                        sb.Append(t.GetString());
                    }
                }
                return ParseYesNoVerdict(sb.ToString());
            }

            return ShotVerdict.Unknown;
        }
        catch (JsonException)
        {
            return ShotVerdict.Unknown;
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new EdgeFinderModelFailure("ModelResponseTooLarge", 502);
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }
}
