#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HPD.Media.Sip;

/// <summary>
/// Local and advertised addresses: what goes into Via sent-by and Contact, and which destinations the
/// transport refuses.
/// </summary>
/// <remarks>
/// <para>
/// A listener advertises its configured public host, else its specific bound address, else the local address the
/// operating system routes toward the destination: a UDP <c>Connect</c> on a scratch socket and its
/// <c>LocalEndPoint</c> (no packet is sent), cached per destination /24 (IPv4) or /64 (IPv6) for the cache lifetime
/// (SIPSorcery's <c>GetLocalAddressForRemote</c> idea, <c>ss/core/SIP/SIPTransport.cs:1149-1229</c>). The result is
/// never an unspecified address: without a route it falls back to an operational interface address of the family, then
/// to loopback. Learned public addresses (received/rport) are a registration concern and never change a listener.
/// </para>
/// <para>
/// Unspecified addresses are <c>0.0.0.0</c>, <c>::</c>, and <c>::ffff:0.0.0.0</c> exactly; <c>::1</c> is loopback, not
/// unspecified (SIPSorcery's <c>StartsWith("::")</c> conflates them, <c>ss/core/SIP/SIPTransport.cs:801-875</c>). The
/// transport never sends to unspecified, multicast, limited or interface-directed broadcast addresses, or to port 0
/// (RFC 4475 section 3.3.10).
/// </para>
/// </remarks>
internal sealed class SipLocalAddresses
{
    private const int MaxCacheEntries = 4096;

    private readonly TimeProvider time;
    private readonly TimeSpan lifetime;
    private readonly ConcurrentDictionary<RouteKey, RouteEntry> routes = new();
    private readonly ConcurrentDictionary<IPAddress, string> hosts = new();
    private readonly object broadcastGate = new();
    private HashSet<IPAddress> directedBroadcasts = [];
    private long broadcastsExpireAt = long.MinValue;

    /// <summary>Creates the resolver.</summary>
    public SipLocalAddresses(TimeProvider time, TimeSpan cacheLifetime)
    {
        this.time = time;
        lifetime = cacheLifetime;
    }

    /// <summary>Gets or sets the route lookup (replaceable in tests); returns null when there is no route.</summary>
    internal Func<IPAddress, IPAddress?> RouteLookup { get; set; } = LookupRoute;

    /// <summary>Gets or sets the source of interface-directed broadcast addresses (replaceable in tests).</summary>
    internal Func<IReadOnlyCollection<IPAddress>> BroadcastLookup { get; set; } = LookupDirectedBroadcasts;

    /// <summary>Returns true for <c>0.0.0.0</c>, <c>::</c>, and <c>::ffff:0.0.0.0</c>.</summary>
    public static bool IsUnspecified(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
    }

    /// <summary>Returns true for multicast addresses and the IPv4 limited broadcast address.</summary>
    public static bool IsMulticastOrBroadcast(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6Multicast;
        }

