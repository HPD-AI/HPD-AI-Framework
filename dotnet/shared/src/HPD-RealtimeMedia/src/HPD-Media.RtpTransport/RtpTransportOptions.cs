#nullable enable

using System.Diagnostics.Metrics;
using HPD.Media.Diagnostics;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport;

/// <summary>How an <see cref="RtpTransport"/> treats RTP whose SSRC nothing names yet.</summary>
public sealed record RtpUnknownSsrcOptions
{
    /// <summary>
    /// Gets how long a packet of an unknown SSRC is held for a description or mapping to name it, before it is dropped
    /// and counted. One second by default: RTP for a reused m-line may arrive before the answer that names its SSRC.
    /// </summary>
    public TimeSpan HoldTime { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets how many packets of unknown SSRCs are held at most, all SSRCs together; the oldest goes first. 64 by default.</summary>
    public int MaxHeldPackets { get; init; } = 64;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(HoldTime, TimeSpan.Zero, "options.UnknownSsrc.HoldTime");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(HoldTime, TimeSpan.FromMinutes(1), "options.UnknownSsrc.HoldTime");
        ArgumentOutOfRangeException.ThrowIfNegative(MaxHeldPackets, "options.UnknownSsrc.MaxHeldPackets");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxHeldPackets, 4096, "options.UnknownSsrc.MaxHeldPackets");
    }
}

/// <summary>Configures RTCP scheduling (RFC 3550 sections 6.2 and 6.3).</summary>
public sealed record RtpRtcpOptions
{
    /// <summary>
    /// Gets the fixed minimum interval between compound RTCP packets, <c>Tmin</c> in RFC 3550 section 6.3.1. The first
    /// packet waits half of it. Each interval is randomized between 0.5 and 1.5 times the calculated interval and divided
    /// by <c>e - 3/2</c>, and the calculated interval grows with the number of members. The default is 5 s, the RFC's
    /// recommended value.
    /// </summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the session bandwidth in bits per second, of which RTCP uses 5% (RFC 3550 section 6.2). It scales the interval
    /// with the number of members and sets the reduced minimum. The default is 1 Mbit/s.
    /// </summary>
    public int SessionBandwidth { get; init; } = 1_000_000;

    /// <summary>
    /// Gets a value indicating whether the reduced minimum interval applies (RFC 3550 section 6.2, RFC 8834 section 4.1): the
    /// minimum is 360 divided by the session bandwidth in kilobits per second, in seconds, never above <see cref="Interval"/>;
    /// the first packet is not delayed; and the fixed <see cref="Interval"/> still times participants out. The default is false.
    /// </summary>
    public bool ReducedMinimum { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Interval, TimeSpan.Zero, "options.Rtcp.Interval");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Interval, TimeSpan.FromMinutes(5), "options.Rtcp.Interval");
        ArgumentOutOfRangeException.ThrowIfLessThan(SessionBandwidth, 1000, "options.Rtcp.SessionBandwidth");
    }
}

/// <summary>
/// Configures the pacer (design section 5): the queues of the four packet classes, the burst and the queue-time limit. The rate is not an option:
/// the congestion controller sets it (<see cref="RtpCongestionOptions.StartBitrate"/> until the first estimate).
/// </summary>
public sealed record RtpPacerOptions
{
    /// <summary>Gets the burst the budget allows, as time at the rate, at most 63,000 bytes. The default is 40 ms.</summary>
    public TimeSpan MaxBurst { get; init; } = TimeSpan.FromMilliseconds(40);

