#nullable enable

using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using HPD.Buffers;

namespace HPD.Media.Transport;

/// <summary>
/// Describes coarse datagram path state.
/// </summary>
public enum PathState
{
    Created = 0,
    Connecting = 1,
    Ready = 2,
    Degraded = 3,
    Failed = 4,
    Closed = 5
}

/// <summary>
/// Gives a best-effort classification for received datagrams.
/// </summary>
public enum DatagramProtocolHint
{
    Unknown = 0,
    Stun = 1,
    Dtls = 2,
    SrtpOrSrtcp = 3
}

/// <summary>
/// Represents a complete datagram received from a selected path.
/// </summary>
public readonly struct Datagram
{
    /// <summary>Gets the complete datagram payload.</summary>
    public required ReadOnlyMemory<byte> Payload { get; init; }

    /// <summary>Gets the local endpoint that received the datagram.</summary>
    public required IPEndPoint LocalEndPoint { get; init; }

    /// <summary>Gets the remote endpoint that sent the datagram.</summary>
    public required IPEndPoint RemoteEndPoint { get; init; }

    /// <summary>Gets the receive timestamp.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Gets a best-effort protocol hint.</summary>
    public DatagramProtocolHint Hint { get; init; }
}

/// <summary>
/// Transfers ownership of a retained datagram backed by leased memory.
/// </summary>
public readonly struct OwnedDatagram : IDisposable
{
    /// <summary>Gets the retained datagram.</summary>
    public required Datagram Datagram { get; init; }

    /// <summary>Gets the lease that owns the memory referenced by the datagram.</summary>
    public required IByteBufferLease Lease { get; init; }

    /// <summary>Releases the owned datagram memory.</summary>
    public void Dispose() => Lease.Dispose();
}

/// <summary>
/// Represents a stack-only datagram view over caller-owned bytes.
/// </summary>
public readonly ref struct DatagramView
{
    /// <summary>Initializes a new instance of the <see cref="DatagramView"/> struct.</summary>
    public DatagramView(
        ReadOnlySpan<byte> payload,
        IPEndPoint localEndPoint,
        IPEndPoint remoteEndPoint,
        DateTimeOffset receivedAt,
        DatagramProtocolHint hint = DatagramProtocolHint.Unknown)
    {
        Payload = payload;
        LocalEndPoint = localEndPoint;
        RemoteEndPoint = remoteEndPoint;
        ReceivedAt = receivedAt;
        Hint = hint;
    }

    /// <summary>Gets the complete datagram payload.</summary>
    public ReadOnlySpan<byte> Payload { get; }

    /// <summary>Gets the local endpoint that received the datagram.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Gets the remote endpoint that sent the datagram.</summary>
    public IPEndPoint RemoteEndPoint { get; }

    /// <summary>Gets the receive timestamp.</summary>
    public DateTimeOffset ReceivedAt { get; }

    /// <summary>Gets a best-effort protocol hint.</summary>
    public DatagramProtocolHint Hint { get; }
}

/// <summary>
/// Classifies a datagram by its first bytes using the RFC 7983 demultiplexing ranges.
/// </summary>
public static class DatagramProtocolClassifier
{
    /// <summary>Classifies one datagram payload.</summary>
    public static DatagramProtocolHint Classify(ReadOnlySpan<byte> payload)
    {
        if (IsStun(payload))
        {
            return DatagramProtocolHint.Stun;
        }

        if (!payload.IsEmpty && payload[0] is >= 20 and <= 63)
        {
            return DatagramProtocolHint.Dtls;
        }

        if (!payload.IsEmpty && payload[0] is >= 128 and <= 191)
        {
            return DatagramProtocolHint.SrtpOrSrtcp;
        }

        return DatagramProtocolHint.Unknown;
    }

    private static bool IsStun(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 20 ||
            (payload[0] & 0xC0) != 0 ||
            payload[4] != 0x21 ||
            payload[5] != 0x12 ||
            payload[6] != 0xA4 ||
            payload[7] != 0x42)
        {
            return false;
        }

        int messageLength = (payload[2] << 8) | payload[3];
        return (messageLength & 0x03) == 0 &&
            messageLength == payload.Length - 20;
    }
}

