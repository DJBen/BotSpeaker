using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace BotSpeaker;

/// <summary>
/// HttpClient factory for the app's cloud calls (Recall, ElevenLabs, Firestore).
/// Some networks reset IPv6 connections to a host while IPv4 works (seen with
/// us-east-1.recall.ai through CloudFront). .NET tries IPv6 first and fails every
/// request with "The SSL connection could not be established". When a request
/// fails before it is sent, on a host that has IPv6 addresses, the host is
/// switched to IPv4 for the rest of the process and the request is retried once.
/// </summary>
public static class NetworkHttp
{
    public static HttpClient Create(TimeSpan timeout) => new(new IPv4FallbackHandler(CreateSocketsHandler())) { Timeout = timeout };

    /// <summary>Hosts that now connect over IPv4 only.</summary>
    public static string[] IPv4OnlyHosts => [.. IPv4Only.Keys];

    internal static readonly ConcurrentDictionary<string, byte> IPv4Only = new(StringComparer.OrdinalIgnoreCase);

    internal static SocketsHttpHandler CreateSocketsHandler() => new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = async (context, cancellation) =>
        {
            var endpoint = context.DnsEndPoint;
            var ipv4 = IPv4Only.ContainsKey(endpoint.Host);
            // Matches the default connect behaviour unless the host fell back to IPv4.
            var socket = ipv4
                ? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
                : new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(ipv4 ? new DnsEndPoint(endpoint.Host, endpoint.Port, AddressFamily.InterNetwork) : endpoint, cancellation).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    /// <summary>True for failures that happen before any request bytes reach the server.</summary>
    internal static bool IsPreRequestFailure(Exception error) =>
        error is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError or HttpRequestError.ConnectionError };

    internal static async Task<bool> HasIPv6Async(string host, CancellationToken cancellation)
    {
        if (IPAddress.TryParse(host, out var literal)) return false;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetworkV6, cancellation).ConfigureAwait(false);
            return addresses.Length > 0;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}

internal sealed class IPv4FallbackHandler : DelegatingHandler
{
    private readonly Func<string, CancellationToken, Task<bool>> hasIPv6;

    public IPv4FallbackHandler(HttpMessageHandler inner, Func<string, CancellationToken, Task<bool>>? hasIPv6 = null) : base(inner) =>
        this.hasIPv6 = hasIPv6 ?? NetworkHttp.HasIPv6Async;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var host = request.RequestUri?.IdnHost;
        if (host is null || NetworkHttp.IPv4Only.ContainsKey(host))
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        // Keep the body so the one retry can send it again.
        byte[]? body = null;
        if (request.Content is not null) body = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (NetworkHttp.IsPreRequestFailure(error) && !cancellationToken.IsCancellationRequested)
        {
            if (!await hasIPv6(host, cancellationToken).ConfigureAwait(false)) throw;
            NetworkHttp.IPv4Only[host] = 0;
            return await base.SendAsync(Clone(request, body), cancellationToken).ConfigureAwait(false);
        }
    }

    private static HttpRequestMessage Clone(HttpRequestMessage original, byte[]? body)
    {
        var copy = new HttpRequestMessage(original.Method, original.RequestUri) { Version = original.Version, VersionPolicy = original.VersionPolicy };
        foreach (var header in original.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (var option in original.Options) ((IDictionary<string, object?>)copy.Options)[option.Key] = option.Value;
        if (body is not null && original.Content is not null)
        {
            copy.Content = new ByteArrayContent(body);
            foreach (var header in original.Content.Headers) copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return copy;
    }
}
