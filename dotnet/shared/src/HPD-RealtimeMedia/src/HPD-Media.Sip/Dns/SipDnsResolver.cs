#nullable enable

using System.Net;
using System.Net.Sockets;

namespace HPD.Media.Sip;

/// <summary>
/// Options for <see cref="SipDnsResolver"/>. Validated when the resolver is created.
/// </summary>
public sealed record SipDnsResolverOptions
{
    /// <summary>
    /// Gets the name servers for NAPTR and SRV queries, or null to use the operating system's (interface DNS addresses,
    /// then <c>/etc/resolv.conf</c>; rediscovered every 30 seconds). An endpoint with port 0 uses port 53. An empty list
    /// disables NAPTR and SRV: every domain resolves through A/AAAA on the default port.
    /// </summary>
    /// <remarks>
    /// On macOS the discovered list is the primary resolver of <c>scutil --dns</c>; per-domain resolvers that a VPN
    /// installs are not included. Set this when SRV records live behind such a resolver.
    /// </remarks>
    public IReadOnlyList<IPEndPoint>? NameServers { get; init; }

    /// <summary>Gets how long each query attempt waits for a response. Default 1 second.</summary>
    public TimeSpan QueryTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets how many times each name server is tried per query (1 to 10). Default 2.</summary>
    public int AttemptsPerServer { get; init; } = 2;

    /// <summary>
    /// Gets a value indicating whether A and AAAA lookups go through the operating system
    /// (<see cref="Dns.GetHostAddressesAsync(string, CancellationToken)"/>), which honors hosts files, VPN split DNS, and
    /// scoped resolvers. Default true. Addresses that a NAPTR or SRV response carries in its additional
    /// section are used either way. Single-label names and <c>.local</c> names always go to the operating system.
    /// </summary>
    public bool OperatingSystemAddressLookup { get; init; } = true;