/// <summary>
/// Represents the result of a caller-buffer datagram receive operation.
/// </summary>
public readonly struct DatagramReceiveResult
{
    /// <summary>Gets a value indicating whether a datagram was received.</summary>
    public required bool HasDatagram { get; init; }

    /// <summary>Gets the number of bytes written to the caller-provided buffer.</summary>
    public int BytesWritten { get; init; }

    /// <summary>Gets the local endpoint that received the datagram.</summary>
    public IPEndPoint? LocalEndPoint { get; init; }

    /// <summary>Gets the remote endpoint that sent the datagram.</summary>
    public IPEndPoint? RemoteEndPoint { get; init; }

    /// <summary>Gets the receive timestamp.</summary>
    public DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Gets a best-effort protocol hint.</summary>
    public DatagramProtocolHint Hint { get; init; }

    /// <summary>Gets a value indicating whether the path completed.</summary>
    public bool IsCompleted => !HasDatagram;
}

/// <summary>
/// Represents a datagram path state transition.
/// </summary>
public readonly struct PathStateChange
{
    /// <summary>Gets the new path state.</summary>
    public required PathState State { get; init; }

    /// <summary>Gets the transition timestamp.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Gets an optional transition reason.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// Receives datagrams without requiring per-datagram collection allocation.
/// </summary>
public interface IDatagramSink
{
    /// <summary>Attempts to accept a received datagram.</summary>
    bool TryWrite(in Datagram datagram);
}

/// <summary>
/// Represents a selected, validated, liveness-monitored datagram path.
/// </summary>
public interface IDatagramPath : IAsyncDisposable
{
    /// <summary>Gets the selected local endpoint.</summary>
    IPEndPoint LocalEndPoint { get; }

    /// <summary>Gets the selected remote endpoint.</summary>
    IPEndPoint RemoteEndPoint { get; }

    /// <summary>Gets the current path state.</summary>
    PathState State { get; }

    /// <summary>Reads the next path state change or null when state events complete.</summary>
    ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default);

    /// <summary>Receives one non-control datagram into a caller-provided buffer.</summary>
    ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default);

    /// <summary>Sends one complete datagram on the selected path.</summary>
    ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional ergonomic datagram receive facade.
/// </summary>
public interface IAsyncDatagramPath : IDatagramPath
{
    /// <summary>Receives complete non-control datagrams from the selected path.</summary>
    IAsyncEnumerable<Datagram> ReceiveDatagramsAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads path state changes.</summary>
    IAsyncEnumerable<PathStateChange> StateChangesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Reuses one linked cancellation source while the tokens it links stay the same, so a receive
/// loop that passes the same token on every call does not allocate per call. Not thread-safe:
/// for one reader at a time, which is how datagram paths are read.
/// </summary>
public sealed class LinkedCancellationCache : IDisposable
{
    private CancellationTokenSource? linked;
    private CancellationToken first;
    private CancellationToken second;

    /// <summary>Gets a token canceled when either token is, creating a new source only when they change.</summary>
    public CancellationToken Link(CancellationToken caller, CancellationToken own)
    {
        if (!caller.CanBeCanceled)
        {
            return own;
        }

        if (!own.CanBeCanceled)
        {
            return caller;
        }

        if (linked is null || linked.IsCancellationRequested || caller != first || own != second)
        {
            linked?.Dispose();
            linked = CancellationTokenSource.CreateLinkedTokenSource(caller, own);
            first = caller;
            second = own;
        }

        return linked.Token;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        linked?.Dispose();
        linked = null;
    }
}

/// <summary>
/// A datagram path whose remote endpoint can change while it runs: symmetric RTP latching, re-INVITEs that
/// move the media, and hold. Setting no remote suspends sending.
/// </summary>
/// <remarks>
/// <see cref="SetRemoteEndPoint"/> may be called from any thread, concurrently with sends and receives. A send
/// uses the remote endpoint current when it starts; a receive compares each datagram with the remote endpoint
/// current when the datagram arrives.
/// </remarks>
public interface ILatchingDatagramPath : IDatagramPath
{
    /// <summary>
    /// Sets the endpoint that sends go to and that received datagrams are matched against.
    /// </summary>
    /// <param name="remote">
    /// The new remote endpoint. Null, an unspecified address (<c>0.0.0.0</c> or <c>::</c>), or port 0 suspends
    /// sending: sends complete without sending anything and are counted.
    /// </param>
    void SetRemoteEndPoint(IPEndPoint? remote);

