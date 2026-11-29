using System.Net;

namespace HPD.Media.Sip.Tests.Dns;

/// <summary>
/// A clock whose time moves only when told to, while timers (query timeouts) run on real time. TTL and demotion tests
/// advance it; the network exchanges underneath still complete normally. Thread-safe.
/// </summary>
internal sealed class SteppedClock : TimeProvider
{
    private long ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref ticks);

    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());

    public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
}

internal static class DnsTest
{
    public static readonly SipTransportProtocol[] UdpTcp = [SipTransportProtocol.Udp, SipTransportProtocol.Tcp];
    public static readonly SipTransportProtocol[] All = [SipTransportProtocol.Udp, SipTransportProtocol.Tcp, SipTransportProtocol.Tls];

    public static SipDnsResolver Resolver(
        IReadOnlyList<IPEndPoint> servers,
        TimeProvider? time = null,
        Random? random = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? operatingSystem = null,
        bool operatingSystemAddresses = false,
        TimeSpan? queryTimeout = null,
        int attempts = 2,
        TimeSpan? maxNegativeTtl = null,
        TimeSpan? maxTtl = null)
    {
        var options = new SipDnsResolverOptions
        {
            NameServers = servers,
            OperatingSystemAddressLookup = operatingSystemAddresses,
            // Generous by default: these servers answer at once, and a retransmission caused only by a slow test host (the
            // first query of a run pays for JIT and socket setup) would break the tests that count queries. Tests about
            // timeouts pass their own short value.
            QueryTimeout = queryTimeout ?? TimeSpan.FromSeconds(5),
            AttemptsPerServer = attempts,
            TimeProvider = time ?? TimeProvider.System,
            MaxNegativeTtl = maxNegativeTtl ?? TimeSpan.FromMinutes(5),
            MaxTtl = maxTtl ?? TimeSpan.FromHours(1)
        };
        return new SipDnsResolver(options, random, discover: null, operatingSystem ?? NoOperatingSystem);
    }

    public static SipDnsResolver Resolver(FakeDnsServer server, TimeProvider? time = null, Random? random = null, Func<string, CancellationToken, Task<IPAddress[]>>? operatingSystem = null, bool operatingSystemAddresses = false, TimeSpan? maxNegativeTtl = null)
        => Resolver([server.EndPoint], time, random, operatingSystem, operatingSystemAddresses, maxNegativeTtl: maxNegativeTtl);

    public static Task<IPAddress[]> NoOperatingSystem(string host, CancellationToken cancellationToken)
        => throw new InvalidOperationException($"The operating system lookup was not expected for '{host}'.");

    public static ValueTask<IReadOnlyList<SipTarget>> Resolve(this SipDnsResolver resolver, string uri, IReadOnlyList<SipTransportProtocol>? available = null, bool secure = false)
        => resolver.ResolveAsync(SipUri.Parse(uri), new SipResolveRequest(available ?? UdpTcp, secure), CancellationToken.None);

    public static IPAddress Ip(string text) => IPAddress.Parse(text);

    public static string Describe(this SipTarget target) => $"{target.Protocol}:{target.EndPoint}";

    public static string[] Describe(this IReadOnlyList<SipTarget> targets) => [.. targets.Select(Describe)];
}
