#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>One RTP packet as it arrived: when, its header fields, and a copy of its payload.</summary>
internal sealed record WirePacket(long Ticks, byte PayloadType, ushort Sequence, uint Timestamp, bool Marker, byte[] Payload)
{
    public RtpTelephoneEvent Event
    {
        get
        {
            Assert.True(RtpTelephoneEvent.TryRead(Payload, out RtpTelephoneEvent ev));
            return ev;
        }
    }

    public double MillisecondsSince(WirePacket earlier) => (Ticks - earlier.Ticks) * 1000.0 / Stopwatch.Frequency;

    public static WirePacket? Parse(ReadOnlySpan<byte> datagram, long ticks)
    {
        if (datagram.Length < 12 || (datagram[1] & 0x7F) is >= 64 and <= 95 ||
            RtpPacketReader.TryParse(datagram, out RtpPacketView view) != RtpPacketStatus.Success)
        {
            return null;
        }

        return new WirePacket(ticks, view.Header.PayloadType, view.Header.SequenceNumber, view.Header.Timestamp, view.Header.Marker, view.Payload.ToArray());
    }
}

/// <summary>Records every plain RTP packet a path receives, payload included.</summary>
internal sealed class WireTap(IDatagramPath inner) : IDatagramPath
{
    private readonly List<WirePacket> packets = [];

    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    public PathState State => inner.State;

    public WirePacket[] Packets()
    {
        lock (packets)
        {
            return [.. packets];
        }
    }

    public WirePacket[] Of(byte payloadType) => [.. Packets().Where(packet => packet.PayloadType == payloadType)];

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        inner.ReadStateChangeAsync(cancellationToken);

    public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        DatagramReceiveResult result = await inner.ReceiveAsync(destination, cancellationToken);
        if (result.HasDatagram && WirePacket.Parse(destination.Span[..result.BytesWritten], Stopwatch.GetTimestamp()) is { } packet)
        {
            lock (packets)
            {
                packets.Add(packet);
            }
        }

        return result;
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        inner.SendAsync(payload, cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>What one side of an <see cref="OutboundPair"/> runs with.</summary>
internal sealed class SideSpec
{
    public AudioSendScheduling? Scheduling { get; set; } = new();

    public RtpJitterBufferOptions? JitterBuffer { get; set; }

    public RtpDtmfOptions Dtmf { get; set; } = new();

    public TimeSpan? SendPacketTime { get; set; }

    public RtpIdleFill IdleFill { get; set; }
}

/// <summary>One side of an <see cref="OutboundPair"/>: its session, decoded audio, received events, and what it received on the wire.</summary>
internal sealed class Side(MediaSession session, CollectingFrameSink sink, List<RtpTelephoneEventObservation> events, WireTap tap)
{
    public MediaSession Session { get; } = session;

    public CollectingFrameSink Sink { get; } = sink;

    public WireTap Received { get; } = tap;

    public RtpTelephoneEventObservation[] Events
    {
        get
        {
            lock (events)
            {
                return [.. events];
            }
        }
    }

    public string Digits => new([.. Events.Select(observation => DtmfDigits.ToChar((DtmfDigit)observation.Code))]);
}

/// <summary>Two plain-RTP sessions on loopback UDP, each with its own map and options, recording what each receives.</summary>
internal sealed class OutboundPair : IAsyncDisposable
{
    private readonly IDatagramPath[] paths;

    private OutboundPair(Side offerer, Side answerer, IDatagramPath[] paths)
    {
        Offerer = offerer;
        Answerer = answerer;
        this.paths = paths;
    }

    public Side Offerer { get; }

    public Side Answerer { get; }

    public static Task<OutboundPair> StartAsync(RtpAudioMediaMap map, IAudioCodecFactory codecs, Action<SideSpec>? offerer = null, Action<SideSpec>? answerer = null) =>
        StartAsync(map, map, codecs, offerer, answerer);

    public static async Task<OutboundPair> StartAsync(
        RtpAudioMediaMap offererMap,
        RtpAudioMediaMap answererMap,
        IAudioCodecFactory codecs,
        Action<SideSpec>? offerer = null,
        Action<SideSpec>? answerer = null)
    {
        var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var leftTap = new WireTap(new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!));
        var rightTap = new WireTap(new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!));
        var leftSpec = new SideSpec();
        var rightSpec = new SideSpec();
        offerer?.Invoke(leftSpec);
        answerer?.Invoke(rightSpec);
        Side first = await StartSideAsync(leftTap, offererMap, codecs, leftSpec);
        Side second = await StartSideAsync(rightTap, answererMap, codecs, rightSpec);
        return new OutboundPair(first, second, [leftTap, rightTap]);
    }