    /// <summary>Gets the current remote endpoint, or null while sending is suspended.</summary>
    IPEndPoint? CurrentRemoteEndPoint { get; }
}

/// <summary>
/// Configures a <see cref="UdpDatagramPath"/>.
/// </summary>
public sealed record UdpDatagramPathOptions
{
    /// <summary>
    /// Gets a value indicating whether <see cref="UdpDatagramPath.ReceiveAsync"/> returns datagrams from any
    /// source, reporting the actual source as <see cref="DatagramReceiveResult.RemoteEndPoint"/>. When false
    /// (the default), datagrams from any source other than the current remote endpoint are dropped and counted.
    /// </summary>
    /// <remarks>
    /// Accepting any source is what a symmetric RTP latching policy needs to observe a peer behind a NAT. The
    /// path itself only reports sources; deciding to switch the remote endpoint (and validating the packets
    /// first) belongs to the caller.
    /// </remarks>
    public bool AcceptAnySource { get; init; }
}

/// <summary>
/// UDP-backed datagram path for an already-selected local socket and a remote endpoint that can change.
/// </summary>
/// <remarks>
/// <para>
/// A steady receive loop allocates nothing per datagram: the source address is compared with the current remote
/// endpoint as raw socket-address bytes. With <see cref="UdpDatagramPathOptions.AcceptAnySource"/>, a datagram
/// from another source allocates one <see cref="IPEndPoint"/> when that source differs from the previous foreign
/// source; repeated datagrams from the same foreign source reuse it.
/// </para>
/// <para>
/// On a dual-mode IPv6 socket, IPv4 remote endpoints are mapped to IPv4-mapped IPv6 addresses, the form in
/// which the socket reports IPv4 sources.
/// </para>
/// <para>
/// Thread safety: one receiver at a time; sends may run concurrently with each other and with the receiver;
/// <see cref="SetRemoteEndPoint"/> may be called from any thread (sends and receives read an immutable snapshot).
/// </para>
/// </remarks>
public sealed class UdpDatagramPath : ILatchingDatagramPath
{
    private readonly Socket socket;
    private readonly CancellationTokenSource disposal = new();
    private readonly LinkedCancellationCache linkedCancellation = new();
    private readonly SocketAddress receivedAddress;
    private readonly SocketAddress lastForeignAddress;
    private readonly IPEndPoint suspendedEndPoint;
    private readonly bool acceptAnySource;
    private readonly TransportAsyncEventQueue<PathStateChange> stateChanges = new();
    private readonly object gate = new();
    private readonly bool ownsSocket;
    private RemoteSnapshot remote;
    private IPEndPoint? lastForeignEndPoint;
    private long suspendedSendsDropped;
    private long otherSourceDatagramsDropped;
    private long otherSourceDatagramsAccepted;
    private PathState state;
    private bool disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="UdpDatagramPath"/> class over a new socket bound to
    /// <paramref name="localEndPoint"/>, which the path owns. Only datagrams from the remote endpoint are received.
    /// </summary>
    /// <param name="localEndPoint">The local endpoint to bind.</param>
    /// <param name="remote">The remote endpoint; null or unspecified suspends sending (see <see cref="SetRemoteEndPoint"/>).</param>
    public UdpDatagramPath(IPEndPoint localEndPoint, IPEndPoint? remote)
        : this(CreateSocket(localEndPoint), remote, new UdpDatagramPathOptions(), ownsSocket: true)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UdpDatagramPath"/> class over an existing socket, which the
    /// path owns and disposes. Only datagrams from the remote endpoint are received.
    /// </summary>
    /// <param name="socket">A bound UDP socket.</param>
    /// <param name="remote">The remote endpoint; null or unspecified suspends sending (see <see cref="SetRemoteEndPoint"/>).</param>
    public UdpDatagramPath(Socket socket, IPEndPoint? remote)
        : this(socket, remote, new UdpDatagramPathOptions(), ownsSocket: true)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UdpDatagramPath"/> class over an existing socket.
    /// </summary>
    /// <param name="socket">A bound UDP socket.</param>
    /// <param name="remote">The remote endpoint; null or unspecified suspends sending (see <see cref="SetRemoteEndPoint"/>).</param>
    /// <param name="options">The path options.</param>
    /// <param name="ownsSocket">True to dispose <paramref name="socket"/> with the path.</param>
    /// <exception cref="ArgumentException">
    /// The socket is not a bound UDP datagram socket, or <paramref name="remote"/> has an address family the socket cannot reach.
    /// </exception>
    public UdpDatagramPath(Socket socket, IPEndPoint? remote, UdpDatagramPathOptions options, bool ownsSocket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(options);
        if (socket.SocketType != SocketType.Dgram || socket.ProtocolType != ProtocolType.Udp)
        {
            throw new ArgumentException("The socket must be a UDP datagram socket.", nameof(socket));
        }

        LocalEndPoint = socket.LocalEndPoint as IPEndPoint
            ?? throw new ArgumentException("The socket must be bound to an IPEndPoint.", nameof(socket));
        this.socket = socket;
        this.ownsSocket = ownsSocket;
        acceptAnySource = options.AcceptAnySource;
        this.remote = CreateSnapshot(remote, nameof(remote));
        int addressSize = LocalEndPoint.Serialize().Size;
        receivedAddress = new SocketAddress(LocalEndPoint.AddressFamily, addressSize);
        lastForeignAddress = new SocketAddress(LocalEndPoint.AddressFamily, addressSize);
        suspendedEndPoint = new IPEndPoint(
            LocalEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
            0);
        state = PathState.Ready;
        EnqueueStateChange(PathState.Ready, "UDP path ready.");
    }

