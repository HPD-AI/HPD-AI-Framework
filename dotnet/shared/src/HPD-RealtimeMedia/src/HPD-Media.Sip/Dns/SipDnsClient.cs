#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace HPD.Media.Sip;

/// <summary>
/// The outcome of a DNS query across all name servers.
/// </summary>
internal enum SipDnsQueryStatus
{
    /// <summary>A server answered with NOERROR (possibly without data) or NXDOMAIN; see the response.</summary>
    Answered = 0,

    /// <summary>Every server that answered reported SERVFAIL, REFUSED, NOTIMP, or FORMERR, or sent unusable data.</summary>
    ServerFailure = 1,

    /// <summary>No server answered in time.</summary>
    Timeout = 2,

    /// <summary>There are no name servers to query.</summary>
    NoNameServers = 3,

    /// <summary>The name is not a valid domain name.</summary>
    InvalidName = 4
}

/// <summary>
/// The result of <see cref="SipDnsClient.QueryAsync"/>.
/// </summary>
/// <param name="Status">The outcome.</param>
/// <param name="Response">The accepted response when <paramref name="Status"/> is <see cref="SipDnsQueryStatus.Answered"/>.</param>
/// <param name="Server">The server that sent the response.</param>
internal readonly record struct SipDnsQueryResult(SipDnsQueryStatus Status, SipDnsMessage? Response, IPEndPoint? Server);

/// <summary>
/// A stub DNS client for the record types .NET cannot query (NAPTR, SRV): UDP with EDNS(0), TCP when a response is
/// truncated, retries across several name servers.
/// </summary>
/// <remarks>
/// <para>
/// Each attempt uses a new UDP socket on an ephemeral port chosen by the operating system and a new random message
/// identifier (RFC 5452 section 9.2). A response is accepted only when it comes from the queried server's address and
/// port, is a response with the query's identifier and opcode, and echoes the question (name ignoring case, type,
/// class); anything else is ignored and the client keeps waiting until the attempt times out (RFC 5452 section 4).
/// Malformed datagrams are ignored the same way, so a bad response can delay but never break a query.
/// </para>
/// <para>
/// Retries go round the servers: attempt 1 on each server in order, then attempt 2, and so on (resolv.conf(5)
/// semantics). A truncated UDP response (TC=1) is retried over TCP on the same server (RFC 7766 section 5; libre only
/// decodes TC, <c>re/dns/hdr.c:82</c>, and pjsip discards it, <c>pjutil/resolver.c:2762-2772</c>). SERVFAIL moves to
/// the next server (<c>re/dns/client.c:273-280</c>); REFUSED, NOTIMP, and transport errors take the server out of the
/// remaining attempts. FORMERR, NOTIMP, or BADVERS to a query with EDNS repeats it without the OPT record
/// (RFC 6891 section 7).
/// </para>
/// </remarks>
internal sealed class SipDnsClient
{
    private const int UdpReceiveBufferLength = 65536;
    private const int QueryBufferLength = SipDnsMessage.HeaderLength + SipDnsMessage.MaxNameLength + 4 + 11 + 2;

    private readonly SipNameServers nameServers;
    private readonly TimeSpan queryTimeout;
    private readonly int attemptsPerServer;
    private readonly TimeProvider timeProvider;
    private readonly ushort ednsPayloadSize;

    private long queriesSent;
    private long responsesIgnored;
    private long truncatedResponses;
    private long timeouts;

    /// <summary>Creates the client.</summary>
    /// <param name="nameServers">The servers to query.</param>
    /// <param name="queryTimeout">How long each attempt waits for a response.</param>
    /// <param name="attemptsPerServer">How many times each server is tried.</param>
    /// <param name="timeProvider">The clock for attempt timeouts.</param>
    /// <param name="ednsPayloadSize">The EDNS UDP payload size to advertise.</param>
    public SipDnsClient(SipNameServers nameServers, TimeSpan queryTimeout, int attemptsPerServer, TimeProvider timeProvider, ushort ednsPayloadSize = SipDnsMessage.DefaultEdnsPayloadSize)
    {
        ArgumentNullException.ThrowIfNull(nameServers);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(queryTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptsPerServer, 1);
        this.nameServers = nameServers;
        this.queryTimeout = queryTimeout;
        this.attemptsPerServer = attemptsPerServer;
        this.timeProvider = timeProvider;
        this.ednsPayloadSize = ednsPayloadSize;
    }

    /// <summary>Gets the number of queries sent, UDP and TCP.</summary>
    public long QueriesSent => Interlocked.Read(ref queriesSent);

    /// <summary>Gets the number of datagrams ignored: wrong source, malformed, wrong identifier or question.</summary>
    public long ResponsesIgnored => Interlocked.Read(ref responsesIgnored);

    /// <summary>Gets the number of truncated UDP responses retried over TCP.</summary>
    public long TruncatedResponses => Interlocked.Read(ref truncatedResponses);

    /// <summary>Gets the number of attempts that timed out.</summary>
    public long Timeouts => Interlocked.Read(ref timeouts);

