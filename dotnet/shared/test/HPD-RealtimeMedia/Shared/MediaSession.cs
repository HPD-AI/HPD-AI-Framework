#nullable enable

using System.Net;
using System.Threading.Channels;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Media.Rtcp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.TestSupport;

// The type and its namespace share a name; inside HPD.Media the namespace would win.
using RtpTransport = HPD.Media.RtpTransport.RtpTransport;

/// <summary>
/// What one <see cref="MediaSession"/> runs with: the transport options and the pipeline options of one RTP audio stream over
/// one path, in one place, for the tests that exercise the two together.
/// </summary>
internal sealed record MediaSessionOptions
{
    public required IDatagramPath Path { get; init; }

    public RtpKeying Keying { get; init; } = RtpKeying.None;

    /// <summary>
    /// Keying that runs a handshake on the path itself, as a peer connection does. When set, the session reads the path, hands
    /// the handshake its datagrams (<see cref="DatagramProtocolHint"/> other than SRTP), feeds the rest to the transport, and
    /// completes <see cref="MediaSession.StartAsync"/> once the keys are in place; <see cref="Keying"/> is not used.
    /// </summary>
    public IPathKeying? PathKeying { get; init; }

    public required RtpAudioMediaMap MediaMap { get; init; }

    public required IAudioCodecFactory Codecs { get; init; }

    public IDatagramPath? RtcpPath { get; init; }

    public byte? SendPayloadType { get; init; }

    public uint? LocalSsrc { get; init; }

    public string? CanonicalName { get; init; }

    public int InboundFrameCapacity { get; init; } = 50;

    public IAudioFrameViewSink? InboundAudioSink { get; init; }

    /// <summary>The call's inbound timeline, or null for none.</summary>
    public RtpCaptureTimeline? CaptureTimeline { get; init; }

    /// <summary>Adds the sender also when the first media map does not send, so that a later one can.</summary>
    public bool SenderUpFront { get; init; }

    public int EarlyMediaCapacity { get; init; } = 64;

    public TimeSpan RtcpInterval { get; init; } = TimeSpan.FromSeconds(5);

    public RtpJitterBufferOptions? JitterBuffer { get; init; }

    public AudioSendScheduling? Scheduling { get; init; }

    public RtpLatchingOptions? Latching { get; init; }

    public RtpInactivityOptions? Inactivity { get; init; }

    public RtpDtmfOptions Dtmf { get; init; } = new();

    public TimeSpan? SendPacketTime { get; init; }

    public RtpIdleFill IdleFill { get; init; }

    public Action<RtpRemoteChange>? RemoteChanged { get; init; }

    public Action<RtpTelephoneEventObservation>? TelephoneEventReceived { get; init; }

    public Action<RtpTransportAlert>? Alert { get; init; }

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public ILoggerFactory? LoggerFactory { get; init; }

    public int MaxPacketSize { get; init; } = RtpTransportOptions.DefaultMaxPacketSize;
}

/// <summary>Keying that is the result of a handshake over the path it protects (DTLS-SRTP, RFC 5764).</summary>
internal interface IPathKeying
{
    /// <summary>Runs the handshake over <paramref name="keyingPath"/>, which carries the path's non-SRTP datagrams, and returns the protectors.</summary>
    ValueTask<IPacketProtectorFactory> EstablishAsync(IDatagramPath keyingPath, CancellationToken cancellationToken);
}

/// <summary>
/// One RTP audio stream as a test runs it: an <see cref="RtpTransport"/> over a path with a sender and a receiver, and an
/// <see cref="AudioPipeline"/> on them. The members forward to whichever of the two owns them, so a test reads what it checks
/// from one object; <see cref="Transport"/> and <see cref="Pipeline"/> are there for what it needs of either.
/// </summary>
internal sealed class MediaSession : IAsyncDisposable
{
    private readonly RtpSender? sender;
    private readonly RtpReceiver receiver;
    private readonly bool rtcpMux;
    private readonly PathPump? pump;

    private MediaSession(RtpTransport transport, AudioPipeline pipeline, RtpSender? sender, RtpReceiver receiver, bool rtcpMux, PathPump? pump)
    {
        this.pump = pump;
        Transport = transport;
        Pipeline = pipeline;
        this.sender = sender;
        this.receiver = receiver;
        this.rtcpMux = rtcpMux;
    }

    public RtpTransport Transport { get; }

    public AudioPipeline Pipeline { get; }

    public RtpSender? Sender => sender;

    public RtpReceiver Receiver => receiver;

    public IAudioSource? InboundAudio => Pipeline.InboundAudio;

    public IClearableAudioSink? OutboundAudio => Pipeline.OutboundAudio;

