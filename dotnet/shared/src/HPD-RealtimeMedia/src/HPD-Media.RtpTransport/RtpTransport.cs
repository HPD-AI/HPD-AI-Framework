#nullable enable

using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using HPD.Media.Congestion;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.RtpTransport;

/// <summary>
/// One RTP transport per media path (a BUNDLE group, or one SIP media section): it owns the SSRCs, sequence numbers,
/// header extensions, retransmission, pacing, RTCP, SRTP keying, symmetric-RTP latching, and demultiplexing for every
/// <see cref="RtpSender"/> and <see cref="RtpReceiver"/> on it, whatever the media.
/// </summary>
/// <remarks>
/// <para>
/// <b>Send pipeline.</b> Senders write RTP headers and queue packets in the pacer; one egress loop per transport releases
/// them by priority (audio first, never budget-limited), writes the negotiated header extensions (RFC 8285), protects them
/// with SRTP per SSRC, and sends them on the path.
/// </para>
/// <para>
/// <b>Receive pipeline.</b> Each datagram is unprotected with its SSRC's SRTP context (the context is kept only after a
/// packet of the SSRC authenticates), checked by latching, counted in the reception reports, and routed to a receiver by the
/// RFC 9143 section 9.2 demultiplexer. RTCP is applied to the senders and receivers it is about.
/// </para>
/// <para>
/// <b>Negotiation.</b> The transport references no SDP: <see cref="Apply"/> takes the negotiated state as typed values
/// (<see cref="RtpTransportParameters"/>), and keys arrive as <see cref="RtpKeying"/>.
/// </para>
/// <para>
/// It carries audio and video. A video sender takes up to three encodings (simulcast); scalability modes are refused.
/// </para>
/// </remarks>
public sealed partial class RtpTransport : IAsyncDisposable, IRtpDeliverySink
{
    /// <summary>The bytes a datagram read from the path may take.</summary>
    internal const int ReceiveBufferBytes = 2048;

    /// <summary>The most feedback packets that wait in the control queue at once.</summary>
    private const int FeedbackSlabBuffers = 32;

    /// <summary>The most RTX packets that wait in the pacer at once: a request past it is counted as skipped, never allocated for.</summary>
    private const int RtxSlabBuffers = 256;

    /// <summary>The SRTP expansion assumed while keys are pending: the largest authentication tag of the supported profiles (AEAD, 16 bytes).</summary>
    internal const int PendingRtpExpansionBytes = 16;

    /// <summary>The SRTCP expansion assumed while keys are pending: the E bit and index word (4 bytes) and the largest tag (16 bytes).</summary>
    internal const int PendingRtcpExpansionBytes = 20;

    private readonly RtpTransportOptions options;
    private readonly TimeProvider time;

    internal TimeProvider Time => time;
    private readonly ILogger logger;
    private readonly RtpTransportMetrics metrics;
    private readonly string canonicalName;
    private readonly uint fallbackReporterSsrc;
    private readonly object gate = new();
    private readonly List<RtpSender> senders = [];
    private readonly List<RtpReceiver> receivers = [];
    private readonly Dictionary<RtpReceiver, RtpRemoteSource[]> descriptionSources = [];
    private readonly RtpPacer pacer;
    private readonly RtpDemultiplexer demultiplexer;
    private readonly RtpRtcpScheduler scheduler;
    private readonly SemaphoreSlim pathChange = new(1, 1);
    private readonly Func<double> random;
    private IDatagramPath path;
    private readonly IDatagramPath? rtcpPath;
    private RtpSender[] senderSnapshot = [];
    private RtpReceiver[] receiverSnapshot = [];
    private RtpHeaderExtensionMap extensionMap = RtpHeaderExtensionMap.Empty;
    private RtpFeedbackSet feedbackSet = RtpFeedbackSet.None;
    private RtpRtxMap rtxMap = RtpRtxMap.Empty;
    private KeyState? keyState;
    private int disposed;
    private int closing;
    private bool reducedSize;
    private bool anyReceiverCanReceive;

