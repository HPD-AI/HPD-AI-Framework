#nullable enable

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using HPD.Media.Diagnostics;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Transactions;

/// <summary>
/// A manual clock for transaction tests: timers in a priority queue (due time, then arm order), fired in order as time
/// advances, so 10,000 transactions with two timers each stay cheap. Single-threaded: the test thread advances it and every
/// callback runs on that thread.
/// </summary>
internal sealed class TransactionClock : TimeProvider
{
    private readonly PriorityQueue<(ClockTimer Timer, long Generation), (long Due, long Sequence)> queue = new();
    private readonly HashSet<ClockTimer> armed = [];
    private long now;
    private long sequence;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(now);

    public override long GetTimestamp() => now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Gets the time since the clock started.</summary>
    public TimeSpan Elapsed => TimeSpan.FromTicks(now);

    /// <summary>Gets the number of timers armed.</summary>
    public int ArmedTimers => armed.Count;

    /// <summary>
    /// Gets or sets how much later than due every timer fires: a clock that coalesces or delays wake-ups, as macOS and busy
    /// thread pools do. Zero fires exactly on time.
    /// </summary>
    public TimeSpan TimerLateness { get; set; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ClockTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock forward, firing due timers in order.</summary>
    public void Advance(TimeSpan by)
    {
        long target = now + by.Ticks;
        while (queue.TryPeek(out (ClockTimer Timer, long Generation) item, out (long Due, long Sequence) priority) && priority.Due <= target)
        {
            queue.Dequeue();
            if (item.Generation != item.Timer.Generation || item.Timer.Disposed)
            {
                continue;
            }

            now = priority.Due;
            item.Timer.Fire();
        }

        now = target;
    }

    /// <summary>Moves the clock to <paramref name="elapsed"/> since start.</summary>
    public void AdvanceTo(TimeSpan elapsed)
    {
        if (elapsed.Ticks > now)
        {
            Advance(TimeSpan.FromTicks(elapsed.Ticks - now));
        }
    }

    private void Schedule(ClockTimer timer, long due)
    {
        queue.Enqueue((timer, timer.Generation), (due + TimerLateness.Ticks, sequence++));
        armed.Add(timer);
    }

    private sealed class ClockTimer(TransactionClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long period;

        public long Generation { get; private set; }

        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (Disposed)
            {
                return false;
            }

            Generation++;
            clock.armed.Remove(this);
            this.period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                clock.Schedule(this, clock.now + Math.Max(0, dueTime.Ticks));
            }

            return true;
        }

        public void Fire()
        {
            Generation++;
            clock.armed.Remove(this);
            if (period > 0)
            {
                clock.Schedule(this, clock.now + period);
            }

            callback(state);
        }