    public RtpAudioMediaMap MediaMap => Pipeline.MediaMap;

    public bool CanSendDtmf => Pipeline.CanSendDtmf;

    public TimeSpan? SendPacketTime => Pipeline.SendPacketTime;

    public long SuppressedOutboundFrames => Pipeline.SuppressedOutboundFrames;

    public RtpJitterBufferStatistics? JitterBufferStatistics => Pipeline.JitterBufferStatistics;

    public long ReceivedRtpPackets => Pipeline.ReceivedRtpPackets;

    /// <summary>
    /// The packets of the stream that were dropped: by the pipeline, and by the transport before a receiver had them (a failed
    /// authentication, an address latching does not take media from, a payload type or SSRC nothing negotiated), as a call counts them.
    /// </summary>
    public long DroppedRtpPackets =>
        Pipeline.DroppedRtpPackets + Transport.Statistics.DroppedRtpPackets + Transport.Statistics.RejectedSrtpPackets + Transport.Statistics.DroppedUnknownSsrcPackets;

    public long LostRtpPackets => Pipeline.LostRtpPackets;

    public long UnknownPayloadPackets => Pipeline.UnknownPayloadPackets;

    public TimeSpan? RoundTripTime => Pipeline.RoundTripTime;

    public RtcpReceptionReportBlock? RemoteReceptionReport => Pipeline.RemoteReceptionReport;

    public long ReceivedRtcpPackets => Transport.Statistics.ReceivedRtcpPackets;

    public long SentRtcpPackets => Transport.Statistics.SentRtcpPackets;

    /// <summary>The SRTP and SRTCP packets that failed authentication or the replay check.</summary>
    public long RejectedSrtpPackets => Transport.Statistics.RejectedSrtpPackets;

    public long RemoteSwitches => Transport.Statistics.RemoteSwitches;

    public long PacketsFromUnexpectedSource => Transport.Statistics.PacketsFromUnexpectedSource;

    public IPEndPoint? RemoteRtpEndPoint => Transport.RemoteEndPoint;

    public IPEndPoint? RemoteRtcpEndPoint => Transport.RemoteRtcpEndPoint;

    public IDatagramPath Path => Transport.Path;

