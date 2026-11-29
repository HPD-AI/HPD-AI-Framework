#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using HPD.Media.Diagnostics;

namespace HPD.Media.Sip.Tests.Transport;

/// <summary>
/// Network impairments applied to unreliable (UDP) packets of a <see cref="SipLoopNetwork"/>. Reliable transports see
/// only <see cref="Latency"/> and keep their order.
/// </summary>
/// <param name="LossRate">Probability in [0, 1] that a packet is dropped.</param>
/// <param name="DuplicateRate">Probability that a packet is delivered twice (the copy one latency later).</param>
/// <param name="ReorderRate">Probability that a packet is held back by <paramref name="ReorderDelay"/>, so later packets overtake it.</param>
/// <param name="Latency">One-way delay of every packet.</param>
/// <param name="ReorderDelay">The extra delay of a reordered packet.</param>
internal sealed record SipLoopImpairment(
    double LossRate = 0,
    double DuplicateRate = 0,
    double ReorderRate = 0,
    TimeSpan Latency = default,
    TimeSpan ReorderDelay = default)
{
    public static SipLoopImpairment None { get; } = new();
}

/// <summary>A packet that crossed (or was dropped by) the loop network.</summary>
internal sealed record SipLoopPacket(SipTransportProtocol Protocol, IPEndPoint From, IPEndPoint To, byte[] Bytes, TimeSpan SentAt)
{
    public string Text => Encoding.UTF8.GetString(Bytes);

    /// <summary>Gets a value indicating whether the network dropped it (loss, a drop rule, or no node at the destination).</summary>
    public bool Dropped { get; init; }
}

/// <summary>
/// An in-memory, deterministic network of <see cref="SipLoopTransport"/> nodes for transaction, dialog, and session tests
/// (design 13.2; pjsip's loop transport is the model, <c>pj/sip_transport_loop.c:354-502</c>). Every delivery is a timer
/// of the network's <see cref="TimeProvider"/>, so with a manual clock deliveries interleave with protocol timers in time
/// order; nothing is delivered inline from a send. Loss, duplication, and reordering draw from a seeded generator, so a
/// seed reproduces a run exactly; <see cref="DropRule"/> drops chosen packets, and <see cref="FailSendsTo"/> makes sends to
/// a destination fail like a refused connection or an unreachable host.
/// </summary>
internal sealed class SipLoopNetwork
{
    private readonly TimeProvider time;
    private readonly Random random;
    private readonly object gate = new();
    private readonly Dictionary<IPEndPoint, SipLoopTransport> nodes = [];
    private readonly Dictionary<IPEndPoint, SipTransportError> failures = [];
    private readonly List<SipLoopPacket> log = [];
    private readonly Dictionary<ulong, int> occurrences = [];
    private readonly long startTimestamp;
    private readonly int seed;

    public SipLoopNetwork(TimeProvider time, int seed = 1)
    {
        this.time = time;
        this.seed = seed;
        random = new Random(seed);
        startTimestamp = time.GetTimestamp();
    }

    /// <summary>
    /// Gets or sets whether impairment draws come from each packet's identity instead of the shared generator: a hash of
    /// the seed, the sender, the start line, the Call-ID and CSeq method, and how many times that sender sent that identity
    /// before.
    /// The fate of every packet then follows from the seed alone, whatever order concurrent senders reach the network in,
    /// so a seed reproduces the same losses, duplicates, and delays (random branches and tags do not enter the hash).
    /// </summary>
    public bool ImpairByPacketIdentity { get; set; }

    /// <summary>Gets or sets whether <see cref="Log"/> keeps packets (a long stress run turns it off to bound memory).</summary>
    public bool KeepLog { get; set; } = true;

    /// <summary>Gets the packets sent so far.</summary>
    public long SentCount { get; private set; }

    /// <summary>Gets the packets the network dropped so far (loss, a drop rule, or no node at the destination).</summary>
    public long DroppedCount { get; private set; }

    /// <summary>Gets or sets the impairments of UDP packets.</summary>
    public SipLoopImpairment Impairment { get; set; } = SipLoopImpairment.None;

    /// <summary>Gets or sets a rule that drops a packet when it returns true (applied to every transport).</summary>
    public Func<SipLoopPacket, bool>? DropRule { get; set; }

    /// <summary>Gets every packet sent, in send order, with its fate.</summary>
    public IReadOnlyList<SipLoopPacket> Log
    {
        get
        {
            lock (gate)
            {
                return [.. log];
            }
        }
    }

    /// <summary>Gets the packets delivered so far.</summary>
    public int Delivered { get; private set; }

    public TimeProvider Time => time;

    /// <summary>Creates a node listening on <paramref name="endPoint"/> for <paramref name="protocols"/> (UDP when none given).</summary>
    public SipLoopTransport CreateTransport(IPEndPoint endPoint, params SipTransportProtocol[] protocols)
    {
        var transport = new SipLoopTransport(this, endPoint, protocols.Length == 0 ? [SipTransportProtocol.Udp] : protocols);
        lock (gate)
        {
            nodes.Add(endPoint, transport);
        }

        return transport;
    }

