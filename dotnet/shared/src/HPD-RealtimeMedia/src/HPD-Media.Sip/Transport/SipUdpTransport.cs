#nullable enable

using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>
/// A SIP UDP listener: one socket used for receiving and for every send through the listener,
/// so responses and NAT bindings use the advertised port (symmetric signaling; RFC 3581).
/// </summary>
/// <remarks>
/// <para>
/// The receive loop reads into one pooled 65,535-byte buffer with a reused <see cref="SocketAddress"/> and caches the
/// <see cref="IPEndPoint"/> per source, so a datagram allocates nothing (the zero-allocation receive of
/// <c>RM/HPD-Media.Transport/MediaTransport.cs:500-505</c>). Sends use the synchronous
/// <c>Socket.SendTo(span, flags, SocketAddress)</c>: concurrent <c>SendToAsync(..., SocketAddress, ...)</c> on one socket
/// shares one cached event-args instance and throws under contention on .NET 10 and 11
/// (<c>RM/HPD-Media.Transport/MediaTransport.cs:571-574</c>); a UDP send never waits for the network anyway.
/// </para>
/// <para>
/// Before a datagram reaches the sink: datagrams of at most 4 bytes made only of CR, LF, and NUL are keep-alives and are
/// dropped (<c>sg/sip/transport_udp.go:222-229</c>), as are the Linphone <c>jaK\0</c> and <c>png</c> pings
/// (<c>ss/core/SIP/SIPMessageBuffer.cs:186-218</c>); datagrams starting with 0x00 or 0x01 are STUN
/// (<see cref="SipStunBinding"/>). On Windows, ICMP port-unreachable is not reported as a receive error
/// (<c>SIO_UDP_CONNRESET</c> off); ICMP is never used as a signal (unlike SIPSorcery's static blacklist,
/// <c>ss/core/SIP/Channels/SIPUDPChannel.cs:53, 180-183</c>). An IPv6 socket is IPv6-only.
/// </para>
/// </remarks>
internal sealed class SipUdpTransport : IAsyncDisposable
{
    /// <summary>The largest UDP payload.</summary>
    public const int MaxDatagramBytes = 65_535;

    private const int MaxEndPointCacheEntries = 4096;
    private const int SioUdpConnReset = -1744830452;

    private readonly Socket socket;
    private readonly SipStunBinding stun;
    private readonly SipTransportCounters counters;
    private readonly SipLocalAddresses addresses;
    private readonly ILogger logger;
    private readonly SocketAddress receiveAddress;
    private readonly IPEndPoint endPointFactory;
    private readonly Dictionary<SocketAddress, IPEndPoint> receiveCache = [];
    private readonly ConcurrentDictionary<IPEndPoint, SocketAddress> sendCache = new();
    private readonly CancellationTokenSource lifetime = new();
    private ISipTransportSink? sink;
    private Task receiveLoop = Task.CompletedTask;
    private int disposed;

