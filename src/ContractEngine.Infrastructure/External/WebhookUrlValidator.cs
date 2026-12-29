using System.Net;
using System.Net.Sockets;

namespace ContractEngine.Infrastructure.External;

/// <summary>
/// SSRF guard for outbound webhook document downloads. Rejects non-HTTPS URLs (unless explicitly
/// opted into for local testing), embedded URL credentials, internal/metadata hostnames, and any
/// literal or DNS-resolved loopback, private (RFC 1918), link-local/IMDS (169.254.0.0/16), CGNAT,
/// multicast, reserved, or IPv6 ULA/loopback/link-local addresses.
/// </summary>
public sealed class WebhookUrlValidator
{
    private static readonly HashSet<string> BlockedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "localhost.localdomain",
        "metadata.google.internal",
        "metadata.goog",
        "metadata",
        "instance-data",
    };

    private static readonly string[] BlockedHostSuffixes =
    {
        ".localhost",
        ".local",
        ".internal",
        ".home.arpa",
    };

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _dnsResolver;
    private readonly bool _allowPrivateForTesting;

    public WebhookUrlValidator(
        bool allowPrivateForTesting = false,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        _allowPrivateForTesting = allowPrivateForTesting;
        _dnsResolver = dnsResolver ?? ResolveHostAddressesAsync;
    }

    /// <summary>
    /// Validates <paramref name="url"/> and returns the parsed absolute <see cref="Uri"/>.
    /// Throws <see cref="InvalidOperationException"/> when the URL violates SSRF policy.
    /// </summary>
    public async Task<Uri> ValidateAsync(string url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("downloadUrl must not be empty", nameof(url));
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("Download URL is not a valid absolute URI.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("Download URL must not contain embedded credentials.");
        }

        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        if (!isHttps && !(_allowPrivateForTesting && isHttp))
        {
            throw new InvalidOperationException(
                $"Download URL scheme '{uri.Scheme}' is not permitted; only HTTPS is allowed.");
        }

        if (_allowPrivateForTesting)
        {
            return uri;
        }

        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host) || IsBlockedHostname(host))
        {
            throw new InvalidOperationException("Download URL target host is not permitted.");
        }

        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsBlockedIpAddress(literalIp))
            {
                throw new InvalidOperationException("Download URL target IP address is not permitted.");
            }
            return uri;
        }

        IPAddress[] resolved;
        try
        {
            resolved = await _dnsResolver(host, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Download URL host could not be resolved.", ex);
        }

        if (resolved is null || resolved.Length == 0)
        {
            throw new InvalidOperationException("Download URL host resolved to no addresses.");
        }

        foreach (var address in resolved)
        {
            if (IsBlockedIpAddress(address))
            {
                throw new InvalidOperationException(
                    "Download URL resolved to a non-public IP address.");
            }
        }

        return uri;
    }

    public static bool IsBlockedHostname(string host)
    {
        var normalized = host.Trim().TrimEnd('.');
        if (BlockedHosts.Contains(normalized))
        {
            return true;
        }

        foreach (var suffix in BlockedHostSuffixes)
        {
            if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsBlockedIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsBlockedIpv4(address.GetAddressBytes());
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return IsBlockedIpv6(address);
        }

        return true;
    }

    private static bool IsBlockedIpv4(byte[] b)
    {
        if (b.Length != 4)
        {
            return true;
        }

        return b[0] == 0                                          // 0.0.0.0/8 (unspecified)
            || b[0] == 10                                         // 10.0.0.0/8 (RFC 1918)
            || (b[0] == 100 && (b[1] & 0xC0) == 64)               // 100.64.0.0/10 (CGNAT)
            || b[0] == 127                                        // 127.0.0.0/8 (loopback)
            || (b[0] == 169 && b[1] == 254)                       // 169.254.0.0/16 (link-local / IMDS)
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)          // 172.16.0.0/12 (RFC 1918)
            || (b[0] == 192 && b[1] == 0 && b[2] == 0)            // 192.0.0.0/24 (IETF protocol)
            || (b[0] == 192 && b[1] == 0 && b[2] == 2)            // 192.0.2.0/24 (TEST-NET-1)
            || (b[0] == 192 && b[1] == 168)                       // 192.168.0.0/16 (RFC 1918)
            || (b[0] == 198 && (b[1] == 18 || b[1] == 19))        // 198.18.0.0/15 (benchmarking)
            || (b[0] == 198 && b[1] == 51 && b[2] == 100)         // 198.51.100.0/24 (TEST-NET-2)
            || (b[0] == 203 && b[1] == 0 && b[2] == 113)          // 203.0.113.0/24 (TEST-NET-3)
            || b[0] >= 224;                                       // 224.0.0.0/4 multicast + 240.0.0.0/4 reserved
    }

    private static bool IsBlockedIpv6(IPAddress address)
    {
        if (address.Equals(IPAddress.IPv6None)
            || address.Equals(IPAddress.IPv6Any)
            || address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast)
        {
            return true;
        }

        var b = address.GetAddressBytes();
        if (b.Length != 16)
        {
            return true;
        }

        // fc00::/7 Unique Local Addresses (ULA)
        if ((b[0] & 0xFE) == 0xFC)
        {
            return true;
        }

        // 64:ff9b::/96 NAT64 well-known prefix — inspect embedded IPv4 in last 4 bytes.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B
            && b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0
            && b[8] == 0 && b[9] == 0 && b[10] == 0 && b[11] == 0)
        {
            return IsBlockedIpv4(new[] { b[12], b[13], b[14], b[15] });
        }

        return false;
    }

    private static Task<IPAddress[]> ResolveHostAddressesAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);
}
