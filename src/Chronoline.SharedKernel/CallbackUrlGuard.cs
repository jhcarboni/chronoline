using System.Net;
using System.Net.Sockets;

namespace Chronoline.SharedKernel;

/// <summary>
/// SSRF protection helpers for HTTP callback URLs and resolved IP addresses.
/// Blocks loopback, RFC1918 private networks, CGNAT, link-local (including
/// cloud metadata 169.254.169.254), unspecified, multicast, broadcast,
/// IPv6 ULA/link-local, and IPv4-mapped IPv6 equivalents.
/// </summary>
public static class CallbackUrlGuard
{
    public static void ValidateUrl(string? url, bool allowPrivateAddresses)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Callback destinations require an absolute http(s) URL.");
        }

        if (allowPrivateAddresses)
            return;

        var host = uri.IdnHost;
        if (IsBlockedHostName(host))
        {
            throw new ArgumentException(
                $"Callback URL host '{host}' is blocked because private/local addresses are not allowed.");
        }

        if (IPAddress.TryParse(host, out var ip) && IsBlockedAddress(ip))
        {
            throw new ArgumentException(
                $"Callback URL address '{ip}' is blocked because private/local addresses are not allowed.");
        }
    }

    public static bool IsBlockedHostName(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return true;

        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        return normalized == "localhost"
               || normalized.EndsWith(".localhost", StringComparison.Ordinal)
               || normalized.EndsWith(".local", StringComparison.Ordinal)
               || normalized.EndsWith(".internal", StringComparison.Ordinal);
    }

    public static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!address.TryWriteBytes(bytes, out _))
                return true;

            var b0 = bytes[0];
            var b1 = bytes[1];

            // 0.0.0.0/8 ("this network" / unspecified)
            if (b0 == 0) return true;
            // 10.0.0.0/8 (RFC1918 private)
            if (b0 == 10) return true;
            // 100.64.0.0/10 (RFC6598 CGNAT)
            if (b0 == 100 && b1 >= 64 && b1 <= 127) return true;
            // 127.0.0.0/8 (loopback)
            if (b0 == 127) return true;
            // 169.254.0.0/16 (link-local & cloud metadata 169.254.169.254)
            if (b0 == 169 && b1 == 254) return true;
            // 172.16.0.0/12 (RFC1918 private)
            if (b0 == 172 && b1 >= 16 && b1 <= 31) return true;
            // 192.0.0.0/24 (IETF protocol assignments)
            if (b0 == 192 && b1 == 0 && bytes[2] == 0) return true;
            // 192.168.0.0/16 (RFC1918 private)
            if (b0 == 192 && b1 == 168) return true;
            // 198.18.0.0/15 (benchmarking)
            if (b0 == 198 && (b1 == 18 || b1 == 19)) return true;
            // 224.0.0.0/4 (multicast) & 240.0.0.0/4 (reserved/broadcast)
            if (b0 >= 224) return true;

            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6None)
                || address.Equals(IPAddress.IPv6Any)
                || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6Multicast
                || address.IsIPv6Teredo)
            {
                return true;
            }

            Span<byte> bytes = stackalloc byte[16];
            if (!address.TryWriteBytes(bytes, out _))
                return true;

            // fc00::/7 (Unique Local Addresses - ULA)
            if ((bytes[0] & 0xFE) == 0xFC) return true;

            // 64:ff9b::/96 (NAT64 well-known prefix embedding an IPv4 address in the last 4 bytes)
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B
                && bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0
                && bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
            {
                var embeddedIpv4 = new IPAddress(bytes[12..16]);
                return IsBlockedAddress(embeddedIpv4);
            }

            return false;
        }

        // Unknown address families are blocked by default.
        return true;
    }
}

/// <summary>Shared callback security options referenced by Configuration and Dispatch.</summary>
public sealed class CallbackSecurityOptions
{
    public const string SectionName = "Dispatch";

    /// <summary>
    /// When false (default), callback URLs and DNS resolutions pointing to
    /// private, loopback, or link-local IP ranges are blocked to prevent SSRF.
    /// </summary>
    public bool AllowPrivateCallbackAddresses { get; set; }
}