        Span<byte> bytes = stackalloc byte[4];
        _ = address.TryWriteBytes(bytes, out _);
        return (bytes[0] & 0xF0) == 0xE0 || BinaryPrimitives.ReadUInt32BigEndian(bytes) == uint.MaxValue;
    }

    /// <summary>Returns the address as IPv4 when it is IPv4-mapped IPv6, else unchanged.</summary>
    public static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>Returns <paramref name="endPoint"/> with an IPv4-mapped address turned into IPv4.</summary>
    public static IPEndPoint Normalize(IPEndPoint endPoint) =>
        endPoint.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(endPoint.Address.MapToIPv4(), endPoint.Port) : endPoint;

    /// <summary>
    /// Returns true when the transport may send to <paramref name="endPoint"/>: port 1-65535, not unspecified, multicast,
    /// limited broadcast, or the directed broadcast address of a local interface.
    /// </summary>
    public bool IsSendable(IPEndPoint endPoint)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        IPAddress address = Normalize(endPoint.Address);
        if (endPoint.Port is < 1 or > IPEndPoint.MaxPort || IsUnspecified(address) || IsMulticastOrBroadcast(address))
        {
            return false;
        }

        return address.AddressFamily != AddressFamily.InterNetwork || !DirectedBroadcasts().Contains(address);
    }

    /// <summary>Throws a <see cref="SipTransportException"/> when <paramref name="endPoint"/> is not sendable.</summary>
    public void ThrowIfNotSendable(IPEndPoint endPoint)
    {
        if (!IsSendable(endPoint))
        {
            throw new SipTransportException(
                Diagnostics.SipTransportError.SendFailed,
                $"SIP never sends to {endPoint}: unspecified, multicast, broadcast addresses and port 0 are refused.");
        }
    }

    /// <summary>
    /// Returns the address <paramref name="listener"/> advertises toward <paramref name="destination"/>, with the listener's
    /// advertised port. <paramref name="destination"/> null (or of the other family) uses the family's default address.
    /// </summary>
    public SipAdvertisedAddress GetAdvertised(SipListener listener, IPAddress? destination)
    {
        ArgumentNullException.ThrowIfNull(listener);
        if (listener.PublicHost is { } publicHost)
        {
            return new SipAdvertisedAddress(publicHost, listener.AdvertisedPort, listener);
        }

        IPAddress address = listener.IsWildcard
            ? GetSourceAddress(listener.AddressFamily, destination)
            : listener.BoundEndPoint.Address;
        return new SipAdvertisedAddress(FormatHost(address), listener.AdvertisedPort, listener);
    }

    /// <summary>
    /// Returns the local address of <paramref name="family"/> the operating system uses toward
    /// <paramref name="destination"/> (cached per /24 or /64), never unspecified.
    /// </summary>
    public IPAddress GetSourceAddress(System.Net.Sockets.AddressFamily family, IPAddress? destination)
    {
        if (destination is not null)
        {
            destination = Normalize(destination);
        }

        if (destination is null || destination.AddressFamily != family || IsUnspecified(destination))
        {
            return GetDefaultAddress(family);
        }

        if (IPAddress.IsLoopback(destination))
        {
            return family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        }

        var key = RouteKey.For(destination);
        long now = time.GetTimestamp();
        if (routes.TryGetValue(key, out RouteEntry entry) && now < entry.ExpiresAt)
        {
            return entry.Source;
        }

        IPAddress? routed = RouteLookup(destination);
        IPAddress source = routed is null || IsUnspecified(routed) || routed.AddressFamily != family
            ? GetDefaultAddress(family)
            : Normalize(routed);
        if (routes.Count >= MaxCacheEntries)
        {
            routes.Clear();
        }

        routes[key] = new RouteEntry(source, now + ToTimestamp(lifetime));
        return source;
    }

    /// <summary>Formats an address for a SIP header host (IPv6 without brackets or zone), cached per address.</summary>
    public string FormatHost(IPAddress address)
    {
        if (hosts.TryGetValue(address, out string? host))
        {
            return host;
        }

        IPAddress normalized = Normalize(address);
        if (normalized.AddressFamily == AddressFamily.InterNetworkV6 && normalized.ScopeId != 0)
        {
            normalized = new IPAddress(normalized.GetAddressBytes());
        }

        host = normalized.ToString();
        if (hosts.Count >= MaxCacheEntries)
        {
            hosts.Clear();
        }

        hosts[address] = host;
        return host;
    }

    private IPAddress GetDefaultAddress(AddressFamily family)
    {
        var key = RouteKey.Default(family);
        long now = time.GetTimestamp();
        if (routes.TryGetValue(key, out RouteEntry entry) && now < entry.ExpiresAt)
        {
            return entry.Source;
        }

        IPAddress source = FirstInterfaceAddress(family)
            ?? (family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback);
        routes[key] = new RouteEntry(source, now + ToTimestamp(lifetime));
        return source;
    }

    private HashSet<IPAddress> DirectedBroadcasts()
    {
        long now = time.GetTimestamp();
        if (now < Volatile.Read(ref broadcastsExpireAt))
        {
            return Volatile.Read(ref directedBroadcasts);
        }

        lock (broadcastGate)
        {
            if (now >= broadcastsExpireAt)
            {
                Volatile.Write(ref directedBroadcasts, [.. BroadcastLookup()]);
                Volatile.Write(ref broadcastsExpireAt, now + ToTimestamp(lifetime));
            }

            return directedBroadcasts;
        }
    }

    private long ToTimestamp(TimeSpan span) => (long)(span.Ticks * ((double)time.TimestampFrequency / TimeSpan.TicksPerSecond));

    private static IPAddress? LookupRoute(IPAddress destination)
    {
        try
        {
            using var probe = new Socket(destination.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(destination, 9));
            return (probe.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static IPAddress? FirstInterfaceAddress(AddressFamily family)
    {
        try
        {
            IPAddress? linkLocal = null;
            foreach (NetworkInterface networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (networkInterface.OperationalStatus != OperationalStatus.Up ||
                    networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in networkInterface.GetIPProperties().UnicastAddresses)
                {
                    IPAddress address = unicast.Address;
                    if (address.AddressFamily != family || IPAddress.IsLoopback(address))
                    {
                        continue;
                    }

                    if (address.IsIPv6LinkLocal)
                    {
                        linkLocal ??= address;
                        continue;
                    }

                    return address;
                }
            }

            return linkLocal;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static IReadOnlyCollection<IPAddress> LookupDirectedBroadcasts()
    {
        var result = new List<IPAddress>();
        try
        {
            Span<byte> address = stackalloc byte[4];
            Span<byte> mask = stackalloc byte[4];
            foreach (NetworkInterface networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (UnicastIPAddressInformation unicast in networkInterface.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.PrefixLength is < 1 or > 30)
                    {
                        continue;
                    }

                    _ = unicast.Address.TryWriteBytes(address, out _);
                    uint hostMask = uint.MaxValue >> unicast.PrefixLength;
                    uint broadcast = BinaryPrimitives.ReadUInt32BigEndian(address) | hostMask;
                    BinaryPrimitives.WriteUInt32BigEndian(mask, broadcast);
                    result.Add(new IPAddress(mask));
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }

        return result;
    }

    private readonly record struct RouteKey(int Family, ulong Prefix)
    {
        public static RouteKey For(IPAddress destination)
        {
            Span<byte> bytes = stackalloc byte[16];
            _ = destination.TryWriteBytes(bytes, out int written);
            return written == 4
                ? new RouteKey(4, BinaryPrimitives.ReadUInt32BigEndian(bytes) >> 8)
                : new RouteKey(6, BinaryPrimitives.ReadUInt64BigEndian(bytes));
        }

        public static RouteKey Default(AddressFamily family) => new(family == AddressFamily.InterNetworkV6 ? -6 : -4, 0);
    }

    private readonly record struct RouteEntry(IPAddress Source, long ExpiresAt);
}
