#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Media.Diagnostics;
using HPD.Media.Stun;

namespace HPD.Media.Sip;

/// <summary>
/// What a keep-alive flow sends (RFC 5626 section 4.4).
/// </summary>
internal enum SipKeepAliveKind
{
    /// <summary>CRLFCRLF: a ping answered by a CRLF pong on TCP and TLS; unanswered on UDP.</summary>
    Crlf = 0,

    /// <summary>A STUN Binding request on UDP (RFC 5626 section 4.4.2), which also detects a changed NAT mapping.</summary>
    Stun = 1
}

/// <summary>
/// Why a keep-alive flow failed. The registration that owns the flow re-registers.
/// </summary>
internal enum SipKeepAliveFailure
{
    /// <summary>No pong or STUN response arrived in time.</summary>
    Timeout = 0,

    /// <summary>The STUN mapped address changed: the NAT binding was lost and recreated (<c>re/sip/keepalive_udp.c:82-104</c>).</summary>
    MappingChanged = 1,

    /// <summary>The flow's connection closed.</summary>
    ConnectionClosed = 2,

    /// <summary>A keep-alive could not be sent.</summary>
    SendFailed = 3,

    /// <summary>The STUN server answered with an error response.</summary>
    ErrorResponse = 4
}

/// <summary>
/// What a keep-alive flow needs: the flow (transport, remote, connection or socket), what to send, how often, and whom
/// to tell when it fails.
/// </summary>
internal sealed record SipKeepAliveOptions
{
    /// <summary>Gets the flow's transport.</summary>
    public required SipTransportProtocol Protocol { get; init; }

    /// <summary>Gets the flow's remote endpoint (the registrar or edge proxy as resolved).</summary>
    public required IPEndPoint RemoteEndPoint { get; init; }

    /// <summary>Gets the UDP listener the flow uses (the socket the REGISTER left from), or null to choose by address family.</summary>
    public SipListener? Listener { get; init; }

    /// <summary>Gets the connection of a TCP or TLS flow, or null to find the open connection to <see cref="RemoteEndPoint"/>.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>Gets what to send: CRLF, or STUN (UDP only, RFC 5626 outbound).</summary>
    public SipKeepAliveKind Kind { get; init; } = SipKeepAliveKind.Crlf;

    /// <summary>
    /// Gets the interval: the Flow-Timer of an RFC 5626 flow, else null for the configured UDP (30 s) or stream (90 s)
    /// keep-alive interval.
    /// </summary>
    public TimeSpan? Interval { get; init; }

    /// <summary>Gets a value indicating whether each interval is drawn uniformly from 80-100 % of <see cref="Interval"/> (RFC 5626 section 4.4.1).</summary>
    public bool Jitter { get; init; }

    /// <summary>Gets the callback told once when the flow fails; it runs on a timer or receive thread and must not block.</summary>
    public Action<SipKeepAlive, SipKeepAliveFailure>? Failed { get; init; }

    /// <summary>Gets the callback told the first STUN mapped address (the flow's public address), or null.</summary>
    public Action<SipKeepAlive, IPEndPoint>? MappedAddressDiscovered { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(RemoteEndPoint);
        if (Interval is { } interval && (interval <= TimeSpan.Zero || interval == Timeout.InfiniteTimeSpan))
        {
            throw new ArgumentOutOfRangeException(nameof(Interval), interval, "The keep-alive interval must be a positive, finite duration.");
        }

        if (Kind == SipKeepAliveKind.Stun && Protocol != SipTransportProtocol.Udp)
        {
            throw new ArgumentException("STUN keep-alives run on UDP flows; TCP and TLS flows use CRLF (RFC 5626 section 4.4).", nameof(Kind));
        }
    }
}

/// <summary>
/// A running keep-alive flow (RFC 5626 section 4.4). Dispose it when the registration ends.
/// </summary>
internal abstract class SipKeepAlive : IDisposable
{
    private int failed;
    private int disposedFlag;

    /// <summary>Creates the flow.</summary>
    protected SipKeepAlive(SipKeepAliveOptions options)
    {
        Options = options;
    }

    /// <summary>Gets the options the flow was started with.</summary>
    public SipKeepAliveOptions Options { get; }

    /// <summary>Gets the failure, once the flow has failed.</summary>
    public SipKeepAliveFailure? Failure { get; private set; }

    /// <summary>Gets a value indicating whether the flow has failed.</summary>
    public bool IsFailed => Volatile.Read(ref failed) != 0;

    /// <summary>Gets the first STUN mapped address, or null.</summary>
    public IPEndPoint? MappedAddress { get; protected set; }

    /// <summary>Gets the number of keep-alives sent (STUN retransmissions included).</summary>
    public int Sent => Volatile.Read(ref sent);

    private int sent;

