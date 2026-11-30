using System.Net;
using System.Net.Sockets;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Default-deny egress guard shared by outbound HTTP nodes. Loopback, link-local, private,
/// CGNAT and metadata ranges are blocked unless the recipe explicitly opts into an audited
/// isolated network. Every redirect hop must pass the same check.
/// </summary>
internal static class NetworkEgressPolicy
{
    public static async Task EnsureAllowedAsync(Uri uri, bool allowPrivateNetwork, string nodeType, CancellationToken cancellationToken)
    {
        if (allowPrivateNetwork) return;
        if (uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException($"{nodeType} URL must use http or https.");
        await EnsureHostAllowedAsync(uri.DnsSafeHost, allowPrivateNetwork: false, nodeType, cancellationToken).ConfigureAwait(false);
    }

    public static async Task EnsureHostAllowedAsync(string host, bool allowPrivateNetwork, string nodeType, CancellationToken cancellationToken)
    {
        if (allowPrivateNetwork) return;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
            addresses = [literal];
        else
        {
            try { addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                throw new InvalidOperationException($"{nodeType}.egressResolveFailed: host '{host}' could not be resolved; {ex.Message}", ex);
            }
        }
        if (addresses.Length == 0)
            throw new InvalidOperationException($"{nodeType}.egressResolveFailed: host '{host}' resolved to no addresses.");
        var blocked = addresses.FirstOrDefault(IsBlockedAddress);
        if (blocked is not null)
            throw new InvalidOperationException(
                $"{nodeType}.egressDenied: '{host}' resolves to non-public address {blocked}. Loopback, link-local, private, CGNAT and metadata endpoints are blocked by default; set allowPrivateNetwork=true only for an audited isolated network.");
    }

    public static bool IsBlockedAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] is 0 or 10 or 127
                || b[0] == 169 && b[1] == 254
                || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && b[1] == 168
                || b[0] == 100 && b[1] is >= 64 and <= 127
                || b[0] >= 224;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0xff || (b[0] & 0xfe) == 0xfc;
        }
        return true;
    }
}
