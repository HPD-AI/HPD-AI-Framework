#nullable enable

using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HPD.Media.Sip;

/// <summary>
/// The name servers the DNS client queries: an explicit list, or the operating system's, rediscovered periodically
/// so network changes (a new Wi-Fi network, a VPN coming up) take effect without a restart.
/// </summary>
/// <remarks>
/// <para>
/// Discovery reads the DNS addresses of every interface that is up (<see cref="NetworkInterface.GetAllNetworkInterfaces"/>),
/// in interface order, and falls back to the <c>nameserver</c> lines of <c>/etc/resolv.conf</c> when that yields
/// nothing (libre's order is resolver library, macOS SCDynamicStore, resolv.conf, Windows API, <c>re/dns/ns.c:76-105</c>).
/// On macOS and Linux, .NET builds the interface DNS addresses from <c>/etc/resolv.conf</c>, which macOS generates
/// from the primary resolver of <c>scutil --dns</c>; scoped resolvers (per-domain VPN DNS) are not listed there. The
/// operating system stays authoritative for A/AAAA lookups, so only NAPTR and SRV queries use this list.
/// <see cref="SipDnsResolverOptions.NameServers"/> overrides discovery.
/// </para>
/// <para>
/// Addresses that cannot be queried are dropped: unspecified addresses, the deprecated <c>fec0:0:0:ffff::1-3</c>
/// site-local placeholders Windows reports for interfaces without IPv6 DNS, and link-local IPv6 addresses without a
/// scope. Duplicates keep their first position.
/// </para>
/// </remarks>
internal sealed class SipNameServers
{
    /// <summary>The DNS port (RFC 1035 section 4.2).</summary>
    public const int DnsPort = 53;

    /// <summary>How long a discovered list is used before it is read again.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private const string ResolvConfPath = "/etc/resolv.conf";

    private readonly IReadOnlyList<IPEndPoint>? configured;
    private readonly TimeProvider timeProvider;
    private readonly Func<IReadOnlyList<IPEndPoint>> discover;
    private readonly Lock gate = new();
    private IReadOnlyList<IPEndPoint> current = [];
    private long discoveredAt;
    private bool discovered;

    /// <summary>Creates the list.</summary>
    /// <param name="configured">An explicit list that replaces discovery, or null to discover.</param>
    /// <param name="timeProvider">The clock for the refresh interval.</param>
    /// <param name="discover">The discovery function; null uses <see cref="Discover"/>.</param>
    public SipNameServers(IReadOnlyList<IPEndPoint>? configured, TimeProvider timeProvider, Func<IReadOnlyList<IPEndPoint>>? discover = null)
    {
        this.configured = configured;
        this.timeProvider = timeProvider;
        this.discover = discover ?? Discover;
    }

    /// <summary>Gets a value indicating whether the list is explicit rather than discovered.</summary>
    public bool IsConfigured => configured is not null;

    /// <summary>Gets the servers to query, in order; discovered lists are refreshed after <see cref="RefreshInterval"/>.</summary>
    public IReadOnlyList<IPEndPoint> Current
    {
        get
        {
            if (configured is not null)
            {
                return configured;
            }

            lock (gate)
            {
                if (!discovered || timeProvider.GetElapsedTime(discoveredAt) >= RefreshInterval)
                {
                    current = discover();
                    discoveredAt = timeProvider.GetTimestamp();
                    discovered = true;
                }

                return current;
            }
        }
    }

    /// <summary>Forces the next <see cref="Current"/> to rediscover; called when every server failed.</summary>
    public void Invalidate()
    {
        lock (gate)
        {
            discovered = false;
        }
    }