    /// <summary>Gets a value indicating whether the flow has stopped (disposed by its owner, or after a failure).</summary>
    public bool IsDisposed => Volatile.Read(ref disposedFlag) != 0;

    /// <summary>Gets or sets a callback run once when the flow stops (the transport forgets it).</summary>
    internal Action<SipKeepAlive>? Stopped { get; set; }

    /// <summary>Stops the flow.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0)
        {
            return;
        }

        DisposeCore();
        Stopped?.Invoke(this);
    }

    /// <summary>Releases the flow's timer, connection, or STUN registration; called once.</summary>
    protected abstract void DisposeCore();

    /// <summary>Returns <paramref name="interval"/> scaled by a uniform factor in [0.8, 1.0] (RFC 5626 section 4.4.1; <c>re/sip/keepalive.c:53-56</c>).</summary>
    internal static TimeSpan Jittered(TimeSpan interval, Func<double> uniform)
    {
        double factor = 0.8 + (0.2 * Math.Clamp(uniform(), 0.0, 1.0));
        return TimeSpan.FromTicks((long)(interval.Ticks * factor));
    }

    /// <summary>Called by a stream connection when it closes.</summary>
    internal virtual void OnConnectionClosed(SipConnectionCloseReason reason)
    {
    }

    /// <summary>Counts one keep-alive sent.</summary>
    protected void CountSent() => Interlocked.Increment(ref sent);

    /// <summary>Marks the flow failed and tells the owner, once.</summary>
    protected bool ReportFailure(SipKeepAliveFailure failure)
    {
        if (Interlocked.Exchange(ref failed, 1) != 0)
        {
            return false;
        }

        Failure = failure;
        Options.Failed?.Invoke(this, failure);
        return true;
    }
}

/// <summary>
/// CRLF keep-alives on a TCP or TLS connection: the flow pins the connection and sets its ping interval; a missing pong
/// or a closed connection fails the flow.
/// </summary>
internal sealed class SipStreamKeepAlive : SipKeepAlive
{
    private readonly SipStreamConnection connection;

    /// <summary>Attaches the flow to <paramref name="connection"/>.</summary>
    public SipStreamKeepAlive(SipKeepAliveOptions options, SipStreamConnection connection)
        : base(options)
    {
        this.connection = connection;
        connection.AddKeepAlive(this);
    }

    /// <summary>Gets the connection.</summary>
    public SipStreamConnection Connection => connection;

    /// <inheritdoc />
    protected override void DisposeCore() => connection.RemoveKeepAlive(this);

    internal override void OnConnectionClosed(SipConnectionCloseReason reason)
    {
        if (!IsDisposed)
        {
            ReportFailure(reason == SipConnectionCloseReason.KeepAliveTimeout ? SipKeepAliveFailure.Timeout : SipKeepAliveFailure.ConnectionClosed);
            Dispose();
        }
    }
}

/// <summary>
/// CRLFCRLF datagrams at a fixed interval on a UDP flow behind NAT. Nothing answers them; they keep the NAT
/// binding open.
/// </summary>
internal sealed class SipUdpCrlfKeepAlive : SipKeepAlive
{
    private static readonly byte[] Ping = "\r\n\r\n"u8.ToArray();

    private readonly SipUdpTransport transport;
    private readonly SocketAddress remote;
    private readonly TimeSpan interval;
    private readonly Func<double> jitter;
    private readonly ITimer timer;