    /// <inheritdoc />
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>
    /// Gets the current remote endpoint, or, while sending is suspended, the unspecified address of the socket's
    /// family with port 0.
    /// </summary>
    public IPEndPoint RemoteEndPoint => Volatile.Read(ref remote).EndPoint ?? suspendedEndPoint;

    /// <inheritdoc />
    public IPEndPoint? CurrentRemoteEndPoint => Volatile.Read(ref remote).EndPoint;

    /// <summary>Gets the number of sends dropped because sending was suspended.</summary>
    public long SuspendedSendsDropped => Interlocked.Read(ref suspendedSendsDropped);

    /// <summary>
    /// Gets the number of received datagrams dropped because they came from a source other than the current
    /// remote endpoint (only without <see cref="UdpDatagramPathOptions.AcceptAnySource"/>).
    /// </summary>
    public long OtherSourceDatagramsDropped => Interlocked.Read(ref otherSourceDatagramsDropped);

    /// <summary>
    /// Gets the number of received datagrams returned from a source other than the current remote endpoint
    /// (only with <see cref="UdpDatagramPathOptions.AcceptAnySource"/>).
    /// </summary>
    public long OtherSourceDatagramsAccepted => Interlocked.Read(ref otherSourceDatagramsAccepted);

    /// <inheritdoc />
    public PathState State
    {
        get
        {
            lock (gate)
            {
                return state;
            }
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="remote"/> has an address family the socket cannot reach.</exception>
    /// <exception cref="ObjectDisposedException">The path is disposed.</exception>
    public void SetRemoteEndPoint(IPEndPoint? remote)
    {
        RemoteSnapshot snapshot = CreateSnapshot(remote, nameof(remote));
        ThrowIfDisposed();
        Volatile.Write(ref this.remote, snapshot);
    }

    /// <inheritdoc />
    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
    {
        return stateChanges.ReadAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One reader at a time: the sender address buffer, the foreign-source cache, and the linked cancellation
    /// are reused across calls, so a steady receive loop allocates nothing per datagram. Without
    /// <see cref="UdpDatagramPathOptions.AcceptAnySource"/>, datagrams from other sources (all datagrams while
    /// sending is suspended) are dropped and counted.
    /// </remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<DatagramReceiveResult> ReceiveAsync(
        Memory<byte> destination,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (destination.IsEmpty)
        {
            throw new ArgumentException("The datagram receive destination must not be empty.", nameof(destination));
        }

        CancellationToken receiveCancellationToken = linkedCancellation.Link(cancellationToken, disposal.Token);
        while (true)
        {
            int received;
            try
            {
                received = await socket.ReceiveFromAsync(
                    destination,
                    SocketFlags.None,
                    receivedAddress,
                    receiveCancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && IsDisposed)
            {
                return CompletedReceiveResult();
            }
            catch (ObjectDisposedException) when (IsDisposed)
            {
                return CompletedReceiveResult();
            }
            catch (SocketException) when (IsDisposed)
            {
                return CompletedReceiveResult();
            }

            RemoteSnapshot current = Volatile.Read(ref remote);
            IPEndPoint source;
            if (current.Address is not null && receivedAddress.Equals(current.Address))
            {
                source = current.EndPoint!;
            }
            else if (!acceptAnySource)
            {
                Interlocked.Increment(ref otherSourceDatagramsDropped);
                continue;
            }
            else
            {
                source = ForeignSource();
                Interlocked.Increment(ref otherSourceDatagramsAccepted);
            }

            return new DatagramReceiveResult
            {
                HasDatagram = true,
                BytesWritten = received,
                LocalEndPoint = LocalEndPoint,
                RemoteEndPoint = source,
                ReceivedAt = DateTimeOffset.UtcNow,
                Hint = ClassifyProtocol(destination.Span[..received])
            };
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Sends go to the remote endpoint current when the send starts. While sending is suspended the send
    /// completes without sending and is counted in <see cref="SuspendedSendsDropped"/>. The datagram is handed to
    /// the socket synchronously (a UDP send does not wait for the network) and the returned task is already
    /// complete; failures are reported through the returned task. Concurrent sends are safe and allocate nothing.
    /// </remarks>
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        try
        {
            ThrowIfDisposed();
            SocketAddress? destination = Volatile.Read(ref remote).Address;
            if (destination is null)
            {
                Interlocked.Increment(ref suspendedSendsDropped);
                return ValueTask.CompletedTask;
            }

            // The synchronous SocketAddress overload: Socket.SendToAsync(..., SocketAddress, ...) reuses one cached
            // event-args instance per socket and is not safe for concurrent sends (it throws NullReferenceException
            // under contention on .NET 10 and 11), and the EndPoint overloads serialize the address on every call.
            int bytesSent = socket.SendTo(payload.Span, SocketFlags.None, destination);
            if (bytesSent != payload.Length)
            {
                throw new IOException($"UDP datagram send completed with {bytesSent} bytes sent from {payload.Length} requested bytes.");
            }

            return ValueTask.CompletedTask;
        }
        catch (Exception exception)
        {
            return ValueTask.FromException(exception);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
            {
                return ValueTask.CompletedTask;
            }

            disposed = true;
        }

        disposal.Cancel();
        if (ownsSocket)
        {
            socket.Dispose();
        }

        EnqueueStateChange(PathState.Closed, "UDP path disposed.");
        stateChanges.Complete();
        disposal.Dispose();
        return ValueTask.CompletedTask;
    }

    // The endpoint of a datagram from a source other than the current remote. Called by the single receiver.
    private IPEndPoint ForeignSource()
    {
        if (lastForeignEndPoint is not null && receivedAddress.Equals(lastForeignAddress))
        {
            return lastForeignEndPoint;
        }

        int size = receivedAddress.Size;
        receivedAddress.Buffer.Span[..size].CopyTo(lastForeignAddress.Buffer.Span);
        lastForeignAddress.Size = size;
        lastForeignEndPoint = (IPEndPoint)suspendedEndPoint.Create(receivedAddress);
        return lastForeignEndPoint;
    }

    private RemoteSnapshot CreateSnapshot(IPEndPoint? endPoint, string parameterName)
    {
        if (endPoint is null ||
            endPoint.Port == 0 ||
            endPoint.Address.Equals(IPAddress.Any) ||
            endPoint.Address.Equals(IPAddress.IPv6Any) ||
            (endPoint.Address.IsIPv4MappedToIPv6 && endPoint.Address.MapToIPv4().Equals(IPAddress.Any)))
        {
            return RemoteSnapshot.Suspended;
        }

        AddressFamily family = LocalEndPoint.AddressFamily;
        if (endPoint.AddressFamily != family)
        {
            if (family == AddressFamily.InterNetworkV6 &&
                endPoint.AddressFamily == AddressFamily.InterNetwork &&
                socket.DualMode)
            {
                endPoint = new IPEndPoint(endPoint.Address.MapToIPv6(), endPoint.Port);
            }
            else
            {
                throw new ArgumentException("The remote endpoint address family must match the bound socket address family.", parameterName);
            }
        }

        return new RemoteSnapshot(endPoint, endPoint.Serialize());
    }

    private static DatagramReceiveResult CompletedReceiveResult()
    {
        return new DatagramReceiveResult { HasDatagram = false };
    }

    private static Socket CreateSocket(IPEndPoint localEndPoint)
    {
        ArgumentNullException.ThrowIfNull(localEndPoint);
        var socket = new Socket(localEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(localEndPoint);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static DatagramProtocolHint ClassifyProtocol(ReadOnlySpan<byte> payload)
    {
        return DatagramProtocolClassifier.Classify(payload);
    }

    private void EnqueueStateChange(PathState newState, string reason)
    {
        lock (gate)
        {
            state = newState;
            stateChanges.Enqueue(new PathStateChange
            {
                State = newState,
                At = DateTimeOffset.UtcNow,
                Reason = reason
            });
        }
    }

    private void ThrowIfDisposed()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
        }
    }

    private bool IsDisposed
    {
        get
        {
            lock (gate)
            {
                return disposed;
            }
        }
    }

    // An immutable remote endpoint and its serialized form; never mutated after publication, so concurrent sends
    // can pass Address to the socket while another thread switches the remote.
    private sealed class RemoteSnapshot(IPEndPoint? endPoint, SocketAddress? address)
    {
        public static readonly RemoteSnapshot Suspended = new(null, null);

        public IPEndPoint? EndPoint { get; } = endPoint;

        public SocketAddress? Address { get; } = address;
    }
}

internal sealed class TransportAsyncEventQueue<T>
    where T : struct
{
    private readonly Queue<T> events = new();
    private readonly Queue<AsyncEventWaiter> waiters = new();
    private readonly object gate = new();
    private bool completed;

    public void Enqueue(T value)
    {
        AsyncEventWaiter? waiter = null;
        lock (gate)
        {
            if (completed)
            {
                return;
            }

            while (waiters.Count != 0)
            {
                waiter = waiters.Dequeue();
                if (waiter.TrySetResult(value))
                {
                    break;
                }

                waiter.Dispose();
                waiter = null;
            }

            if (waiter is null)
            {
                events.Enqueue(value);
                return;
            }
        }

        waiter.Dispose();
    }

    public ValueTask<T?> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (events.Count != 0)
            {
                return new ValueTask<T?>((T?)events.Dequeue());
            }

            if (completed)
            {
                return new ValueTask<T?>((T?)null);
            }

            var waiter = new AsyncEventWaiter(cancellationToken);
            waiters.Enqueue(waiter);
            return new ValueTask<T?>(waiter.Task);
        }
    }

    public void Complete()
    {
        Queue<AsyncEventWaiter> drained;
        lock (gate)
        {
            if (completed)
            {
                return;
            }

            completed = true;
            drained = new Queue<AsyncEventWaiter>(waiters);
            waiters.Clear();
        }

        while (drained.Count != 0)
        {
            AsyncEventWaiter waiter = drained.Dequeue();
            _ = waiter.TrySetResult(null);
            waiter.Dispose();
        }
    }

    private sealed class AsyncEventWaiter : IDisposable
    {
        private readonly CancellationTokenRegistration cancellationRegistration;

        public AsyncEventWaiter(CancellationToken cancellationToken)
        {
            Source = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (cancellationToken.CanBeCanceled)
            {
                cancellationRegistration = cancellationToken.Register(
                    static state => ((AsyncEventWaiter)state!).Source.TrySetCanceled(),
                    this);
            }
        }

        public Task<T?> Task => Source.Task;

        private TaskCompletionSource<T?> Source { get; }

        public bool TrySetResult(T? value) => Source.TrySetResult(value);

        public void Dispose() => cancellationRegistration.Dispose();
    }
}

/// <summary>
/// Exposes a generic asynchronous transport control plane.
/// </summary>
public interface ITransportControlPlane<TEvent, TCommand>
{
    /// <summary>Reads control-plane events.</summary>
    IAsyncEnumerable<TEvent> EventsAsync(CancellationToken cancellationToken = default);

    /// <summary>Sends a control-plane command.</summary>
    ValueTask SendAsync(TCommand command, CancellationToken cancellationToken = default);
}

/// <summary>
/// Exposes generic offer, answer, and update negotiation.
/// </summary>
public interface ISessionNegotiator<TEvent, TOffer, TAnswer, TUpdate>
{
    /// <summary>Reads negotiation events.</summary>
    IAsyncEnumerable<TEvent> EventsAsync(CancellationToken cancellationToken = default);

    /// <summary>Sends a local offer.</summary>
    ValueTask SendOfferAsync(TOffer offer, string negotiationId, CancellationToken cancellationToken = default);

    /// <summary>Sends a local answer.</summary>
    ValueTask SendAnswerAsync(TAnswer answer, string negotiationId, CancellationToken cancellationToken = default);

    /// <summary>Sends a negotiation update.</summary>
    ValueTask SendUpdateAsync(TUpdate update, string negotiationId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Identifies the local DTLS role.
/// </summary>
public enum DtlsRole
{
    Client = 0,
    Server = 1
}

/// <summary>
/// Identifies an SRTP protection profile: the cipher, master key and salt lengths, and the
/// authentication tag. DTLS-SRTP (RFC 5764) negotiates the AES-128 profiles; SDES (RFC 4568) keys
/// any of them.
/// </summary>
public enum SrtpProtectionProfile
{
    /// <summary>AES-128 counter mode with an 80-bit HMAC-SHA1 tag (RFC 3711): 16-byte key, 14-byte salt.</summary>
    Aes128CmHmacSha1_80 = 1,

    /// <summary>AES-128 counter mode with a 32-bit SRTP tag and an 80-bit SRTCP tag (RFC 3711, RFC 5764 section 4.1.2).</summary>
    Aes128CmHmacSha1_32 = 2,

    /// <summary>AEAD AES-128-GCM with a 16-byte tag (RFC 7714): 16-byte key, 12-byte salt.</summary>
    AeadAes128Gcm = 3,

    /// <summary>AES-192 counter mode with an 80-bit HMAC-SHA1 tag (RFC 6188): 24-byte key, 14-byte salt.</summary>
    Aes192CmHmacSha1_80 = 4,

    /// <summary>AES-192 counter mode with a 32-bit SRTP tag and an 80-bit SRTCP tag (RFC 6188).</summary>
    Aes192CmHmacSha1_32 = 5,

    /// <summary>AES-256 counter mode with an 80-bit HMAC-SHA1 tag (RFC 6188): 32-byte key, 14-byte salt.</summary>
    Aes256CmHmacSha1_80 = 6,

    /// <summary>AES-256 counter mode with a 32-bit SRTP tag and an 80-bit SRTCP tag (RFC 6188).</summary>
    Aes256CmHmacSha1_32 = 7,

    /// <summary>AEAD AES-256-GCM with a 16-byte tag (RFC 7714): 32-byte key, 12-byte salt.</summary>
    AeadAes256Gcm = 8
}

/// <summary>
/// Carries a local certificate for a secure handshake.
/// </summary>
public sealed class LocalCertificate
{
    /// <summary>Gets the local certificate.</summary>
    public required X509Certificate2 Certificate { get; init; }
}

/// <summary>
/// Configures a secure handshake.
/// </summary>
public sealed class SecureHandshakeOptions
{
    /// <summary>Gets the preferred local DTLS role, or null when role is selected by the handshake provider.</summary>
    public DtlsRole? PreferredLocalRole { get; init; }

    /// <summary>Gets the acceptable SRTP protection profiles.</summary>
    public ReadOnlyMemory<SrtpProtectionProfile> SrtpProfiles { get; init; }

    /// <summary>
    /// Gets a value indicating whether the association stays open after the handshake to carry application data, such as
    /// SCTP for WebRTC data channels (RFC 8261); the result then carries <see cref="SecureHandshakeResult.ApplicationData"/>.
    /// False by default: the handshake only exports keys.
    /// </summary>
    public bool ApplicationData { get; init; }
}

/// <summary>
/// Represents provider-neutral peer proof material from a secure handshake.
/// </summary>
public readonly struct PeerProofMaterial
{
    /// <summary>Gets the peer certificate in DER form when available.</summary>
    public required ReadOnlyMemory<byte> CertificateDer { get; init; }
}

/// <summary>
/// Identifies a certificate fingerprint algorithm.
/// </summary>
public enum CertificateFingerprintAlgorithm
{
    Unknown = 0,
    Sha256 = 1,
    Sha384 = 2,
    Sha512 = 3
}

/// <summary>
/// Represents the expected peer identity from signaling or configuration.
/// </summary>
public readonly struct ExpectedPeerIdentity
{
    /// <summary>Gets the expected certificate fingerprint algorithm.</summary>
    public required CertificateFingerprintAlgorithm FingerprintAlgorithm { get; init; }

    /// <summary>Gets the expected certificate fingerprint bytes.</summary>
    public required ReadOnlyMemory<byte> Fingerprint { get; init; }
}

/// <summary>
/// Represents the result of peer identity verification.
/// </summary>
public readonly struct PeerIdentityVerificationResult
{
    /// <summary>Gets a value indicating whether the identity matched.</summary>
    public required bool IsVerified { get; init; }

    /// <summary>Gets an optional verification failure reason.</summary>
    public string? FailureReason { get; init; }
}

/// <summary>
/// Performs a secure datagram handshake and exposes key export material.
/// </summary>
public interface ISecureHandshake
{
    /// <summary>Runs the secure handshake over a validated datagram path.</summary>
    ValueTask<SecureHandshakeResult> HandshakeAsync(
        IDatagramPath path,
        LocalCertificate localCertificate,
        SecureHandshakeOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Represents the result of a secure handshake.
/// </summary>
public readonly struct SecureHandshakeResult
{
    /// <summary>Gets the peer proof material.</summary>
    public required PeerProofMaterial PeerProof { get; init; }

    /// <summary>Gets the negotiated local DTLS role.</summary>
    public required DtlsRole LocalRole { get; init; }

    /// <summary>Gets the negotiated SRTP protection profile.</summary>
    public required SrtpProtectionProfile NegotiatedSrtpProfile { get; init; }

    /// <summary>Gets the handshake key exporter.</summary>
    public required IKeyExporter KeyExporter { get; init; }

    /// <summary>
    /// Gets the application data transport of the open association when the handshake ran with
    /// <see cref="SecureHandshakeOptions.ApplicationData"/>, or null; its owner disposes it.
    /// </summary>
    public ISecureApplicationDataTransport? ApplicationData { get; init; }
}

/// <summary>
/// Exports keying material from a completed secure handshake.
/// </summary>
public interface IKeyExporter
{
    /// <summary>Exports keying material for the supplied label and context into caller-provided storage.</summary>
    bool TryExport(string label, ReadOnlySpan<byte> context, Span<byte> destination);
}

/// <summary>
/// Verifies out-of-band peer identity against handshake proof material.
/// </summary>
public interface IPeerIdentityVerifier
{
    /// <summary>Verifies the peer proof against the expected identity.</summary>
    PeerIdentityVerificationResult Verify(PeerProofMaterial proof, ExpectedPeerIdentity expected);
}

/// <summary>
/// Derives role-resolved SRTP protection material from a secure handshake.
/// </summary>
public interface ISrtpKeySchedule
{
    /// <summary>Derives SRTP protection material.</summary>
    SrtpProtectionMaterial Derive(SecureHandshakeResult handshake);
}

/// <summary>
/// Contains role-resolved SRTP and SRTCP master key material.
/// </summary>
public readonly struct SrtpProtectionMaterial
{
    /// <summary>Gets the SRTP protection profile.</summary>
    public required SrtpProtectionProfile Profile { get; init; }

    /// <summary>Gets the outbound master key.</summary>
    public required ReadOnlyMemory<byte> OutboundMasterKey { get; init; }

    /// <summary>Gets the outbound master salt.</summary>
    public required ReadOnlyMemory<byte> OutboundMasterSalt { get; init; }

    /// <summary>Gets the inbound master key.</summary>
    public required ReadOnlyMemory<byte> InboundMasterKey { get; init; }

    /// <summary>Gets the inbound master salt.</summary>
    public required ReadOnlyMemory<byte> InboundMasterSalt { get; init; }

    /// <summary>
    /// Gets the master key identifier (RFC 3711 section 3.1) written into every outbound SRTP and
    /// SRTCP packet, or empty for none. SDES (RFC 4568) carries it in the local key's
    /// <c>|value:length</c> field; DTLS-SRTP uses none.
    /// </summary>
    public ReadOnlyMemory<byte> OutboundMki { get; init; }

    /// <summary>
    /// Gets the master key identifier every inbound SRTP and SRTCP packet must carry, or empty for
    /// none. SDES takes it from the remote key; packets whose MKI differs are rejected.
    /// </summary>
    public ReadOnlyMemory<byte> InboundMki { get; init; }

    /// <summary>
    /// Gets the outbound master key lifetime in packets (RFC 3711 section 9.2, the SDES
    /// <c>|lifetime</c> field), or null for the RFC 3711 maxima of 2^48 SRTP and 2^31 SRTCP packets.
    /// The SRTP and SRTCP packet counts of the key are each capped at the smaller of this value and
    /// their maximum; reaching either makes the key expire.
    /// </summary>
    public ulong? OutboundKeyLifetime { get; init; }

    /// <summary>
    /// Gets the inbound master key lifetime in packets, or null for the RFC 3711 maxima. Only
    /// authenticated packets count against it.
    /// </summary>
    public ulong? InboundKeyLifetime { get; init; }
}

/// <summary>
/// Identifies packet protection direction.
/// </summary>
public enum PacketDirection
{
    Inbound = 0,
    Outbound = 1
}

/// <summary>
/// Identifies the protected packet family.
/// </summary>
public enum PacketProtectionPurpose
{
    Rtp = 0,
    Rtcp = 1
}

/// <summary>
/// Creates stateful packet protectors for a protection material set.
/// </summary>
public interface IPacketProtectorFactory
{
    /// <summary>Creates a protector for a purpose, direction, and SSRC.</summary>
    IPacketProtector Create(PacketProtectionPurpose purpose, PacketDirection direction, uint ssrc);
}

/// <summary>
/// Protects or unprotects RTP-family packets in place.
/// </summary>
public interface IPacketProtector
{
    /// <summary>Gets the number of bytes required for authentication tag, index, and MKI expansion.</summary>
    int MaximumExpansionBytes { get; }

    /// <summary>Protects a packet in place and reports the valid output length.</summary>
    PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength);

    /// <summary>Unprotects a packet in place and reports the valid output length.</summary>
    PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength);
}

/// <summary>
/// Classifies SRTP/SRTCP packet protection results without using exceptions for normal packet flow.
/// </summary>
public enum PacketProtectionStatus
{
    Success = 0,
    InvalidPacket = 1,
    DestinationTooSmall = 2,
    AuthenticationFailed = 3,
    ReplayRejected = 4,
    UnsupportedProfile = 5,
    WrongSsrc = 6,

    /// <summary>
    /// The master key reached its lifetime (RFC 3711 section 9.2); the key protects or accepts no
    /// more packets and must be replaced by rekeying.
    /// </summary>
    KeyExpired = 7
}
