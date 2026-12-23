using System.Net;
using System.Net.Sockets;

namespace ShahAgent.Connectors;

/// <summary>
/// An HTTP client for URLs you don't fully control. The address is checked on the lookup that is really used to connect: a
/// check done earlier proves nothing, because a host can answer the next lookup with an internal address.
/// </summary>
public static class SafeHttpClient
{
    /// <summary>Create it once and keep it. It follows redirects itself, and a redirect never leads to an internal host.</summary>
    public static HttpClient Create(OutboundUrlPolicy? policy = null) => new(CreatePipeline(policy));

    internal static OutboundHttpHandler CreatePipeline(OutboundUrlPolicy? policy)
    {
        policy ??= OutboundUrlPolicy.PublicOnly;
        var connections = CreateHandler(policy);
        connections.PooledConnectionLifetime = TimeSpan.FromMinutes(5);

        return new OutboundHttpHandler(policy.CheckAsync, OutboundUrlPolicy.PublicOnly.CheckAsync) { InnerHandler = connections };
    }

    /// <summary>
    /// Only the innermost handler, for <c>IHttpClientFactory</c>. Put an <see cref="OutboundHttpHandler"/> in front of it: this
    /// one follows no redirects and doesn't see the URL. It ignores any system proxy, which would connect for us and so skip
    /// the check, and keeps no cookies, because one handler may serve several customers.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(OutboundUrlPolicy? policy = null) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = (context, cancellationToken) => ConnectAsync(
            context.DnsEndPoint.Host,
            context.DnsEndPoint.Port,
            policy?.IsInternalHost(context.DnsEndPoint.Host) == true ? _ => false : OutboundUrlPolicy.IsBlockedAddress,
            cancellationToken),
    };

    /// <summary>For other protocols, such as mail. The host is looked up once, and only a checked address is used.</summary>
    /// <param name="isBlocked">Usually <see cref="OutboundUrlPolicy.IsBlockedAddress"/>.</param>
    /// <exception cref="HttpRequestException">The host has a blocked address, or none.</exception>
    public static async ValueTask<Stream> ConnectAsync(
        string host,
        int port,
        Func<IPAddress, bool> isBlocked,
        CancellationToken cancellationToken)
    {
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0 || addresses.Any(isBlocked))
        {
            throw new HttpRequestException("Request URL resolves to a blocked network address.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