    private SipUdpTransport(SipListener listener, Socket socket, SipStunBinding stun, SipTransportCounters counters, SipLocalAddresses addresses, ILogger logger)
    {
        this.logger = logger;
        Listener = listener;
        this.socket = socket;
        this.stun = stun;
        this.counters = counters;
        this.addresses = addresses;
        LocalEndPoint = listener.BoundEndPoint;
        receiveAddress = new SocketAddress(LocalEndPoint.AddressFamily, LocalEndPoint.Serialize().Size);
        endPointFactory = new IPEndPoint(LocalEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        listener.Udp = this;
    }

    /// <summary>Gets the listener.</summary>
    public SipListener Listener { get; }

    /// <summary>Gets the bound local endpoint.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Binds a UDP socket for <paramref name="options"/>.</summary>
    /// <exception cref="SocketException">The endpoint could not be bound.</exception>
    public static SipUdpTransport Bind(
        string id,
        SipListenerOptions options,
        SipStunBinding stun,
        SipTransportCounters counters,
        SipLocalAddresses addresses,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var socket = new Socket(options.EndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (options.EndPoint.AddressFamily == AddressFamily.InterNetworkV6)
            {
                socket.DualMode = false;
            }

            if (OperatingSystem.IsWindows())
            {
                socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            }

            socket.Bind(options.EndPoint);
            var bound = (IPEndPoint)socket.LocalEndPoint!;
            return new SipUdpTransport(new SipListener(id, options, bound), socket, stun, counters, addresses, logger);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Starts the receive loop.</summary>
    public void Start(ISipTransportSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (Interlocked.CompareExchange(ref this.sink, sink, null) is not null)
        {
            throw new InvalidOperationException("The UDP transport has already started.");
        }

        receiveLoop = ReceiveLoopAsync();
    }

    /// <summary>Sends one datagram to <paramref name="destination"/> from this listener's socket.</summary>
    /// <exception cref="SipTransportException">The destination is refused or the send failed.</exception>
    public void Send(ReadOnlySpan<byte> datagram, IPEndPoint destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!sendCache.TryGetValue(destination, out SocketAddress? address))
        {
            address = ResolveSendAddress(destination);
        }

        Send(datagram, address);
    }

    /// <summary>Sends one datagram to <paramref name="destination"/> (already checked) from this listener's socket.</summary>
    /// <exception cref="SipTransportException">The send failed.</exception>
    public void Send(ReadOnlySpan<byte> datagram, SocketAddress destination)
    {
        if (datagram.Length > MaxDatagramBytes)
        {
            throw new SipTransportException(Diagnostics.SipTransportError.SendFailed, $"A {datagram.Length}-byte datagram exceeds the UDP limit.");
        }

        try
        {
            int sent = socket.SendTo(datagram, SocketFlags.None, destination);
            if (sent != datagram.Length)
            {
                throw new SipTransportException(Diagnostics.SipTransportError.SendFailed, $"UDP sent {sent} of {datagram.Length} bytes.");
            }

            Interlocked.Increment(ref counters.DatagramsSent);
        }
        catch (SocketException exception)
        {
            Interlocked.Increment(ref counters.SendFailures);
            throw new SipTransportException(Diagnostics.SipTransportError.SendFailed, $"UDP send from {LocalEndPoint} failed: {exception.SocketErrorCode}.", exception);
        }
        catch (ObjectDisposedException exception)
        {
            throw new SipTransportException(Diagnostics.SipTransportError.SendFailed, $"The UDP listener {Listener.Id} is closed.", exception);
        }
    }

    /// <summary>Returns true for keep-alive datagrams: at most 4 bytes of CR, LF, and NUL, or <c>jaK\0</c>, or <c>png</c>.</summary>
    public static bool IsKeepAlive(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length is 0 or > 4)
        {
            return false;
        }

        if (datagram.SequenceEqual("jaK\0"u8) || datagram.SequenceEqual("png"u8))
        {
            return true;
        }

        foreach (byte b in datagram)
        {
            if (b is not ((byte)'\r' or (byte)'\n' or 0))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Classifies and dispatches one received datagram: keep-alives dropped, STUN to <see cref="SipStunBinding"/>, the rest
    /// to the sink. Runs on the receive loop; allocates nothing for a known source.
    /// </summary>
    internal void ProcessDatagram(ReadOnlySpan<byte> datagram, SocketAddress sourceAddress)
    {
        Interlocked.Increment(ref counters.DatagramsReceived);
        if (datagram.IsEmpty || IsKeepAlive(datagram))
        {
            Interlocked.Increment(ref counters.KeepAlivesReceived);
            return;
        }

        IPEndPoint source = GetEndPoint(sourceAddress);
        if (SipStunBinding.IsStunCandidate(datagram))
        {
            stun.Handle(this, datagram, sourceAddress, source);
            return;
        }

        ISipTransportSink? target = Volatile.Read(ref sink);
        if (target is null)
        {
            return;
        }

        target.OnMessage(datagram, new SipTransportSource(SipTransportProtocol.Udp, Listener, LocalEndPoint, source, null));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lifetime.Cancel();
        socket.Dispose();
        try
        {
            await receiveLoop.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        lifetime.Dispose();
    }

    private SocketAddress ResolveSendAddress(IPEndPoint destination)
    {
        IPEndPoint normalized = SipLocalAddresses.Normalize(destination);
        if (normalized.AddressFamily != LocalEndPoint.AddressFamily)
        {
            throw new SipTransportException(
                Diagnostics.SipTransportError.SendFailed,
                $"The {LocalEndPoint.AddressFamily} listener {Listener.Id} cannot send to {destination}.");
        }

        addresses.ThrowIfNotSendable(normalized);
        SocketAddress address = normalized.Serialize();
        if (sendCache.Count >= MaxEndPointCacheEntries)
        {
            sendCache.Clear();
        }

        sendCache[destination] = address;
        return address;
    }

    private IPEndPoint GetEndPoint(SocketAddress address)
    {
        if (receiveCache.TryGetValue(address, out IPEndPoint? endPoint))
        {
            return endPoint;
        }

        var key = new SocketAddress(address.Family, address.Size);
        address.Buffer.Span[..address.Size].CopyTo(key.Buffer.Span);
        endPoint = (IPEndPoint)endPointFactory.Create(key);
        if (receiveCache.Count >= MaxEndPointCacheEntries)
        {
            receiveCache.Clear();
        }

        receiveCache[key] = endPoint;
        return endPoint;
    }

    private async Task ReceiveLoopAsync()
    {
        await Task.Yield();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxDatagramBytes);
        Memory<byte> memory = buffer.AsMemory(0, MaxDatagramBytes);
        CancellationToken token = lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                int received;
                try
                {
                    received = await socket.ReceiveFromAsync(memory, SocketFlags.None, receiveAddress, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (Volatile.Read(ref disposed) == 0)
                {
                    // ICMP-induced resets and oversize datagrams are not signals; keep receiving.
                    Interlocked.Increment(ref counters.ReceiveErrors);
                    continue;
                }
                catch (SocketException)
                {
                    break;
                }

                try
                {
                    ProcessDatagram(buffer.AsSpan(0, received), receiveAddress);
                }
                catch (Exception exception)
                {
                    // A sink failure never stops the listener.
                    Interlocked.Increment(ref counters.SinkErrors);
                    SipTransportLog.UdpMessageHandlerFailed(logger, exception, Listener.Id);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
