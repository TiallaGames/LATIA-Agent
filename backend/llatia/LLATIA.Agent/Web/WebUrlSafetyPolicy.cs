
using System.Net;
using System.Net.Sockets;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Web;

public sealed class WebUrlSafetyPolicy
{
    private static readonly HashSet<string> AlwaysBlockedHostnames = new(
        ["metadata.google.internal", "metadata.goog"],
        StringComparer.OrdinalIgnoreCase);

    private readonly bool _allowPrivateUrls;

    public WebUrlSafetyPolicy(bool allowPrivateUrls = false)
    {
        _allowPrivateUrls = allowPrivateUrls;
    }

    public static WebUrlSafetyPolicy FromConfiguration(AgentConfigSnapshot configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var configured = IsTruthy(configuration.Resolve("security.allow_private_urls"))
            || IsTruthy(configuration.Resolve("browser.allow_private_urls"));
        return new WebUrlSafetyPolicy(configured);
    }

    public async ValueTask<bool> IsSafeAsync(
        Uri uri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        var hostname = uri.IdnHost.TrimEnd('.');
        if (AlwaysBlockedHostnames.Contains(hostname))
        {
            return false;
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(hostname, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(hostname, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is SocketException or ArgumentException)
            {
                return false;
            }
        }

        if (addresses.Length == 0 || addresses.Any(IsAlwaysBlocked))
        {
            return false;
        }
        return _allowPrivateUrls || addresses.All(address => !IsPrivateOrReserved(address));
    }

    private static bool IsAlwaysBlocked(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var octets = address.GetAddressBytes();
            return (octets[0] == 169 && octets[1] == 254)
                || (octets[0] == 100 && octets[1] == 100
                    && octets[2] == 100 && octets[3] == 200);
        }
        return address.Equals(IPAddress.Parse("fd00:ec2::254"));
    }

    private static bool IsPrivateOrReserved(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return IsPrivateOrReserved(address.MapToIPv4());
        }
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var octets = address.GetAddressBytes();
            return octets[0] == 0
                || octets[0] == 10
                || octets[0] == 127
                || (octets[0] == 100 && octets[1] is >= 64 and <= 127)
                || (octets[0] == 169 && octets[1] == 254)
                || (octets[0] == 172 && octets[1] is >= 16 and <= 31)
                || (octets[0] == 192 && octets[1] == 0 && octets[2] is 0 or 2)
                || (octets[0] == 192 && octets[1] == 168)
                || (octets[0] == 198 && octets[1] is 18 or 19)
                || (octets[0] == 198 && octets[1] == 51 && octets[2] == 100)
                || (octets[0] == 203 && octets[1] == 0 && octets[2] == 113)
                || octets[0] >= 224;
        }

        if (address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.IPv6None)
            || address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast)
        {
            return true;
        }
        var bytes = address.GetAddressBytes();
        return (bytes[0] & 0xFE) == 0xFC
            || (bytes[0] == 0x20 && bytes[1] == 0x01
                && bytes[2] == 0x0D && bytes[3] == 0xB8);
    }

    private static bool IsTruthy(object? value)
        => value switch
        {
            bool boolean => boolean,
            string text => text.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on",
            byte number => number != 0,
            short number => number != 0,
            int number => number != 0,
            long number => number != 0,
            _ => false,
        };
}
