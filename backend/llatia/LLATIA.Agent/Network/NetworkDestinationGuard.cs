using System.Net;
using System.Net.Sockets;

namespace LLATIA.Agent.Network;

public sealed record NetworkDestination(
    IReadOnlyList<IPAddress> Addresses,
    bool ContainsPrivateAddress,
    bool ContainsPublicAddress);

public static class NetworkDestinationGuard
{
    private static readonly HashSet<string> MetadataHostnames = new(
        [
            "metadata.google.internal",
            "metadata.goog",
            "instance-data",
            "instance-data.ec2.internal",
        ],
        StringComparer.OrdinalIgnoreCase);

    public static async ValueTask<(NetworkDestination? Destination, string? Error)> ResolveAsync(
        Uri uri,
        bool allowSsh,
        CancellationToken cancellationToken)
    {
        var allowedScheme = uri.Scheme == Uri.UriSchemeHttp
                            || uri.Scheme == Uri.UriSchemeHttps
                            || allowSsh && string.Equals(uri.Scheme, "ssh", StringComparison.OrdinalIgnoreCase);
        if (!uri.IsAbsoluteUri
            || !allowedScheme
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return (null, "invalid_uri");
        }

        var host = uri.IdnHost.TrimEnd('.');
        if (MetadataHostnames.Contains(host))
        {
            return (null, "metadata_destination");
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [Normalize(literal)];
        }
        else
        {
            try
            {
                addresses = (await Dns.GetHostAddressesAsync(host, cancellationToken)
                        .ConfigureAwait(false))
                    .Select(Normalize)
                    .Distinct()
                    .ToArray();
            }
            catch (Exception exception) when (
                exception is SocketException or ArgumentException or OperationCanceledException)
            {
                if (exception is OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return (null, "dns_resolution_failed");
            }
        }

        if (addresses.Length == 0)
        {
            return (null, "dns_resolution_empty");
        }

        if (addresses.Any(IsMetadata))
        {
            return (null, "metadata_destination");
        }

        var privateFlags = addresses.Select(IsPrivateOrReserved).ToArray();
        var containsPrivate = privateFlags.Any(value => value);
        var containsPublic = privateFlags.Any(value => !value);
        if (containsPrivate && containsPublic)
        {
            return (null, "dns_mixed_public_private");
        }

        return (new NetworkDestination(addresses, containsPrivate, containsPublic), null);
    }

    public static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsMetadata(IPAddress address)
    {
        address = Normalize(address);
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return (bytes[0] == 169 && bytes[1] == 254)
                   || (bytes[0] == 100 && bytes[1] == 100
                       && bytes[2] == 100 && bytes[3] == 200);
        }

        return address.Equals(IPAddress.Parse("fd00:ec2::254"));
    }

    private static bool IsPrivateOrReserved(IPAddress address)
    {
        address = Normalize(address);
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 0
                   || bytes[0] == 10
                   || bytes[0] == 127
                   || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
                   || (bytes[0] == 169 && bytes[1] == 254)
                   || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                   || (bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2)
                   || (bytes[0] == 192 && bytes[1] == 168)
                   || (bytes[0] == 198 && bytes[1] is 18 or 19)
                   || (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100)
                   || (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113)
                   || bytes[0] >= 224;
        }

        if (address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.IPv6None)
            || address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast)
        {
            return true;
        }

        var bytes6 = address.GetAddressBytes();
        return (bytes6[0] & 0xFE) == 0xFC
               || (bytes6[0] == 0x20 && bytes6[1] == 0x01
                   && bytes6[2] == 0x0D && bytes6[3] == 0xB8);
    }
}