    /// <summary>
    /// Queries <paramref name="name"/> for <paramref name="type"/> records. Never throws for network or protocol
    /// errors; only <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public async Task<SipDnsQueryResult> QueryAsync(string name, SipDnsRecordType type, CancellationToken cancellationToken)
    {
        if (!IsValidName(name))
        {
            return new SipDnsQueryResult(SipDnsQueryStatus.InvalidName, null, null);
        }

        IReadOnlyList<IPEndPoint> servers = nameServers.Current;
        if (servers.Count == 0)
        {
            return new SipDnsQueryResult(SipDnsQueryStatus.NoNameServers, null, null);
        }

        var excluded = new bool[servers.Count];
        var withoutEdns = new bool[servers.Count];
        bool sawFailure = false;
        for (int attempt = 0; attempt < attemptsPerServer; attempt++)
        {
            bool anyTried = false;
            for (int i = 0; i < servers.Count; i++)
            {
                if (excluded[i])
                {
                    continue;
                }

                anyTried = true;
                ServerOutcome outcome = await QueryServerAsync(servers[i], name, type, !withoutEdns[i], cancellationToken).ConfigureAwait(false);
                if (outcome.Kind == OutcomeKind.EdnsRejected)
                {
                    withoutEdns[i] = true;
                    outcome = await QueryServerAsync(servers[i], name, type, edns: false, cancellationToken).ConfigureAwait(false);
                }

                switch (outcome.Kind)
                {
                    case OutcomeKind.Answer:
                        return new SipDnsQueryResult(SipDnsQueryStatus.Answered, outcome.Response, servers[i]);
                    case OutcomeKind.ServerFailure:
                        sawFailure = true;
                        break;
                    case OutcomeKind.Refused:
                    case OutcomeKind.EdnsRejected:
                        sawFailure = true;
                        excluded[i] = true;
                        break;
                    case OutcomeKind.TransportError:
                        excluded[i] = true;
                        break;
                    case OutcomeKind.Timeout:
                        break;
                }
            }

            if (!anyTried)
            {
                break;
            }
        }

        nameServers.Invalidate();
        return new SipDnsQueryResult(sawFailure ? SipDnsQueryStatus.ServerFailure : SipDnsQueryStatus.Timeout, null, null);
    }