    /// <summary>
    /// Gets how long an operating-system address lookup is cached, since it reports no TTL (libre's
    /// <c>GETADDRINFO_TTL</c>, <c>re/dns/client.c:34-44</c>). Failed lookups are cached for the smaller of this and
    /// <see cref="MaxNegativeTtl"/>. Zero disables caching them. Default 60 seconds.
    /// </summary>
    public TimeSpan OperatingSystemAddressTtl { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets the longest time a positive DNS answer is cached, whatever its TTL. Default 1 hour.</summary>
    public TimeSpan MaxTtl { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets the longest time a negative answer (NXDOMAIN or no records) is cached; the TTL comes from the SOA record of the
    /// response (RFC 2308 section 5), and answers without one are not cached. Default 5 minutes.
    /// </summary>
    public TimeSpan MaxNegativeTtl { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets the order in which transports are tried when the URI and NAPTR records leave the choice open: the SRV
    /// queries without NAPTR, and the default for a numeric host or explicit port when UDP is not available. Must be
    /// non-empty without duplicates. Default UDP, TCP, TLS.
    /// </summary>
    public IReadOnlyList<SipTransportProtocol> TransportPreference { get; init; } = [SipTransportProtocol.Udp, SipTransportProtocol.Tcp, SipTransportProtocol.Tls];

    /// <summary>
    /// Gets how long a target reported through <see cref="ISipResolver.ReportFailure"/> is listed after the others
    /// (pjsip, <c>pj/sip_resolve.c:204-235, 367-403</c>). A 503 Retry-After longer than this extends it, up to
    /// <see cref="MaxTtl"/>. Zero disables demotion. Default 30 seconds.
    /// </summary>
    public TimeSpan FailedTargetDemotion { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the largest number of cached answers. Default 1,024.</summary>
    public int MaxCacheEntries { get; init; } = 1024;

    /// <summary>Gets the clock for TTLs, demotion, and query timeouts.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// Locates SIP servers by the RFC 3263 client procedures, with a built-in DNS client for NAPTR and SRV and the
/// operating system for A/AAAA by default.
/// </summary>
/// <remarks>
/// <para>
/// The procedure (RFC 3263 section 4; libre <c>re/sip/request.c:692-767</c>; pjsip <c>pj/sip_resolve.c:597-866</c>):
/// </para>
/// <list type="number">
/// <item>Transport: the URI's <c>transport</c> parameter; else, for a numeric host or an explicit port, TLS for
/// <c>sips</c> and UDP otherwise (the first available in <see cref="SipDnsResolverOptions.TransportPreference"/> when
/// UDP is not available); else NAPTR.</item>
/// <item>A numeric host is used as is, with the URI's port or 5060 (5061 for TLS).</item>
/// <item>An explicit port skips SRV: A/AAAA on that port.</item>
/// <item>A known transport without a port: SRV <c>_sip._udp</c>, <c>_sip._tcp</c>, or <c>_sips._tcp</c>
/// (<c>re/sip/request.c:605-615</c>), then A/AAAA on the default port when there are no SRV records or the query
/// fails (pjsip's fallback, <c>pjutil/srv_resolver.c:831-870</c>).</item>
/// <item>Neither: NAPTR, keeping <c>SIP+D2U</c>, <c>SIP+D2T</c>, and <c>SIPS+D2T</c> records with flag <c>s</c> and an
/// empty regexp whose transport is available (only <c>SIPS+D2T</c> when TLS is required), sorted by order then
/// preference (<c>re/sip/request.c:431-515</c>). Records sharing the first usable order are one rule (RFC 3403
/// section 4.1) and all of them are expanded, in preference order; a later order is used only when the earlier ones
/// yield no target (RFC 3402 section 3.3). SRV records and addresses in the additional section are used without new
/// queries. Without a usable NAPTR, SRV per available transport in preference order; without SRV, A/AAAA on the
/// default port with UDP (TLS when required).</item>
/// <item>SRV records are ordered by ascending priority and, within a priority, by the RFC 2782 weighted random
/// selection (<c>pjutil/srv_resolver.c:419-480</c>). Every SRV target expands to all its addresses.
/// A single SRV record with target "." means the service is not offered (RFC 2782).</item>
/// <item>Targets reported failed are listed last while demoted.</item>
/// </list>
/// <para>
/// Answers are cached by (name, type) for their TTL, capped by <see cref="SipDnsResolverOptions.MaxTtl"/>; negative
/// answers by the SOA minimum (RFC 2308), capped by <see cref="SipDnsResolverOptions.MaxNegativeTtl"/>. CNAME chains
/// are followed up to 8 hops. Concurrent identical queries share one network query. A/AAAA addresses from DNS list
/// IPv4 before IPv6; addresses from the operating system keep its order (RFC 6724).
/// </para>
/// </remarks>
public sealed class SipDnsResolver : ISipResolver, IAsyncDisposable
{
    /// <summary>The default port for UDP and TCP (RFC 3261 section 19.1.2).</summary>
    public const int DefaultPort = 5060;

    /// <summary>The default port for TLS (RFC 3261 section 19.1.2).</summary>
    public const int DefaultTlsPort = 5061;

    private const int MaxAliasHops = 8;
    private const int MaxDemotedTargets = 1024;
    private const ushort OperatingSystemAddressKey = 0;

    private readonly SipDnsResolverOptions options;
    private readonly SipNameServers nameServers;
    private readonly SipDnsClient client;
    private readonly SipDnsCache cache;
    private readonly Random random;
    private readonly Lock randomGate = new();
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> operatingSystemLookup;
    private readonly Dictionary<(string Name, ushort Type), Task<SipDnsLookupResult>> inflight = [];
    private readonly Lock inflightGate = new();
    private readonly Dictionary<(SipTransportProtocol Protocol, IPEndPoint EndPoint), long> demoted = [];
    private readonly Lock demotedGate = new();
    private readonly CancellationTokenSource lifetime = new();
    private long coalescedLookups;
    private int disposed;

    /// <summary>Creates a resolver.</summary>
    /// <param name="options">The options, or null for the defaults.</param>
    /// <exception cref="ArgumentException">An option is out of range.</exception>
    public SipDnsResolver(SipDnsResolverOptions? options = null)
        : this(options ?? new SipDnsResolverOptions(), random: null, discover: null, operatingSystemLookup: null)
    {
    }

    /// <summary>Creates a resolver with test seams for randomness, name-server discovery, and the operating-system lookup.</summary>
    internal SipDnsResolver(
        SipDnsResolverOptions options,
        Random? random,
        Func<IReadOnlyList<IPEndPoint>>? discover,
        Func<string, CancellationToken, Task<IPAddress[]>>? operatingSystemLookup)
    {
        ArgumentNullException.ThrowIfNull(options);
        Validate(options);
        this.options = options;
        IReadOnlyList<IPEndPoint>? configured = options.NameServers is null
            ? null
            : options.NameServers.Select(server => server.Port == 0 ? new IPEndPoint(server.Address, SipNameServers.DnsPort) : server).ToArray();
        nameServers = new SipNameServers(configured, options.TimeProvider, discover);
        client = new SipDnsClient(nameServers, options.QueryTimeout, options.AttemptsPerServer, options.TimeProvider);
        cache = new SipDnsCache(options.MaxCacheEntries, options.TimeProvider);
        this.random = random ?? Random.Shared;
        this.operatingSystemLookup = operatingSystemLookup ?? (static (host, token) => Dns.GetHostAddressesAsync(host, token));
    }

    /// <summary>Gets the DNS client, for statistics.</summary>
    internal SipDnsClient Client => client;

    /// <summary>Gets the answer cache, for statistics.</summary>
    internal SipDnsCache Cache => cache;

    /// <summary>Gets the name servers in use.</summary>
    internal SipNameServers NameServers => nameServers;

    /// <summary>Gets the number of lookups that joined a query already in flight.</summary>
    internal long CoalescedLookups => Interlocked.Read(ref coalescedLookups);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SipTarget>> ResolveAsync(SipUri target, SipResolveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Scheme is not (SipUriScheme.Sip or SipUriScheme.Sips))
        {
            throw new SipResolutionException(SipResolutionFailure.UnsupportedUri, target.Host, $"Only sip and sips URIs can be resolved, not '{target.SchemeName}'.");
        }

        // TARGET is the maddr parameter when present, otherwise the host (RFC 3263 section 4).
        string host = string.IsNullOrEmpty(target.MaddrParameter) ? target.Host : target.MaddrParameter;
        return ResolveAsync(host, target.Port, target.Transport, target.Scheme == SipUriScheme.Sips, request, cancellationToken);
    }

    /// <summary>
    /// Resolves the parts of a URI: <c>sip:host:port;transport=x</c>, or <c>sips:</c> when <paramref name="sips"/> is true.
    /// Used for next hops that are not URIs (an outbound proxy given as a host name; RFC 3263 section 4) and by
    /// <see cref="ResolveAsync(SipUri, SipResolveRequest, CancellationToken)"/>.
    /// </summary>
    internal async ValueTask<IReadOnlyList<SipTarget>> ResolveAsync(string host, int? port, string? transport, bool sips, SipResolveRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(host);
        if (host.Length > 2 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        if (host.Length == 0)
        {
            throw new SipResolutionException(SipResolutionFailure.UnsupportedUri, host, "The URI has no host.");
        }

        if (port is { } explicitPort && (explicitPort < 1 || explicitPort > IPEndPoint.MaxPort))
        {
            throw new SipResolutionException(SipResolutionFailure.UnsupportedUri, host, $"Port {explicitPort} is out of range.");
        }

        bool secure = sips || request.Secure;
        List<SipTransportProtocol> available = AvailableTransports(request.Available, secure);
        if (available.Count == 0)
        {
            throw new SipResolutionException(SipResolutionFailure.NoUsableTransport, host, secure ? "TLS is required but not available." : "No transport is available.");
        }

        SipTransportProtocol? chosen = null;
        if (transport is not null)
        {
            chosen = ParseTransport(transport, secure, host);
            if (!available.Contains(chosen.Value))
            {
                throw new SipResolutionException(SipResolutionFailure.NoUsableTransport, host, $"Transport '{transport}' is not available.");
            }
        }

        List<SipTarget> targets;
        if (IPAddress.TryParse(host, out IPAddress? address))
        {
            // RFC 3263 section 4.2: a numeric host is contacted directly.
            SipTransportProtocol protocol = chosen ?? DefaultTransport(available, secure);
            targets = [CreateTarget(protocol, address, port ?? DefaultPortFor(protocol), host)];
        }
        else if (port is not null || chosen is not null || IsOperatingSystemOnly(host))
        {
            SipTransportProtocol protocol = chosen ?? DefaultTransport(available, secure);
            if (port is not null || IsOperatingSystemOnly(host))
            {
                targets = await AddressTargetsAsync(protocol, host, port ?? DefaultPortFor(protocol), host, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                targets = await SrvThenAddressAsync(protocol, host, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            targets = await NaptrAsync(host, available, secure, cancellationToken).ConfigureAwait(false);
        }

        targets = Deduplicate(targets);
        ApplyDemotion(targets);
        return targets;
    }

    /// <inheritdoc />
    public void ReportFailure(SipTarget target, TimeSpan? retryAfter)
    {
        ArgumentNullException.ThrowIfNull(target.EndPoint);
        TimeSpan duration = options.FailedTargetDemotion;
        if (retryAfter is { } after && after > duration)
        {
            duration = after > options.MaxTtl ? options.MaxTtl : after;
        }

        if (duration <= TimeSpan.Zero)
        {
            return;
        }

        TimeProvider time = options.TimeProvider;
        long now = time.GetTimestamp();
        long expiresAt = now + (long)(duration.TotalSeconds * time.TimestampFrequency);
        var key = (target.Protocol, target.EndPoint);
        lock (demotedGate)
        {
            if (!demoted.ContainsKey(key) && demoted.Count >= MaxDemotedTargets)
            {
                PruneDemoted(now, force: true);
            }

            demoted[key] = expiresAt;
        }
    }

    /// <summary>Cancels lookups in flight and stops accepting resolutions.</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            lifetime.Cancel();
            lifetime.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------ procedure steps

    private async Task<List<SipTarget>> NaptrAsync(string host, List<SipTransportProtocol> available, bool secure, CancellationToken cancellationToken)
    {
        SipDnsLookupResult naptr = await LookupAsync(host, SipDnsRecordType.Naptr, cancellationToken).ConfigureAwait(false);
        if (naptr.Status == SipDnsLookupStatus.Found)
        {
            List<(ushort Order, SipTransportProtocol Protocol, string Replacement)> rules = UsableNaptrRules(naptr.Records, available, secure);
            int index = 0;
            while (index < rules.Count)
            {
                ushort order = rules[index].Order;
                int end = index;
                while (end < rules.Count && rules[end].Order == order)
                {
                    end++;
                }

                var srvTasks = new Task<SrvOutcome>[end - index];
                for (int i = index; i < end; i++)
                {
                    srvTasks[i - index] = SrvAsync(rules[i].Protocol, rules[i].Replacement, host, naptr.Additionals, cancellationToken);
                }

                var targets = new List<SipTarget>();
                foreach (Task<SrvOutcome> task in srvTasks)
                {
                    targets.AddRange((await task.ConfigureAwait(false)).Targets);
                }

                if (targets.Count > 0)
                {
                    return targets;
                }

                index = end;
            }
        }

        // No usable NAPTR: SRV per transport (RFC 3263 section 4.1).
        var outcomes = new Task<SrvOutcome>[available.Count];
        for (int i = 0; i < available.Count; i++)
        {
            outcomes[i] = SrvAsync(available[i], ServiceName(available[i]) + host, host, [], cancellationToken);
        }

        var all = new List<SipTarget>();
        bool anyRecords = false;
        foreach (Task<SrvOutcome> task in outcomes)
        {
            SrvOutcome outcome = await task.ConfigureAwait(false);
            anyRecords |= outcome.Kind is SrvKind.Found or SrvKind.NotOffered;
            all.AddRange(outcome.Targets);
        }

        if (all.Count > 0)
        {
            return all;
        }

        if (anyRecords)
        {
            throw new SipResolutionException(SipResolutionFailure.NotFound, host, $"The SRV records of '{host}' lead to no reachable address.");
        }

        // No SRV: A/AAAA on the default port, UDP for sip and TLS for sips (RFC 3263 section 4.2).
        SipTransportProtocol protocol = DefaultTransport(available, secure);
        return await AddressTargetsAsync(protocol, host, DefaultPortFor(protocol), host, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<SipTarget>> SrvThenAddressAsync(SipTransportProtocol protocol, string host, CancellationToken cancellationToken)
    {
        SrvOutcome outcome = await SrvAsync(protocol, ServiceName(protocol) + host, host, [], cancellationToken).ConfigureAwait(false);
        if (outcome.Targets.Count > 0)
        {
            return outcome.Targets;
        }

        if (outcome.Kind is SrvKind.Found or SrvKind.NotOffered)
        {
            throw new SipResolutionException(SipResolutionFailure.NotFound, host, $"The SRV records of '{host}' lead to no reachable address.");
        }

        return await AddressTargetsAsync(protocol, host, DefaultPortFor(protocol), host, cancellationToken).ConfigureAwait(false);
    }

    private static List<(ushort Order, SipTransportProtocol Protocol, string Replacement)> UsableNaptrRules(IReadOnlyList<SipDnsRecord> records, List<SipTransportProtocol> available, bool secure)
    {
        var naptrs = new List<SipDnsNaptrRecord>(records.Count);
        foreach (SipDnsRecord record in records)
        {
            if (record is SipDnsNaptrRecord naptr)
            {
                naptrs.Add(naptr);
            }
        }

        // Stable sort by order, then preference (RFC 3403 section 4.1).
        naptrs = [.. naptrs.OrderBy(static r => r.Order).ThenBy(static r => r.Preference)];
        var rules = new List<(ushort, SipTransportProtocol, string)>();
        foreach (SipDnsNaptrRecord naptr in naptrs)
        {
            // SIP uses terminal "s" rules with an empty regexp and a replacement (RFC 3263 section 4.1).
            if (!naptr.Flags.Equals("s", StringComparison.OrdinalIgnoreCase) || naptr.Regexp.Length != 0 || naptr.Replacement == ".")
            {
                continue;
            }

            SipTransportProtocol protocol;
            if (naptr.Services.Equals("SIP+D2U", StringComparison.OrdinalIgnoreCase))
            {
                protocol = SipTransportProtocol.Udp;
            }
            else if (naptr.Services.Equals("SIP+D2T", StringComparison.OrdinalIgnoreCase))
            {
                protocol = SipTransportProtocol.Tcp;
            }
            else if (naptr.Services.Equals("SIPS+D2T", StringComparison.OrdinalIgnoreCase))
            {
                protocol = SipTransportProtocol.Tls;
            }
            else
            {
                // D2S (SCTP), D2W (WebSocket), and other services are not transports of this stack.
                continue;
            }

            // A sips URI keeps only SIPS services; a sip URI keeps SIPS when TLS is available (RFC 3263 section 4.1).
            if ((secure && protocol != SipTransportProtocol.Tls) || !available.Contains(protocol))
            {
                continue;
            }

            rules.Add((naptr.Order, protocol, naptr.Replacement));
        }

        return rules;
    }

    /// <summary>
    /// Looks up the SRV records at <paramref name="srvName"/> (from <paramref name="additionals"/> when a NAPTR response
    /// carried them), orders them, and expands each to its addresses.
    /// </summary>
    private async Task<SrvOutcome> SrvAsync(SipTransportProtocol protocol, string srvName, string domain, IReadOnlyList<SipDnsRecord> additionals, CancellationToken cancellationToken)
    {
        var srvRecords = new List<SipDnsSrvRecord>();
        foreach (SipDnsRecord record in additionals)
        {
            if (record is SipDnsSrvRecord srv && SipDnsMessage.NamesEqual(srv.Name, srvName))
            {
                srvRecords.Add(srv);
            }
        }

        IReadOnlyList<SipDnsRecord> addressSource = additionals;
        if (srvRecords.Count == 0)
        {
            SipDnsLookupResult lookup = await LookupAsync(srvName, SipDnsRecordType.Srv, cancellationToken).ConfigureAwait(false);
            if (lookup.Status != SipDnsLookupStatus.Found)
            {
                bool failed = lookup.Status is SipDnsLookupStatus.ServerFailure or SipDnsLookupStatus.Timeout;
                return new SrvOutcome(failed ? SrvKind.Failed : SrvKind.None, []);
            }

            foreach (SipDnsRecord record in lookup.Records)
            {
                if (record is SipDnsSrvRecord srv)
                {
                    srvRecords.Add(srv);
                }
            }

            addressSource = lookup.Additionals;
        }

        // RFC 2782: a single record with target "." means the service is decidedly not available.
        if (srvRecords.Count == 1 && srvRecords[0].Target == ".")
        {
            return new SrvOutcome(SrvKind.NotOffered, []);
        }

        srvRecords.RemoveAll(static srv => srv.Target == ".");
        List<SipDnsSrvRecord> ordered = OrderSrvRecords(srvRecords);

        // Expand every target concurrently, keeping the RFC 2782 order in the result.
        var expansions = new Task<List<SipTarget>>[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            SipDnsSrvRecord srv = ordered[i];
            List<IPAddress> known = AddressesFrom(addressSource, srv.Target);
            expansions[i] = known.Count > 0
                ? Task.FromResult(known.ConvertAll(address => CreateTarget(protocol, address, srv.Port, domain)))
                : ExpandSrvTargetAsync(protocol, srv, domain, cancellationToken);
        }

        var targets = new List<SipTarget>();
        foreach (Task<List<SipTarget>> expansion in expansions)
        {
            targets.AddRange(await expansion.ConfigureAwait(false));
        }

        return new SrvOutcome(SrvKind.Found, targets);
    }

    private async Task<List<SipTarget>> ExpandSrvTargetAsync(SipTransportProtocol protocol, SipDnsSrvRecord srv, string domain, CancellationToken cancellationToken)
    {
        AddressOutcome addresses = await LookupAddressesAsync(srv.Target, cancellationToken).ConfigureAwait(false);

        // A target whose addresses cannot be found is skipped; the others are still tried.
        return addresses.Addresses.ConvertAll(address => CreateTarget(protocol, address, srv.Port, domain));
    }

    private async Task<List<SipTarget>> AddressTargetsAsync(SipTransportProtocol protocol, string host, int port, string domain, CancellationToken cancellationToken)
    {
        AddressOutcome outcome = await LookupAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        if (outcome.Addresses.Count == 0)
        {
            SipResolutionFailure failure = outcome.Status switch
            {
                SipDnsLookupStatus.Timeout => SipResolutionFailure.Timeout,
                SipDnsLookupStatus.ServerFailure => SipResolutionFailure.ServerFailure,
                _ => SipResolutionFailure.NotFound
            };
            throw new SipResolutionException(failure, host, $"No address found for '{host}' ({outcome.Status}).");
        }

        return outcome.Addresses.ConvertAll(address => CreateTarget(protocol, address, port, domain));
    }

    // ------------------------------------------------------------------ address lookups

    private async Task<AddressOutcome> LookupAddressesAsync(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return new AddressOutcome(SipDnsLookupStatus.Found, [literal]);
        }

        if (!options.OperatingSystemAddressLookup && !IsOperatingSystemOnly(host))
        {
            Task<SipDnsLookupResult> a = LookupAsync(host, SipDnsRecordType.A, cancellationToken);
            Task<SipDnsLookupResult> aaaa = LookupAsync(host, SipDnsRecordType.Aaaa, cancellationToken);
            SipDnsLookupResult v4 = await a.ConfigureAwait(false);
            SipDnsLookupResult v6 = await aaaa.ConfigureAwait(false);
            if (v4.Status != SipDnsLookupStatus.NoNameServers || v6.Status != SipDnsLookupStatus.NoNameServers)
            {
                var addresses = new List<IPAddress>(v4.Records.Count + v6.Records.Count);
                AddAddresses(addresses, v4.Records);
                AddAddresses(addresses, v6.Records);
                SipDnsLookupStatus status = addresses.Count > 0 ? SipDnsLookupStatus.Found : Worse(v4.Status, v6.Status);
                return new AddressOutcome(status, addresses);
            }

            // Without name servers the operating system is the only way left.
        }

        SipDnsLookupResult os = await LookupAsync(host, OperatingSystemAddressKey, cancellationToken, token => OperatingSystemLookupAsync(host, token)).ConfigureAwait(false);
        var found = new List<IPAddress>(os.Records.Count);
        AddAddresses(found, os.Records);
        return new AddressOutcome(found.Count > 0 ? SipDnsLookupStatus.Found : os.Status, found);
    }

    private async Task<SipDnsLookupResult> OperatingSystemLookupAsync(string host, CancellationToken cancellationToken)
    {
        TimeSpan negativeTtl = options.OperatingSystemAddressTtl < options.MaxNegativeTtl ? options.OperatingSystemAddressTtl : options.MaxNegativeTtl;
        try
        {
            IPAddress[] addresses = await operatingSystemLookup(host, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                return new SipDnsLookupResult(SipDnsLookupStatus.NoData, [], [], negativeTtl);
            }

            var records = new SipDnsRecord[addresses.Length];
            for (int i = 0; i < addresses.Length; i++)
            {
                IPAddress address = addresses[i].IsIPv4MappedToIPv6 ? addresses[i].MapToIPv4() : addresses[i];
                records[i] = new SipDnsAddressRecord(host, (uint)options.OperatingSystemAddressTtl.TotalSeconds, address);
            }

            return new SipDnsLookupResult(SipDnsLookupStatus.Found, records, [], options.OperatingSystemAddressTtl);
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            return new SipDnsLookupResult(exception.SocketErrorCode == SocketError.NoData ? SipDnsLookupStatus.NoData : SipDnsLookupStatus.NameError, [], [], negativeTtl);
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.TryAgain)
        {
            return SipDnsLookupResult.Failure(SipDnsLookupStatus.Timeout);
        }
        catch (SocketException)
        {
            return SipDnsLookupResult.Failure(SipDnsLookupStatus.ServerFailure);
        }
        catch (ArgumentException)
        {
            // Names the operating system refuses (too long, invalid characters).
            return SipDnsLookupResult.Failure(SipDnsLookupStatus.InvalidName);
        }
    }

    private static void AddAddresses(List<IPAddress> addresses, IReadOnlyList<SipDnsRecord> records)
    {
        foreach (SipDnsRecord record in records)
        {
            if (record is SipDnsAddressRecord address && !addresses.Contains(address.Address))
            {
                addresses.Add(address.Address);
            }
        }
    }

    private static List<IPAddress> AddressesFrom(IReadOnlyList<SipDnsRecord> additionals, string name)
    {
        // IPv4 first, then IPv6, matching the order of addresses looked up through DNS.
        var addresses = new List<IPAddress>();
        foreach (SipDnsRecord record in additionals)
        {
            if (record is SipDnsAddressRecord { Type: SipDnsRecordType.A } address && SipDnsMessage.NamesEqual(address.Name, name) && !addresses.Contains(address.Address))
            {
                addresses.Add(address.Address);
            }
        }

        foreach (SipDnsRecord record in additionals)
        {
            if (record is SipDnsAddressRecord { Type: SipDnsRecordType.Aaaa } address && SipDnsMessage.NamesEqual(address.Name, name) && !addresses.Contains(address.Address))
            {
                addresses.Add(address.Address);
            }
        }

        return addresses;
    }

    private static SipDnsLookupStatus Worse(SipDnsLookupStatus a, SipDnsLookupStatus b)
    {
        // A definite negative from one family beats a failure of the other only when both are negative.
        if (a is SipDnsLookupStatus.Timeout || b is SipDnsLookupStatus.Timeout)
        {
            return SipDnsLookupStatus.Timeout;
        }

        if (a is SipDnsLookupStatus.ServerFailure || b is SipDnsLookupStatus.ServerFailure)
        {
            return SipDnsLookupStatus.ServerFailure;
        }

        return a == SipDnsLookupStatus.NameError || b == SipDnsLookupStatus.NameError ? SipDnsLookupStatus.NameError : SipDnsLookupStatus.NoData;
    }

    // ------------------------------------------------------------------ cached, coalesced lookups

    private Task<SipDnsLookupResult> LookupAsync(string name, SipDnsRecordType type, CancellationToken cancellationToken)
    {
        return LookupAsync(name, (ushort)type, cancellationToken, token => QueryFollowingAliasesAsync(name, type, token));
    }

    private async Task<SipDnsLookupResult> LookupAsync(string name, ushort type, CancellationToken cancellationToken, Func<CancellationToken, Task<SipDnsLookupResult>> query)
    {
        if (cache.TryGet(name, type, out SipDnsLookupResult cached))
        {
            return cached;
        }

        var key = (Normalize(name), type);
        Task<SipDnsLookupResult>? running;
        TaskCompletionSource<SipDnsLookupResult>? owner = null;
        lock (inflightGate)
        {
            if (inflight.TryGetValue(key, out running))
            {
                Interlocked.Increment(ref coalescedLookups);
            }
            else
            {
                owner = new TaskCompletionSource<SipDnsLookupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                running = owner.Task;
                inflight[key] = running;
            }
        }

        if (owner is not null)
        {
            // The query runs on the resolver's lifetime, not the first caller's token, so a caller that gives up does
            // not fail the others waiting on it.
            _ = RunLookupAsync(name, type, key, owner, query);
        }

        return await running.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunLookupAsync(string name, ushort type, (string, ushort) key, TaskCompletionSource<SipDnsLookupResult> owner, Func<CancellationToken, Task<SipDnsLookupResult>> query)
    {
        SipDnsLookupResult result;
        try
        {
            CancellationToken token;
            try
            {
                token = lifetime.Token;
            }
            catch (ObjectDisposedException)
            {
                token = new CancellationToken(canceled: true);
            }

            result = await query(token).ConfigureAwait(false);
            if (result.IsCacheable)
            {
                cache.Set(name, type, result, result.TimeToLive);
            }
        }
        catch (OperationCanceledException)
        {
            result = SipDnsLookupResult.Failure(SipDnsLookupStatus.Timeout);
        }
        catch (Exception)
        {
            // The client never throws for network or protocol errors; anything else must not strand the waiters.
            result = SipDnsLookupResult.Failure(SipDnsLookupStatus.ServerFailure);
        }

        lock (inflightGate)
        {
            inflight.Remove(key);
        }

        owner.SetResult(result);
    }

    /// <summary>
    /// Queries <paramref name="name"/> and follows CNAME aliases, within one response and across new queries, up to
    /// <see cref="MaxAliasHops"/> hops.
    /// </summary>
    private async Task<SipDnsLookupResult> QueryFollowingAliasesAsync(string name, SipDnsRecordType type, CancellationToken cancellationToken)
    {
        string current = name;
        TimeSpan chainTtl = options.MaxTtl;
        int hops = 0;
        while (true)
        {
            SipDnsQueryResult query = await client.QueryAsync(current, type, cancellationToken).ConfigureAwait(false);
            switch (query.Status)
            {
                case SipDnsQueryStatus.Timeout:
                    return SipDnsLookupResult.Failure(SipDnsLookupStatus.Timeout);
                case SipDnsQueryStatus.ServerFailure:
                    return SipDnsLookupResult.Failure(SipDnsLookupStatus.ServerFailure);
                case SipDnsQueryStatus.NoNameServers:
                    return SipDnsLookupResult.Failure(SipDnsLookupStatus.NoNameServers);
                case SipDnsQueryStatus.InvalidName:
                    return SipDnsLookupResult.Failure(SipDnsLookupStatus.InvalidName);
            }

            SipDnsMessage response = query.Response!;
            bool advanced = false;
            while (true)
            {
                List<SipDnsRecord>? matching = null;
                foreach (SipDnsRecord record in response.Answers)
                {
                    if (record.Type == type && SipDnsMessage.NamesEqual(record.Name, current))
                    {
                        (matching ??= []).Add(record);
                    }
                }

                if (matching is not null)
                {
                    TimeSpan ttl = chainTtl;
                    foreach (SipDnsRecord record in matching)
                    {
                        ttl = Min(ttl, TimeSpan.FromSeconds(record.TimeToLive));
                    }

                    var additionals = new List<SipDnsRecord>();
                    foreach (SipDnsRecord record in response.Additionals)
                    {
                        if (record.Type is SipDnsRecordType.Srv or SipDnsRecordType.A or SipDnsRecordType.Aaaa)
                        {
                            additionals.Add(record);
                            ttl = Min(ttl, TimeSpan.FromSeconds(record.TimeToLive));
                        }
                    }

                    return new SipDnsLookupResult(SipDnsLookupStatus.Found, matching, additionals, ttl);
                }

                SipDnsCnameRecord? alias = null;
                foreach (SipDnsRecord record in response.Answers)
                {
                    if (record is SipDnsCnameRecord cname && SipDnsMessage.NamesEqual(cname.Name, current))
                    {
                        alias = cname;
                        break;
                    }
                }

                if (alias is null)
                {
                    break;
                }

                if (++hops > MaxAliasHops)
                {
                    return SipDnsLookupResult.Failure(SipDnsLookupStatus.ServerFailure);
                }

                chainTtl = Min(chainTtl, TimeSpan.FromSeconds(alias.TimeToLive));
                current = alias.CanonicalName;
                advanced = true;
            }

            TimeSpan? negativeTtl = NegativeTtl(response);
            if (response.ResponseCode == SipDnsResponseCode.NameError)
            {
                return new SipDnsLookupResult(SipDnsLookupStatus.NameError, [], [], Min(chainTtl, negativeTtl ?? TimeSpan.Zero));
            }

            if (advanced && negativeTtl is null)
            {
                // The server stopped at an alias without saying the target has no data: ask for the target.
                continue;
            }

            return new SipDnsLookupResult(SipDnsLookupStatus.NoData, [], [], Min(chainTtl, negativeTtl ?? TimeSpan.Zero));
        }
    }

    /// <summary>
    /// The negative-caching TTL of a response: the smaller of the authority SOA record's TTL and its MINIMUM field
    /// (RFC 2308 section 5), capped by <see cref="SipDnsResolverOptions.MaxNegativeTtl"/>; null without an SOA record.
    /// </summary>
    private TimeSpan? NegativeTtl(SipDnsMessage response)
    {
        foreach (SipDnsRecord record in response.Authorities)
        {
            if (record is SipDnsSoaRecord soa)
            {
                uint seconds = Math.Min(soa.TimeToLive, soa.Minimum);
                return Min(TimeSpan.FromSeconds(seconds), options.MaxNegativeTtl);
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ ordering

    /// <summary>
    /// Orders SRV records by ascending priority and, within a priority, by the RFC 2782 weighted random selection: zero
    /// weights first, a random number in [0, sum of weights], the first record whose running sum reaches it, repeated
    /// over the remaining records.
    /// </summary>
    internal List<SipDnsSrvRecord> OrderSrvRecords(List<SipDnsSrvRecord> records)
    {
        var result = new List<SipDnsSrvRecord>(records.Count);
        if (records.Count == 0)
        {
            return result;
        }

        List<SipDnsSrvRecord> byPriority = [.. records.OrderBy(static r => r.Priority)];
        int start = 0;
        var pool = new List<SipDnsSrvRecord>();
        while (start < byPriority.Count)
        {
            ushort priority = byPriority[start].Priority;
            int end = start;
            pool.Clear();
            for (; end < byPriority.Count && byPriority[end].Priority == priority; end++)
            {
                if (byPriority[end].Weight == 0)
                {
                    pool.Add(byPriority[end]);
                }
            }

            for (int i = start; i < end; i++)
            {
                if (byPriority[i].Weight != 0)
                {
                    pool.Add(byPriority[i]);
                }
            }

            while (pool.Count > 0)
            {
                int sum = 0;
                foreach (SipDnsSrvRecord record in pool)
                {
                    sum += record.Weight;
                }

                int pick;
                lock (randomGate)
                {
                    pick = random.Next(0, sum + 1);
                }

                int running = 0;
                int chosen = pool.Count - 1;
                for (int i = 0; i < pool.Count; i++)
                {
                    running += pool[i].Weight;
                    if (running >= pick)
                    {
                        chosen = i;
                        break;
                    }
                }

                result.Add(pool[chosen]);
                pool.RemoveAt(chosen);
            }

            start = end;
        }

        return result;
    }

    private void ApplyDemotion(List<SipTarget> targets)
    {
        if (targets.Count < 2)
        {
            return;
        }

        long now = options.TimeProvider.GetTimestamp();
        List<SipTarget>? failed = null;
        lock (demotedGate)
        {
            if (demoted.Count == 0)
            {
                return;
            }

            PruneDemoted(now, force: false);
            for (int i = 0; i < targets.Count; i++)
            {
                if (demoted.ContainsKey((targets[i].Protocol, targets[i].EndPoint)))
                {
                    (failed ??= []).Add(targets[i]);
                    targets.RemoveAt(i--);
                }
            }
        }

        if (failed is not null)
        {
            // Failed targets go last, keeping their relative order (pj/sip_resolve.c:367-403).
            targets.AddRange(failed);
        }
    }

    private void PruneDemoted(long now, bool force)
    {
        List<(SipTransportProtocol, IPEndPoint)>? expired = null;
        (SipTransportProtocol, IPEndPoint) soonest = default;
        long soonestExpiry = long.MaxValue;
        foreach (((SipTransportProtocol, IPEndPoint) key, long expiresAt) in demoted)
        {
            if (expiresAt <= now)
            {
                (expired ??= []).Add(key);
            }
            else if (expiresAt < soonestExpiry)
            {
                soonestExpiry = expiresAt;
                soonest = key;
            }
        }

        if (expired is not null)
        {
            foreach ((SipTransportProtocol, IPEndPoint) key in expired)
            {
                demoted.Remove(key);
            }
        }
        else if (force && soonestExpiry != long.MaxValue)
        {
            demoted.Remove(soonest);
        }
    }

    // ------------------------------------------------------------------ helpers

    private List<SipTransportProtocol> AvailableTransports(IReadOnlyList<SipTransportProtocol>? requested, bool secure)
    {
        var available = new List<SipTransportProtocol>(3);
        foreach (SipTransportProtocol protocol in options.TransportPreference)
        {
            if ((requested is null || requested.Contains(protocol)) && (!secure || protocol == SipTransportProtocol.Tls))
            {
                available.Add(protocol);
            }
        }

        // Transports the caller has but the preference list leaves out still count, after the preferred ones.
        if (requested is not null)
        {
            foreach (SipTransportProtocol protocol in requested)
            {
                if (protocol is SipTransportProtocol.Udp or SipTransportProtocol.Tcp or SipTransportProtocol.Tls && !available.Contains(protocol) && (!secure || protocol == SipTransportProtocol.Tls))
                {
                    available.Add(protocol);
                }
            }
        }

        return available;
    }

    private static SipTransportProtocol ParseTransport(string transport, bool secure, string host)
    {
        SipTransportProtocol protocol;
        if (transport.Equals("udp", StringComparison.OrdinalIgnoreCase))
        {
            if (secure)
            {
                // RFC 3261 section 26.2.2: sips cannot use UDP.
                throw new SipResolutionException(SipResolutionFailure.NoUsableTransport, host, "A sips URI cannot use transport=udp.");
            }

            protocol = SipTransportProtocol.Udp;
        }
        else if (transport.Equals("tcp", StringComparison.OrdinalIgnoreCase))
        {
            // sips with transport=tcp means TLS over TCP (RFC 3261 section 26.2.2).
            protocol = secure ? SipTransportProtocol.Tls : SipTransportProtocol.Tcp;
        }
        else if (transport.Equals("tls", StringComparison.OrdinalIgnoreCase))
        {
            // transport=tls is deprecated (RFC 3261 section 26.2.2) but common.
            protocol = SipTransportProtocol.Tls;
        }
        else
        {
            throw new SipResolutionException(SipResolutionFailure.NoUsableTransport, host, $"Transport '{transport}' is not supported.");
        }

        return protocol;
    }

    private static SipTransportProtocol DefaultTransport(List<SipTransportProtocol> available, bool secure)
    {
        if (secure)
        {
            return SipTransportProtocol.Tls;
        }

        return available.Contains(SipTransportProtocol.Udp) ? SipTransportProtocol.Udp : available[0];
    }

    private static int DefaultPortFor(SipTransportProtocol protocol) => protocol == SipTransportProtocol.Tls ? DefaultTlsPort : DefaultPort;

    private static string ServiceName(SipTransportProtocol protocol) => protocol switch
    {
        SipTransportProtocol.Udp => "_sip._udp.",
        SipTransportProtocol.Tcp => "_sip._tcp.",
        _ => "_sips._tcp."
    };

    private static SipTarget CreateTarget(SipTransportProtocol protocol, IPAddress address, int port, string domain)
    {
        return new SipTarget(protocol, new IPEndPoint(address, port), protocol == SipTransportProtocol.Tls ? domain : null, domain);
    }

    /// <summary>
    /// True for names that skip NAPTR and SRV and go to the operating system: single-label names and <c>.local</c>
    /// (multicast DNS) names (SIPSorcery does the same, <c>ss/core/DNS/SIPDns.cs:129-136</c>).
    /// </summary>
    private static bool IsOperatingSystemOnly(string host)
    {
        ReadOnlySpan<char> name = host.EndsWith('.') ? host.AsSpan(0, host.Length - 1) : host.AsSpan();
        return !name.Contains('.') || name.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    private static List<SipTarget> Deduplicate(List<SipTarget> targets)
    {
        if (targets.Count < 2)
        {
            return targets;
        }

        var seen = new HashSet<(SipTransportProtocol, IPEndPoint)>(targets.Count);
        var unique = new List<SipTarget>(targets.Count);
        foreach (SipTarget target in targets)
        {
            if (seen.Add((target.Protocol, target.EndPoint)))
            {
                unique.Add(target);
            }
        }

        return unique;
    }

    private static string Normalize(string name)
    {
        ReadOnlySpan<char> span = name.Length > 1 && name[^1] == '.' ? name.AsSpan(0, name.Length - 1) : name.AsSpan();
        return span.ToString().ToLowerInvariant();
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static void Validate(SipDnsResolverOptions options)
    {
        ArgumentNullException.ThrowIfNull(options.TimeProvider, nameof(options.TimeProvider));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.QueryTimeout, TimeSpan.Zero, nameof(options.QueryTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.AttemptsPerServer, 1, nameof(options.AttemptsPerServer));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.AttemptsPerServer, 10, nameof(options.AttemptsPerServer));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.OperatingSystemAddressTtl, TimeSpan.Zero, nameof(options.OperatingSystemAddressTtl));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxTtl, TimeSpan.Zero, nameof(options.MaxTtl));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxNegativeTtl, TimeSpan.Zero, nameof(options.MaxNegativeTtl));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.FailedTargetDemotion, TimeSpan.Zero, nameof(options.FailedTargetDemotion));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxCacheEntries, 1, nameof(options.MaxCacheEntries));
        ArgumentNullException.ThrowIfNull(options.TransportPreference, nameof(options.TransportPreference));
        if (options.TransportPreference.Count == 0)
        {
            throw new ArgumentException("At least one transport is required.", nameof(options.TransportPreference));
        }

        var seen = new HashSet<SipTransportProtocol>();
        foreach (SipTransportProtocol protocol in options.TransportPreference)
        {
            if (protocol is not (SipTransportProtocol.Udp or SipTransportProtocol.Tcp or SipTransportProtocol.Tls) || !seen.Add(protocol))
            {
                throw new ArgumentException($"Transport preference contains an unknown or repeated transport '{protocol}'.", nameof(options.TransportPreference));
            }
        }

        if (options.NameServers is { } servers)
        {
            foreach (IPEndPoint? server in servers)
            {
                if (server is null)
                {
                    throw new ArgumentException("Name servers cannot contain null.", nameof(options.NameServers));
                }
            }
        }
    }

    private enum SrvKind
    {
        Found,
        NotOffered,
        None,
        Failed
    }

    private readonly record struct SrvOutcome(SrvKind Kind, List<SipTarget> Targets);

    private readonly record struct AddressOutcome(SipDnsLookupStatus Status, List<IPAddress> Addresses);
}