    public async ValueTask DisposeAsync()
    {
        await Offerer.Session.DisposeAsync();
        await Answerer.Session.DisposeAsync();
        foreach (IDatagramPath path in paths)
        {
            await path.DisposeAsync();
        }
    }

    private static async Task<Side> StartSideAsync(WireTap tap, RtpAudioMediaMap map, IAudioCodecFactory codecs, SideSpec spec)
    {
        var sink = new CollectingFrameSink();
        var events = new List<RtpTelephoneEventObservation>();
        MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = tap,
            Keying = RtpKeying.None,
            MediaMap = map,
            Codecs = codecs,
            InboundAudioSink = sink,
            JitterBuffer = spec.JitterBuffer,
            Scheduling = spec.Scheduling,
            Dtmf = spec.Dtmf,
            SendPacketTime = spec.SendPacketTime,
            IdleFill = spec.IdleFill,
            RtcpInterval = TimeSpan.FromMilliseconds(500),
            TelephoneEventReceived = observation =>
            {
                lock (events)
                {
                    events.Add(observation);
                }
            }
        }).AsTask().WaitAsync(InboundKit.Timeout);
        return new Side(session, sink, events, tap);
    }
}

/// <summary>A session on loopback UDP that sends to a bare socket, which records every packet with its arrival time.</summary>
internal sealed class SessionToPeer : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task receiveLoop;

    private SessionToPeer(MediaSession session, WireTap peer, IDatagramPath path)
    {
        Session = session;
        Peer = peer;
        Path = path;
        receiveLoop = ReceiveLoopAsync();
    }

    public MediaSession Session { get; }

    /// <summary>Gets the peer's path, which records what the session sends.</summary>
    public WireTap Peer { get; }

    public IDatagramPath Path { get; }

    public WirePacket[] Packets => Peer.Packets();

    public WirePacket[] Of(byte payloadType) => Peer.Of(payloadType);

    public static async Task<SessionToPeer> StartAsync(RtpAudioMediaMap map, IAudioCodecFactory codecs, Action<SideSpec>? configure = null)
    {
        var spec = new SideSpec();
        configure?.Invoke(spec);
        var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peerSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var peer = new WireTap(new UdpDatagramPath(peerSocket, (IPEndPoint)socket.LocalEndPoint!));
        IDatagramPath path = new UdpDatagramPath(socket, (IPEndPoint)peerSocket.LocalEndPoint!);
        MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            Keying = RtpKeying.None,
            MediaMap = map,
            Codecs = codecs,
            InboundAudioSink = new CountingFrameSink(),
            Scheduling = spec.Scheduling,
            Dtmf = spec.Dtmf,
            SendPacketTime = spec.SendPacketTime,
            IdleFill = spec.IdleFill,
            RtcpInterval = TimeSpan.FromSeconds(30)
        }).AsTask().WaitAsync(InboundKit.Timeout);
        return new SessionToPeer(session, peer, path);
    }

    public async Task WaitForAsync(Func<WirePacket[], bool> condition, string because, TimeSpan? timeout = null) =>
        await InboundKit.WaitUntilAsync(() => condition(Packets), because, timeout);

    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync();
        await stop.CancelAsync();
        try
        {
            await receiveLoop;
        }
        catch (OperationCanceledException)
        {
        }

        await Path.DisposeAsync();
        await Peer.DisposeAsync();
        stop.Dispose();
    }

    private async Task ReceiveLoopAsync()
    {
        byte[] buffer = new byte[2048];
        while (!stop.IsCancellationRequested)
        {
            try
            {
                DatagramReceiveResult result = await Peer.ReceiveAsync(buffer, stop.Token);
                if (!result.HasDatagram)
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }
        }
    }
}
