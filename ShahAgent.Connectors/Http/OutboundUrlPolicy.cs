using System.Net;
using System.Net.Sockets;

namespace ShahAgent.Connectors;

/// <summary>
/// Where the server may connect to: https on public addresses. Without this, someone who controls a URL could reach cloud
/// metadata or internal services through your server.
/// </summary>
/// <param name="internalHosts">
/// Exact names of your own systems that may also be reached on a private address or with http, for example
/// <c>erp.company.local</c>. Set them in code or configuration, never from user input.
/// </param>
public sealed class OutboundUrlPolicy(params IReadOnlyCollection<string> internalHosts)
{
    private const string Field = "baseUrl";

    private readonly HashSet<string> _internalHosts = internalHosts.Select(NormalizeHost).ToHashSet(StringComparer.Ordinal);

    public static OutboundUrlPolicy PublicOnly { get; } = new();

    /// <summary>Checks what can be seen in the URL, without a lookup of its host.</summary>
    /// <exception cref="ConnectorException">The URL is not allowed.</exception>
    public void CheckUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri)
        {
            throw new ConnectorException(Field, "Request URL must be absolute.");
        }

        var isInternal = IsInternalHost(url.Host);
        if (url.Scheme != Uri.UriSchemeHttps && !(isInternal && url.Scheme == Uri.UriSchemeHttp))
        {
            throw new ConnectorException(Field, "Only https URLs are allowed.");
        }

        if (string.IsNullOrWhiteSpace(url.Host))
        {
            throw new ConnectorException(Field, "Request URL host is required.");
        }

        if (isInternal)
        {
            return;
        }

        if (IsBlockedHost(url.Host))
        {
            throw new ConnectorException(Field, "Request URL host is not allowed.");
        }

        if (IPAddress.TryParse(url.Host, out var address) && IsBlockedAddress(address))
        {
            throw BlockedAddress();
        }
    }

    /// <summary>Also looks the host up. <see cref="SafeHttpClient"/> checks the address again when it connects.</summary>
    /// <exception cref="ConnectorException">The URL is not allowed, or its host can't be found.</exception>
    public async Task CheckAsync(Uri url, CancellationToken cancellationToken = default)
    {
        CheckUrl(url);
        if (IsInternalHost(url.Host) || IPAddress.TryParse(url.Host, out _))
        {
            return;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(url.Host, cancellationToken);
        }
        catch (SocketException ex)
        {
            throw new ConnectorException(Field, $"Request URL host could not be resolved: {ex.Message}");
        }

        if (addresses.Length == 0)
        {
            throw new ConnectorException(Field, "Request URL host could not be resolved.");
        }

        if (addresses.Any(IsBlockedAddress))
        {
            throw BlockedAddress();
        }
    }

    /// <summary>A name that belongs to the machine itself or an internal network.</summary>
    public static bool IsBlockedHost(string host)
    {
        var normalized = NormalizeHost(host);
        return normalized is "localhost" or "metadata.google.internal"
            || normalized.EndsWith(".localhost", StringComparison.Ordinal)
            || normalized.EndsWith(".local", StringComparison.Ordinal)
            || normalized.EndsWith(".internal", StringComparison.Ordinal);
    }

    /// <summary>An address that is not on the public internet.</summary>
    public static bool IsBlockedAddress(IPAddress ipAddress)
    {
        if (IPAddress.IsLoopback(ipAddress))
        {
            return true;
        }

        if (ipAddress.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ipAddress.GetAddressBytes();
            return bytes[0] switch
            {
                0 => true,
                10 => true,
                100 when bytes[1] is >= 64 and <= 127 => true, // carrier-grade NAT
                127 => true,
                168 when bytes is [168, 63, 129, 16] => true, // Azure's internal platform address
                169 when bytes[1] == 254 => true,
                172 when bytes[1] is >= 16 and <= 31 => true,
                192 when bytes[1] == 168 => true,
                198 when bytes[1] is 18 or 19 => true,
                >= 224 => true, // multicast and reserved
                _ => false,
            };
        }

        if (ipAddress.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ipAddress.IsIPv4MappedToIPv6)
            {
                return IsBlockedAddress(ipAddress.MapToIPv4());
            }

            if (ipAddress.Equals(IPAddress.IPv6Any)
                || ipAddress.IsIPv6LinkLocal
                || ipAddress.IsIPv6SiteLocal
                || ipAddress.IsIPv6Multicast
                || ipAddress.IsIPv6UniqueLocal)
            {
                return true;
            }

            return EmbeddedIPv4(ipAddress.GetAddressBytes()) is { } embedded && IsBlockedAddress(embedded);
        }

        return false;
    }

    /// <summary>IPv6 forms that lead to an IPv4 address, which could be an internal one.</summary>
    private static IPAddress? EmbeddedIPv4(byte[] ipv6) => ipv6 switch
    {
        [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, ..] => new IPAddress(ipv6[12..]), // IPv4-compatible
        [0x00, 0x64, 0xFF, 0x9B, 0x00, 0x01, ..] => IPAddress.Any, // NAT64 inside one network: always blocked
        [0x00, 0x64, 0xFF, 0x9B, ..] => new IPAddress(ipv6[12..]), // NAT64
        [0x20, 0x02, ..] => new IPAddress(ipv6[2..6]), // 6to4
        [0x20, 0x01, 0, 0, ..] => new IPAddress(ipv6[12..].Select(part => (byte)~part).ToArray()), // Teredo
        _ => null,
    };

    internal bool IsInternalHost(string host) => _internalHosts.Contains(NormalizeHost(host));

    private static string NormalizeHost(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    private static ConnectorException BlockedAddress() => new(Field, "Request URL resolves to a blocked network address.");
}