    public static async ValueTask<MediaSession> StartAsync(MediaSessionOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = options.Path,
            RtcpPath = options.RtcpPath,
            Keying = options.PathKeying is null ? options.Keying : null,
            ReadPath = options.PathKeying is null,
            CanonicalName = options.CanonicalName,
            MaxPacketSize = options.MaxPacketSize,
            Rtcp = new RtpRtcpOptions { Interval = options.RtcpInterval },
            Latching = options.Latching,
            Inactivity = options.Inactivity,
            EarlyMediaCapacity = options.EarlyMediaCapacity,
            RemoteChanged = options.RemoteChanged,
            Alert = options.Alert,
            TimeProvider = options.TimeProvider,
            LoggerFactory = options.LoggerFactory
        });
        PathPump? pump = options.PathKeying is null ? null : new PathPump(transport, options.Path);
        try
        {
            RtpSender? sender = options.MediaMap.CanSend || options.SenderUpFront
                ? transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = options.LocalSsrc })
                : null;
            RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
            transport.Apply(options.MediaMap.CreateTransportParameters(sender, receiver, options.RtcpPath is null));
            AudioPipeline pipeline = AudioPipeline.Start(new AudioPipelineOptions
            {
                Sender = sender,
                Receivers = [receiver],
                CaptureTimeline = options.CaptureTimeline,
                MediaMap = options.MediaMap,
                Codecs = options.Codecs,
                SendPayloadType = options.SendPayloadType,
                InboundFrameCapacity = options.InboundFrameCapacity,
                InboundAudioSink = options.InboundAudioSink,
                JitterBuffer = options.JitterBuffer,
                Scheduling = options.Scheduling,
                Dtmf = options.Dtmf,
                SendPacketTime = options.SendPacketTime,
                IdleFill = options.IdleFill,
                TelephoneEventReceived = options.TelephoneEventReceived,
                TimeProvider = options.TimeProvider,
                LoggerFactory = options.LoggerFactory
            });
            var session = new MediaSession(transport, pipeline, sender, receiver, options.RtcpPath is null, pump);
            if (options.PathKeying is { } keying)
            {
                try
                {
                    IPacketProtectorFactory protectors = await keying.EstablishAsync(pump!.KeyingView, cancellationToken).ConfigureAwait(false);
                    await transport.UpdateKeyingAsync(RtpKeying.Srtp(protectors), cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await session.DisposeAsync();
                    throw;
                }
            }

            return session;
        }
        catch
        {
            if (pump is not null)
            {
                await pump.DisposeAsync();
            }

            await transport.DisposeAsync();
            throw;
        }
    }

    public ValueTask SendDtmfAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan tone, CancellationToken cancellationToken = default) =>
        Pipeline.SendDtmfAsync(digits, tone, cancellationToken);

    /// <summary>Applies a renegotiated media map to the transport and the pipeline, as a call does.</summary>
    public bool UpdateMediaMap(RtpAudioMediaMap map)
    {
        Transport.Apply(map.CreateTransportParameters(sender, receiver, rtcpMux));
        return Pipeline.UpdateMediaMap(map);
    }

    /// <summary>Applies a new signaled remote to the transport, and restarts the inbound stream.</summary>
    public bool UpdateRemote(IPEndPoint? rtp, IPEndPoint? rtcp)
    {
        bool moved = Transport.UpdateRemote(rtp, rtcp);
        if (moved)
        {
            Pipeline.ResetInbound();
        }

        return moved;
    }

    public ValueTask UpdateKeyingAsync(RtpKeying keying, CancellationToken cancellationToken = default) =>
        Transport.UpdateKeyingAsync(keying, cancellationToken);

    public ValueTask<bool> ReplacePathAsync(Func<CancellationToken, ValueTask<IDatagramPath>> connect, CancellationToken cancellationToken = default)
    {
        if (pump is null)
        {
            return Transport.ReplacePathAsync(connect, cancellationToken);
        }

        // The new path is read before the transport moves to it, and the old one until it is disposed: no datagram falls in between.
        return Transport.ReplacePathAsync(
            async ct =>
            {
                IDatagramPath next = await connect(ct).ConfigureAwait(false);
                pump.Follow(next);
                return next;
            },
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await Pipeline.DisposeAsync();
        await Transport.DisposeAsync();
        if (pump is not null)
        {
            await pump.DisposeAsync();
        }
    }

    /// <summary>
    /// What a peer connection does for its transport: reads the path, gives the handshake the datagrams that are not SRTP, and
    /// gives the transport the ones that are.
    /// </summary>
    private sealed class PathPump : IAsyncDisposable
    {
        private readonly RtpTransport transport;
        private readonly CancellationTokenSource stop = new();
        private readonly List<Task> loops = [];
        private readonly Channel<(byte[] Datagram, DatagramReceiveResult Result)> handshake = Channel.CreateBounded<(byte[], DatagramReceiveResult)>(64);
        private IDatagramPath current;

        public PathPump(RtpTransport transport, IDatagramPath path)
        {
            this.transport = transport;
            current = path;
            KeyingView = new HandshakeView(this);
            loops.Add(ReadAsync(path));
        }

        public IDatagramPath KeyingView { get; }

        public void Follow(IDatagramPath next)
        {
            Volatile.Write(ref current, next);
            lock (loops)
            {
                loops.Add(ReadAsync(next));
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync().ConfigureAwait(false);
            Task[] running;
            lock (loops)
            {
                running = [.. loops];
            }

            try
            {
                await Task.WhenAll(running).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            stop.Dispose();
        }

        private async Task ReadAsync(IDatagramPath path)
        {
            byte[] buffer = new byte[2048];
            while (!stop.IsCancellationRequested)
            {
                DatagramReceiveResult result;
                try
                {
                    result = await path.ReceiveAsync(buffer, stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException or InvalidOperationException)
                {
                    return;
                }

                if (!result.HasDatagram)
                {
                    return;
                }

                if (result.Hint == DatagramProtocolHint.SrtpOrSrtcp)
                {
                    transport.ProcessDatagram(buffer, result.BytesWritten, result.RemoteEndPoint);
                }
                else
                {
                    await handshake.Writer.WriteAsync((buffer.AsSpan(0, result.BytesWritten).ToArray(), result), stop.Token).ConfigureAwait(false);
                }
            }
        }

        /// <summary>The path as the handshake sees it: it receives the datagrams that are not SRTP and sends on the current path.</summary>
        private sealed class HandshakeView(PathPump owner) : IDatagramPath
        {
            public IPEndPoint LocalEndPoint => Volatile.Read(ref owner.current).LocalEndPoint;

            public IPEndPoint RemoteEndPoint => Volatile.Read(ref owner.current).RemoteEndPoint;

            public PathState State => Volatile.Read(ref owner.current).State;

            public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
                Volatile.Read(ref owner.current).ReadStateChangeAsync(cancellationToken);

            public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
            {
                (byte[] datagram, DatagramReceiveResult result) = await owner.handshake.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                datagram.CopyTo(destination);
                return result;
            }

            public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
                Volatile.Read(ref owner.current).SendAsync(payload, cancellationToken);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