    /// <summary>
    /// Discovers the operating system's name servers: interface DNS addresses, then <c>/etc/resolv.conf</c>.
    /// Never throws; returns an empty list when nothing is configured or readable.
    /// </summary>
    public static IReadOnlyList<IPEndPoint> Discover()
    {
        IReadOnlyList<IPEndPoint> fromInterfaces = FromNetworkInterfaces();
        if (fromInterfaces.Count > 0)
        {
            return fromInterfaces;
        }

        if (OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            return File.Exists(ResolvConfPath) ? ParseResolvConf(File.ReadAllText(ResolvConfPath)) : [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Reads the DNS addresses of every interface that is up. Never throws.</summary>
    public static IReadOnlyList<IPEndPoint> FromNetworkInterfaces()
    {
        var servers = new List<IPEndPoint>();
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return servers;
        }
        catch (PlatformNotSupportedException)
        {
            return servers;
        }

        foreach (NetworkInterface networkInterface in interfaces)
        {
            try
            {
                if (networkInterface.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                foreach (IPAddress address in networkInterface.GetIPProperties().DnsAddresses)
                {
                    Add(servers, address);
                }
            }
            catch (NetworkInformationException)
            {
                // An interface that disappears while being read is skipped.
            }
            catch (PlatformNotSupportedException)
            {
            }
        }

        return servers;
    }

    /// <summary>
    /// Parses the <c>nameserver</c> lines of a resolv.conf (resolv.conf(5)): one address per line, IPv6 with an optional
    /// <c>%scope</c>; comments start with <c>#</c> or <c>;</c>.
    /// </summary>
    public static IReadOnlyList<IPEndPoint> ParseResolvConf(string text)
    {
        var servers = new List<IPEndPoint>();
        foreach (ReadOnlySpan<char> rawLine in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> line = rawLine;
            int comment = line.IndexOfAny('#', ';');
            if (comment >= 0)
            {
                line = line[..comment];
            }

            line = line.Trim();
            const string Keyword = "nameserver";
            if (!line.StartsWith(Keyword, StringComparison.Ordinal) || line.Length == Keyword.Length || !char.IsWhiteSpace(line[Keyword.Length]))
            {
                continue;
            }

            ReadOnlySpan<char> value = line[Keyword.Length..].Trim();
            int space = value.IndexOfAny(' ', '\t');
            if (space >= 0)
            {
                value = value[..space];
            }

            if (TryParseAddress(value, out IPAddress? address))
            {
                Add(servers, address);
            }
        }

        return servers;
    }

    private static bool TryParseAddress(ReadOnlySpan<char> value, out IPAddress address)
    {
        int percent = value.IndexOf('%');
        if (percent < 0)
        {
            return IPAddress.TryParse(value, out address!);
        }

        // IPv6 with a scope: a numeric index or an interface name.
        if (!IPAddress.TryParse(value[..percent], out address!) || address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        ReadOnlySpan<char> scope = value[(percent + 1)..];
        if (long.TryParse(scope, NumberStyles.None, CultureInfo.InvariantCulture, out long index) && index is > 0 and <= uint.MaxValue)
        {
            address.ScopeId = index;
            return true;
        }

        try
        {
            string scopeName = scope.ToString();
            foreach (NetworkInterface networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (string.Equals(networkInterface.Name, scopeName, StringComparison.Ordinal))
                {
                    address.ScopeId = networkInterface.GetIPProperties().GetIPv6Properties().Index;
                    return true;
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }

        return false;
    }

    private static void Add(List<IPEndPoint> servers, IPAddress address)
    {
        if (!IsUsable(address))
        {
            return;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        foreach (IPEndPoint existing in servers)
        {
            if (existing.Address.Equals(address))
            {
                return;
            }
        }

        servers.Add(new IPEndPoint(address, DnsPort));
    }

    private static bool IsUsable(IPAddress address)
    {
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6SiteLocal)
            {
                // fec0::/10 is deprecated (RFC 3879); Windows reports fec0:0:0:ffff::1-3 as placeholders.
                return false;
            }

            if (address.IsIPv6LinkLocal && address.ScopeId == 0)
            {
                return false;
            }

            return true;
        }

        return address.AddressFamily == AddressFamily.InterNetwork;
    }
}