    /// <summary>Starts the flow; the first keep-alive goes out after one interval.</summary>
    public SipUdpCrlfKeepAlive(SipKeepAliveOptions options, SipUdpTransport transport, TimeSpan interval, TimeProvider time, Func<double> jitter)
        : base(options)
    {
        this.transport = transport;
        remote = options.RemoteEndPoint.Serialize();
        this.interval = interval;
        this.jitter = jitter;
        timer = time.CreateTimer(static s => ((SipUdpCrlfKeepAlive)s!).OnTimer(), this, NextDelay(), Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc />
    protected override void DisposeCore() => timer.Dispose();

    private TimeSpan NextDelay() => Options.Jitter ? Jittered(interval, jitter) : interval;

    private void OnTimer()
    {
        if (IsDisposed)
        {
            return;
        }

        try
        {
            transport.Send(Ping, remote);
            CountSent();
        }
        catch (SipTransportException)
        {
            ReportFailure(SipKeepAliveFailure.SendFailed);
            Dispose();
            return;
        }

        timer.Change(NextDelay(), Timeout.InfiniteTimeSpan);
    }
}

/// <summary>
/// STUN Binding keep-alives on an RFC 5626 UDP flow (section 4.4.2): one request per interval, retransmitted per RFC 5389
/// section 7.2.1 (RTO 500 ms doubling, 7 requests, a final wait of 16 RTO: 39.5 s), the first mapped address remembered,
/// a changed mapping or no response failing the flow (<c>re/sip/keepalive_udp.c:61-131</c>).
/// </summary>
internal sealed class SipUdpStunKeepAlive : SipKeepAlive, ISipStunClient
{
    /// <summary>RFC 5389 section 7.2.1 initial retransmission timeout.</summary>
    internal static readonly TimeSpan InitialRto = TimeSpan.FromMilliseconds(500);

    /// <summary>RFC 5389 section 7.2.1 Rc: requests per transaction.</summary>
    internal const int MaxRequests = 7;

    /// <summary>RFC 5389 section 7.2.1 Rm: the final wait in RTO units.</summary>
    internal const int FinalWaitMultiplier = 16;

    private readonly SipUdpTransport transport;
    private readonly SipStunBinding binding;
    private readonly SocketAddress remote;
    private readonly TimeSpan interval;
    private readonly Func<double> jitter;
    private readonly ITimer timer;
    private readonly object gate = new();
    private StunTransactionId transactionId;
    private bool inTransaction;
    private int requests;
    private TimeSpan rto;
    private bool stopped;

    /// <summary>Starts the flow; the first request goes out after one interval.</summary>
    public SipUdpStunKeepAlive(
        SipKeepAliveOptions options,
        SipUdpTransport transport,
        SipStunBinding binding,
        TimeSpan interval,
        TimeProvider time,
        Func<double> jitter)
        : base(options)
    {
        this.transport = transport;
        this.binding = binding;
        remote = options.RemoteEndPoint.Serialize();
        this.interval = interval;
        this.jitter = jitter;
        timer = time.CreateTimer(static s => ((SipUdpStunKeepAlive)s!).OnTimer(), this, NextInterval(), Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc />
    protected override void DisposeCore()
    {
        lock (gate)
        {
            stopped = true;
            if (inTransaction)
            {
                binding.Unregister(transactionId);
                inTransaction = false;
            }

            timer.Dispose();
        }
    }

    /// <inheritdoc />
    public void OnStunResponse(IPEndPoint source, bool success, IPEndPoint? mapped)
    {
        if (!source.Equals(Options.RemoteEndPoint))
        {
            return;
        }

        SipKeepAliveFailure? failure = null;
        bool discovered = false;
        lock (gate)
        {
            if (stopped || !inTransaction)
            {
                return;
            }

            binding.Unregister(transactionId);
            inTransaction = false;
            if (!success || mapped is null)
            {
                failure = SipKeepAliveFailure.ErrorResponse;
            }
            else if (MappedAddress is null)
            {
                MappedAddress = mapped;
                discovered = true;
            }
            else if (!MappedAddress.Equals(mapped))
            {
                failure = SipKeepAliveFailure.MappingChanged;
            }

            if (failure is null)
            {
                timer.Change(NextInterval(), Timeout.InfiniteTimeSpan);
            }
        }

        if (discovered)
        {
            Options.MappedAddressDiscovered?.Invoke(this, mapped!);
        }

        if (failure is { } reason)
        {
            ReportFailure(reason);
            Dispose();
        }
    }

    private TimeSpan NextInterval() => Options.Jitter ? Jittered(interval, jitter) : interval;

    private void OnTimer()
    {
        bool timedOut = false;
        lock (gate)
        {
            if (stopped)
            {
                return;
            }

            if (!inTransaction)
            {
                transactionId = StunTransactionId.CreateRandom();
                binding.Register(transactionId, this);
                inTransaction = true;
                requests = 0;
                rto = InitialRto;
            }
            else if (requests >= MaxRequests)
            {
                binding.Unregister(transactionId);
                inTransaction = false;
                timedOut = true;
            }

            if (!timedOut)
            {
                SendRequestLocked();
            }
        }

        if (timedOut)
        {
            ReportFailure(SipKeepAliveFailure.Timeout);
            Dispose();
        }
    }

    // Sends one request and arms the next retransmission (or the final wait). A send failure ends the flow.
    private void SendRequestLocked()
    {
        Span<byte> request = stackalloc byte[StunMessage.HeaderLength];
        int length = SipStunBinding.WriteBindingRequest(request, transactionId);
        try
        {
            transport.Send(request[..length], remote);
            CountSent();
        }
        catch (SipTransportException)
        {
            binding.Unregister(transactionId);
            inTransaction = false;
            stopped = true;
            timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            // Reported off the lock, like every other callback.
            ThreadPool.UnsafeQueueUserWorkItem(
                static s =>
                {
                    s.ReportFailure(SipKeepAliveFailure.SendFailed);
                    s.Dispose();
                },
                this,
                preferLocal: false);
            return;
        }

        requests++;
        TimeSpan wait = requests >= MaxRequests ? InitialRto * FinalWaitMultiplier : rto;
        rto += rto;
        timer.Change(wait, Timeout.InfiniteTimeSpan);
    }
}
