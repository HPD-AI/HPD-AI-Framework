using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace HPD.Media.Sip.Tests.Dns;

/// <summary>
/// What the fake server does with one query instead of answering from its zone.
/// </summary>
/// <param name="Reply">The bytes to send, or null to answer from the zone.</param>
/// <param name="Drop">True to send nothing (a silent server).</param>
/// <param name="SendFirst">Datagrams sent before the reply (spoofing tests).</param>
/// <param name="Delay">A wait before replying.</param>
/// <param name="FromOtherPort">True to send <see cref="Reply"/> from a different socket (wrong source port).</param>
internal sealed record FakeDnsAction(byte[]? Reply = null, bool Drop = false, byte[][]? SendFirst = null, TimeSpan Delay = default, bool FromOtherPort = false);

/// <summary>
/// An authoritative-and-recursive DNS server on loopback UDP and TCP (same port) for the resolver tests, modelled on
/// libre's mock (<c>re/test/mock/dnssrv.c:126-365</c>). It answers from a zone, follows CNAMEs, adds SRV and address
/// records to the additional section, returns NXDOMAIN or NODATA with an SOA, and truncates UDP responses that exceed
/// the client's advertised payload size (512 without EDNS). <see cref="Behavior"/> overrides any query.
/// </summary>
internal sealed class FakeDnsServer : IAsyncDisposable
{
    private readonly Socket udp;
    private readonly Socket tcp;
    private readonly Socket otherPort;
    private readonly CancellationTokenSource stop = new();
    private readonly Task udpLoop;
    private readonly Task tcpLoop;
    private readonly List<FakeRecord> zone = [];
    private readonly Lock zoneGate = new();

    private FakeDnsServer(Socket udp, Socket tcp)
    {
        this.udp = udp;
        this.tcp = tcp;
        EndPoint = (IPEndPoint)udp.LocalEndPoint!;
        otherPort = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        otherPort.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        udpLoop = Task.Run(UdpLoopAsync);
        tcpLoop = Task.Run(TcpLoopAsync);
    }

    /// <summary>Gets the UDP and TCP endpoint.</summary>
    public IPEndPoint EndPoint { get; }

    /// <summary>Gets every query received, in order.</summary>
    public ConcurrentQueue<FakeDnsQuery> Queries { get; } = new();

    /// <summary>Gets or sets an override for queries; returning null answers from the zone.</summary>
    public Func<FakeDnsQuery, FakeDnsAction?>? Behavior { get; set; }

    /// <summary>Gets or sets a value indicating whether NAPTR and SRV answers carry SRV and address records in the additional section.</summary>
    public bool IncludeAdditionals { get; set; }

    /// <summary>Gets or sets a value indicating whether negative answers carry an SOA record.</summary>
    public bool IncludeSoa { get; set; } = true;

    /// <summary>Gets or sets the SOA MINIMUM and TTL of negative answers.</summary>
    public uint NegativeTtl { get; set; } = 60;