    /// <summary>
    /// Gets the longest the queue may take to drain (design section 5.2). When it could not drain in time, the rate rises to
    /// <c>queued / (limit - average queue time)</c> so that it does. The default is 2 s.
    /// </summary>
    public TimeSpan MaxQueueTime { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets how many bytes the audio queue holds; on overflow the oldest packet is dropped and counted. The default is 256 KiB.</summary>
    public int AudioQueueBytes { get; init; } = 256 * 1024;

    /// <summary>Gets how many bytes the retransmission queue holds. The default is 256 KiB.</summary>
    public int RetransmissionQueueBytes { get; init; } = 256 * 1024;

    /// <summary>Gets how many bytes the video queue holds. The default is 4 MiB.</summary>
    public int VideoQueueBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Gets how many bytes the padding queue holds. The default is 64 KiB.</summary>
    public int PaddingQueueBytes { get; init; } = 64 * 1024;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxQueueTime, TimeSpan.Zero, "options.Pacer.MaxQueueTime");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxQueueTime, TimeSpan.FromMinutes(1), "options.Pacer.MaxQueueTime");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxBurst, TimeSpan.Zero, "options.Pacer.MaxBurst");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxBurst, TimeSpan.FromSeconds(5), "options.Pacer.MaxBurst");
        ArgumentOutOfRangeException.ThrowIfLessThan(AudioQueueBytes, 4096, "options.Pacer.AudioQueueBytes");
        ArgumentOutOfRangeException.ThrowIfLessThan(RetransmissionQueueBytes, 4096, "options.Pacer.RetransmissionQueueBytes");
        ArgumentOutOfRangeException.ThrowIfLessThan(VideoQueueBytes, 4096, "options.Pacer.VideoQueueBytes");
        ArgumentOutOfRangeException.ThrowIfLessThan(PaddingQueueBytes, 4096, "options.Pacer.PaddingQueueBytes");
    }

    internal int QueueBytes(RtpPacketPriority priority) => priority switch
    {
        RtpPacketPriority.Audio => AudioQueueBytes,
        RtpPacketPriority.Retransmission => RetransmissionQueueBytes,
        RtpPacketPriority.Video => VideoQueueBytes,
        _ => PaddingQueueBytes
    };
}

/// <summary>How much a sender keeps for retransmission: packets older than <see cref="MaxAge"/> or beyond <see cref="MaxPackets"/> are forgotten.</summary>
public sealed record RtpRetransmissionOptions
{
    /// <summary>Gets how long a packet is kept after it was sent.</summary>
    public required TimeSpan MaxAge { get; init; }

    /// <summary>Gets how many packets are kept, at most <see cref="RtpTransportLimits.MaxRetransmissionPackets"/>.</summary>
    public required int MaxPackets { get; init; }

    /// <summary>Gets the default for audio: 10 s or 512 packets, about 10 s of 20 ms audio.</summary>
    public static RtpRetransmissionOptions AudioDefault { get; } = new() { MaxAge = TimeSpan.FromSeconds(10), MaxPackets = 512 };

    /// <summary>Gets the default for video: 3 s or 2048 packets. Three seconds is as long as a video receiver waits for repair.</summary>
    public static RtpRetransmissionOptions VideoDefault { get; } = new() { MaxAge = TimeSpan.FromSeconds(3), MaxPackets = 2048 };

    internal void Validate(string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxAge, TimeSpan.Zero, name + ".MaxAge");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPackets, 1, name + ".MaxPackets");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxPackets, RtpTransportLimits.MaxRetransmissionPackets, name + ".MaxPackets");
    }
}

/// <summary>Configures an <see cref="RtpTransport"/>.</summary>
public sealed record RtpTransportOptions
{
    /// <summary>The default for <see cref="MaxPacketSize"/>: room for the IPv6, UDP, and TURN headers under a 1280-byte path.</summary>
    public const int DefaultMaxPacketSize = 1200;

    /// <summary>
    /// Gets the path RTP, and RTCP too when it is multiplexed (RFC 5761), is sent on. The transport does not dispose it. With
    /// <see cref="Latching"/> it must be an <see cref="ILatchingDatagramPath"/> that reports every source (such as a
    /// <see cref="UdpDatagramPath"/> with <see cref="UdpDatagramPathOptions.AcceptAnySource"/>).
    /// </summary>
    public required IDatagramPath Path { get; init; }

    /// <summary>
    /// Gets a value indicating whether the transport reads <see cref="Path"/> itself. True by default: the transport owns
    /// reading it from creation to dispose. False when the path's owner reads it, as a peer connection does so that it can
    /// route DTLS, and passes each SRTP or SRTCP datagram to <see cref="RtpTransport.ProcessDatagram"/>.
    /// </summary>
    public bool ReadPath { get; init; } = true;