        public void Dispose()
        {
            Disposed = true;
            Generation++;
            clock.armed.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A resolver with a fixed table: IP literals resolve to themselves, names to their configured targets.</summary>
internal sealed class FakeResolver : ISipResolver
{
    private readonly Dictionary<string, IReadOnlyList<SipTarget>> names = new(StringComparer.OrdinalIgnoreCase);

    public List<(SipTarget Target, TimeSpan? RetryAfter)> Failures { get; } = [];

    public int Resolutions { get; private set; }

    public List<(SipUri Uri, SipResolveRequest Request)> Requests { get; } = [];

    /// <summary>Gets or sets a pending resolution (tests of a transaction ended while resolving).</summary>
    public TaskCompletionSource<IReadOnlyList<SipTarget>>? Pending { get; set; }

    public void Add(string host, params SipTarget[] targets) => names[host] = targets;

    public static SipTarget Udp(string address, int port = 5060, string domain = "example.com") =>
        new(SipTransportProtocol.Udp, new IPEndPoint(IPAddress.Parse(address), port), null, domain);

    public static SipTarget Tcp(string address, int port = 5060, string domain = "example.com") =>
        new(SipTransportProtocol.Tcp, new IPEndPoint(IPAddress.Parse(address), port), null, domain);

    public ValueTask<IReadOnlyList<SipTarget>> ResolveAsync(SipUri target, SipResolveRequest request, CancellationToken cancellationToken)
    {
        Resolutions++;
        Requests.Add((target, request));
        if (Pending is { } pending)
        {
            return new ValueTask<IReadOnlyList<SipTarget>>(pending.Task.WaitAsync(cancellationToken));
        }

        string host = target.MaddrParameter ?? target.Host;
        if (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address))
        {
            SipTransportProtocol protocol = target.Transport?.ToLowerInvariant() switch
            {
                "tcp" => SipTransportProtocol.Tcp,
                "tls" => SipTransportProtocol.Tls,
                _ => SipTransportProtocol.Udp
            };
            if (request.Available is { Count: 1 } only)
            {
                protocol = only[0];
            }

            return ValueTask.FromResult<IReadOnlyList<SipTarget>>([new SipTarget(protocol, new IPEndPoint(address, target.Port ?? 5060), null, host)]);
        }

        if (names.TryGetValue(host, out IReadOnlyList<SipTarget>? targets))
        {
            return ValueTask.FromResult(targets);
        }

        return ValueTask.FromException<IReadOnlyList<SipTarget>>(new SipResolutionException(SipResolutionFailure.NotFound, host, "Not in the fake table."));
    }

    public void ReportFailure(SipTarget target, TimeSpan? retryAfter) => Failures.Add((target, retryAfter));
}

/// <summary>A transaction user that records what the layer delivers and can answer requests.</summary>
internal sealed class RecordingUser : ISipTransactionUser
{
    public List<ISipServerTransaction> Requests { get; } = [];

    public List<(SipRequest Ack, ISipServerTransaction? Invite)> Acks { get; } = [];

    public List<SipResponse> Unmatched { get; } = [];

    public List<(ISipServerTransaction Transaction, SipServerTransactionFailure Failure)> Failures { get; } = [];

    /// <summary>Gets or sets what to do with each new request (runs on the receive path).</summary>
    public Action<ISipServerTransaction>? Handler { get; set; }

    public bool TakeAcks { get; set; } = true;

    public bool TakeUnmatched { get; set; } = true;

    public void OnRequest(ISipServerTransaction transaction)
    {
        Requests.Add(transaction);
        Handler?.Invoke(transaction);
    }

    public bool OnAck(SipRequest ack, ISipServerTransaction? inviteTransaction)
    {
        Acks.Add((ack, inviteTransaction));
        return TakeAcks;
    }

    public bool OnUnmatchedResponse(SipResponse response)
    {
        Unmatched.Add(response);
        return TakeUnmatched;
    }

    public void OnServerTransactionFailed(ISipServerTransaction transaction, SipServerTransactionFailure failure) =>
        Failures.Add((transaction, failure));
}

/// <summary>A message a raw peer received.</summary>
internal sealed record RawReceived(string Text, SipTransportSource Source, TimeSpan At)
{
    public SipMessage Message => SipMessageParser.Parse(Encoding.UTF8.GetBytes(Text), Source.IsReliable ? SipParseMode.Stream : SipParseMode.Datagram).Message!;

    public SipRequest Request => (SipRequest)Message;

    public SipResponse Response => (SipResponse)Message;

    public bool IsRequest => !Text.StartsWith("SIP/2.0 ", StringComparison.Ordinal);

    public string StartLine => Text[..Text.IndexOf('\r')];
}

/// <summary>
/// A scripted SIP peer on the loop network: records what it receives and sends hand-written messages. It never runs a
/// transaction layer, so tests see exactly what the layer under test puts on the wire.
/// </summary>
internal sealed class RawPeer : ISipTransportSink
{
    private readonly TransactionClock clock;

    public RawPeer(SipLoopNetwork network, TransactionClock clock, IPEndPoint endPoint, params SipTransportProtocol[] protocols)
    {
        this.clock = clock;
        EndPoint = endPoint;
        Transport = network.CreateTransport(endPoint, protocols);
        Transport.Start(this);
    }

    public IPEndPoint EndPoint { get; }

    public SipLoopTransport Transport { get; }

    public List<RawReceived> Received { get; } = [];