    /// <summary>Makes every send to <paramref name="endPoint"/> fail with <paramref name="error"/> until <see cref="ClearFailure"/>.</summary>
    public void FailSendsTo(IPEndPoint endPoint, SipTransportError error = SipTransportError.ConnectFailed)
    {
        lock (gate)
        {
            failures[endPoint] = error;
        }
    }

    public void ClearFailure(IPEndPoint endPoint)
    {
        lock (gate)
        {
            failures.Remove(endPoint);
        }
    }

    internal void Remove(SipLoopTransport transport)
    {
        lock (gate)
        {
            nodes.Remove(transport.EndPoint);
        }
    }

    internal void Send(SipLoopTransport from, SipTransportProtocol protocol, IPEndPoint to, ReadOnlySpan<byte> bytes)
    {
        byte[] copy = bytes.ToArray();
        TimeSpan sentAt = time.GetElapsedTime(startTimestamp);
        var packet = new SipLoopPacket(protocol, from.EndPoint, to, copy, sentAt);
        bool reliable = protocol != SipTransportProtocol.Udp;
        SipLoopImpairment impairment = Impairment;
        lock (gate)
        {
            if (failures.TryGetValue(to, out SipTransportError error))
            {
                log.Add(packet with { Dropped = true });
                throw new SipTransportException(error, $"Loop send to {to} fails by test setup.");
            }

            SentCount++;
            bool known = nodes.TryGetValue(to, out SipLoopTransport? destination) && destination.Accepts(protocol);
            if (!known && reliable)
            {
                log.Add(packet with { Dropped = true });
                throw new SipTransportException(SipTransportError.ConnectFailed, $"No {protocol} node listens on {to}.");
            }

            Random draws = !reliable && ImpairByPacketIdentity ? IdentityRandom(packet) : random;
            bool dropped = !known || (DropRule?.Invoke(packet) ?? false) || (!reliable && draws.NextDouble() < impairment.LossRate);
            if (KeepLog)
            {
                log.Add(packet with { Dropped = dropped });
            }

            if (dropped)
            {
                DroppedCount++;
                return;
            }

            TimeSpan delay = impairment.Latency;
            if (!reliable && draws.NextDouble() < impairment.ReorderRate)
            {
                delay += impairment.ReorderDelay;
            }

            Schedule(packet, delay);
            if (!reliable && draws.NextDouble() < impairment.DuplicateRate)
            {
                Schedule(packet, delay + impairment.Latency);
            }
        }
    }

    /// <summary>A generator seeded from the packet's identity and occurrence (called under the lock).</summary>
    private Random IdentityRandom(SipLoopPacket packet)
    {
        ReadOnlySpan<byte> bytes = packet.Bytes;
        ulong hash = 14695981039346656037UL;
        Mix(ref hash, BitConverter.GetBytes(seed));
        Mix(ref hash, System.Text.Encoding.ASCII.GetBytes(packet.From.ToString()));
        int lineEnd = bytes.IndexOf((byte)'\r');
        Mix(ref hash, lineEnd < 0 ? bytes : bytes[..lineEnd]);
        MixHeader(ref hash, bytes, "\r\nCall-ID:"u8);
        MixHeader(ref hash, bytes, "\r\nCSeq:"u8, methodOnly: true);
        occurrences.TryGetValue(hash, out int seen);
        occurrences[hash] = seen + 1;
        ulong keyed = hash;
        Mix(ref keyed, BitConverter.GetBytes(seen));
        return new Random((int)(keyed ^ (keyed >> 32)));

        static void MixHeader(ref ulong hash, ReadOnlySpan<byte> message, ReadOnlySpan<byte> name, bool methodOnly = false)
        {
            int start = message.IndexOf(name);
            if (start < 0)
            {
                return;
            }

            ReadOnlySpan<byte> rest = message[(start + name.Length)..];
            int end = rest.IndexOf((byte)'\r');
            ReadOnlySpan<byte> value = (end < 0 ? rest : rest[..end]).Trim((byte)' ');
            if (methodOnly && value.LastIndexOf((byte)' ') is int space and >= 0)
            {
                // The CSeq number of a new INVITE is random (RFC 3261 section 8.1.1.5); the method identifies the request.
                value = value[(space + 1)..];
            }

            Mix(ref hash, value);
        }

        static void Mix(ref ulong hash, ReadOnlySpan<byte> data)
        {
            // FNV-1a: stable across processes, unlike HashCode.
            foreach (byte b in data)
            {
                hash = (hash ^ b) * 1099511628211UL;
            }
        }
    }

