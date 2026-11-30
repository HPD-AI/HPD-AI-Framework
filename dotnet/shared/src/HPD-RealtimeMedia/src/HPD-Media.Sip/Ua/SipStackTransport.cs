#nullable enable

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace HPD.Media.Sip;

/// <summary>
/// The stack's view of the transport: wraps the socket transport (or a test loop transport) to count messages per method
/// and status class, drop sources above the flood threshold before parsing, produce trace entries, and tell
/// the stack about closed connections (registration flow recovery). Everything else is forwarded unchanged.
/// </summary>
/// <remarks>
/// The decorator adds no allocation on the steady-state path: statistics read the start line in place, and the bytes of
/// an outgoing request are read from the transport's own pooled encoding buffer. Trace entries copy the message only when
/// a trace handler is configured or the message trace log category is enabled at Trace level.
/// </remarks>
internal sealed class SipStackTransport : ISipTransport, ISipTransportSink
{
    private readonly ISipTransport inner;
    private readonly SipStackStatistics statistics;
    private readonly SipLimiter limiter;
    private readonly SipTracer tracer;
    private readonly SipParserLimits parserLimits;
    private ISipTransportSink? sink;

    public SipStackTransport(ISipTransport inner, SipStackStatistics statistics, SipLimiter limiter, SipTracer tracer, SipParserLimits parserLimits)
    {
        this.inner = inner;
        this.statistics = statistics;
        this.limiter = limiter;
        this.tracer = tracer;
        this.parserLimits = parserLimits;
    }

    /// <summary>Gets the wrapped transport.</summary>
    public ISipTransport Inner => inner;

    /// <summary>Gets or sets the callback told when a stream connection closes (after the transaction layer).</summary>
    public Action<SipStreamConnection, SipConnectionCloseReason>? ConnectionClosed { get; set; }

    /// <inheritdoc />
    public IReadOnlyList<SipListener> Listeners => inner.Listeners;

    /// <inheritdoc />
    public void Start(ISipTransportSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (Interlocked.CompareExchange(ref this.sink, sink, null) is not null)
        {
            throw new InvalidOperationException("The transport has already started.");
        }

        inner.Start(this);
    }

    /// <inheritdoc />
    public SipAdvertisedAddress GetAdvertisedAddress(SipTransportProtocol protocol, IPAddress destination) =>
        inner.GetAdvertisedAddress(protocol, destination);

    /// <inheritdoc />
    public async ValueTask<SipSendRoute> SendRequestAsync<TState>(SipSendTarget target, TState state, SipMessageEncoder<TState> encoder, CancellationToken cancellationToken)
    {
        var observed = new ObservedEncoding<TState>(this, state, encoder);
        SipSendRoute route = await inner.SendRequestAsync(target, observed, ObservedEncoding<TState>.Encode, cancellationToken).ConfigureAwait(false);
        observed.Complete(in route);
        return route;
    }

    /// <inheritdoc />
    public async ValueTask<SipSendRoute> SendAsync(SipSendTarget target, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        SipSendRoute route = await inner.SendAsync(target, message, cancellationToken).ConfigureAwait(false);
        Sent(message.Span, route.Protocol, route.Connection?.LocalEndPoint ?? route.Listener.BoundEndPoint, route.RemoteEndPoint, route.Connection?.Id);
        return route;
    }

    /// <inheritdoc />
    public async ValueTask SendToSourceAsync(SipTransportSource source, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        await inner.SendToSourceAsync(source, message, cancellationToken).ConfigureAwait(false);
        Sent(message.Span, source.Protocol, source.LocalEndPoint, source.RemoteEndPoint, source.ConnectionId);
    }

    /// <inheritdoc />
    public bool TryGetConnection(string connectionId, [NotNullWhen(true)] out SipStreamConnection? connection) =>
        inner.TryGetConnection(connectionId, out connection);

    /// <inheritdoc />
    public bool TryAddAlias(SipStreamConnection connection, string sentByHost, int? sentByPort) =>
        inner.TryAddAlias(connection, sentByHost, sentByPort);

    /// <inheritdoc />
    public SipKeepAlive StartKeepAlive(SipKeepAliveOptions options) => inner.StartKeepAlive(options);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    // ---- ISipTransportSink ----