    /// <summary>
    /// Gets a separate path for RTCP (RFC 3550: the RTP port + 1), or null when RTCP is multiplexed on <see cref="Path"/>
    /// (RFC 5761). The transport reads it from creation to dispose, sends its reports and the closing BYE on it, and does
    /// not dispose it. With <see cref="Latching"/> it must be an <see cref="ILatchingDatagramPath"/>. Needs <see cref="ReadPath"/>.
    /// </summary>
    public IDatagramPath? RtcpPath { get; init; }

    /// <summary>
    /// Gets the packet protection, or null while keys are pending (a peer connection before DTLS completes): packets that
    /// arrive meanwhile are held up to <see cref="EarlyMediaCapacity"/> and replayed when the first keying arrives, and
    /// packets sent meanwhile are dropped and counted. <see cref="RtpKeying.None"/> is plain RTP.
    /// </summary>
    public RtpKeying? Keying { get; init; }

    /// <summary>
    /// Gets the CNAME the transport's RTCP carries in SDES (RFC 3550 section 6.5.1), one per transport (RFC 8834 section
    /// 4.9), or null for a random one that reveals nothing about the host (RFC 7022). At most 255 bytes of UTF-8, with no
    /// whitespace or control characters.
    /// </summary>
    public string? CanonicalName { get; init; }

    /// <summary>Gets the largest RTP packet the transport sends, protection included. The default is 1200.</summary>
    public int MaxPacketSize { get; init; } = DefaultMaxPacketSize;

    /// <summary>Gets the RTCP scheduling options.</summary>
    public RtpRtcpOptions Rtcp { get; init; } = new();

    /// <summary>Gets the pacer options.</summary>
    public RtpPacerOptions Pacer { get; init; } = new();

    /// <summary>Gets the congestion control options: the start, minimum and maximum bitrate, and the circuit breaker (design section 3.11).</summary>
    public RtpCongestionOptions Congestion { get; init; } = new();

    /// <summary>Gets how much an audio sender keeps for retransmission. The default is <see cref="RtpRetransmissionOptions.AudioDefault"/>.</summary>
    public RtpRetransmissionOptions AudioRetransmission { get; init; } = RtpRetransmissionOptions.AudioDefault;

    /// <summary>Gets how much a video sender keeps for retransmission. The default is <see cref="RtpRetransmissionOptions.VideoDefault"/>.</summary>
    public RtpRetransmissionOptions VideoRetransmission { get; init; } = RtpRetransmissionOptions.VideoDefault;

    /// <summary>Gets symmetric RTP latching, or null to send to the signaled remote only.</summary>
    public RtpLatchingOptions? Latching { get; init; }

    /// <summary>
    /// Gets a value indicating whether a new path between the same two addresses keeps the bandwidth estimate
    /// (<see cref="RtpTransport.ReplacePathAsync"/>); ports may differ, as after an ICE restart on an unchanged network. A path
    /// between other addresses always starts the estimate over. False by default: every new path does.
    /// </summary>
    public bool KeepEstimateOnSameAddresses { get; init; }

    /// <summary>Gets the media timeout, or null for none.</summary>
    public RtpInactivityOptions? Inactivity { get; init; }

    /// <summary>Gets how RTP of an SSRC nothing names yet is held.</summary>
    public RtpUnknownSsrcOptions UnknownSsrc { get; init; } = new();

    /// <summary>Gets how many packets each audio receiver buffers before it drops the oldest. The default is 256.</summary>
    public int AudioReceiveCapacity { get; init; } = 256;

    /// <summary>Gets how many packets each video receiver buffers before it drops the oldest. The default is 2048: one large keyframe is hundreds of packets.</summary>
    public int VideoReceiveCapacity { get; init; } = 2048;

    /// <summary>Gets how many datagrams that arrive before keying are kept and replayed. The default is 64.</summary>
    public int EarlyMediaCapacity { get; init; } = 64;