    private void Schedule(SipLoopPacket packet, TimeSpan delay)
    {
        ITimer? timer = null;
        timer = time.CreateTimer(
            _ =>
            {
                timer!.Dispose();
                Deliver(packet);
            },
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void Deliver(SipLoopPacket packet)
    {
        SipLoopTransport? destination;
        lock (gate)
        {
            nodes.TryGetValue(packet.To, out destination);
            if (destination is not null)
            {
                Delivered++;
            }
        }

        destination?.Receive(packet);
    }
}

/// <summary>
/// One node of a <see cref="SipLoopNetwork"/>, implementing <see cref="ISipTransport"/> for the layers above the transport.
/// Requests are encoded once for a route naming the node's address; there are no connections, aliases, or size switch
/// (those belong to the socket transport and its own tests).
/// </summary>
internal sealed class SipLoopTransport : ISipTransport
{
    private readonly SipLoopNetwork network;
    private readonly Dictionary<SipTransportProtocol, SipListener> listeners = [];
    private ISipTransportSink? sink;

    internal SipLoopTransport(SipLoopNetwork network, IPEndPoint endPoint, IReadOnlyList<SipTransportProtocol> protocols)
    {
        this.network = network;
        EndPoint = endPoint;
        foreach (SipTransportProtocol protocol in protocols.Distinct())
        {
            listeners[protocol] = new SipListener(
                $"loop-{protocol.ToString().ToLowerInvariant()}",
                new SipListenerOptions { Protocol = protocol, EndPoint = endPoint },
                endPoint);
        }
    }

    public IPEndPoint EndPoint { get; }

    public IReadOnlyList<SipListener> Listeners => [.. listeners.Values];

    public void Start(ISipTransportSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (Interlocked.CompareExchange(ref this.sink, sink, null) is not null)
        {
            throw new InvalidOperationException("The loop transport has already started.");
        }
    }

    public SipAdvertisedAddress GetAdvertisedAddress(SipTransportProtocol protocol, IPAddress destination)
    {
        SipListener listener = ListenerFor(protocol);
        return new SipAdvertisedAddress(EndPoint.Address.ToString(), EndPoint.Port, listener);
    }

    public ValueTask<SipSendRoute> SendRequestAsync<TState>(SipSendTarget target, TState state, SipMessageEncoder<TState> encoder, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SipSendRoute>(cancellationToken);
        }

        try
        {
            SipSendRoute route = Route(target);
            using var writer = new SipPooledBufferWriter();
            encoder(route, state, writer);
            network.Send(this, target.Protocol, target.EndPoint, writer.WrittenSpan);
            return ValueTask.FromResult(route);
        }
        catch (SipTransportException exception)
        {
            return ValueTask.FromException<SipSendRoute>(exception);
        }
    }

    public ValueTask<SipSendRoute> SendAsync(SipSendTarget target, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SipSendRoute>(cancellationToken);
        }

        try
        {
            SipSendRoute route = Route(target);
            network.Send(this, target.Protocol, target.EndPoint, message.Span);
            return ValueTask.FromResult(route);
        }
        catch (SipTransportException exception)
        {
            return ValueTask.FromException<SipSendRoute>(exception);
        }
    }

    public ValueTask SendToSourceAsync(SipTransportSource source, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        try
        {
            network.Send(this, source.Protocol, source.RemoteEndPoint, message.Span);
            return ValueTask.CompletedTask;
        }
        catch (SipTransportException exception)
        {
            return ValueTask.FromException(exception);
        }
    }

    public bool TryGetConnection(string connectionId, [NotNullWhen(true)] out SipStreamConnection? connection)
    {
        connection = null;
        return false;
    }

    public bool TryAddAlias(SipStreamConnection connection, string sentByHost, int? sentByPort) => false;

    public SipKeepAlive StartKeepAlive(SipKeepAliveOptions options) => new LoopKeepAlive(options);

    public ValueTask DisposeAsync()
    {
        network.Remove(this);
        return ValueTask.CompletedTask;
    }

    internal bool Accepts(SipTransportProtocol protocol) => listeners.ContainsKey(protocol);

    internal void Receive(SipLoopPacket packet)
    {
        if (sink is not { } target || !listeners.TryGetValue(packet.Protocol, out SipListener? listener))
        {
            return;
        }

        target.OnMessage(packet.Bytes, new SipTransportSource(packet.Protocol, listener, EndPoint, packet.From, null));
    }

    private SipSendRoute Route(SipSendTarget target)
    {
        SipListener listener = ListenerFor(target.Protocol);
        return new SipSendRoute(target.Protocol, listener, EndPoint.Address.ToString(), EndPoint.Port, advertiseAlias: false, target.EndPoint, null);
    }

    private SipListener ListenerFor(SipTransportProtocol protocol) =>
        listeners.TryGetValue(protocol, out SipListener? listener)
            ? listener
            : throw new SipTransportException(SipTransportError.SendFailed, $"The loop node {EndPoint} has no {protocol} listener.");

    private sealed class LoopKeepAlive(SipKeepAliveOptions options) : SipKeepAlive(options)
    {
        protected override void DisposeCore()
        {
        }
    }
}