    /// <summary>Gets or sets an automatic reply: given what arrived, the text to send back to its source (null for none).</summary>
    public Func<RawReceived, string?>? AutoReply { get; set; }

    public IEnumerable<RawReceived> Requests(string method) => Received.Where(r => r.IsRequest && r.StartLine.StartsWith(method + " ", StringComparison.Ordinal));

    public IEnumerable<RawReceived> Responses => Received.Where(r => !r.IsRequest);

    public void OnMessage(ReadOnlySpan<byte> message, in SipTransportSource source)
    {
        var received = new RawReceived(Encoding.UTF8.GetString(message), source, clock.Elapsed);
        Received.Add(received);
        if (AutoReply?.Invoke(received) is { } reply)
        {
            Reply(received, reply);
        }
    }

    public void OnFramingError(SipFramingError error, ReadOnlySpan<byte> head, in SipTransportSource source)
    {
    }

    public void OnConnectionClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error)
    {
    }

    public void Reply(RawReceived to, string text) =>
        Transport.SendToSourceAsync(to.Source, Encoding.UTF8.GetBytes(text), default).AsTask().GetAwaiter().GetResult();

    public void Send(IPEndPoint to, string text, SipTransportProtocol protocol = SipTransportProtocol.Udp) =>
        Transport.SendAsync(new SipSendTarget(protocol, to), Encoding.UTF8.GetBytes(text), default).AsTask().GetAwaiter().GetResult();

    /// <summary>Builds a response to a received request with the library writer (status, To tag, extra header lines).</summary>
    public static string Respond(RawReceived request, int status, string? toTag = "peer1", params string[] extraHeaders)
    {
        SipResponse response = SipResponse.Create(request.Request, status);
        if (toTag is not null && request.Request.To.Tag is null && status > 100)
        {
            response.Headers.Set("To", request.Request.Headers.Get("To") + ";tag=" + toTag);
        }

        foreach (string header in extraHeaders)
        {
            int colon = header.IndexOf(':');
            response.Headers.Add(header[..colon], header[(colon + 1)..].Trim());
        }

        return Encoding.UTF8.GetString(SipMessageWriter.ToArray(response));
    }
}

/// <summary>A loop network, a clock, and helpers to create transaction layers and raw peers on it.</summary>
internal sealed class TransactionHarness
{
    public static readonly IPEndPoint Alice = new(IPAddress.Parse("192.0.2.1"), 5060);
    public static readonly IPEndPoint Bob = new(IPAddress.Parse("192.0.2.2"), 5060);

    public TransactionHarness(int seed = 1)
    {
        Clock = new TransactionClock();
        Network = new SipLoopNetwork(Clock, seed);
    }

    public TransactionClock Clock { get; }

    public SipLoopNetwork Network { get; }

    public FakeResolver Resolver { get; } = new();

    public SipTransactionLayer Layer(IPEndPoint endPoint, ISipTransactionUser user, SipTransactionLayerOptions? options = null, params SipTransportProtocol[] protocols)
    {
        SipLoopTransport transport = Network.CreateTransport(endPoint, protocols.Length == 0 ? [SipTransportProtocol.Udp, SipTransportProtocol.Tcp] : protocols);
        var layer = new SipTransactionLayer(transport, Resolver, (options ?? new SipTransactionLayerOptions()) with { TimeProvider = Clock });
        layer.Start(user);
        return layer;
    }

    public RawPeer Peer(IPEndPoint endPoint, params SipTransportProtocol[] protocols) =>
        new(Network, Clock, endPoint, protocols.Length == 0 ? [SipTransportProtocol.Udp, SipTransportProtocol.Tcp] : protocols);

    /// <summary>Gets the packets of one direction whose start line begins with <paramref name="startsWith"/>.</summary>
    public IReadOnlyList<SipLoopPacket> Sent(IPEndPoint from, string startsWith) =>
        Network.Log.Where(p => p.From.Equals(from) && p.Text.StartsWith(startsWith, StringComparison.Ordinal)).ToList();

    /// <summary>Gets the send instants (seconds) of packets.</summary>
    public static double[] Instants(IEnumerable<SipLoopPacket> packets) => packets.Select(p => Math.Round(p.SentAt.TotalSeconds, 3)).ToArray();