    /// <summary>Gets or sets a value indicating whether responses use name compression.</summary>
    public bool Compress { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether queries with an OPT record get FORMERR (a pre-EDNS server).</summary>
    public bool RejectEdns { get; set; }

    /// <summary>Starts a server on a free loopback port bound for both UDP and TCP.</summary>
    public static FakeDnsServer Start()
    {
        for (int attempt = 0; ; attempt++)
        {
            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                tcp.Bind(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)udp.LocalEndPoint!).Port));
                tcp.Listen(16);
                return new FakeDnsServer(udp, tcp);
            }
            catch (SocketException) when (attempt < 20)
            {
                udp.Dispose();
                tcp.Dispose();
            }
        }
    }

    /// <summary>Adds records to the zone.</summary>
    public void Add(params FakeRecord[] records)
    {
        lock (zoneGate)
        {
            zone.AddRange(records);
        }
    }

    /// <summary>Removes every record from the zone.</summary>
    public void ClearZone()
    {
        lock (zoneGate)
        {
            zone.Clear();
        }
    }

    /// <summary>Counts the queries received for a name and type.</summary>
    public int Count(string name, ushort type) => Queries.Count(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase) && q.Type == type);

    /// <summary>Builds the zone answer for a query.</summary>
    public byte[] Answer(FakeDnsQuery query)
    {
        if (RejectEdns && query.HasOpt)
        {
            return FakeDnsWire.Response(query, rcode: 1, compress: Compress);
        }

        List<FakeRecord> snapshot;
        lock (zoneGate)
        {
            snapshot = [.. zone];
        }

        var answers = new List<FakeRecord>();
        string current = query.Name;
        for (int hops = 0; hops < 16; hops++)
        {
            var matching = snapshot.Where(r => NameIs(r.Name, current) && r.Type == query.Type).ToList();
            if (matching.Count > 0)
            {
                answers.AddRange(matching);
                break;
            }

            FakeRecord? alias = snapshot.FirstOrDefault(r => NameIs(r.Name, current) && r is FakeCname);
            if (alias is not FakeCname cname)
            {
                break;
            }

            answers.Add(cname);
            current = cname.Target;
        }

        if (answers.Any(r => r.Type == query.Type))
        {
            var additional = new List<FakeRecord>();
            if (IncludeAdditionals)
            {
                foreach (FakeRecord record in answers)
                {
                    if (record is FakeNaptr naptr)
                    {
                        foreach (FakeSrv srv in snapshot.OfType<FakeSrv>().Where(s => NameIs(s.Name, naptr.Replacement)))
                        {
                            additional.Add(srv);
                            additional.AddRange(snapshot.OfType<FakeAddress>().Where(a => NameIs(a.Name, srv.Target)));
                        }
                    }
                    else if (record is FakeSrv srv)
                    {
                        additional.AddRange(snapshot.OfType<FakeAddress>().Where(a => NameIs(a.Name, srv.Target)));
                    }
                }
            }

            return FakeDnsWire.Response(query, answers: answers, additional: additional.Distinct(), compress: Compress, includeOpt: query.HasOpt);
        }

        bool exists = snapshot.Any(r => NameIs(r.Name, current));
        FakeRecord[] soa = IncludeSoa ? [new FakeSoa(ApexOf(current), NegativeTtl, NegativeTtl)] : [];
        return FakeDnsWire.Response(query, rcode: exists ? 0 : 3, answers: answers, authority: soa, compress: Compress, includeOpt: query.HasOpt);
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        udp.Dispose();
        tcp.Dispose();
        otherPort.Dispose();
        try
        {
            await Task.WhenAll(udpLoop, tcpLoop).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        stop.Dispose();
    }

    private static bool NameIs(string a, string b) => string.Equals(a.TrimEnd('.'), b.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    private static string ApexOf(string name)
    {
        string[] labels = name.TrimEnd('.').Split('.');
        return labels.Length <= 2 ? name : string.Join('.', labels[^2..]);
    }

    private async Task UdpLoopAsync()
    {
        byte[] buffer = new byte[65536];
        while (!stop.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await udp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token).ConfigureAwait(false);
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            var source = (IPEndPoint)received.RemoteEndPoint;
            FakeDnsQuery? query = FakeDnsWire.ParseQuery(buffer.AsSpan(0, received.ReceivedBytes), tcp: false, source);
            if (query is null)
            {
                continue;
            }

            Queries.Enqueue(query);
            _ = Task.Run(() => ReplyUdpAsync(query));
        }
    }

    private async Task ReplyUdpAsync(FakeDnsQuery query)
    {
        try
        {
            FakeDnsAction? action = Behavior?.Invoke(query);
            if (action?.Delay > TimeSpan.Zero)
            {
                await Task.Delay(action.Delay, stop.Token).ConfigureAwait(false);
            }

            if (action?.Drop == true)
            {
                return;
            }

            foreach (byte[] datagram in action?.SendFirst ?? [])
            {
                await udp.SendToAsync(datagram, SocketFlags.None, query.Source).ConfigureAwait(false);
            }

            byte[] reply = action?.Reply ?? Answer(query);
            int limit = query.HasOpt ? Math.Max((int)query.OptPayloadSize, 512) : 512;
            if (action?.Reply is null && reply.Length > limit)
            {
                reply = FakeDnsWire.Response(query, truncated: true, includeOpt: query.HasOpt);
            }

            Socket sender = action?.FromOtherPort == true ? otherPort : udp;
            await sender.SendToAsync(reply, SocketFlags.None, query.Source).ConfigureAwait(false);
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task TcpLoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            Socket connection;
            try
            {
                connection = await tcp.AcceptAsync(stop.Token).ConfigureAwait(false);
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            _ = Task.Run(() => ServeTcpAsync(connection));
        }
    }

    private async Task ServeTcpAsync(Socket connection)
    {
        using (connection)
        {
            byte[] prefix = new byte[2];
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    if (!await ReadExactlyAsync(connection, prefix).ConfigureAwait(false))
                    {
                        return;
                    }

                    byte[] message = new byte[BinaryPrimitives.ReadUInt16BigEndian(prefix)];
                    if (!await ReadExactlyAsync(connection, message).ConfigureAwait(false))
                    {
                        return;
                    }

                    FakeDnsQuery? query = FakeDnsWire.ParseQuery(message, tcp: true, (IPEndPoint)connection.RemoteEndPoint!);
                    if (query is null)
                    {
                        return;
                    }

                    Queries.Enqueue(query);
                    FakeDnsAction? action = Behavior?.Invoke(query);
                    if (action?.Delay > TimeSpan.Zero)
                    {
                        await Task.Delay(action.Delay, stop.Token).ConfigureAwait(false);
                    }

                    if (action?.Drop == true)
                    {
                        continue;
                    }

                    byte[] reply = action?.Reply ?? Answer(query);
                    byte[] framed = new byte[reply.Length + 2];
                    BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)reply.Length);
                    reply.CopyTo(framed, 2);
                    await connection.SendAsync(framed, SocketFlags.None, stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private async Task<bool> ReadExactlyAsync(Socket socket, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, stop.Token).ConfigureAwait(false);
            if (count == 0)
            {
                return false;
            }

            read += count;
        }

        return true;
    }
}