    /// <summary>
    /// Gets a callback for changes of the remote address the transport sends to: latching, RTCP following RTP, and
    /// <see cref="RtpTransport.UpdateRemote"/>. It runs on the transport's receive path (or the caller of
    /// <see cref="RtpTransport.UpdateRemote"/>) and must not block.
    /// </summary>
    public Action<RtpRemoteChange>? RemoteChanged { get; init; }

    /// <summary>
    /// Gets a callback for <see cref="RtpTransportAlert"/> conditions: a media timeout, an SRTP key that reached its
    /// lifetime, or a circuit breaker that stopped the transport. Each condition is reported once until it clears (media resumes, or new keys arrive;
    /// a stopped transport stays stopped). It runs on a transport thread, outside every lock of the transport, and must not block.
    /// </summary>
    public Action<RtpTransportAlert>? Alert { get; init; }

    /// <summary>Gets the clock behind pacing, RTCP timing, latching windows, and the media timeout. The default is <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the factory of the transport's loggers (categories <c>HPD.Media.RtpTransport.*</c>, event ids 5800-5899), or null
    /// for no logging. The transport logs its start and stop, keying, path and remote changes, and alerts; never a packet,
    /// a key, or a payload.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the factory of the meter that carries the <c>hpd.rtp.*</c> instruments, or null for the shared <c>HPD.RealtimeMedia</c> meter.</summary>
    public IMeterFactory? MeterFactory { get; init; }

    /// <summary>Gets the telemetry emitters for reception reports, or null for none.</summary>
    public RealtimeMediaTelemetryEmitters? Telemetry { get; init; }

    internal Func<double>? RandomSource { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Path, "options.Path");
        ArgumentNullException.ThrowIfNull(Rtcp, "options.Rtcp");
        ArgumentNullException.ThrowIfNull(Pacer, "options.Pacer");
        ArgumentNullException.ThrowIfNull(Congestion, "options.Congestion");
        ArgumentNullException.ThrowIfNull(AudioRetransmission, "options.AudioRetransmission");
        ArgumentNullException.ThrowIfNull(VideoRetransmission, "options.VideoRetransmission");
        ArgumentNullException.ThrowIfNull(UnknownSsrc, "options.UnknownSsrc");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPacketSize, 256, "options.MaxPacketSize");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxPacketSize, 9000, "options.MaxPacketSize");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(AudioReceiveCapacity, "options.AudioReceiveCapacity");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(VideoReceiveCapacity, "options.VideoReceiveCapacity");
        ArgumentOutOfRangeException.ThrowIfNegative(EarlyMediaCapacity, "options.EarlyMediaCapacity");
        if (CanonicalName is { } canonicalName && !IsValidCanonicalName(canonicalName))
        {
            throw new ArgumentException("The canonical name must be 1 to 255 bytes of UTF-8 with no whitespace or control characters.", "options.CanonicalName");
        }

        Rtcp.Validate();
        Pacer.Validate();
        Congestion.Validate();
        AudioRetransmission.Validate("options.AudioRetransmission");
        VideoRetransmission.Validate("options.VideoRetransmission");
        UnknownSsrc.Validate();
        Latching?.Validate();
        Inactivity?.Validate();

        if (ReferenceEquals(RtcpPath, Path))
        {
            throw new ArgumentException("The RTCP path must differ from the media path; leave it null for rtcp-mux.", "options.RtcpPath");
        }

        if (RtcpPath is not null && !ReadPath)
        {
            throw new ArgumentException("A separate RTCP path is read by the transport; set ReadPath to true.", "options.RtcpPath");
        }

        if (Latching is { Mode: not RtpLatchingMode.Off })
        {
            if (Path is not ILatchingDatagramPath)
            {
                throw new ArgumentException("Latching needs a media path that implements ILatchingDatagramPath, such as UdpDatagramPath.", "options.Path");
            }

            if (RtcpPath is not null and not ILatchingDatagramPath)
            {
                throw new ArgumentException("Latching needs an RTCP path that implements ILatchingDatagramPath, such as UdpDatagramPath.", "options.RtcpPath");
            }
        }
    }

    private static bool IsValidCanonicalName(string value)
    {
        if (value.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(value) > 255)
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return false;
            }
        }

        return true;
    }
}