    public static SipRequest Request(
        SipMethod method,
        string requestUri = "sip:bob@192.0.2.2",
        string callId = "call-1@192.0.2.1",
        uint cseq = 1,
        string fromTag = "alice1")
    {
        return SipRequest.Create(
            method,
            SipUri.Parse(requestUri),
            SipNameAddress.Parse("<sip:alice@192.0.2.1>;tag=" + fromTag),
            SipNameAddress.Parse("<sip:bob@192.0.2.2>"),
            callId,
            new SipCSeq(cseq, method));
    }

    /// <summary>Builds a raw request text with the given top Via value.</summary>
    public static string RawRequest(
        string method,
        string via,
        string callId = "raw-1@192.0.2.1",
        uint cseq = 1,
        string fromTag = "f1",
        string? toTag = null,
        string requestUri = "sip:bob@192.0.2.2",
        string cseqMethod = "",
        params string[] extra)
    {
        var builder = new StringBuilder();
        builder.Append(method).Append(' ').Append(requestUri).Append(" SIP/2.0\r\n");
        builder.Append("Via: ").Append(via).Append("\r\n");
        builder.Append("Max-Forwards: 70\r\n");
        builder.Append("From: <sip:alice@192.0.2.1>;tag=").Append(fromTag).Append("\r\n");
        builder.Append("To: <sip:bob@192.0.2.2>").Append(toTag is null ? string.Empty : ";tag=" + toTag).Append("\r\n");
        builder.Append("Call-ID: ").Append(callId).Append("\r\n");
        builder.Append("CSeq: ").Append(cseq).Append(' ').Append(cseqMethod.Length == 0 ? method : cseqMethod).Append("\r\n");
        foreach (string line in extra)
        {
            builder.Append(line).Append("\r\n");
        }

        builder.Append("Content-Length: 0\r\n\r\n");
        return builder.ToString();
    }

    public static SipResponse Final(ISipClientTransaction transaction)
    {
        Assert.True(transaction.FinalResponse.IsCompleted, "The transaction has no final response yet.");
        return transaction.FinalResponse.Result;
    }

    /// <summary>Reads the buffered responses without waiting (a pending async reader would steal later items).</summary>
    public static List<SipResponse> Drain(ISipClientTransaction transaction)
    {
        var list = new List<SipResponse>();
        while (((SipClientTransaction)transaction).TryReadResponse(out SipResponse? response))
        {
            list.Add(response);
        }

        return list;
    }

    public static void Respond(ISipServerTransaction transaction, int status) =>
        transaction.SendResponseAsync(transaction.CreateResponse(status), default).AsTask().GetAwaiter().GetResult();
}

/// <summary>
/// A transport that hands the layer a scripted route, to test what the loop transport does not model: the UDP to TCP size
/// switch falling back to UDP, and allocation gates without the loop's copies.
/// </summary>
internal sealed class ScriptedTransport : ISipTransport
{
    private readonly SipListener udp;
    private readonly SipListener tcp;