    private async Task<ServerOutcome> QueryServerAsync(IPEndPoint server, string name, SipDnsRecordType type, bool edns, CancellationToken cancellationToken)
    {
        ushort id = (ushort)RandomNumberGenerator.GetInt32(0, 0x10000);
        SipDnsMessage query = SipDnsMessage.CreateQuery(id, name, type, edns ? ednsPayloadSize : null);
        byte[] queryBuffer = ArrayPool<byte>.Shared.Rent(QueryBufferLength + 2);
        try
        {
            // Two leading octets hold the TCP length prefix (RFC 1035 section 4.2.2); UDP sends from offset 2.
            if (!query.TryEncode(queryBuffer.AsSpan(2, QueryBufferLength), out int queryLength))
            {
                return new ServerOutcome(OutcomeKind.ServerFailure, null);
            }

            BinaryPrimitives.WriteUInt16BigEndian(queryBuffer, (ushort)queryLength);
            SipDnsMessage? response;
            using (var timeout = new CancellationTokenSource(queryTimeout, timeProvider))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
            {
                try
                {
                    response = await ExchangeUdpAsync(server, queryBuffer.AsMemory(2, queryLength), id, name, type, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Increment(ref timeouts);
                    return new ServerOutcome(OutcomeKind.Timeout, null);
                }
                catch (SocketException)
                {
                    // ICMP unreachable (reported as a reset on Windows), no route, or no address family support.
                    return new ServerOutcome(OutcomeKind.TransportError, null);
                }
            }

            if (response.Truncated)
            {
                Interlocked.Increment(ref truncatedResponses);
                using var timeout = new CancellationTokenSource(queryTimeout, timeProvider);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                try
                {
                    response = await ExchangeTcpAsync(server, queryBuffer.AsMemory(0, queryLength + 2), id, name, type, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Increment(ref timeouts);
                    return new ServerOutcome(OutcomeKind.Timeout, null);
                }
                catch (SocketException)
                {
                    return new ServerOutcome(OutcomeKind.TransportError, null);
                }
                catch (IOException)
                {
                    return new ServerOutcome(OutcomeKind.TransportError, null);
                }

                if (response is null)
                {
                    return new ServerOutcome(OutcomeKind.ServerFailure, null);
                }
            }

            return Classify(response, edns);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(queryBuffer);
        }
    }

    private static ServerOutcome Classify(SipDnsMessage response, bool edns)
    {
        switch (response.ResponseCode)
        {
            case SipDnsResponseCode.NoError:
            case SipDnsResponseCode.NameError:
                return new ServerOutcome(OutcomeKind.Answer, response);
            case SipDnsResponseCode.FormatError:
            case SipDnsResponseCode.NotImplemented:
            case SipDnsResponseCode.BadVersion:
                return new ServerOutcome(edns ? OutcomeKind.EdnsRejected : OutcomeKind.Refused, null);
            case SipDnsResponseCode.Refused:
                return new ServerOutcome(OutcomeKind.Refused, null);
            default:
                return new ServerOutcome(OutcomeKind.ServerFailure, null);
        }
    }

    private async Task<SipDnsMessage> ExchangeUdpAsync(IPEndPoint server, ReadOnlyMemory<byte> query, ushort id, string name, SipDnsRecordType type, CancellationToken cancellationToken)
    {
        using var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(server.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        SocketAddress serverAddress = server.Serialize();
        var from = new SocketAddress(server.AddressFamily);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(UdpReceiveBufferLength);
        try
        {
            Interlocked.Increment(ref queriesSent);
            await socket.SendToAsync(query, SocketFlags.None, serverAddress, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                int received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, from, cancellationToken).ConfigureAwait(false);
                if (!SameEndPoint(from, serverAddress)
                    || !SipDnsMessage.TryDecode(buffer.AsSpan(0, received), out SipDnsMessage? response)
                    || !IsResponseTo(response, id, name, type))
                {
                    Interlocked.Increment(ref responsesIgnored);
                    continue;
                }

                return response;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<SipDnsMessage?> ExchangeTcpAsync(IPEndPoint server, ReadOnlyMemory<byte> framedQuery, ushort id, string name, SipDnsRecordType type, CancellationToken cancellationToken)
    {
        using var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(server, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref queriesSent);
        int sent = 0;
        while (sent < framedQuery.Length)
        {
            int count = await socket.SendAsync(framedQuery[sent..], SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return null;
            }

            sent += count;
        }

        byte[] prefix = ArrayPool<byte>.Shared.Rent(2);
        int length;
        try
        {
            if (!await ReceiveExactlyAsync(socket, prefix.AsMemory(0, 2), cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            length = BinaryPrimitives.ReadUInt16BigEndian(prefix);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(prefix);
        }

        if (length < SipDnsMessage.HeaderLength)
        {
            return null;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            if (!await ReceiveExactlyAsync(socket, buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false)
                || !SipDnsMessage.TryDecode(buffer.AsSpan(0, length), out SipDnsMessage? response)
                || !IsResponseTo(response, id, name, type))
            {
                return null;
            }

            return response;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async ValueTask<bool> ReceiveExactlyAsync(Socket socket, Memory<byte> destination, CancellationToken cancellationToken)
    {
        int received = 0;
        while (received < destination.Length)
        {
            int count = await socket.ReceiveAsync(destination[received..], SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return false;
            }

            received += count;
        }

        return true;
    }

    /// <summary>
    /// Checks that <paramref name="response"/> answers the query: QR set, same identifier, standard query opcode, and the
    /// question echoed. Error responses without a question section are accepted, since some servers omit it.
    /// </summary>
    internal static bool IsResponseTo(SipDnsMessage response, ushort id, string name, SipDnsRecordType type)
    {
        if (!response.IsResponse || response.Id != id || response.Opcode != 0)
        {
            return false;
        }

        if (response.Questions.Count == 0)
        {
            return response.ResponseCode is SipDnsResponseCode.FormatError or SipDnsResponseCode.ServerFailure or SipDnsResponseCode.NotImplemented or SipDnsResponseCode.Refused or SipDnsResponseCode.BadVersion;
        }

        if (response.Questions.Count != 1)
        {
            return false;
        }

        SipDnsQuestion question = response.Questions[0];
        return question.Type == type && question.Class == SipDnsMessage.InternetClass && SipDnsMessage.NamesEqual(question.Name, name);
    }

    /// <summary>Compares the port and address of two socket addresses of the same family (sockaddr_in and sockaddr_in6 layouts).</summary>
    private static bool SameEndPoint(SocketAddress received, SocketAddress expected)
    {
        if (received.Family != expected.Family)
        {
            return false;
        }

        int addressOffset = expected.Family == AddressFamily.InterNetworkV6 ? 8 : 4;
        int addressLength = expected.Family == AddressFamily.InterNetworkV6 ? 16 : 4;
        if (received.Size < addressOffset + addressLength || expected.Size < addressOffset + addressLength)
        {
            return false;
        }

        if (received[2] != expected[2] || received[3] != expected[3])
        {
            return false;
        }

        for (int i = addressOffset; i < addressOffset + addressLength; i++)
        {
            if (received[i] != expected[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidName(string name)
    {
        Span<byte> wire = stackalloc byte[SipDnsMessage.MaxNameLength];
        return name.Length > 0 && SipDnsMessage.TryEncodeName(name, wire, out _);
    }

    private enum OutcomeKind
    {
        Answer,
        ServerFailure,
        Refused,
        EdnsRejected,
        TransportError,
        Timeout
    }

    private readonly record struct ServerOutcome(OutcomeKind Kind, SipDnsMessage? Response);
}