    /// <inheritdoc />
    public void OnMessage(ReadOnlySpan<byte> message, in SipTransportSource source)
    {
        if (sink is not { } target)
        {
            return;
        }

        if (!limiter.TryTake(SipLimitKind.Messages, source.RemoteEndPoint.Address))
        {
            statistics.CountFloodDropped();
            return;
        }

        bool peeked = SipMessagePeekInfo.TryRead(message, out SipMessagePeekInfo info);
        if (peeked)
        {
            statistics.CountReceived(in info);
        }

        if (tracer.IsEnabled)
        {
            string? error = peeked ? SipTracer.DescribeParseFailure(message, source.IsReliable, parserLimits) : "MalformedStartLine";
            tracer.Trace(SipTraceDirection.Received, source.Protocol, source.LocalEndPoint, source.RemoteEndPoint, source.ConnectionId, message, error);
        }

        target.OnMessage(message, in source);
    }

    /// <inheritdoc />
    public void OnFramingError(SipFramingError error, ReadOnlySpan<byte> head, in SipTransportSource source)
    {
        if (tracer.IsEnabled)
        {
            tracer.Trace(SipTraceDirection.Received, source.Protocol, source.LocalEndPoint, source.RemoteEndPoint, source.ConnectionId, head, "Framing: " + error.ToString());
        }

        sink?.OnFramingError(error, head, in source);
    }

    /// <inheritdoc />
    public void OnConnectionClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error)
    {
        sink?.OnConnectionClosed(connection, reason, error);
        ConnectionClosed?.Invoke(connection, reason);
    }

    private void Sent(ReadOnlySpan<byte> message, SipTransportProtocol protocol, IPEndPoint? local, IPEndPoint remote, string? connectionId)
    {
        if (SipMessagePeekInfo.TryRead(message, out SipMessagePeekInfo info))
        {
            statistics.CountSent(in info);
        }

        if (tracer.IsEnabled)
        {
            tracer.Trace(SipTraceDirection.Sent, protocol, local, remote, connectionId, message, null);
        }
    }

    /// <summary>
    /// Wraps the transaction layer's encoder: after it writes the message for the route the transport picked, the bytes are
    /// read for statistics and, when tracing, copied; the trace entry is emitted once the send succeeded.
    /// </summary>
    private sealed class ObservedEncoding<TState>
    {
        private readonly SipStackTransport owner;
        private readonly TState state;
        private readonly SipMessageEncoder<TState> encoder;
        private SipMessagePeekInfo info;
        private bool peeked;
        private byte[]? traced;

        public ObservedEncoding(SipStackTransport owner, TState state, SipMessageEncoder<TState> encoder)
        {
            this.owner = owner;
            this.state = state;
            this.encoder = encoder;
        }

        public static void Encode(in SipSendRoute route, ObservedEncoding<TState> self, IBufferWriter<byte> destination)
        {
            if (destination is SipPooledBufferWriter pooled)
            {
                int start = pooled.WrittenCount;
                self.encoder(in route, self.state, pooled);
                self.Observe(pooled.WrittenSpan[start..]);
                return;
            }

            // A transport that encodes into another writer: encode into a pooled buffer first, then copy.
            using var buffer = new SipPooledBufferWriter();
            self.encoder(in route, self.state, buffer);
            self.Observe(buffer.WrittenSpan);
            destination.Write(buffer.WrittenSpan);
        }

        public void Complete(in SipSendRoute route)
        {
            if (peeked)
            {
                owner.statistics.CountSent(in info);
            }

            if (traced is not null)
            {
                owner.tracer.Trace(
                    SipTraceDirection.Sent,
                    route.Protocol,
                    route.Connection?.LocalEndPoint ?? route.Listener.BoundEndPoint,
                    route.RemoteEndPoint,
                    route.Connection?.Id,
                    traced,
                    null);
            }
        }

        private void Observe(ReadOnlySpan<byte> bytes)
        {
            // The encoder runs once per route tried (UDP to TCP switch); the last encoding is the one that went out.
            peeked = SipMessagePeekInfo.TryRead(bytes, out info);
            if (owner.tracer.IsEnabled)
            {
                traced = bytes.ToArray();
            }
        }
    }
}