    public ScriptedTransport()
    {
        IPEndPoint local = TransactionHarness.Alice;
        udp = new SipListener("udp-0", new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = local }, local);
        tcp = new SipListener("tcp-0", new SipListenerOptions { Protocol = SipTransportProtocol.Tcp, EndPoint = local }, local);
    }

    public IReadOnlyList<SipListener> Listeners => [udp, tcp];

    public ISipTransportSink? Sink { get; private set; }

    public List<(string Text, SipSendTarget Target)> Sent { get; } = [];

    public int SendToSourceCount { get; private set; }

    /// <summary>Gets or sets whether a request is first encoded for TCP and then falls back to UDP (RFC 3261 section 18.1.1).</summary>
    public bool SimulateTcpFallback { get; set; }

    public bool RecordSends { get; set; } = true;

    public void Start(ISipTransportSink sink) => Sink = sink;

    public SipAdvertisedAddress GetAdvertisedAddress(SipTransportProtocol protocol, IPAddress destination) => new("192.0.2.1", 5060, udp);

    public ValueTask<SipSendRoute> SendRequestAsync<TState>(SipSendTarget target, TState state, SipMessageEncoder<TState> encoder, CancellationToken cancellationToken)
    {
        if (SimulateTcpFallback && target.Protocol == SipTransportProtocol.Udp)
        {
            var tcpRoute = new SipSendRoute(SipTransportProtocol.Tcp, tcp, "192.0.2.1", 5060, false, target.EndPoint, null);
            var discard = new ArrayBufferWriter<byte>();
            encoder(tcpRoute, state, discard);
            Sent.Add(("(tcp refused) " + Encoding.UTF8.GetString(discard.WrittenSpan), target with { Protocol = SipTransportProtocol.Tcp }));
        }

        var route = new SipSendRoute(target.Protocol, target.Protocol == SipTransportProtocol.Udp ? udp : tcp, "192.0.2.1", 5060, false, target.EndPoint, ConnectionFor?.Invoke(target));
        var buffer = new ArrayBufferWriter<byte>();
        encoder(route, state, buffer);
        string text = Encoding.UTF8.GetString(buffer.WrittenSpan);
        Sent.Add((text, target));
        BeforeSendReturns?.Invoke(text);
        return ValueTask.FromResult(route);
    }

    public ValueTask<SipSendRoute> SendAsync(SipSendTarget target, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        if (RecordSends)
        {
            Sent.Add((Encoding.UTF8.GetString(message.Span), target));
        }

        return ValueTask.FromResult(new SipSendRoute(target.Protocol, udp, "192.0.2.1", 5060, false, target.EndPoint, null));
    }

    public ValueTask SendToSourceAsync(SipTransportSource source, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        SendToSourceCount++;
        if (RecordSends)
        {
            Sent.Add((Encoding.UTF8.GetString(message.Span), new SipSendTarget(source.Protocol, source.RemoteEndPoint)));
        }

        return ValueTask.CompletedTask;
    }

    public bool TryGetConnection(string connectionId, [NotNullWhen(true)] out SipStreamConnection? connection)
    {
        connection = null;
        return false;
    }

    public bool TryAddAlias(SipStreamConnection connection, string sentByHost, int? sentByPort)
    {
        Aliases.Add((connection, sentByHost, sentByPort));
        return true;
    }

    public SipKeepAlive StartKeepAlive(SipKeepAliveOptions options) => throw new NotSupportedException();

    /// <summary>Gets or sets what happens once a request is on the wire but its send has not returned yet (a fast peer's answer).</summary>
    public Action<string>? BeforeSendReturns { get; set; }

    /// <summary>Gets or sets the connection a request route uses (TCP tests of pinning and connection loss).</summary>
    public Func<SipSendTarget, SipStreamConnection?>? ConnectionFor { get; set; }

    public List<(SipStreamConnection Connection, string Host, int? Port)> Aliases { get; } = [];

    /// <summary>Creates an unstarted stream connection over a memory stream (never reads or writes).</summary>
    public SipStreamConnection CreateConnection(IPEndPoint remote, bool inbound, TimeProvider time) =>
        new(new NullConnectionOwner(), new SipTransportOptions { Listeners = [tcp.Options], TimeProvider = time }, SipTransportProtocol.Tcp, tcp, new MemoryStream(), null, TransactionHarness.Alice, remote, inbound);

    private sealed class NullConnectionOwner : ISipConnectionOwner
    {
        public void OnMessage(SipStreamConnection connection, ReadOnlySpan<byte> message)
        {
        }

        public void OnFramingError(SipStreamConnection connection, SipFramingError error, ReadOnlySpan<byte> head)
        {
        }

        public void OnClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error)
        {
        }

        public void OnKeepAliveTraffic(SipStreamConnection connection, SipKeepAliveTraffic traffic)
        {
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public SipTransportSource SourceFrom(IPEndPoint remote, SipTransportProtocol protocol = SipTransportProtocol.Udp) =>
        new(protocol, protocol == SipTransportProtocol.Udp ? udp : tcp, TransactionHarness.Alice, remote, null);
}