    private RtpTransport(RtpTransportOptions options)
    {
        this.options = options;
        time = options.TimeProvider;
        logger = options.LoggerFactory?.CreateLogger(RtpTransportLog.TransportCategory) ?? NullLogger.Instance;
        metrics = RtpTransportMetrics.Get(options.MeterFactory);
        path = options.Path;
        rtcpPath = options.RtcpPath;
        canonicalName = options.CanonicalName ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(12));
        fallbackReporterSsrc = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        random = options.RandomSource ?? (static () => Random.Shared.NextDouble());
        allocationSignal = new RtpCoalescedWorkItem(RunAllocations);
        bandwidthSignal = new RtpCoalescedWorkItem(RunBandwidthChanged);
        alertSignal = new RtpCoalescedWorkItem(RunAlert);
        pacer = new RtpPacer(options.Pacer, time.TimestampFrequency, InitialPacingRate(), options.MaxPacketSize);
        allocator = new BitrateAllocator(time, options.LoggerFactory?.CreateLogger(AllocatorCategory));
        if (!options.Congestion.CircuitBreaker.DisabledForTesting)
        {
            breaker = new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions
            {
                TimeProvider = time,
                Arming = options.Congestion.CircuitBreaker.Arming,
                RtcpBandwidth = Math.Max(1000, (int)Math.Min(int.MaxValue, options.Rtcp.SessionBandwidth * 0.05)),
                Logger = options.LoggerFactory?.CreateLogger(CongestionControllerCategory.Replace("CongestionController", "RtcpCircuitBreaker", StringComparison.Ordinal))
            });
        }

        InitializeBandwidth();
        ConfigureControllerLocked(RtpFeedbackSet.None);
        demultiplexer = new RtpDemultiplexer(
            options.UnknownSsrc,
            time,
            options.LoggerFactory?.CreateLogger(RtpTransportLog.DemultiplexerCategory) ?? NullLogger.Instance,
            metrics.UnknownSsrcDropped,
            this);
        scheduler = new RtpRtcpScheduler(this, options.Rtcp, time, random, canonicalName, options.Telemetry);
        feedbackSlab = new RtpBufferSlab(options.MaxPacketSize + 64, FeedbackSlabBuffers);
        rtxSlab = new RtpBufferSlab(options.MaxPacketSize + 64, RtxSlabBuffers);
        receiveFeedback = new RtpReceiveFeedback(this, time, scheduler.Account, feedbackSlab, Encoding.UTF8.GetBytes(canonicalName));
        keyedLatching = options.Keying is null || options.Keying.Protects;
        IPEndPoint? rtpRemote = path is ILatchingDatagramPath latchingPath ? latchingPath.CurrentRemoteEndPoint : path.RemoteEndPoint;
        IPEndPoint? rtcpRemote = rtcpPath is null
            ? null
            : rtcpPath is ILatchingDatagramPath latchingRtcp ? latchingRtcp.CurrentRemoteEndPoint : rtcpPath.RemoteEndPoint;
        latch = new RtpLatch(options.Latching, keyedLatching, separateRtcp: rtcpPath is not null, time.TimestampFrequency, rtpRemote, rtcpRemote);
        if (latch.Enabled)
        {
            ApplyRemote(path, latch.RtpRemote);
            if (rtcpPath is not null)
            {
                ApplyRemote(rtcpPath, latch.RtcpRemote);
            }
        }

        receiveStop = new CancellationTokenSource();
        receiveLoopStop = CancellationTokenSource.CreateLinkedTokenSource(receiveStop.Token);
        if (options.Keying is { } keying)
        {
            keyState = CreateKeyState(keying, generation: 1, previous: null);
        }
    }

    /// <summary>
    /// Creates a transport and starts it: the egress loop, the RTCP timer, and, with <see cref="RtpTransportOptions.ReadPath"/>,
    /// the receive loop of the path (and of the RTCP path).
    /// </summary>
    /// <param name="options">The options; they are validated up front.</param>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public static RtpTransport Create(RtpTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var transport = new RtpTransport(options);
        transport.Start();
        return transport;
    }

    /// <summary>Gets the CNAME the transport's RTCP carries: one per transport (RFC 8834 section 4.9).</summary>
    public string CanonicalName => canonicalName;

    /// <summary>Gets the largest RTP packet the transport sends, protection included.</summary>
    public int MaxPacketSize => options.MaxPacketSize;

    /// <summary>Gets the senders, in the order they were added.</summary>
    public IReadOnlyList<RtpSender> Senders => Volatile.Read(ref senderSnapshot);

    /// <summary>Gets the receivers, in the order they were added.</summary>
    public IReadOnlyList<RtpReceiver> Receivers => Volatile.Read(ref receiverSnapshot);

    /// <summary>Gets the path RTP is sent on now.</summary>
    public IDatagramPath Path => Volatile.Read(ref path);

    /// <summary>Gets the transport's statistics.</summary>
    public RtpTransportStatistics Statistics
    {
        get
        {
            lock (receiveGate)
            {
                return new RtpTransportStatistics
                {
                    ReceivedRtpPackets = Interlocked.Read(ref receivedRtp),
                    ReceivedRtcpPackets = Interlocked.Read(ref receivedRtcp),
                    SentRtpPackets = Interlocked.Read(ref sentRtp),
                    SentRtcpPackets = Interlocked.Read(ref sentRtcp),
                    RetransmittedPackets = Interlocked.Read(ref retransmitted),
                    DroppedRtpPackets = Interlocked.Read(ref droppedRtp),
                    DroppedUnknownSsrcPackets = demultiplexer.DroppedUnknownPackets,
                    HeldUnknownSsrcPackets = demultiplexer.HeldPackets,
                    RejectedSrtpPackets = Interlocked.Read(ref rejectedSrtp),
                    SendDroppedPackets = Interlocked.Read(ref sendDropped),
                    PacerDroppedPackets = Interlocked.Read(ref pacerDropped),
                    ExtensionElementsOmitted = Interlocked.Read(ref extensionOmitted),
                    UnknownRtcpPackets = Interlocked.Read(ref unknownRtcp),
                    RemoteSwitches = latch.RemoteSwitches,
                    PacketsFromUnexpectedSource = latch.PacketsFromUnexpectedSource,
                    EarlyMediaDropped = Interlocked.Read(ref earlyDropped),
                    ReceiveBandwidthEstimate = receiveFeedback.ReceiveBandwidthEstimate,
                    IsReceiveBandwidthLimited = receiveFeedback.IsReceiveBandwidthLimited,
                    FeedbackPacketsSent = Interlocked.Read(ref feedbackSent),
                    FeedbackPacketsReceived = Interlocked.Read(ref feedbackReceived),
                    TransportFeedbackLate = Interlocked.Read(ref feedbackLate),
                    ReducedSizeFallback = scheduler.Account.ReducedSizeFallback,
                    FeedbackPacketsDropped = receiveFeedback.Dropped,
                    RtxPacketsReceived = Interlocked.Read(ref rtxReceived),
                    PaddingPacketsReceived = Interlocked.Read(ref paddingReceived),
                    RtxPacketsDropped = Interlocked.Read(ref rtxDropped),
                    PaddingPacketsSent = Interlocked.Read(ref paddingSent),
                    PaddingBytesSent = Interlocked.Read(ref paddingBytesSent),
                    ProbeClustersSent = Interlocked.Read(ref probeClustersSent)
                };
            }
        }
    }

    /// <summary>Gets the RTP destination now, or null while sending is suspended or when the path is not a latching one.</summary>
    public IPEndPoint? RemoteEndPoint
    {
        get
        {
            lock (receiveGate)
            {
                return latch.RtpRemote;
            }
        }
    }

    /// <summary>Gets the separate RTCP path's destination now, or null.</summary>
    public IPEndPoint? RemoteRtcpEndPoint
    {
        get
        {
            lock (receiveGate)
            {
                return rtcpPath is null ? null : latch.RtcpRemote;
            }
        }
    }

    /// <summary>Gets the latest keying generation: 0 while keys are pending, then 1 and up with each <see cref="UpdateKeyingAsync"/>.</summary>
    public int KeyingGeneration => Volatile.Read(ref keyState)?.Generation ?? 0;

    internal RtpHeaderExtensionMap ExtensionMap => Volatile.Read(ref extensionMap);

    /// <summary>Gets the feedback loops the negotiated state turns on, derived in <see cref="Apply"/> and nowhere else.</summary>
    internal RtpFeedbackSet Feedback => Volatile.Read(ref feedbackSet);

    internal bool ReducedSizeRtcp => Volatile.Read(ref reducedSize);

    internal long Timestamp => time.GetTimestamp();

    internal long TimestampFrequency => time.TimestampFrequency;

    internal RtpRtcpScheduler Rtcp => scheduler;

    internal RtpPacer Pacer => pacer;

    internal RtpDemultiplexer Demultiplexer => demultiplexer;

    // How long a sender with several encodings repeats its identifiers after the path changed, as after an ICE restart.
    private static readonly TimeSpan AnnounceAfterPathChange = TimeSpan.FromSeconds(2);

    internal uint ReporterSsrc => Volatile.Read(ref senderSnapshot) is { Length: > 0 } snapshot ? snapshot[0].Streams[0].Ssrc : fallbackReporterSsrc;

    internal bool AnyRtpSent
    {
        get
        {
            foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
            {
                if (sender.HasQueuedOrSent)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The bytes an RTCP compound can take before protection.</summary>
    internal int RtcpBudget => options.MaxPacketSize - (Volatile.Read(ref keyState)?.RtcpExpansion ?? PendingRtcpExpansionBytes);

    internal bool IsClosing => Volatile.Read(ref closing) != 0;

    /// <summary>
    /// Adds a sender: the sending half of a media section. Nothing is sent until <see cref="Apply"/> negotiates a codec for it.
    /// </summary>
    /// <param name="init">The sender's kind, SSRC, encodings, and clock.</param>
    /// <returns>The sender.</returns>
    /// <exception cref="NotSupportedException">The encodings are more than three for video or more than one for audio, or an encoding sets a scalability mode (<c>"scalability modes are not supported"</c>).</exception>
    /// <exception cref="ArgumentException">A rid does not match <c>1*(alpha-numeric / "-" / "_")</c> (RFC 8851 section 10), one of several encodings has no rid or one above 16 characters, only some encodings have a rid, a rid repeats, or the SSRC is already used.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A scale is below 1.0, or a frame rate is 0 or less.</exception>
    /// <exception cref="InvalidOperationException">The transport holds <see cref="RtpTransportLimits.MaxSendersAndReceivers"/> senders.</exception>
    /// <exception cref="ObjectDisposedException">The transport is disposed.</exception>
    public RtpSender AddSender(RtpSenderInit init)
    {
        ArgumentNullException.ThrowIfNull(init);
        RtpEncodingValidation.CheckKind(init.Kind);
        RtpEncodingParameters[] encodings = RtpEncodingValidation.ValidateForNewSender(init.Kind, init.Encodings);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
            if (senders.Count >= RtpTransportLimits.MaxSendersAndReceivers)
            {
                throw new InvalidOperationException($"The transport holds {RtpTransportLimits.MaxSendersAndReceivers} senders, the most it takes.");
            }

            uint ssrc;
            if (init.Ssrc is { } requested)
            {
                if (IsLocalSsrcLocked(requested))
                {
                    throw new ArgumentException($"The SSRC {requested} is already used by another sender.", nameof(init));
                }

                ssrc = requested;
            }
            else
            {
                ssrc = NewSsrcLocked();
            }

            init.Allocation?.Validate();
            var ssrcs = new uint[encodings.Length];
            ssrcs[0] = ssrc;
            for (int i = 1; i < ssrcs.Length; i++)
            {
                do
                {
                    ssrcs[i] = NewSsrcLocked();
                }
                while (Array.IndexOf(ssrcs, ssrcs[i]) != i);
            }

            var sender = new RtpSender(this, init.Kind, ssrcs, encodings, init.Clock, init.Allocation);
            senders.Add(sender);
            Volatile.Write(ref senderSnapshot, [.. senders]);
            RegisterAllocationLocked(sender);
            RtpTransportLog.SenderAdded(logger, init.Kind, ssrc);
            return sender;
        }
    }

    /// <summary>Adds a receiver: the receiving half of a media section. Packets reach it once <see cref="Apply"/> names its payload types.</summary>
    /// <param name="init">The receiver's kind.</param>
    /// <returns>The receiver.</returns>
    /// <exception cref="InvalidOperationException">The transport holds <see cref="RtpTransportLimits.MaxSendersAndReceivers"/> receivers.</exception>
    /// <exception cref="ObjectDisposedException">The transport is disposed.</exception>
    public RtpReceiver AddReceiver(RtpReceiverInit init)
    {
        ArgumentNullException.ThrowIfNull(init);
        RtpEncodingValidation.CheckKind(init.Kind);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
            if (receivers.Count >= RtpTransportLimits.MaxSendersAndReceivers)
            {
                throw new InvalidOperationException($"The transport holds {RtpTransportLimits.MaxSendersAndReceivers} receivers, the most it takes.");
            }

            var receiver = new RtpReceiver(this, init.Kind, init.Kind == RtpMediaKind.Video ? options.VideoReceiveCapacity : options.AudioReceiveCapacity);
            receivers.Add(receiver);
            Volatile.Write(ref receiverSnapshot, [.. receivers]);
            demultiplexer.AddReceiver(receiver);
            RtpTransportLog.ReceiverAdded(logger, init.Kind);
            return receiver;
        }
    }

    /// <summary>Removes a sender: it stops sending, what it has queued is discarded, and an RTCP BYE ends its SSRC (a stopped transceiver).</summary>
    /// <param name="sender">The sender.</param>
    /// <returns>False when it is not a sender of this transport.</returns>
    public bool RemoveSender(RtpSender sender)
    {
        ArgumentNullException.ThrowIfNull(sender);
        var all = new List<uint>();
        var ended = new List<uint>();
        lock (gate)
        {
            if (!senders.Remove(sender))
            {
                return false;
            }

            foreach (RtpSendStream stream in sender.Streams)
            {
                uint ssrc = stream.Ssrc;
                uint rtxSsrc = stream.RtxSsrc;
                all.Add(ssrc);
                bool rtxSent = stream.RtxHasQueuedOrSent;

                // RFC 4588 section 6.1: a BYE is sent for both streams.
                if (stream.HasQueuedOrSent || rtxSent)
                {
                    ended.Add(ssrc);
                }

                if (rtxSent)
                {
                    ended.Add(rtxSsrc);
                }
            }

            Volatile.Write(ref senderSnapshot, [.. senders]);
        }

        // Before the BYE: what the sender has queued is discarded, and what the send loop holds is sent first or not at all.
        sender.MarkRemoved();
        if (ended.Count != 0 && Volatile.Read(ref closing) == 0)
        {
            scheduler.SendByeFor([.. ended]);
        }

        UnregisterAllocation(sender);
        foreach (uint ssrc in all)
        {
            breaker?.OnSendingStopped(ssrc);
            RtpTransportLog.SenderRemoved(logger, ssrc);
        }

        return true;
    }

    /// <summary>Removes a receiver and every SSRC routed to it; reading it completes.</summary>
    /// <param name="receiver">The receiver.</param>
    /// <returns>False when it is not a receiver of this transport.</returns>
    public bool RemoveReceiver(RtpReceiver receiver)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        lock (gate)
        {
            if (!receivers.Remove(receiver))
            {
                return false;
            }

            Volatile.Write(ref receiverSnapshot, [.. receivers]);
            descriptionSources.Remove(receiver);
        }

        receiver.FreezeLostPackets();
        demultiplexer.RemoveReceiver(receiver);
        receiveFeedback.RemoveReceiver(receiver);
        receiver.Complete();
        RefreshReceiveState();
        return true;
    }

    /// <summary>
    /// Applies the negotiated state: the header extension map, the senders' codecs and media identifiers, the receivers' payload
    /// types and SSRCs, RTCP multiplexing and reduced-size RTCP. It takes effect from the next packet and never restarts
    /// the transport: SSRCs, sequence numbers, and SRTP state carry on. A renegotiation applies the whole state again.
    /// One change does start a new stream: an encoding that queued or sent media and gets a codec with another clock rate moves to a
    /// new SSRC, as with <see cref="RtpSender.ReplaceSsrc(int, uint?)"/> (RFC 9429 section 5.11, RFC 7160 section 4.1). Signaling that names the SSRC is the caller's to update.
    /// </summary>
    /// <param name="parameters">The negotiated state.</param>
    /// <exception cref="ArgumentException">A sender or receiver does not belong to this transport, an extension identifier or URI repeats, or RTCP is not multiplexed and the transport has no RTCP path.</exception>
    /// <exception cref="ObjectDisposedException">The transport is disposed.</exception>
    public void Apply(RtpTransportParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(parameters.Senders);
        ArgumentNullException.ThrowIfNull(parameters.Receivers);
        RtpHeaderExtensionMap map = RtpHeaderExtensionMap.Create(parameters.HeaderExtensions, parameters.AllowMixedHeaderExtensions);
        if (!parameters.RtcpMux && rtcpPath is null)
        {
            throw new ArgumentException("RTCP is not multiplexed, so the transport needs a separate RTCP path (RtpTransportOptions.RtcpPath).", nameof(parameters));
        }

        // A sender about to stop sending hears it first, outside every lock, while it still accepts packets.
        foreach (RtpSenderParameters senderParameters in parameters.Senders)
        {
            if (senderParameters is { Sender: { } stopping } && (!senderParameters.CanSend || senderParameters.Codec is null) && stopping.IsOf(this))
            {
                stopping.NotifySendingStopping();
            }
        }

        // The senders stay locked from the check of their clock rates to the change, so nothing is queued between the two. Only this method holds
        // more than one sender's lock, and it does so under the transport's.
        var locked = new List<RtpSender>(parameters.Senders.Count);
        var ended = new List<uint>();
        var replaced = new List<(uint Old, uint New)>();
        Monitor.Enter(gate);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closing) != 0, this);
            foreach (RtpSenderParameters senderParameters in parameters.Senders)
            {
                RtpSender sender = senderParameters?.Sender ?? throw new ArgumentException("A sender entry is null.", nameof(parameters));
                if (!senders.Contains(sender))
                {
                    throw new ArgumentException("A sender does not belong to this transport.", nameof(parameters));
                }

                senderParameters.Codec?.Validate("parameters.Senders.Codec");
                foreach (RtpCodecParameters auxiliary in senderParameters.AuxiliaryCodecs)
                {
                    auxiliary.Validate("parameters.Senders.AuxiliaryCodecs");
                }

                RtpSender.ValidateRtx(senderParameters);
                Monitor.Enter(sender.Gate);
                locked.Add(sender);
            }

            foreach (RtpReceiverParameters receiverParameters in parameters.Receivers)
            {
                RtpReceiver receiver = receiverParameters?.Receiver ?? throw new ArgumentException("A receiver entry is null.", nameof(parameters));
                if (!receivers.Contains(receiver))
                {
                    throw new ArgumentException("A receiver does not belong to this transport.", nameof(parameters));
                }

                foreach (RtpCodecParameters codec in receiverParameters.Codecs)
                {
                    codec.Validate("parameters.Receivers.Codecs");
                }

                RtpReceiver.ValidateCodecs(receiverParameters.Codecs);
            }

            Volatile.Write(ref extensionMap, map);
            Volatile.Write(ref reducedSize, parameters.ReducedSizeRtcp);
            Span<uint> rtxCandidates = stackalloc uint[RtpEncodingValidation.MaxVideoEncodings];
            Span<uint> oldRtx = stackalloc uint[RtpEncodingValidation.MaxVideoEncodings];
            Span<bool> oldRtxSent = stackalloc bool[RtpEncodingValidation.MaxVideoEncodings];
            foreach (RtpSenderParameters senderParameters in parameters.Senders)
            {
                RtpSender applying = senderParameters.Sender;

                RtpRetransmissionOptions retransmission = applying.Kind == RtpMediaKind.Audio ? options.AudioRetransmission : options.VideoRetransmission;
                RtpSendStream[] streams = applying.Streams;
                for (int i = 0; i < streams.Length; i++)
                {
                    RtpSendStream stream = streams[i];

                    // Decided here, with the sender locked: a packet queued just before the change would outrun a check the caller makes.
                    if (senderParameters.Codec is { } next && applying.NeedsNewSsrc(stream, next))
                    {
                        uint old = stream.Ssrc;
                        SwitchSsrcLocked(stream, NewSsrcLocked(), ended);
                        replaced.Add((old, stream.Ssrc));
                    }

                    // An RTX stream gets its SSRC here, under the transport's lock, unique among every SSRC of the transport (RFC 4588 section 4).
                    oldRtx[i] = stream.RtxSsrc;
                    oldRtxSent[i] = stream.RtxHasQueuedOrSent;
                    rtxCandidates[i] = 0;
                    if (senderParameters.Rtx is not null && oldRtx[i] == 0)
                    {
                        do
                        {
                            rtxCandidates[i] = NewSsrcLocked();
                        }
                        while (rtxCandidates[..i].Contains(rtxCandidates[i]));
                    }
                }

                applying.Apply(senderParameters, retransmission, RtpCodecFeedback.Of(senderParameters.Codec).Nack, rtxCandidates[..streams.Length]);
                for (int i = 0; i < streams.Length; i++)
                {
                    if (oldRtx[i] != 0 && streams[i].RtxSsrc == 0 && oldRtxSent[i] && Volatile.Read(ref closing) == 0)
                    {
                        // RTX negotiated away: its stream ends with a BYE (RFC 4588 section 6.1).
                        ended.Add(oldRtx[i]);
                    }
                }
            }

            // The receive path takes a receiver's or the scheduler's lock before a sender's: the senders are released before either.
            ReleaseSenders(locked);
            if (ended.Count != 0 && Volatile.Read(ref closing) == 0)
            {
                scheduler.SendByeFor([.. ended]);
            }

            foreach (RtpReceiverParameters receiverParameters in parameters.Receivers)
            {
                receiverParameters.Receiver.Apply(receiverParameters);
                descriptionSources[receiverParameters.Receiver] = [.. receiverParameters.RemoteSources];
            }

            // An RTX SSRC is no media source: only the media SSRC of each pair is routed; the RTX SSRC is unwrapped before routing (design section 3.6).
            var named = new List<(uint Ssrc, RtpReceiver Receiver)>();
            foreach ((RtpReceiver receiver, RtpRemoteSource[] sources) in descriptionSources)
            {
                foreach (RtpRemoteSource source in sources)
                {
                    named.Add((source.Ssrc, receiver));
                }
            }

            RtpRtxMap rtx = RtpRtxMap.Create(descriptionSources, receivers);
            Volatile.Write(ref rtxMap, rtx);
            RtpFeedbackSet derived = DeriveFeedbackLocked(map);
            Volatile.Write(ref feedbackSet, derived);
            foreach (RtpSender sender in senders)
            {
                sender.FeedbackReportsPackets = derived.Reports(sender.NegotiatedCodec);
            }

            receiveFeedback.Configure(derived, map.TransportSequenceKind, parameters.ReducedSizeRtcp);
            demultiplexer.SetExtensionMap(map);
            demultiplexer.SetDescriptionSsrcs(named);
            ConfigureControllerLocked(derived);
            RtpTransportLog.ParametersApplied(logger, map.Entries.Count, parameters.Senders.Count, parameters.Receivers.Count);
        }
        finally
        {
            ReleaseSenders(locked);
            Monitor.Exit(gate);
        }

        foreach ((uint old, uint next) in replaced)
        {
            RtpTransportLog.SsrcReplaced(logger, old, next);
        }

        // What each sender may send changed: the allocator hears it outside the transport's lock, the controller and the breaker hear the new totals.
        foreach (RtpSenderParameters senderParameters in parameters.Senders)
        {
            UpdateAllocation(senderParameters.Sender);
        }

        RefreshReceiveState();
    }

    private static void ReleaseSenders(List<RtpSender> locked)
    {
        foreach (RtpSender sender in locked)
        {
            Monitor.Exit(sender.Gate);
        }

        locked.Clear();
    }

    /// <summary>
    /// Derives the feedback loops from the codecs the senders and receivers hold now (a sender or receiver the last apply did not
    /// list keeps its previous state), the extension map, and the congestion mechanism the transport already uses.
    /// </summary>
    private RtpFeedbackSet DeriveFeedbackLocked(RtpHeaderExtensionMap map)
    {
        var sending = new List<RtpCodecParameters>(senders.Count);
        bool rtxSend = false;
        foreach (RtpSender sender in senders)
        {
            if (sender.CanSendNow && sender.NegotiatedCodec is { } codec)
            {
                sending.Add(codec);
                foreach (RtpSendStream stream in sender.Streams)
                {
                    rtxSend |= stream.RtxSsrc != 0;
                }
            }
        }

        var receiving = new List<RtpCodecParameters>();
        foreach (RtpReceiver receiver in receivers)
        {
            receiving.AddRange(receiver.NegotiatedCodecs);
        }

        return RtpFeedbackSet.Derive(sending, receiving, map, feedbackSet.Mechanism, rtxSend);
    }

    /// <summary>Routes a remote SSRC to a receiver, as signaling says (LiveKit's <c>mid_to_track_id</c>), and replays its held packets.</summary>
    /// <param name="ssrc">The remote SSRC.</param>
    /// <param name="receiver">The receiver.</param>
    /// <returns>False when the receiver is not one of this transport's.</returns>
    public bool MapRemoteSsrc(uint ssrc, RtpReceiver receiver)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        lock (gate)
        {
            if (!receivers.Contains(receiver))
            {
                return false;
            }
        }

        demultiplexer.MapSsrc(ssrc, receiver);
        return true;
    }

    /// <summary>Gets the receiver a remote SSRC is routed to, or null.</summary>
    public RtpReceiver? FindReceiver(uint remoteSsrc) => demultiplexer.FindRemote(remoteSsrc);

    /// <summary>
    /// Moves the transport to a new path, as after an ICE restart, without new keying: the SRTP keys carry on (RFC 8445
    /// section 2.4). The old path is disposed once the transport has moved.
    /// </summary>
    /// <param name="connect">
    /// Produces the new path, typically <c>factory.RestartAsync(...)</c> or <c>factory.ConnectAsync()</c>. With
    /// <see cref="RtpTransportOptions.ReadPath"/> the transport keeps reading the old path while it connects; with the built-in
    /// ICE factories the connecting agent hands the old path the datagrams of the old pair, so media keeps flowing until the
    /// transport switches.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the switch.</param>
    /// <returns>True when the transport moved; false, with the old path still in use, when connecting failed.</returns>
    public async ValueTask<bool> ReplacePathAsync(Func<CancellationToken, ValueTask<IDatagramPath>> connect, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connect);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await pathChange.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IDatagramPath old = Volatile.Read(ref path);
            IDatagramPath next;
            try
            {
                next = await connect(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (Volatile.Read(ref closing) == 0)
            {
                RtpTransportLog.PathReplaceFailed(logger, exception);
                return false;
            }

            ArgumentNullException.ThrowIfNull(next);
            if (options.ReadPath)
            {
                await SwapReadLoopAsync(next).ConfigureAwait(false);
            }
            else
            {
                Volatile.Write(ref path, next);
            }

            if (!ReferenceEquals(old, next))
            {
                // The old path shares the socket and does not own it; disposing stops its consent checks.
                await old.DisposeAsync().ConfigureAwait(false);
            }

            // RFC 8843 section 15.2: a new path may end at a peer that has bound nothing, so the identifiers are written again for a while.
            long announceUntil = time.GetTimestamp() + (long)(AnnounceAfterPathChange.TotalSeconds * time.TimestampFrequency);
            foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
            {
                foreach (RtpSendStream stream in sender.Streams)
                {
                    stream.AnnounceUntil(announceUntil);
                }
            }

            // A new route: what the controller learned of the old one no longer holds (design section 4.1).
            if (!options.KeepEstimateOnSameAddresses || !SameAddresses(old, next))
            {
                Volatile.Read(ref controller)?.OnNetworkRouteChanged();
            }

            if (logger.IsEnabled(LogLevel.Debug))
            {
                RtpTransportLog.PathReplaced(logger, SafeLocal(next), SafeRemote(next));
            }

            return true;
        }
        finally
        {
            pathChange.Release();
        }
    }

    private static bool SameAddresses(IDatagramPath old, IDatagramPath next)
    {
        IPEndPoint? from = SafeRemote(old);
        IPEndPoint? to = SafeRemote(next);
        return from is not null && to is not null && from.Address.Equals(to.Address) &&
            SafeLocal(old) is { } local && SafeLocal(next) is { } other && local.Address.Equals(other.Address);
    }

    /// <summary>
    /// Holds all RTP, or releases it, for an owner that knows the peer is not there, such as while the path's consent is late.
    /// While held, senders cannot send (<see cref="RtpSender.CanSend"/>), what the pacer holds is dropped, and nothing RTP
    /// leaves: no media, resend, probe or padding. RTCP goes on. The circuit breaker's clocks stand still; on release they start
    /// over and its reports from before are dropped. The bandwidth estimate, which falls while feedback stays away, goes back on
    /// release to what it was before the silence (a new path has started it over meanwhile, unless
    /// <see cref="RtpTransportOptions.KeepEstimateOnSameAddresses"/> kept it), and video senders are asked for a keyframe.
    /// Calls do not nest, and one at a time.
    /// </summary>
    /// <param name="held">True to hold, false to release.</param>
    public void SetMediaHeld(bool held)
    {
        if (Volatile.Read(ref disposed) != 0 || held == MediaHeld)
        {
            return;
        }

        if (held)
        {
            Volatile.Write(ref mediaHeld, 1);
            breaker?.OnSendingHeld(time.GetTimestamp());
            scheduler.Account.ForgetNackRounds();
            ClearNonAudio();
            pacer.Clear();
            signal.Set();
            return;
        }

        long now = time.GetTimestamp();
        breaker?.OnSendingReleased(now);
        Volatile.Read(ref controller)?.OnSendingReleased(now);

        // Asked for while still held, so that no picture that depends on one the peer never got goes first.
        foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
        {
            if (sender.Kind == RtpMediaKind.Video && sender.Observer is { } observer)
            {
                try
                {
                    observer.SendingReleased();
                }
                catch (Exception exception)
                {
                    OnCallbackFailed("SendingReleased", exception);
                }
            }
        }

        Volatile.Write(ref mediaHeld, 0);
        signal.Set();
    }

    /// <summary>
    /// Switches to new SRTP keys: the first keying after a pending start, a DTLS re-handshake, or an SDES re-offer with a new
    /// key (RFC 4568 section 7.1.4). Outbound packets use the new keys from the next one. Inbound packets try the new keys
    /// first and the previous ones for a 2 s grace period, or until a packet of that SSRC authenticates with the new keys.
    /// Each key gets a fresh replay window and rollover counter; SSRCs, sequence numbers, and timestamps carry on. Datagrams
    /// that arrived before the first keying are replayed in order.
    /// </summary>
    /// <param name="keying">The new keying.</param>
    /// <param name="cancellationToken">A token checked before the keys are applied.</param>
    /// <exception cref="ObjectDisposedException">The transport is disposed.</exception>
    public ValueTask UpdateKeyingAsync(RtpKeying keying, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keying);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        ApplyKeying(keying);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Applies a new signaled remote, as a re-INVITE that changes the connection address or port does, or a hold with
    /// <c>c=0.0.0.0</c>. Latching starts over (a new SSRC is accepted), the reception statistics restart, and the media
    /// timeout restarts. SRTP state carries on: the keys did not change.
    /// </summary>
    /// <param name="rtp">The RTP remote; null, an unspecified address, or port 0 suspends sending.</param>
    /// <param name="rtcp">The separate RTCP path's remote (ignored with rtcp-mux); null, an unspecified address, or port 0 suspends RTCP sending.</param>
    /// <returns>False, changing nothing, when the media path (or the RTCP path) is not an <see cref="ILatchingDatagramPath"/>, or the transport is disposed.</returns>
    public bool UpdateRemote(IPEndPoint? rtp, IPEndPoint? rtcp)
    {
        if (Volatile.Read(ref path) is not ILatchingDatagramPath rtpTarget ||
            (rtcpPath is not null && rtcpPath is not ILatchingDatagramPath))
        {
            return false;
        }

        lock (receiveGate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            IPEndPoint? oldRtp = latch.RtpRemote;
            IPEndPoint? oldRtcp = latch.RtcpRemote;
            latch.Reset(rtp, rtcpPath is null ? null : rtcp);
            ApplyRemote(rtpTarget, latch.RtpRemote);
            if (rtcpPath is not null)
            {
                ApplyRemote(rtcpPath, latch.RtcpRemote);
            }

            scheduler.ResetReception();
            receiveFeedback.Reset();
            ResetRtxLocked();
            RestartInactivityLocked();
            if (!SameRemote(oldRtp, latch.RtpRemote))
            {
                ReportRemoteChange(new RtpRemoteChange(oldRtp, latch.RtpRemote, IsRtcp: false, RtpRemoteChangeReason.Signaled));
            }

            if (rtcpPath is not null && !SameRemote(oldRtcp, latch.RtcpRemote))
            {
                ReportRemoteChange(new RtpRemoteChange(oldRtcp, latch.RtcpRemote, IsRtcp: true, RtpRemoteChangeReason.Signaled));
            }
        }

        return true;
    }

    /// <summary>
    /// Ends the transport: sends the closing RTCP BYE for every SSRC (within 250 ms, and only when something was sent,
    /// RFC 3550 section 6.3.7), stops the loops and timers, and completes every receiver. The paths are not disposed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        // The process timer first: a run in flight finishes, and none starts again, before the pacer and the senders are torn down.
        await StopProcessTimerAsync().ConfigureAwait(false);
        allocationSignal.Stop();
        bandwidthSignal.Stop();

        // The closing BYE is queued before the egress loop is told to wind down, and goes out after the audio still queued.
        int byeSsrcs = scheduler.SendBye();
        Volatile.Write(ref closing, 1);
        signal.Set();
        using (var bound = new CancellationTokenSource(RtpTransportLimits.ByeSendTimeout))
        {
            try
            {
                await egressTask.WaitAsync(bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The path did not take the BYE in time: the peer learns of the end from signaling or its own timeout.
            }
        }

        if (byeSsrcs > 0)
        {
            RtpTransportLog.ByeSent(logger, byeSsrcs);
        }

        await egressStop.CancelAsync().ConfigureAwait(false);
        signal.Set();
        await receiveStop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(egressTask, receiveLoop, rtcpReceiveLoop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        foreach (RtpReceiver receiver in Volatile.Read(ref receiverSnapshot))
        {
            receiver.FreezeLostPackets();
        }

        alertSignal.Stop();
        wakeTimer?.Dispose();
        sweepTimer?.Dispose();
        inactivityTimer?.Dispose();
        receiveFeedback.Dispose();
        StopRepairSignals();
        scheduler.Dispose();
        demultiplexer.Dispose();
        lock (gate)
        {
            foreach (RtpSender sender in senders)
            {
                sender.MarkRemoved();
            }

            foreach (RtpReceiver receiver in receivers)
            {
                receiver.Complete();
            }

            senders.Clear();
            receivers.Clear();
            Volatile.Write(ref senderSnapshot, []);
            Volatile.Write(ref receiverSnapshot, []);
        }

        DrainQueues();
        lock (receiveGate)
        {
            early.Clear();
        }

        egressStop.Dispose();
        receiveLoopStop.Dispose();
        receiveStop.Dispose();
        pathChange.Dispose();
        RtpTransportLog.Stopped(logger, Interlocked.Read(ref receivedRtp), Interlocked.Read(ref sentRtp), Interlocked.Read(ref receivedRtcp), Interlocked.Read(ref sentRtcp));
    }

    /// <summary>Feeds one SRTP or SRTCP datagram the path's owner read, for a transport created with <see cref="RtpTransportOptions.ReadPath"/> false.</summary>
    /// <param name="datagram">The datagram; it is unprotected in place, so it must be writable.</param>
    /// <param name="length">The datagram's length.</param>
    /// <param name="source">Where it came from, for latching, or null when the path does not say.</param>
    public void ProcessDatagram(Span<byte> datagram, int length, IPEndPoint? source = null)
    {
        if (length < 0 || length > datagram.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        ProcessDatagramAt(datagram, length, source, time.GetTimestamp());
    }

    /// <summary>Feeds one datagram that arrived at <paramref name="arrival"/>, a <see cref="TimeProvider.GetTimestamp"/> value taken at the receive call.</summary>
    private void ProcessDatagramAt(Span<byte> datagram, int length, IPEndPoint? source, long arrival)
    {
        lock (receiveGate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            HandleDatagramLocked(datagram, length, source, arrival);
        }
    }

    /// <summary>The bytes of a packet beyond its fixed header and payload: the extension block the negotiated extensions can need and the SRTP expansion.</summary>
    internal int PacketOverheadBeyondHeader(RtpMediaKind kind, int midLength, int ridLength = 0) =>
        ExtensionMap.MaximumBlockBytes(kind, midLength, ridLength) + (Volatile.Read(ref keyState)?.RtpExpansion ?? PendingRtpExpansionBytes);

    internal bool HasKeys => Volatile.Read(ref keyState) is not null;

    internal int MaxPayloadSize(RtpMediaKind kind, int midLength, int ridLength = 0)
    {
        int expansion = Volatile.Read(ref keyState)?.RtpExpansion ?? PendingRtpExpansionBytes;
        int size = options.MaxPacketSize - RtpWire.FixedHeaderLength - ExtensionMap.MaximumBlockBytes(kind, midLength, ridLength) - expansion;
        return Math.Max(0, size);
    }

    internal double ElapsedSeconds(long from, long to) => (to - from) / (double)time.TimestampFrequency;

    internal RtpSender[] SenderSnapshot() => Volatile.Read(ref senderSnapshot);

    internal bool AnySenderSentSince(long sinceTicks)
    {
        foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
        {
            if (sender.HasSentSince(sinceTicks))
            {
                return true;
            }
        }

        return false;
    }

    internal uint[] GetRemoteSsrcs(RtpReceiver receiver) => demultiplexer.GetSsrcs(receiver);

    internal void OnSourceLimitReached() => RtpTransportLog.SourceLimitReached(logger, RtpTransportLimits.MaxRemoteSources);

    internal uint ReplaceSsrc(RtpSendStream stream, uint? requested)
    {
        uint old;
        uint next;
        lock (gate)
        {
            if (!senders.Contains(stream.Sender))
            {
                throw new ObjectDisposedException(nameof(RtpSender));
            }

            old = stream.Ssrc;
            if (requested is { } wanted)
            {
                if (wanted != old && IsLocalSsrcLocked(wanted))
                {
                    throw new ArgumentException($"The SSRC {wanted} is already used by another sender.", nameof(requested));
                }

                next = wanted;
            }
            else
            {
                next = NewSsrcLocked();
            }

            if (next == old)
            {
                return old;
            }

            var ended = new List<uint>();
            SwitchSsrcLocked(stream, next, ended);
            if (ended.Count != 0 && Volatile.Read(ref closing) == 0)
            {
                scheduler.SendByeFor([.. ended]);
            }
        }

        RtpTransportLog.SsrcReplaced(logger, old, next);
        return next;
    }

    /// <summary>
    /// Moves an encoding's stream, and its RTX stream when it has one, to new SSRCs. Under the transport's lock. Adds the SSRCs that need a BYE to
    /// <paramref name="ended"/>: both streams of an encoding end with one (RFC 4588 section 6.1).
    /// </summary>
    private void SwitchSsrcLocked(RtpSendStream stream, uint next, List<uint> ended)
    {
        uint old = stream.Ssrc;
        uint oldRtx = stream.RtxSsrc;
        bool sent = stream.HasQueuedOrSent;
        bool rtxSent = stream.RtxHasQueuedOrSent;
        stream.Sender.SwitchSsrc(stream, next, oldRtx == 0 ? 0 : NewSsrcLocked(next));
        Volatile.Write(ref senderSnapshot, [.. senders]);
        if (sent || rtxSent)
        {
            ended.Add(old);
        }

        if (rtxSent)
        {
            ended.Add(oldRtx);
        }
    }

    private void Start()
    {
        egressTask = EgressLoopAsync(egressStop.Token);
        wakeTimer = time.CreateTimer(static state => ((RtpTransport)state!).signal.Set(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        sweepTimer = time.CreateTimer(static state => ((RtpTransport)state!).Sweep(), this, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        scheduler.Start();
        StartProcessTimer();
        if (options.ReadPath)
        {
            receiveLoop = ReceiveLoopAsync(Volatile.Read(ref path), receiveLoopStop.Token, isRtcpPath: false);
            if (rtcpPath is not null)
            {
                rtcpReceiveLoop = ReceiveLoopAsync(rtcpPath, receiveStop.Token, isRtcpPath: true);
            }
        }

        if (options.Inactivity is not null && keyState is not null)
        {
            // The media timeout starts when keys exist: media before then is held, not counted.
            lock (receiveGate)
            {
                StartInactivityLocked();
            }
        }

        if (logger.IsEnabled(LogLevel.Debug))
        {
            RtpTransportLog.Started(logger, SafeLocal(path), keyState is not null);
        }
    }

    private bool IsLocalSsrcLocked(uint ssrc)
    {
        foreach (RtpSender sender in senders)
        {
            foreach (RtpSendStream stream in sender.Streams)
            {
                if (stream.Ssrc == ssrc || stream.RtxSsrc == ssrc)
                {
                    return true;
                }
            }
        }

        return ssrc == fallbackReporterSsrc;
    }

    private uint NewSsrcLocked(uint also = 0)
    {
        while (true)
        {
            uint candidate = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
            if (candidate != 0 && candidate != also && !IsLocalSsrcLocked(candidate))
            {
                return candidate;
            }
        }
    }

    private void RefreshReceiveState()
    {
        bool any = false;
        foreach (RtpReceiver receiver in Volatile.Read(ref receiverSnapshot))
        {
            any |= receiver.CanReceive;
        }

        Volatile.Write(ref anyReceiverCanReceive, any);
        demultiplexer.Refresh();
    }

    private static IPEndPoint? SafeLocal(IDatagramPath target)
    {
        try
        {
            return target.LocalEndPoint;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or NotSupportedException or NotImplementedException)
        {
            return null;
        }
    }

    private static IPEndPoint? SafeRemote(IDatagramPath target)
    {
        try
        {
            return target.RemoteEndPoint;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or NotSupportedException or NotImplementedException)
        {
            return null;
        }
    }

    /// <summary>Logs the aggregated conditions that can repeat per packet, at most once a second.</summary>
    private void Sweep()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        for (int i = 0; i < 4; i++)
        {
            long dropped = pacer.Dropped((RtpPacketPriority)i);
            long reported = Interlocked.Exchange(ref pacerDropReported[i], dropped);
            if (dropped > reported)
            {
                RtpTransportLog.PacerDropped(logger, (RtpPacketPriority)i, dropped - reported);
            }
        }

        if (Interlocked.Read(ref extensionOmitted) > 0 && Interlocked.Exchange(ref extensionOmittedLogged, 1) == 0)
        {
            RtpTransportLog.ExtensionElementOmitted(logger);
        }
    }
}
