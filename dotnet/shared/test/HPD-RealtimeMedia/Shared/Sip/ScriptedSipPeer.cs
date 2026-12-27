#nullable enable

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using HPD.Media.RtpTransport;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Sip;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.Tests.Shared.Sip;

// The type and its namespace share a name.
using RtpTransport = HPD.Media.RtpTransport.RtpTransport;

/// <summary>Options of a <see cref="ScriptedSipPeer"/>.</summary>
internal sealed record ScriptedSipPeerOptions
{
    /// <summary>Gets the local address the SIP socket binds; the default is every IPv4 interface.</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Any;

    /// <summary>Gets the SIP port, or 0 for any free port.</summary>
    public int Port { get; init; }

    /// <summary>Gets the address written in Via and Contact, or null for the bind address (loopback for a wildcard bind).</summary>
    public IPAddress? AdvertisedAddress { get; init; }

    /// <summary>Gets the user part of Contact and of From when an invite names none.</summary>
    public string UserName { get; init; } = "hpd";

    /// <summary>Gets T1, the round-trip estimate (RFC 3261 section 17.1.1.1); the default is 500 ms.</summary>
    public TimeSpan T1 { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Gets T2, the maximum retransmission interval of non-INVITE requests and INVITE responses; the default is 4 s.</summary>
    public TimeSpan T2 { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Gets the User-Agent header value.</summary>
    public string UserAgent { get; init; } = "HPD-ScriptedSipPeer";

    /// <summary>Gets a callback for every message sent (true) or received (false), for test diagnostics.</summary>
    public Action<bool, SipWireMessage, IPEndPoint>? Trace { get; init; }

    /// <summary>
    /// Gets a value indicating whether the peer only records what it receives (<see cref="ScriptedSipPeer.Captured"/>) and
    /// answers nothing on its own: no 100 Trying, no retransmission absorption, no dialog handling. Tests then script every
    /// message with the raw builders and <see cref="ScriptedSipPeer.SendRawAsync(ReadOnlyMemory{byte}, IPEndPoint)"/>.
    /// </summary>
    public bool Manual { get; init; }
}

/// <summary>The media side of a call a <see cref="ScriptedSipPeer"/> places or answers.</summary>
internal sealed record ScriptedMediaOptions
{
    /// <summary>Gets the SIP media options (codecs, SDES, rtcp-mux, latching, ...).</summary>
    public SipMediaOptions Media { get; init; } = new();

    /// <summary>Gets the address the RTP port pair binds.</summary>
    public IPAddress Bind { get; init; } = IPAddress.Any;

    /// <summary>Gets the address advertised in SDP, or null for the bind address (or the routed interface for a wildcard bind).</summary>
    public IPAddress? Advertised { get; init; }

    /// <summary>Gets the RTP port range, or null for any free pair.</summary>
    public UdpPortRange? Ports { get; init; }

    /// <summary>Gets a sink for decoded inbound audio, or null to read it from the session.</summary>
    public IAudioFrameViewSink? Inbound { get; init; }
}

/// <summary>What a <see cref="ScriptedSipPeer"/> places as UAC.</summary>
internal sealed record ScriptedInvite
{
    /// <summary>Gets the address every request of the dialog is sent to (an outbound proxy, RFC 3261 section 8.1.2).</summary>
    public required IPEndPoint Proxy { get; init; }

    /// <summary>Gets the Request-URI, such as <c>sip:echo@127.0.0.1:5060</c>.</summary>
    public required string RequestUri { get; init; }

    /// <summary>Gets the From user, or null for <see cref="ScriptedSipPeerOptions.UserName"/>; PBXs pick the endpoint by it.</summary>
    public string? FromUser { get; init; }

    /// <summary>Gets a value indicating whether the INVITE carries no SDP: the peer offers in its 2xx and the answer goes in the ACK.</summary>
    public bool OfferLess { get; init; }

    /// <summary>Gets the media.</summary>
    public ScriptedMediaOptions Media { get; init; } = new();

    /// <summary>Gets how long to wait for a final response after the first provisional one; the default is 30 s.</summary>
    public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>How a <see cref="ScriptedSipPeer"/> answers an incoming INVITE as UAS.</summary>
internal sealed record ScriptedAnswer
{
    /// <summary>Gets the media.</summary>
    public ScriptedMediaOptions Media { get; init; } = new();

    /// <summary>Gets the delay between 180 Ringing and 200 OK.</summary>
    public TimeSpan RingTime { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets a value indicating whether a 183 Session Progress with the answer is sent before the 200 (early media).</summary>
    public bool EarlyMedia { get; init; }

    /// <summary>Gets a value indicating whether the 200 after early media repeats the SDP (false: the 200 has no body).</summary>
    public bool RepeatSdpInFinal { get; init; } = true;
}

/// <summary>A final error response to an INVITE.</summary>
internal sealed class ScriptedSipException(int statusCode, string reason) : Exception($"SIP {statusCode} {reason}")
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// A scripted SIP user agent over raw UDP for interop tests: places calls (UAC) and answers them (UAS) with the
/// minimal RFC 3261 transaction behavior real PBXs need, with SDP from <see cref="SipSdpNegotiator"/> and media through
/// <see cref="SipRtpMedia"/>.
/// </summary>
/// <remarks>
/// <para>
/// This is a test harness, not the library's SIP stack: no authentication, no REGISTER, no TCP/TLS, no forking, no
/// DNS (RFC 3263), no PRACK, one call leg per dialog. Every request of a dialog goes to one fixed address, the
/// outbound proxy (RFC 3261 section 8.1.2): for calls it places, the PBX's published port; for calls it answers, the
/// address the INVITE came from. A PBX in a container advertises a Contact on its container network that the host
/// cannot route to, so the Request-URI and Route set follow RFC 3261 section 12.2.1.1 while the datagram goes to the proxy.
/// </para>
/// <para>
/// Transactions: INVITE client (17.1.1: retransmitted at T1 doubling until any response, Timer B at 64*T1, ACK for
/// 3xx-6xx in the transaction and for every 2xx, retransmissions included, by the UA), non-INVITE client (17.1.2:
/// T1 doubling capped at T2, Timer F), INVITE server (100 Trying at once, 2xx retransmitted at T1 doubling to T2 until
/// the ACK, 13.3.1.4; a retransmitted INVITE gets the latest response again), non-INVITE server (a retransmitted
/// request gets the same response). Responses go to the source address and port of the request (RFC 3581 rport;
/// received and rport are stamped on the top Via).
/// </para>
/// </remarks>
internal sealed partial class ScriptedSipPeer : IAsyncDisposable
{
    private readonly ScriptedSipPeerOptions options;
    private readonly Socket socket;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task receiveLoop;
    private readonly ConcurrentDictionary<string, ClientTransaction> clientTransactions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ServerTransaction> serverTransactions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ScriptedSipCall> dialogs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SentAck> sentAcks = new(StringComparer.Ordinal);
    private readonly Channel<IncomingInvite> incoming = Channel.CreateUnbounded<IncomingInvite>();
    private long invitesSent;
    private long inviteRetransmissions;
    private long finalResponseRetransmissions;
    private long acksSent;

    private ScriptedSipPeer(ScriptedSipPeerOptions options, Socket socket)
    {
        this.options = options;
        this.socket = socket;
        IPEndPoint local = (IPEndPoint)socket.LocalEndPoint!;
        IPAddress advertised = options.AdvertisedAddress ??
            (local.Address.Equals(IPAddress.Any) ? IPAddress.Loopback : local.Address.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : local.Address);
        LocalEndPoint = local;
        AdvertisedEndPoint = new IPEndPoint(advertised, local.Port);
        receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>Gets the bound SIP endpoint.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Gets the endpoint written in Via and Contact.</summary>
    public IPEndPoint AdvertisedEndPoint { get; }

    /// <summary>Gets the options.</summary>
    public ScriptedSipPeerOptions Options => options;

    /// <summary>Gets how many INVITE transmissions were sent, first transmissions and retransmissions.</summary>
    public long InviteTransmissions => Interlocked.Read(ref invitesSent);

    /// <summary>Gets how many INVITE retransmissions Timer A caused.</summary>
    public long InviteRetransmissions => Interlocked.Read(ref inviteRetransmissions);

    /// <summary>Gets how many 2xx retransmissions to INVITEs were sent while waiting for the ACK.</summary>
    public long FinalResponseRetransmissions => Interlocked.Read(ref finalResponseRetransmissions);

    /// <summary>Gets how many ACKs were sent, retransmitted ones included.</summary>
    public long AcksSent => Interlocked.Read(ref acksSent);

    /// <summary>Binds the SIP socket and starts receiving.</summary>
    public static ScriptedSipPeer Start(ScriptedSipPeerOptions? options = null)
    {
        options ??= new ScriptedSipPeerOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.T1, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.T2, options.T1);
        var socket = new Socket(options.BindAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(options.BindAddress, options.Port));
            return new ScriptedSipPeer(options, socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Places a call: INVITE, provisional responses (early media from 183 SDP), 2xx, ACK, media start.</summary>
    /// <exception cref="ScriptedSipException">The INVITE got a final error response.</exception>
    /// <exception cref="TimeoutException">Timer B fired, or no final response came within <see cref="ScriptedInvite.AnswerTimeout"/>.</exception>
    public async Task<ScriptedSipCall> InviteAsync(ScriptedInvite invite, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invite);
        var call = ScriptedSipCall.CreateOutgoing(this, invite);
        try
        {
            await call.RunInviteAsync(invite, cancellationToken).ConfigureAwait(false);
            return call;
        }
        catch
        {
            await call.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Waits for the next new INVITE and answers it: 180 Ringing, optionally 183 with SDP, then 200 OK with the answer
    /// (or, for an INVITE without SDP, with an offer whose answer comes in the ACK), retransmitted until the ACK.
    /// </summary>
    public async Task<ScriptedSipCall> AcceptNextCallAsync(ScriptedAnswer answer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(answer);
        IncomingInvite next = await incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var call = ScriptedSipCall.CreateIncoming(this, next.Request, next.Source, next.Transaction);
        try
        {
            await call.RunAnswerAsync(answer, cancellationToken).ConfigureAwait(false);
            return call;
        }
        catch
        {
            await call.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Sends an OPTIONS request and returns the final response, or null when none came within the timeout.</summary>
    public async Task<SipWireMessage?> PingAsync(IPEndPoint target, string requestUri, string fromUser, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        SipWireMessage request = SipWireMessage.Request("OPTIONS", requestUri);
        AddVia(request, SipWireMessage.NewBranch());
        request.Add("Max-Forwards", "70");
        request.Add("From", $"<sip:{fromUser}@{SipWireMessage.FormatHost(AdvertisedEndPoint.Address)}>;tag={SipWireMessage.NewToken()}");
        request.Add("To", $"<{requestUri}>");
        request.Add("Call-ID", SipWireMessage.NewToken(12) + "@hpd");
        request.Add("CSeq", "1 OPTIONS");
        request.Add("Contact", ContactHeader);
        request.Add("Accept", "application/sdp");
        request.Add("User-Agent", options.UserAgent);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            return await SendNonInviteAsync(request, target, timeoutSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (ScriptedSipCall call in dialogs.Values.Distinct())
        {
            await call.DisposeAsync().ConfigureAwait(false);
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        socket.Dispose();
        try
        {
            await receiveLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        stopping.Dispose();
    }

    internal string ContactHeader =>
        $"<sip:{options.UserName}@{SipWireMessage.FormatHost(AdvertisedEndPoint.Address)}:{AdvertisedEndPoint.Port.ToString(CultureInfo.InvariantCulture)}>";

    internal string LocalHostPort =>
        $"{SipWireMessage.FormatHost(AdvertisedEndPoint.Address)}:{AdvertisedEndPoint.Port.ToString(CultureInfo.InvariantCulture)}";

    internal void AddVia(SipWireMessage request, string branch) =>
        request.Add("Via", $"SIP/2.0/UDP {LocalHostPort};branch={branch};rport");

    internal void RegisterDialog(ScriptedSipCall call, string key) => dialogs[key] = call;

    internal void UnregisterDialog(string key) => dialogs.TryRemove(key, out _);

    internal void RegisterAck(string inviteBranch, SipWireMessage ack, IPEndPoint target) => sentAcks[inviteBranch] = new SentAck(ack.ToBytes(), target);

    internal async Task SendAsync(SipWireMessage message, IPEndPoint target)
    {
        options.Trace?.Invoke(true, message, target);
        if (message.IsRequest && message.Method == "ACK")
        {
            Interlocked.Increment(ref acksSent);
        }

        await SendBytesAsync(message.ToBytes(), target).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs an INVITE client transaction (RFC 3261 section 17.1.1): retransmits at T1 doubling until a response,
    /// reports each provisional response, and returns the final one. Error finals are ACKed here (17.1.1.3); 2xx
    /// ACKs are the caller's (13.2.2.4).
    /// </summary>
    internal async Task<SipWireMessage> SendInviteAsync(
        SipWireMessage invite,
        IPEndPoint target,
        Func<SipWireMessage, Task> onProvisional,
        TimeSpan answerTimeout,
        CancellationToken cancellationToken)
    {
        string branch = invite.TopVia!.Branch!;
        var transaction = new ClientTransaction("INVITE");
        clientTransactions[branch] = transaction;
        try
        {
            byte[] bytes = invite.ToBytes();
            options.Trace?.Invoke(true, invite, target);
            await SendBytesAsync(bytes, target).ConfigureAwait(false);
            Interlocked.Increment(ref invitesSent);

            TimeSpan interval = options.T1;
            DateTime nextRetransmit = DateTime.UtcNow + interval;
            DateTime timerB = DateTime.UtcNow + (64 * options.T1);
            bool proceeding = false;
            DateTime answerDeadline = DateTime.MaxValue;
            while (true)
            {
                DateTime now = DateTime.UtcNow;
                if (proceeding && now >= answerDeadline)
                {
                    throw new TimeoutException($"No final response to the INVITE within {answerTimeout.TotalSeconds:0} s.");
                }

                // Timer A before Timer B: a late wake that finds both due still sends the retransmission that was due first.
                if (!proceeding && now >= nextRetransmit && nextRetransmit < timerB)
                {
                    // Timer A (RFC 3261 section 17.1.1.2): retransmit and double the interval until a response arrives. The next
                    // deadline counts from this one's, not from the wake: a clock that wakes late would otherwise add its lateness to
                    // every interval and push the last retransmission past Timer B.
                    options.Trace?.Invoke(true, invite, target);
                    await SendBytesAsync(bytes, target).ConfigureAwait(false);
                    Interlocked.Increment(ref invitesSent);
                    Interlocked.Increment(ref inviteRetransmissions);
                    nextRetransmit += interval + interval;
                    interval += interval;
                }

                if (!proceeding && now >= timerB)
                {
                    throw new TimeoutException($"Timer B: no response to the INVITE within 64*T1 ({(64 * options.T1).TotalSeconds:0.#} s).");
                }

                DateTime until = proceeding ? answerDeadline : (nextRetransmit < timerB ? nextRetransmit : timerB);
                TimeSpan wait = until - DateTime.UtcNow;
                SipWireMessage? response = await transaction.ReadAsync(wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(1), cancellationToken).ConfigureAwait(false);
                if (response is null)
                {
                    continue;
                }

                if (response.StatusCode < 200)
                {
                    if (!proceeding)
                    {
                        proceeding = true;
                        answerDeadline = DateTime.UtcNow + answerTimeout;
                    }

                    await onProvisional(response).ConfigureAwait(false);
                    continue;
                }

                if (response.StatusCode >= 300)
                {
                    SipWireMessage ack = BuildNon2xxAck(invite, response);
                    await SendAsync(ack, target).ConfigureAwait(false);
                    sentAcks[branch] = new SentAck(ack.ToBytes(), target);
                }

                return response;
            }
        }
        finally
        {
            clientTransactions.TryRemove(branch, out _);
        }
    }

    /// <summary>Runs a non-INVITE client transaction (RFC 3261 section 17.1.2) and returns the final response.</summary>
    internal async Task<SipWireMessage> SendNonInviteAsync(SipWireMessage request, IPEndPoint target, CancellationToken cancellationToken)
    {
        string branch = request.TopVia!.Branch!;
        var transaction = new ClientTransaction(request.Method!);
        clientTransactions[branch] = transaction;
        try
        {
            byte[] bytes = request.ToBytes();
            options.Trace?.Invoke(true, request, target);
            await SendBytesAsync(bytes, target).ConfigureAwait(false);
            TimeSpan interval = options.T1;
            DateTime timerF = DateTime.UtcNow + (64 * options.T1);
            bool proceeding = false;
            while (true)
            {
                TimeSpan remaining = timerF - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException($"Timer F: no final response to {request.Method} within 64*T1.");
                }

                SipWireMessage? response = await transaction.ReadAsync(Min(interval, remaining), cancellationToken).ConfigureAwait(false);
                if (response is null)
                {
                    // Timer E: T1 doubling capped at T2; after a provisional response, every T2 (17.1.2.2).
                    options.Trace?.Invoke(true, request, target);
                    await SendBytesAsync(bytes, target).ConfigureAwait(false);
                    interval = proceeding ? options.T2 : Min(interval + interval, options.T2);
                    continue;
                }

                if (response.StatusCode < 200)
                {
                    proceeding = true;
                    interval = options.T2;
                    continue;
                }

                return response;
            }
        }
        finally
        {
            clientTransactions.TryRemove(branch, out _);
        }
    }

    /// <summary>Builds a response to a request (RFC 3261 section 8.2.6): Via (stamped), From, To (tagged), Call-ID, CSeq copied.</summary>
    internal static SipWireMessage BuildResponse(SipWireMessage request, IPEndPoint source, int status, string reason, string? toTag)
    {
        SipWireMessage response = SipWireMessage.Response(status, reason);
        bool first = true;
        foreach (string via in request.GetAll("Via"))
        {
            response.Add("Via", first ? StampVia(via, source) : via);
            first = false;
        }

        response.Add("From", request.Get("From")!);
        string to = request.Get("To")!;
        if (toTag is not null && SipNameAddress.Parse(to).Tag is null && status > 100)
        {
            to += ";tag=" + toTag;
        }

        response.Add("To", to);
        response.Add("Call-ID", request.CallId);
        response.Add("CSeq", request.Get("CSeq")!);
        return response;
    }

    internal ServerTransaction? FindServerTransaction(string key) => serverTransactions.TryGetValue(key, out ServerTransaction? found) ? found : null;

    internal void RememberResponse(SipWireMessage request, SipWireMessage response, IPEndPoint target)
    {
        string key = ServerKey(request);
        ServerTransaction transaction = serverTransactions.GetOrAdd(key, _ => new ServerTransaction(request.Method!));
        transaction.LastResponse = response.ToBytes();
        transaction.Target = target;
    }

    internal void CountFinalRetransmission() => Interlocked.Increment(ref finalResponseRetransmissions);

    internal static string ServerKey(SipWireMessage request)
    {
        // RFC 3261 section 17.2.3: branch + sent-by + method; ACK matches its INVITE's transaction.
        SipVia via = request.TopVia!;
        string method = request.Method == "ACK" ? "INVITE" : request.Method!;
        return $"{via.Branch}|{via.Host}:{via.Port}|{method}";
    }

    internal static string DialogKey(string callId, string localTag) => callId + "|" + localTag;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static string StampVia(string via, IPEndPoint source)
    {
        // RFC 3261 section 18.2.1 (received) and RFC 3581 section 4 (rport): the response goes back to the source.
        if (!SipVia.TryParse(via, out SipVia? parsed))
        {
            return via;
        }

        string stamped = via;
        if (parsed!.HasRport && parsed.Rport is null)
        {
            stamped = ReplaceFlag(stamped, "rport", "rport=" + source.Port.ToString(CultureInfo.InvariantCulture));
        }

        if (parsed.Received is null && (parsed.HasRport || !parsed.Host.Equals(source.Address.ToString(), StringComparison.OrdinalIgnoreCase)))
        {
            stamped += ";received=" + source.Address;
        }

        return stamped;
    }

    private static string ReplaceFlag(string via, string flag, string replacement)
    {
        string[] parts = via.Split(';');
        for (int i = 1; i < parts.Length; i++)
        {
            if (parts[i].Trim().Equals(flag, StringComparison.OrdinalIgnoreCase))
            {
                parts[i] = replacement;
            }
        }

        return string.Join(';', parts);
    }

    private SipWireMessage BuildNon2xxAck(SipWireMessage invite, SipWireMessage response)
    {
        // RFC 3261 section 17.1.1.3: same Request-URI, top Via, From, Call-ID, CSeq number; To from the response.
        SipWireMessage ack = SipWireMessage.Request("ACK", invite.RequestUri!);
        ack.Add("Via", invite.Get("Via")!);
        ack.Add("Max-Forwards", "70");
        ack.Add("From", invite.Get("From")!);
        ack.Add("To", response.Get("To")!);
        ack.Add("Call-ID", invite.CallId);
        ack.Add("CSeq", invite.CSeqNumber.ToString(CultureInfo.InvariantCulture) + " ACK");
        foreach (string route in invite.GetAll("Route"))
        {
            ack.Add("Route", route);
        }

        return ack;
    }

    private async Task SendBytesAsync(byte[] bytes, IPEndPoint target)
    {
        try
        {
            await socket.SendToAsync(bytes, SocketFlags.None, target).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
            // UDP: a send to an unreachable address is lost like any datagram; retransmission timers handle it.
        }
    }

    private async Task ReceiveLoopAsync()
    {
        byte[] buffer = new byte[65535];
        EndPoint any = new IPEndPoint(options.BindAddress.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!stopping.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // ICMP port unreachable reported on the socket (Windows); keep receiving.
                continue;
            }

            var source = (IPEndPoint)received.RemoteEndPoint;
            if (source.Address.IsIPv4MappedToIPv6)
            {
                source = new IPEndPoint(source.Address.MapToIPv4(), source.Port);
            }

            bool parsed = SipWireMessage.TryParse(buffer.AsSpan(0, received.ReceivedBytes), out SipWireMessage? message, out _);
            Capture(buffer.AsSpan(0, received.ReceivedBytes), parsed ? message : null, source);
            if (!parsed)
            {
                continue;
            }

            options.Trace?.Invoke(false, message!, source);
            if (options.Manual)
            {
                continue;
            }

            try
            {
                if (message!.IsRequest)
                {
                    await HandleRequestAsync(message, source).ConfigureAwait(false);
                }
                else
                {
                    await HandleResponseAsync(message).ConfigureAwait(false);
                }
            }
            catch (Exception) when (!stopping.IsCancellationRequested)
            {
                // A message the harness cannot process must not stop the loop; the test sees the missing effect.
            }
        }
    }

    private async Task HandleResponseAsync(SipWireMessage response)
    {
        string? branch = response.TopVia?.Branch;
        if (branch is null)
        {
            return;
        }

        if (clientTransactions.TryGetValue(branch, out ClientTransaction? transaction) &&
            transaction.Method.Equals(response.CSeqMethod, StringComparison.OrdinalIgnoreCase))
        {
            transaction.Deliver(response);
            return;
        }

        // A retransmitted final response after the transaction ended: re-send the ACK (13.2.2.4 for 2xx, 17.1.1.2 for errors).
        if (response.CSeqMethod == "INVITE" && response.StatusCode >= 200 && sentAcks.TryGetValue(branch, out SentAck? ack))
        {
            Interlocked.Increment(ref acksSent);
            await SendBytesAsync(ack.Bytes, ack.Target).ConfigureAwait(false);
        }
    }

    private async Task HandleRequestAsync(SipWireMessage request, IPEndPoint source)
    {
        if (request.TopVia?.Branch is null)
        {
            return;
        }

        string key = ServerKey(request);
        if (request.Method == "ACK")
        {
            // ACK to an error response belongs to the INVITE transaction; ACK to a 2xx is a new transaction the dialog takes.
            if (FindDialog(request) is { } ackCall)
            {
                ackCall.OnAck(request);
            }

            if (serverTransactions.TryGetValue(key, out ServerTransaction? errorTransaction))
            {
                errorTransaction.Acked = true;
            }

            return;
        }

        if (serverTransactions.TryGetValue(key, out ServerTransaction? existing))
        {
            // A retransmitted request: the latest response again (17.2.1, 17.2.2).
            if (existing.LastResponse is { } last && existing.Target is { } target)
            {
                await SendBytesAsync(last, target).ConfigureAwait(false);
            }

            return;
        }

        var transaction = new ServerTransaction(request.Method!);
        serverTransactions[key] = transaction;
        switch (request.Method)
        {
            case "INVITE":
                // 100 Trying at once (17.2.1) so the client stops retransmitting.
                SipWireMessage trying = BuildResponse(request, source, 100, "Trying", toTag: null);
                transaction.LastResponse = trying.ToBytes();
                transaction.Target = source;
                await SendAsync(trying, source).ConfigureAwait(false);
                if (request.ToTag is null)
                {
                    await incoming.Writer.WriteAsync(new IncomingInvite(request, source, transaction)).ConfigureAwait(false);
                }
                else if (FindDialog(request) is { } dialog)
                {
                    _ = Task.Run(() => dialog.OnReInviteAsync(request, source, transaction));
                }
                else
                {
                    await RespondAsync(request, source, 481, "Call/Transaction Does Not Exist").ConfigureAwait(false);
                }

                break;

            case "BYE":
                if (FindDialog(request) is { } byeCall)
                {
                    await RespondAsync(request, source, 200, "OK").ConfigureAwait(false);
                    byeCall.OnRemoteBye();
                }
                else
                {
                    await RespondAsync(request, source, 481, "Call/Transaction Does Not Exist").ConfigureAwait(false);
                }

                break;

            case "CANCEL":
                // RFC 3261 section 9.2: 200 to the CANCEL; the INVITE, if still unanswered, gets 487.
                await RespondAsync(request, source, 200, "OK").ConfigureAwait(false);
                foreach (ScriptedSipCall call in dialogs.Values)
                {
                    call.OnCancel(request);
                }

                break;

            case "OPTIONS":
                SipWireMessage options200 = BuildResponse(request, source, 200, "OK", SipWireMessage.NewToken());
                options200.Add("Allow", "INVITE, ACK, CANCEL, BYE, OPTIONS");
                options200.Add("Accept", "application/sdp");
                options200.Add("User-Agent", options.UserAgent);
                transaction.LastResponse = options200.ToBytes();
                transaction.Target = source;
                await SendAsync(options200, source).ConfigureAwait(false);
                break;

            default:
                SipWireMessage notAllowed = BuildResponse(request, source, 405, "Method Not Allowed", SipWireMessage.NewToken());
                notAllowed.Add("Allow", "INVITE, ACK, CANCEL, BYE, OPTIONS");
                transaction.LastResponse = notAllowed.ToBytes();
                transaction.Target = source;
                await SendAsync(notAllowed, source).ConfigureAwait(false);
                break;
        }
    }

    private async Task RespondAsync(SipWireMessage request, IPEndPoint source, int status, string reason)
    {
        SipWireMessage response = BuildResponse(request, source, status, reason, SipWireMessage.NewToken());
        RememberResponse(request, response, source);
        await SendAsync(response, source).ConfigureAwait(false);
    }

    private ScriptedSipCall? FindDialog(SipWireMessage request)
    {
        // For requests the peer receives, the local tag is the To tag (RFC 3261 section 12.2.2).
        string? localTag = request.ToTag;
        if (localTag is not null && dialogs.TryGetValue(DialogKey(request.CallId, localTag), out ScriptedSipCall? call))
        {
            return call;
        }

        // An ACK to a 2xx of a dialog this side answered carries the tag this side put in the 200.
        return null;
    }

    private sealed record IncomingInvite(SipWireMessage Request, IPEndPoint Source, ServerTransaction Transaction);

    private sealed record SentAck(byte[] Bytes, IPEndPoint Target);

    internal sealed class ClientTransaction(string method)
    {
        private readonly Channel<SipWireMessage> responses = Channel.CreateUnbounded<SipWireMessage>();

        public string Method { get; } = method;

        public void Deliver(SipWireMessage response) => responses.Writer.TryWrite(response);

        public async Task<SipWireMessage?> ReadAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timer.CancelAfter(timeout);
            try
            {
                return await responses.Reader.ReadAsync(timer.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    internal sealed class ServerTransaction(string method)
    {
        public string Method { get; } = method;

        public byte[]? LastResponse { get; set; }

        public IPEndPoint? Target { get; set; }

        public volatile bool Acked;

        public volatile bool Answered;

        public volatile bool Cancelled;
    }
}

/// <summary>
/// One call of a <see cref="ScriptedSipPeer"/>: the dialog (Call-ID, tags, CSeq, route set, remote target), the SDP
/// negotiator, and the RTP media. Records what the peer sent (offers, answers, provisional responses) for assertions.
/// </summary>
internal sealed class ScriptedSipCall : IAsyncDisposable
{
    private readonly ScriptedSipPeer peer;
    private readonly IPEndPoint proxy;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Channel<RtpTelephoneEventObservation> digits = Channel.CreateUnbounded<RtpTelephoneEventObservation>();
    private readonly ConcurrentQueue<RtpRemoteChange> remoteChanges = new();
    private readonly ConcurrentQueue<SipWireMessage> provisionalResponses = new();
    private readonly TaskCompletionSource remoteBye = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SipWireMessage? initialRequest;
    private readonly ScriptedSipPeer.ServerTransaction? initialTransaction;
    private TaskCompletionSource<SipWireMessage>? pendingAck;
    private string localUri = string.Empty;
    private string remoteUri = string.Empty;
    private string remoteTarget = string.Empty;
    private List<string> routeSet = [];
    private uint localCSeq;
    private bool terminated;
    private bool disposed;

    private ScriptedSipCall(ScriptedSipPeer peer, IPEndPoint proxy, string callId, string localTag, SipWireMessage? initialRequest, ScriptedSipPeer.ServerTransaction? initialTransaction)
    {
        this.peer = peer;
        this.proxy = proxy;
        CallId = callId;
        LocalTag = localTag;
        this.initialRequest = initialRequest;
        this.initialTransaction = initialTransaction;
    }

    /// <summary>Gets the Call-ID.</summary>
    public string CallId { get; }

    /// <summary>Gets this side's tag.</summary>
    public string LocalTag { get; }

    /// <summary>Gets the remote side's tag, once known.</summary>
    public string? RemoteTag { get; private set; }

    /// <summary>Gets the RTP media.</summary>
    public SipRtpMedia Media { get; private set; } = null!;

    /// <summary>Gets the SDP negotiator of the dialog.</summary>
    public SipSdpNegotiator Negotiator { get; private set; } = null!;

    /// <summary>Gets the running audio pipeline.</summary>
    public AudioPipeline Pipeline => Media.Pipeline ?? throw new InvalidOperationException("The media is not started.");

    /// <summary>Gets the RTP transport the pipeline runs on.</summary>
    public RtpTransport Transport => Media.Transport ?? throw new InvalidOperationException("The media is not started.");

    /// <summary>Gets the media of the last exchange.</summary>
    public SipNegotiatedMedia NegotiatedMedia { get; private set; } = null!;

    /// <summary>Gets the first offer the remote side sent (INVITE SDP, or the 2xx of an offer-less INVITE), or null.</summary>
    public string? RemoteOffer { get; private set; }

    /// <summary>Gets the last answer the remote side sent, or null.</summary>
    public string? RemoteAnswer { get; private set; }

    /// <summary>Gets the provisional responses received to the initial INVITE.</summary>
    public IReadOnlyCollection<SipWireMessage> ProvisionalResponses => provisionalResponses;

    /// <summary>Gets the media of the provisional (183) answer, or null.</summary>
    public SipNegotiatedMedia? EarlyMedia { get; private set; }

    /// <summary>Gets the changes of the remote address the session sends to.</summary>
    public IReadOnlyCollection<RtpRemoteChange> RemoteChanges => remoteChanges;

    /// <summary>Gets the received RFC 4733 events.</summary>
    public ChannelReader<RtpTelephoneEventObservation> Digits => digits.Reader;

    /// <summary>Gets a task that completes when the remote side sends BYE.</summary>
    public Task RemoteBye => remoteBye.Task;

    /// <summary>Gets a value indicating whether the dialog has ended (BYE sent or received).</summary>
    public bool Terminated => Volatile.Read(ref terminated);

    internal static ScriptedSipCall CreateOutgoing(ScriptedSipPeer peer, ScriptedInvite invite)
    {
        var call = new ScriptedSipCall(peer, invite.Proxy, SipWireMessage.NewToken(12) + "@hpd", SipWireMessage.NewToken(), null, null);
        string fromUser = invite.FromUser ?? peer.Options.UserName;
        call.localUri = $"sip:{fromUser}@{SipWireMessage.FormatHost(peer.AdvertisedEndPoint.Address)}";
        call.remoteUri = invite.RequestUri;
        call.remoteTarget = invite.RequestUri;
        call.localCSeq = (uint)Random.Shared.Next(1, 10_000);
        return call;
    }

    internal static ScriptedSipCall CreateIncoming(ScriptedSipPeer peer, SipWireMessage request, IPEndPoint source, ScriptedSipPeer.ServerTransaction transaction)
    {
        var call = new ScriptedSipCall(peer, source, request.CallId, SipWireMessage.NewToken(), request, transaction)
        {
            RemoteTag = request.FromTag
        };

        // RFC 3261 section 12.1.1: the UAS route set is the Record-Route list in order; the target is the Contact.
        call.routeSet = [.. request.GetAll("Record-Route")];
        call.remoteTarget = request.Get("Contact") is { } contact ? SipNameAddress.Parse(contact).Uri : SipNameAddress.Parse(request.Get("From")!).Uri;
        call.remoteUri = SipNameAddress.Parse(request.Get("From")!).Uri;
        call.localUri = SipNameAddress.Parse(request.Get("To")!).Uri;
        call.localCSeq = (uint)Random.Shared.Next(1, 10_000);
        peer.RegisterDialog(call, ScriptedSipPeer.DialogKey(call.CallId, call.LocalTag));
        return call;
    }

    /// <summary>Re-INVITEs with a new offer in the given direction (hold: sendonly; resume: sendrecv) and applies the answer.</summary>
    public async Task<SipNegotiatedMedia> ReInviteAsync(SdpMediaDirection direction, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfTerminated();
            string offer = Negotiator.CreateOffer(direction);
            SipWireMessage invite = NewInDialogRequest("INVITE", ++localCSeq);
            invite.Add("Contact", peer.ContactHeader);
            invite.Add("Allow", "INVITE, ACK, CANCEL, BYE, OPTIONS");
            invite.WithSdp(offer);
            SipWireMessage final = await peer.SendInviteAsync(invite, proxy, _ => Task.CompletedTask, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            if (final.StatusCode >= 300)
            {
                throw new ScriptedSipException(final.StatusCode, final.ReasonPhrase ?? string.Empty);
            }

            await SendAckAsync(invite, final, body: null).ConfigureAwait(false);
            if (!final.HasSdp)
            {
                throw new InvalidOperationException("The 2xx to the re-INVITE carries no answer.");
            }

            RemoteAnswer = final.Body;
            SipNegotiatedMedia media = await Negotiator.ApplyAnswerAsync(final.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            await Media.ApplyAsync(media, cancellationToken).ConfigureAwait(false);
            NegotiatedMedia = media;
            return media;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Sends BYE and waits for its final response; the media is disposed.</summary>
    public async Task<int> ByeAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Terminated)
            {
                return 0;
            }

            Volatile.Write(ref terminated, true);
            SipWireMessage bye = NewInDialogRequest("BYE", ++localCSeq);
            SipWireMessage response = await peer.SendNonInviteAsync(bye, proxy, cancellationToken).ConfigureAwait(false);
            return response.StatusCode;
        }
        finally
        {
            gate.Release();
            await Media.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Collects received RFC 4733 digits until <paramref name="count"/> arrived or the timeout passed.</summary>
    public async Task<string> ReadDigitsAsync(int count, TimeSpan timeout)
    {
        using var cancel = new CancellationTokenSource(timeout);
        var text = new System.Text.StringBuilder();
        try
        {
            while (text.Length < count)
            {
                RtpTelephoneEventObservation digit = await digits.Reader.ReadAsync(cancel.Token).ConfigureAwait(false);
                if (digit.Code <= 15)
                {
                    text.Append("0123456789*#ABCD"[digit.Code]);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return text.ToString();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (!Terminated && RemoteTag is not null && Media is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await ByeAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        if (Media is not null)
        {
            await Media.DisposeAsync().ConfigureAwait(false);
        }

        peer.UnregisterDialog(ScriptedSipPeer.DialogKey(CallId, LocalTag));
    }

    internal async Task RunInviteAsync(ScriptedInvite invite, CancellationToken cancellationToken)
    {
        BindMedia(invite.Media);
        string? offer = invite.OfferLess ? null : Negotiator.CreateOffer();
        SipWireMessage request = SipWireMessage.Request("INVITE", invite.RequestUri);
        peer.AddVia(request, SipWireMessage.NewBranch());
        request.Add("Max-Forwards", "70");
        request.Add("From", $"<{localUri}>;tag={LocalTag}");
        request.Add("To", $"<{invite.RequestUri}>");
        request.Add("Call-ID", CallId);
        request.Add("CSeq", $"{++localCSeq} INVITE");
        request.Add("Contact", peer.ContactHeader);
        request.Add("Allow", "INVITE, ACK, CANCEL, BYE, OPTIONS");
        request.Add("User-Agent", peer.Options.UserAgent);
        request.WithSdp(offer);

        peer.RegisterDialog(this, ScriptedSipPeer.DialogKey(CallId, LocalTag));
        SipWireMessage final = await peer.SendInviteAsync(
            request,
            proxy,
            provisional => OnProvisionalAsync(provisional, invite, cancellationToken),
            invite.AnswerTimeout,
            cancellationToken).ConfigureAwait(false);

        if (final.StatusCode >= 300)
        {
            throw new ScriptedSipException(final.StatusCode, final.ReasonPhrase ?? string.Empty);
        }

        // RFC 3261 section 12.1.2: the UAC route set is the 2xx Record-Route list reversed; the target its Contact.
        RemoteTag = final.ToTag;
        routeSet = [.. final.GetAll("Record-Route").Reverse()];
        if (final.Get("Contact") is { } contact)
        {
            remoteTarget = SipNameAddress.Parse(contact).Uri;
        }

        SipNegotiatedMedia media;
        string? ackBody = null;
        if (invite.OfferLess)
        {
            if (!final.HasSdp)
            {
                await SendAckAsync(request, final, null).ConfigureAwait(false);
                throw new InvalidOperationException("The 2xx to an offer-less INVITE carries no offer.");
            }

            RemoteOffer = final.Body;
            try
            {
                (string answer, SipNegotiatedMedia answered) = await Negotiator.AnswerAsync(final.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
                ackBody = answer;
                media = answered;
            }
            catch (SipSdpException)
            {
                // RFC 3261 section 13.2.2.4: the 2xx is ACKed even when its offer is unacceptable; the caller then BYEs.
                await SendAckAsync(request, final, null).ConfigureAwait(false);
                throw;
            }
        }
        else if (final.HasSdp)
        {
            RemoteAnswer = final.Body;
            try
            {
                media = await Negotiator.ApplyAnswerAsync(final.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (SipSdpException)
            {
                // The 2xx is ACKed even when its answer is unusable (RFC 3261 section 13.2.2.4); disposing the call BYEs.
                await SendAckAsync(request, final, null).ConfigureAwait(false);
                throw;
            }
        }
        else if (EarlyMedia is { } early)
        {
            // RFC 3264 / SIPSorcery issue 414: a 200 without SDP after a 183 with SDP keeps the early answer.
            media = early;
        }
        else
        {
            await SendAckAsync(request, final, null).ConfigureAwait(false);
            throw new InvalidOperationException("The 2xx carries no answer and no provisional answer came.");
        }

        await SendAckAsync(request, final, ackBody).ConfigureAwait(false);
        await StartOrApplyAsync(media, invite.Media, cancellationToken).ConfigureAwait(false);
    }

    internal async Task RunAnswerAsync(ScriptedAnswer answer, CancellationToken cancellationToken)
    {
        SipWireMessage request = initialRequest!;
        BindMedia(answer.Media);
        string body;
        SipNegotiatedMedia? media = null;
        bool offerLess = !request.HasSdp;
        if (offerLess)
        {
            body = Negotiator.CreateOffer();
        }
        else
        {
            RemoteOffer = request.Body;
            try
            {
                (body, media) = await Negotiator.AnswerAsync(request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (SipSdpException)
            {
                // RFC 3261 section 13.3.1.3 / RFC 3264: an offer that cannot be answered gets 488 Not Acceptable Here.
                initialTransaction!.Answered = true;
                SipWireMessage reject = ScriptedSipPeer.BuildResponse(request, proxy, 488, "Not Acceptable Here", LocalTag);
                peer.RememberResponse(request, reject, proxy);
                await peer.SendAsync(reject, proxy).ConfigureAwait(false);
                Volatile.Write(ref terminated, true);
                throw;
            }
        }

        await RespondInDialogAsync(request, proxy, initialTransaction!, 180, "Ringing", sdp: null).ConfigureAwait(false);
        if (answer.EarlyMedia && !offerLess)
        {
            await RespondInDialogAsync(request, proxy, initialTransaction!, 183, "Session Progress", body).ConfigureAwait(false);
            await StartOrApplyAsync(media!, answer.Media, cancellationToken).ConfigureAwait(false);
        }

        await Task.Delay(answer.RingTime, cancellationToken).ConfigureAwait(false);
        if (initialTransaction!.Cancelled)
        {
            throw new OperationCanceledException("The INVITE was cancelled before it was answered.");
        }

        string? finalBody = answer.EarlyMedia && !answer.RepeatSdpInFinal && !offerLess ? null : body;
        SipWireMessage ack = await SendFinalAndAwaitAckAsync(request, proxy, initialTransaction, finalBody, cancellationToken).ConfigureAwait(false);
        if (offerLess)
        {
            if (!ack.HasSdp)
            {
                throw new InvalidOperationException("The ACK to an offer-less INVITE's 200 carries no answer.");
            }

            RemoteAnswer = ack.Body;
            media = await Negotiator.ApplyAnswerAsync(ack.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (Media.Pipeline is null || offerLess)
        {
            await StartOrApplyAsync(media!, answer.Media, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task OnReInviteAsync(SipWireMessage request, IPEndPoint source, ScriptedSipPeer.ServerTransaction transaction)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(64 * peer.Options.T1.TotalSeconds));
            if (request.Get("Contact") is { } contact)
            {
                remoteTarget = SipNameAddress.Parse(contact).Uri;
            }

            if (request.HasSdp)
            {
                (string answer, SipNegotiatedMedia media) = await Negotiator.AnswerAsync(request.Body, cancellationToken: timeout.Token).ConfigureAwait(false);
                await SendFinalAndAwaitAckAsync(request, source, transaction, answer, timeout.Token).ConfigureAwait(false);
                await Media.ApplyAsync(media, timeout.Token).ConfigureAwait(false);
                NegotiatedMedia = media;
            }
            else
            {
                string offer = Negotiator.CreateOffer();
                SipWireMessage ack = await SendFinalAndAwaitAckAsync(request, source, transaction, offer, timeout.Token).ConfigureAwait(false);
                if (ack.HasSdp)
                {
                    SipNegotiatedMedia media = await Negotiator.ApplyAnswerAsync(ack.Body, cancellationToken: timeout.Token).ConfigureAwait(false);
                    await Media.ApplyAsync(media, timeout.Token).ConfigureAwait(false);
                    NegotiatedMedia = media;
                }
            }
        }
        catch (SipSdpException)
        {
            SipWireMessage reject = ScriptedSipPeer.BuildResponse(request, source, 488, "Not Acceptable Here", LocalTag);
            peer.RememberResponse(request, reject, source);
            await peer.SendAsync(reject, source).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        finally
        {
            gate.Release();
        }
    }

    internal void OnAck(SipWireMessage ack) => Volatile.Read(ref pendingAck)?.TrySetResult(ack);

    internal void OnRemoteBye()
    {
        Volatile.Write(ref terminated, true);
        remoteBye.TrySetResult();
    }

    internal void OnCancel(SipWireMessage cancel)
    {
        if (initialRequest is null || initialTransaction is null || initialTransaction.Answered || initialTransaction.Cancelled ||
            cancel.CallId != CallId || cancel.TopVia?.Branch != initialRequest.TopVia?.Branch)
        {
            return;
        }

        initialTransaction.Cancelled = true;
        SipWireMessage terminatedResponse = ScriptedSipPeer.BuildResponse(initialRequest, proxy, 487, "Request Terminated", LocalTag);
        peer.RememberResponse(initialRequest, terminatedResponse, proxy);
        _ = peer.SendAsync(terminatedResponse, proxy);
        Volatile.Write(ref terminated, true);
        remoteBye.TrySetResult();
    }

    private void BindMedia(ScriptedMediaOptions options)
    {
        Media = SipRtpMedia.Bind(options.Media, options.Bind, options.Advertised, options.Ports);
        Negotiator = new SipSdpNegotiator(options.Media, Media.LocalAddresses);
    }

    private async Task StartOrApplyAsync(SipNegotiatedMedia media, ScriptedMediaOptions options, CancellationToken cancellationToken)
    {
        if (Media.Pipeline is null)
        {
            var handlers = new SipRtpMediaHandlers
            {
                TelephoneEventReceived = observation => digits.Writer.TryWrite(observation),
                RemoteChanged = change => remoteChanges.Enqueue(change)
            };
            await Media.StartAsync(media, options.Inbound, handlers, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await Media.ApplyAsync(media, cancellationToken).ConfigureAwait(false);
        }

        NegotiatedMedia = media;
    }

    private async Task OnProvisionalAsync(SipWireMessage provisional, ScriptedInvite invite, CancellationToken cancellationToken)
    {
        provisionalResponses.Enqueue(provisional);
        if (provisional.ToTag is { } tag)
        {
            RemoteTag ??= tag;
        }

        if (provisional.StatusCode > 100 && provisional.HasSdp && !invite.OfferLess)
        {
            // Early media (RFC 3261 section 13.2.1, unreliable 183): the provisional answer starts the media.
            RemoteAnswer = provisional.Body;
            SipNegotiatedMedia early = await Negotiator.ApplyAnswerAsync(provisional.Body, provisional: true, cancellationToken).ConfigureAwait(false);
            EarlyMedia = early;
            await StartOrApplyAsync(early, invite.Media, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendAckAsync(SipWireMessage invite, SipWireMessage final, string? body)
    {
        // RFC 3261 section 13.2.2.4: the ACK to a 2xx is built like an in-dialog request with the INVITE's CSeq number.
        SipWireMessage ack = NewInDialogRequest("ACK", invite.CSeqNumber);
        ack.WithSdp(body);
        peer.RegisterAck(invite.TopVia!.Branch!, ack, proxy);
        await peer.SendAsync(ack, proxy).ConfigureAwait(false);
    }

    private SipWireMessage NewInDialogRequest(string method, uint cseq)
    {
        // RFC 3261 section 12.2.1.1: loose routing puts the remote target in the Request-URI and the route set in
        // Route; a strict first route takes the Request-URI and the remote target goes last.
        string requestUri = remoteTarget;
        var routes = new List<string>(routeSet);
        if (routes.Count > 0 && !SipNameAddress.Parse(routes[0]).IsLooseRoute)
        {
            requestUri = SipNameAddress.Parse(routes[0]).Uri;
            routes.RemoveAt(0);
            routes.Add($"<{remoteTarget}>");
        }

        SipWireMessage request = SipWireMessage.Request(method, requestUri);
        peer.AddVia(request, SipWireMessage.NewBranch());
        request.Add("Max-Forwards", "70");
        foreach (string route in routes)
        {
            request.Add("Route", route);
        }

        request.Add("From", $"<{localUri}>;tag={LocalTag}");
        request.Add("To", RemoteTag is null ? $"<{remoteUri}>" : $"<{remoteUri}>;tag={RemoteTag}");
        request.Add("Call-ID", CallId);
        request.Add("CSeq", $"{cseq.ToString(CultureInfo.InvariantCulture)} {method}");
        request.Add("User-Agent", peer.Options.UserAgent);
        return request;
    }

    private async Task RespondInDialogAsync(SipWireMessage request, IPEndPoint target, ScriptedSipPeer.ServerTransaction transaction, int status, string reason, string? sdp)
    {
        SipWireMessage response = ScriptedSipPeer.BuildResponse(request, target, status, reason, LocalTag);
        foreach (string recordRoute in request.GetAll("Record-Route"))
        {
            response.Add("Record-Route", recordRoute);
        }

        response.Add("Contact", peer.ContactHeader);
        response.Add("User-Agent", peer.Options.UserAgent);
        response.WithSdp(sdp);
        transaction.LastResponse = response.ToBytes();
        transaction.Target = target;
        await peer.SendAsync(response, target).ConfigureAwait(false);
    }

    private async Task<SipWireMessage> SendFinalAndAwaitAckAsync(
        SipWireMessage request,
        IPEndPoint target,
        ScriptedSipPeer.ServerTransaction transaction,
        string? sdp,
        CancellationToken cancellationToken)
    {
        var ackReceived = new TaskCompletionSource<SipWireMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref pendingAck, ackReceived);
        transaction.Answered = true;
        SipWireMessage ok = ScriptedSipPeer.BuildResponse(request, target, 200, "OK", LocalTag);
        foreach (string recordRoute in request.GetAll("Record-Route"))
        {
            ok.Add("Record-Route", recordRoute);
        }

        ok.Add("Contact", peer.ContactHeader);
        ok.Add("Allow", "INVITE, ACK, CANCEL, BYE, OPTIONS");
        ok.Add("User-Agent", peer.Options.UserAgent);
        ok.WithSdp(sdp);
        byte[] bytes = ok.ToBytes();
        transaction.LastResponse = bytes;
        transaction.Target = target;
        await peer.SendAsync(ok, target).ConfigureAwait(false);

        // RFC 3261 section 13.3.1.4: retransmit the 2xx at T1 doubling up to T2 until the ACK, for 64*T1.
        TimeSpan interval = peer.Options.T1;
        DateTime deadline = DateTime.UtcNow + (64 * peer.Options.T1);
        while (true)
        {
            Task delay = Task.Delay(interval, cancellationToken);
            Task winner = await Task.WhenAny(ackReceived.Task, delay).ConfigureAwait(false);
            if (winner == ackReceived.Task)
            {
                Volatile.Write(ref pendingAck, null);
                return await ackReceived.Task.ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("No ACK for the 2xx within 64*T1.");
            }

            await peer.SendAsync(ok, target).ConfigureAwait(false);
            peer.CountFinalRetransmission();
            interval = interval + interval < peer.Options.T2 ? interval + interval : peer.Options.T2;
        }
    }

    private void ThrowIfTerminated()
    {
        if (Terminated)
        {
            throw new InvalidOperationException("The dialog has ended.");
        }
    }
}
