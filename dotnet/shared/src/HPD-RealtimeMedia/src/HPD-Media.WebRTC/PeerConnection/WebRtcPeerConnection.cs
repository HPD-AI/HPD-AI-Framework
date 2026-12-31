#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using HPD.Media.Congestion;
using HPD.Media.RtpTransport;
using HPD.Media.Sctp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.WebRTC;

// The type and its namespace share a name; inside HPD.Media the namespace would win.
using RtpTransport = HPD.Media.RtpTransport.RtpTransport;

/// <summary>
/// A bundled WebRTC peer connection for audio and video: one ICE path, one DTLS association, one <see cref="RtpTransport"/> that
/// protects and sends the RTP of every transceiver with SRTP, and any number of audio and video transceivers, each with the
/// <see cref="RtpSender"/> and <see cref="RtpReceiver"/> a media pipeline runs on (RFC 8829 JSEP, RFC 8843 BUNDLE,
/// RFC 5764 DTLS-SRTP).
/// </summary>
/// <remarks>
/// <para>
/// <b>Negotiation.</b> Add transceivers with <see cref="AddTransceiver"/> and offer with <see cref="CreateOfferAsync"/>, then
/// apply the answer with <see cref="SetRemoteAnswerAsync"/>; or apply a peer's offer with <see cref="SetRemoteOfferAsync"/>
/// and answer with <see cref="CreateAnswerAsync"/>. Descriptions are Unified Plan with BUNDLE, rtcp-mux, trickle ICE,
/// <c>a=msid</c>, <c>a=ssrc</c> with a CNAME for sending transceivers, the header extensions of
/// <see cref="WebRtcPeerConnectionOptions.HeaderExtensions"/>, <c>a=extmap-allow-mixed</c>, and, with <see cref="WebRtcPeerConnectionOptions.EnableDataChannelSection"/>, a data channel section. One negotiation runs at
/// a time; changes made meanwhile raise one <see cref="WebRtcPeerConnectionEventKind.NegotiationNeeded"/> when it ends.
/// Offers are numbered; an answer to an older offer is ignored. Glare follows <see cref="WebRtcPeerConnectionOptions.Polite"/>.
/// </para>
/// <para>
/// <b>Transport.</b> After the first exchange, ICE connects (controlling when this side offered first, or when the peer is
/// ICE-lite), DTLS runs in the role the descriptions set, and SRTP keys every stream. One receive loop classifies datagrams
/// (RFC 7983), unprotects SRTP and SRTCP with the sender SSRC's context, and routes them: RTP by MID extension, SSRC, or
/// payload type, holding unknown SSRCs briefly (<see cref="WebRtcPeerConnectionOptions.UnknownSsrc"/>); RTCP per packet.
/// An ICE restart (<c>CreateOfferAsync(iceRestart: true)</c>, or a remote offer with new credentials) keeps media on the old
/// pair until the new one is selected.
/// </para>
/// <para>
/// <b>Data channels.</b> With <see cref="WebRtcPeerConnectionOptions.EnableDataChannelSection"/>, an SCTP association
/// (<see cref="Sctp"/>) runs over DTLS application data once the data channel section is negotiated on both sides (RFC 8261,
/// RFC 8831): both sides initiate it, and the collision resolves to one association. Open negotiated channels with
/// <see cref="OpenDataChannelAsync"/>, before or after connecting. The peer's <c>a=max-message-size</c> limits what is sent.
/// An ICE restart keeps the association; closing the connection aborts it and sends DTLS close_notify.
/// </para>
/// <para>
/// <b>Events</b> (local candidates to trickle, negotiation needed, connection state) are read in order with
/// <see cref="ReadEventAsync"/>; no handler code runs on the connection's loops. Every member is thread-safe.
/// </para>
/// </remarks>
public sealed partial class WebRtcPeerConnection : IAsyncDisposable
{
    private const int ReceiveBufferBytes = 2048;
    private const int DrainBufferBytes = 2048;
    private const int EventCapacity = 256;

    /// <summary>
    /// The SRTP anti-replay window of every stream, in packets (RFC 3711 section 3.3.2 sets 64 as the minimum, which a video key frame of a
    /// few hundred packets outruns when the network reorders it).
    /// </summary>
    internal const int SrtpReplayWindowSize = 1024;
    private const int DtlsViewCapacity = 64;

    // SCTP bursts a congestion window of records; the view holds them while the DTLS reader catches up.
    private const int DtlsViewDataCapacity = 512;
    private static readonly TimeSpan GatheringGrace = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MediaHeldTimeout = TimeSpan.FromSeconds(1);

    private readonly WebRtcPeerConnectionOptions options;
    private readonly ILogger logger;
    private readonly FullIceDatagramPathFactory ice;
    private readonly X509Certificate2 certificate;
    private readonly bool ownsCertificate;
    private readonly LocalCertificate localCertificate;
    private readonly string cname;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken closing;
    private readonly Channel<WebRtcPeerConnectionEvent> events = Channel.CreateBounded<WebRtcPeerConnectionEvent>(
        new BoundedChannelOptions(EventCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly RtpTransport transport;
    private readonly WebRtcExtensionRegistry extensionRegistry;
    private readonly WebRtcCodecTable codecTable;
    private SdpCongestionMechanisms congestionMechanism;
    private readonly DtlsView dtlsView;
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object candidateGate = new();
    private readonly List<IceCandidate> localCandidates = [];
    private readonly SemaphoreSlim restartGate = new(1, 1);
    private readonly Task candidatePump;
    private readonly SctpAssociation? sctp;
    private ISecureApplicationDataTransport? applicationData;
    private int sctpStarted;
    private readonly object drainGate = new();
    private CancellationTokenSource? drainStop;
    private Task drainTask = Task.CompletedTask;
    private int remoteClosed;
    private int breakerStopped;
    private int dtlsTransportState;
    private IDatagramPath? path;
    private CancellationTokenSource? pathStop;
    private Task receiveLoop = Task.CompletedTask;
    private Task connectTask = Task.CompletedTask;
    private CancellationTokenSource? connectStop;
    private Task restartTask = Task.CompletedTask;

    // The restart that runs, for a newer one to stop; null once its ICE has settled.
    private CancellationTokenSource? restartStop;
    private readonly SemaphoreSlim holdGate = new(1, 1);
    private bool mediaHeld;
    private HandshakeBox? handshake;
    private volatile WebRtcPeerConnectionState state;
    private volatile WebRtcPeerConnectionFailure failure;
    private volatile PathState pathState = PathState.Created;
    private TaskCompletionSource gatheringComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? gatheringBackstop;
    private int gatheringGeneration = 1;
    private int writtenCandidates = -1;
    private bool endOfCandidatesRaised;
    private bool gathered;
    private int disposed;

    private WebRtcPeerConnection(WebRtcPeerConnectionOptions options, FullIceDatagramPathFactory ice, X509Certificate2 certificate, bool ownsCertificate, SctpAssociation? sctp)
    {
        this.sctp = sctp;
        this.options = options;
        SelectedPathWrapperForTesting = options.SelectedPathWrapperForTesting;
        this.ice = ice;
        this.certificate = certificate;
        this.ownsCertificate = ownsCertificate;
        localCertificate = new LocalCertificate { Certificate = certificate };
        logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(WebRtcPeerConnectionLog.Category);
        closing = lifetime.Token;
        cname = options.CanonicalName ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(12));
        sessionState = new WebRtcSessionState(new WebRtcSessionStateOptions
        {
            SdpParser = new SdpParser(),
            Polite = options.Polite,
            RemoteOfferValidator = offer => Accepts(WebRtcDescriptionValidator.ValidateOffer(offer, options.FormatRules)),
            RemoteAnswerValidator = (offered, answer) => Accepts(WebRtcDescriptionValidator.ValidateAnswer(offered, answer))
        });
        extensionRegistry = new WebRtcExtensionRegistry(options.HeaderExtensions, offerSequenceNumber: options.Transport.FeedbackMechanism == WebRtcFeedbackMechanism.TransportCc);
        codecTable = new WebRtcCodecTable([.. options.Codecs.Audio, .. options.Codecs.Video], options.Transport.FeedbackMechanism, options.FormatRules);

        // The transport sends on whatever path ICE selected: until ICE selects one it holds a path that refuses to send, and keys
        // arrive with DTLS (RtpKeying.Srtp), so what is sent before then is dropped and counted, as before.
        transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = UnselectedPath.Instance,
            ReadPath = false,
            Keying = null,
            CanonicalName = cname,
            MaxPacketSize = options.Transport.MaxPacketSize,
            Rtcp = options.Transport.Rtcp,
            Pacer = options.Transport.Pacer,
            Congestion = options.Transport.Congestion,
            KeepEstimateOnSameAddresses = options.HoldMediaWhilePathSilent,
            UnknownSsrc = options.Transport.UnknownSsrc,
            AudioReceiveCapacity = options.Transport.AudioReceiveCapacity,
            VideoReceiveCapacity = options.Transport.VideoReceiveCapacity,
            TimeProvider = options.TimeProvider,
            LoggerFactory = options.LoggerFactory,
            MeterFactory = options.MeterFactory,
            Alert = OnTransportAlert
        });
        dtlsView = new DtlsView(this, sctp is null ? DtlsViewCapacity : DtlsViewDataCapacity);
        ArmGatheringBackstop(gatheringGeneration);

        // The factory gathered its host candidates as it was created. They are taken here, not by the pump: the first offer can be
        // written before the pump gets a thread, and would go out without them.
        while (ice.TryReadGatheredCandidate(out IceCandidateEvent gatheredAlready))
        {
            OnCandidateEvent(gatheredAlready);
        }

        candidatePump = PumpCandidatesAsync();
    }

    /// <summary>Gets the connection state.</summary>
    public WebRtcPeerConnectionState State => state;

    /// <summary>
    /// Gets the state of the DTLS transport (W3C WebRTC section 5.5). It is <see cref="WebRtcDtlsTransportState.Closed"/> once the peer
    /// sent <c>close_notify</c> or a fatal alert (<see cref="WebRtcPeerConnectionEventKind.RemoteClosed"/>) or this connection closed;
    /// <see cref="State"/> does not follow it.
    /// </summary>
    public WebRtcDtlsTransportState DtlsTransportState => (WebRtcDtlsTransportState)Volatile.Read(ref dtlsTransportState);

    /// <summary>
    /// Gets the CNAME of every source this connection sends (RFC 3550 section 6.5.1): <see cref="WebRtcPeerConnectionOptions.CanonicalName"/>,
    /// or a random one per connection (RFC 7022). Descriptions carry it in <c>a=ssrc:&lt;ssrc&gt; cname:</c>, and the
    /// <see cref="Transport"/>'s RTCP SDES carries it too (<see cref="RtpTransport.CanonicalName"/>).
    /// </summary>
    public string CanonicalName => cname;

    /// <summary>Gets why the connection failed, or <see cref="WebRtcPeerConnectionFailure.None"/>.</summary>
    public WebRtcPeerConnectionFailure Failure => failure;

    /// <summary>Gets the completed DTLS handshake (role and SRTP profile), or null before DTLS completes.</summary>
    public SecureHandshakeResult? Handshake => Volatile.Read(ref handshake)?.Result;

    /// <summary>Gets the local ICE credentials in force (the last ones written in a description).</summary>
    public IceCredentials LocalIceCredentials => pendingLocalCredentials ?? committedLocalCredentials ?? ice.LocalCredentials;

    /// <summary>Gets the local candidates gathered so far.</summary>
    public IReadOnlyList<IceCandidate> LocalCandidates
    {
        get
        {
            lock (candidateGate)
            {
                return [.. localCandidates];
            }
        }
    }

    /// <summary>Gets the selected pair's local endpoint, or null before ICE connects.</summary>
    public IPEndPoint? LocalEndPoint => CurrentPath?.LocalEndPoint;

    /// <summary>Gets the selected pair's remote endpoint, or null before ICE connects.</summary>
    public IPEndPoint? RemoteEndPoint => CurrentPath?.RemoteEndPoint;

    /// <summary>
    /// Gets how the selected pair's media travels: directly over UDP, over an ICE-TCP connection, or through a TURN relay
    /// reached over UDP, TCP or TLS; null before ICE connects. It changes when an ICE restart selects another pair.
    /// </summary>
    public IceCandidatePairTransport? SelectedPairTransport => CurrentPath is null ? null : ice.SelectedPairTransport;

    /// <summary>
    /// Gets the outbound packets dropped because an ICE-TCP connection did not drain (RTP and RTCP packets are dropped rather than queued
    /// behind a stalled connection; see <see cref="WebRtcPeerConnectionOptions.IceTcp"/>).
    /// </summary>
    public long IceTcpDroppedPackets => ice.IceTcpDroppedPackets;

    /// <summary>Gets a value indicating whether remote <c>tcp passive</c> candidates are used: ICE-TCP is on and relay-only is not.</summary>
    private bool UsesIceTcp => options.IceTcp == IceTcpPolicy.Enabled && options.IcePolicy != IceGatheringPolicy.RelayOnly;

    /// <summary>
    /// Gets the connection's RTP transport: the senders and receivers of the transceivers, SRTP, RTCP, retransmission, and
    /// demultiplexing. Its <see cref="RtpTransport.Statistics"/> count the packets of unknown SSRCs dropped and held
    /// (<see cref="RtpTransportStatistics.DroppedUnknownSsrcPackets"/>, <see cref="RtpTransportStatistics.HeldUnknownSsrcPackets"/>)
    /// and the SRTP and SRTCP packets that failed authentication or replay checks (<see cref="RtpTransportStatistics.RejectedSrtpPackets"/>).
    /// </summary>
    public RtpTransport Transport => transport;

    /// <summary>
    /// Gets the estimate of the bit rate this connection can send at, in bit/s (W3C <c>RTCIceCandidatePairStats.availableOutgoingBitrate</c>): the
    /// transport's target rate (<see cref="RtpTransport.Bandwidth"/>), over RTP header, payload and SRTP tag, once congestion feedback has arrived.
    /// It is null before, and on a connection that negotiated no feedback: until then the target is only the start rate, which measures nothing
    /// (design section 3.11).
    /// </summary>
    public long? AvailableOutgoingBitrate
    {
        get
        {
            RtpBandwidthEstimate estimate = transport.Bandwidth;
            return estimate.State == BandwidthState.NoFeedback ? null : estimate.TargetBitrate;
        }
    }

    /// <summary>
    /// Gets the SCTP association that carries data channels, or null without
    /// <see cref="WebRtcPeerConnectionOptions.EnableDataChannelSection"/>. It starts once DTLS is up and the data channel
    /// section is negotiated on both sides; its <see cref="SctpAssociation.State"/> says where it stands.
    /// </summary>
    public SctpAssociation? Sctp => sctp;

    /// <summary>
    /// Opens a negotiated data channel (W3C <c>negotiated: true</c>): the peer opens the same id with the same options. The
    /// channel receives at once; the task completes with it open once the association is established, so it may be called
    /// before the connection is.
    /// </summary>
    /// <exception cref="InvalidOperationException">Data channels are off, or the id is in use.</exception>
    /// <exception cref="SctpAssociationException">The association ended or could not be set up.</exception>
    public ValueTask<DataChannel> OpenDataChannelAsync(DataChannelOptions channel, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        return sctp is null
            ? throw new InvalidOperationException("Data channels are off; set WebRtcPeerConnectionOptions.EnableDataChannelSection.")
            : sctp.OpenNegotiatedAsync(channel, cancellationToken);
    }

    internal IDatagramPath? CurrentPath => Volatile.Read(ref path);

    /// <summary>
    /// Gets or sets a wrapper applied to each selected path as it is installed (tests: holding a send on a path while an
    /// ICE restart replaces it). Starts as <see cref="WebRtcPeerConnectionOptions.SelectedPathWrapperForTesting"/>; set it before the connection selects its first path.
    /// </summary>
    internal Func<IDatagramPath, IDatagramPath>? SelectedPathWrapperForTesting { get; set; }

    internal TimeProvider Time => options.TimeProvider;

    internal PathState PathState => pathState;

    /// <summary>
    /// Creates a connection and starts gathering candidates: host candidates at once, server-reflexive and relay
    /// candidates as the STUN and TURN servers answer.
    /// </summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    /// <exception cref="IOException">Every port in <see cref="WebRtcPeerConnectionOptions.Ports"/> is in use.</exception>
    public static WebRtcPeerConnection Create(WebRtcPeerConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        SctpAssociation? sctp = options.EnableDataChannelSection ? new SctpAssociation(options.SctpOptionsFor(null)) : null;
        var ice = new FullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.Full,
            BindEndPoint = new IPEndPoint(options.BindAddress, 0),
            Ports = options.Ports,
            AdvertisedAddress = options.AdvertisedAddress,
            Role = IceRole.Controlled,
            GatheringPolicy = options.IcePolicy,
            TcpPolicy = options.IceTcp,
            ReconnectTimeout = options.ReconnectTimeout,
            IceServers = options.IceServers,
            GatheringTimeout = options.GatheringTimeout,
            LoggerFactory = options.LoggerFactory,
            MeterFactory = options.MeterFactory
        });

        X509Certificate2 certificate = options.Certificate ?? CreateCertificate();
        return new WebRtcPeerConnection(options, ice, certificate, ownsCertificate: options.Certificate is null, sctp);
    }

    /// <summary>Reads the next event in order, or null once the connection closed and every event was read.</summary>
    public async ValueTask<WebRtcPeerConnectionEvent?> ReadEventAsync(CancellationToken cancellationToken = default)
    {
        ChannelReader<WebRtcPeerConnectionEvent> reader = events.Reader;
        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.TryRead(out WebRtcPeerConnectionEvent next))
            {
                return next;
            }
        }

        return null;
    }

    /// <summary>
    /// Waits until candidate gathering completes (every server answered or the gathering timeout passed); after
    /// <see cref="SetIceServers"/>, until the restart's gathering from the new servers completes. Connecting never waits
    /// for it: checks start with the candidates found so far, and later ones are trickled and paired as they come.
    /// </summary>
    public Task WaitForGatheringCompleteAsync(CancellationToken cancellationToken = default) =>
        Volatile.Read(ref gatheringComplete).Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Replaces the STUN and TURN servers, such as with the fresh short-lived TURN credentials a signaling server sends on
    /// reconnect. Candidates gathered so far stay in use; the next ICE restart (<c>CreateOfferAsync(iceRestart: true)</c>,
    /// or a remote offer that restarts ICE) gathers server-reflexive and relay candidates from the new servers and trickles
    /// them with the restart's username fragment, then one <see cref="WebRtcPeerConnectionEventKind.LocalCandidatesComplete"/>.
    /// Relays from the previous servers carry media until the restart selects a pair, then are released (each raises
    /// <see cref="WebRtcPeerConnectionEventKind.LocalCandidateRemoved"/>). Credentials are never logged.
    /// </summary>
    /// <exception cref="ArgumentException">A server is null or its URL does not parse; the message says which.</exception>
    /// <exception cref="ObjectDisposedException">The connection closed.</exception>
    public void SetIceServers(ReadOnlyMemory<IceServerOptions> iceServers)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ice.SetIceServers(iceServers);
        WebRtcPeerConnectionLog.IceServersReplaced(logger, iceServers.Length);
    }

    /// <summary>Waits until ICE connected and DTLS-SRTP keyed every stream.</summary>
    /// <exception cref="WebRtcPeerConnectionException">The connection failed; <see cref="WebRtcPeerConnectionException.Failure"/> says how.</exception>
    public Task WaitForConnectedAsync(CancellationToken cancellationToken = default) =>
        connected.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Adds a remote candidate trickled by the peer (its <c>candidate:</c> line, as in W3C <c>RTCIceCandidateInit</c>). Any
    /// media identifier of the bundle is accepted: every m-line shares the one ICE transport. A candidate that arrives
    /// before the description it belongs to, or during this side's ICE restart, is held until it can be used; one of a
    /// retired generation (by <see cref="WebRtcIceCandidate.UsernameFragment"/>) is dropped. An ICE-TCP <c>tcp passive</c>
    /// candidate is used with <see cref="WebRtcPeerConnectionOptions.IceTcp"/> on; one without it, a <c>tcp active</c> or
    /// <c>tcp so</c> candidate (this side never listens), a candidate of another transport, or one that does not parse is
    /// ignored (RFC 8839 section 5.1) and logged at Debug. An empty candidate, or <c>end-of-candidates</c>, ends the remote
    /// candidates (RFC 8838).
    /// </summary>
    public async ValueTask AddRemoteCandidateAsync(WebRtcIceCandidate candidate, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        string text = (candidate.Candidate ?? string.Empty).Trim();
        if (text.StartsWith("a=", StringComparison.Ordinal))
        {
            text = text[2..];
        }

        if (text.Length == 0 || text.Equals("end-of-candidates", StringComparison.Ordinal))
        {
            await EndRemoteCandidatesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!IceCandidateParser.TryParse(text, candidate.SdpMid, out IceCandidate parsed, out IceCandidateRejectReason reason) ||
            reason != IceCandidateRejectReason.None)
        {
            // RFC 8839 section 5.1: a candidate of an unsupported transport (such as ICE-TCP's tcp) or one that does not
            // parse is ignored, not an error.
            WebRtcPeerConnectionLog.RemoteCandidateIgnored(logger, reason == IceCandidateRejectReason.UnsupportedTransport
                ? "its transport is neither UDP nor TCP"
                : "it does not parse");
            return;
        }

        if (parsed.IsTcp && IgnoredTcpReason(parsed) is { } tcpReason)
        {
            WebRtcPeerConnectionLog.RemoteCandidateIgnored(logger, tcpReason);
            return;
        }

        if (candidate.UsernameFragment is { } ufrag && !HasUfrag(parsed))
        {
            parsed = parsed with { ExtensionAttributes = (IceCandidateAttribute[])[.. parsed.ExtensionAttributes.Span, new IceCandidateAttribute { Name = "ufrag", Value = ufrag }] };
        }

        WebRtcRemoteCandidateDisposition disposition;
        lock (stateGate)
        {
            if (sessionState.AddRemoteCandidate(parsed, out disposition) == WebRtcSessionStatus.Closed)
            {
                return;
            }
        }

        switch (disposition)
        {
            case WebRtcRemoteCandidateDisposition.Accepted:
                await ice.AddRemoteCandidateAsync(parsed, cancellationToken).ConfigureAwait(false);
                break;
            case WebRtcRemoteCandidateDisposition.Stale:
                WebRtcPeerConnectionLog.RemoteCandidateIgnored(logger, "it belongs to a retired ICE generation");
                break;
        }
    }

    /// <summary>Ends the remote candidates of the current ICE generation (RFC 8838): connecting fails as soon as every pair has failed.</summary>
    public async ValueTask EndRemoteCandidatesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        WebRtcRemoteCandidateDisposition disposition;
        lock (stateGate)
        {
            if (sessionState.AddRemoteEndOfCandidates(out disposition) == WebRtcSessionStatus.Closed)
            {
                return;
            }
        }

        if (disposition == WebRtcRemoteCandidateDisposition.Accepted)
        {
            await ice.EndRemoteCandidatesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Routes a remote SSRC to a transceiver's receiver as signaling says, for an SFU whose downstream RTP carries no MID and whose
    /// answer may name the SSRC late (LiveKit resolves <c>mid_to_track_id</c> to a mid and the track's SSRC). Packets of the
    /// SSRC held so far are replayed in order.
    /// </summary>
    /// <returns>False when no transceiver has the mid.</returns>
    public bool MapRemoteSsrc(uint ssrc, string mid)
    {
        ArgumentNullException.ThrowIfNull(mid);
        WebRtcTransceiver? transceiver = FindTransceiver(mid);
        if (transceiver is null || transceiver.IsStopping || transceiver.IsStopped || transceiver.ReceiverOrNull is not { } receiver)
        {
            return false;
        }

        WebRtcPeerConnectionLog.RemoteSsrcMapped(logger, ssrc, mid);
        return transport.MapRemoteSsrc(ssrc, receiver);
    }

    /// <summary>
    /// Closes the connection: streams end, ICE stops (TURN allocations are released), and the socket closes. The last
    /// event is <see cref="WebRtcPeerConnectionEventKind.Closed"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        lock (stateGate)
        {
            sessionState.Close();
        }

        connectStop?.Cancel();
        await IgnoreFailureAsync(connectTask).ConfigureAwait(false);
        await IgnoreFailureAsync(restartTask).ConfigureAwait(false);
        // The drain loop stops before the association is disposed: our own close_notify raises nothing.
        await StopDrainAsync().ConfigureAwait(false);
        Volatile.Write(ref dtlsTransportState, (int)WebRtcDtlsTransportState.Closed);
        if (sctp is not null)
        {
            // ABORT goes out while the path is up; then the DTLS application data closes (close_notify).
            await sctp.DisposeAsync().ConfigureAwait(false);
        }

        if (Interlocked.Exchange(ref applicationData, null) is { } unused)
        {
            await unused.DisposeAsync().ConfigureAwait(false);
        }

        pathStop?.Cancel();
        await IgnoreFailureAsync(receiveLoop).ConfigureAwait(false);
        dtlsView.Complete();

        // The closing RTCP BYE goes out on the path that is still current; then every receiver completes.
        RtpTransportStatistics transportStatistics = transport.Statistics;
        await transport.DisposeAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref path, null) is { } last)
        {
            await last.DisposeAsync().ConfigureAwait(false);
        }

        await ice.DisposeAsync().ConfigureAwait(false);
        await IgnoreFailureAsync(candidatePump).ConfigureAwait(false);
        connected.TrySetException(new WebRtcPeerConnectionException(WebRtcPeerConnectionFailure.None, "The peer connection closed."));
        _ = connected.Task.Exception;
        Volatile.Read(ref gatheringComplete).TrySetResult();
        lock (candidateGate)
        {
            gatheringBackstop?.Dispose();
            gatheringBackstop = null;
        }

        state = WebRtcPeerConnectionState.Closed;
        WebRtcPeerConnectionLog.Closed(logger, Transceivers.Count, transportStatistics.DroppedUnknownSsrcPackets, transport.Statistics.RetransmittedPackets);
        Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.Closed });
        events.Writer.TryComplete();
        if (ownsCertificate)
        {
            certificate.Dispose();
        }

        negotiation.Dispose();
        lifetime.Dispose();
    }

    /// <summary>Whether a description passed its checks; a refusal is logged with its reason.</summary>
    private bool Accepts(string? refusal)
    {
        if (refusal is null)
        {
            return true;
        }

        WebRtcPeerConnectionLog.DescriptionRejected(logger, refusal);
        return false;
    }

    private static X509Certificate2 CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=HPD WebRTC", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    /// <summary>Why a remote TCP candidate is not used, or null when it is (RFC 6544 section 6.2, active side only).</summary>
    private string? IgnoredTcpReason(in IceCandidate candidate) =>
        candidate.TcpType != IceTcpType.Passive ? "it is a tcp active or tcp so candidate; this side only opens TCP connections"
        : options.IcePolicy == IceGatheringPolicy.RelayOnly ? "it is a TCP candidate, and the relay-only policy pairs nothing direct"
        : options.IceTcp != IceTcpPolicy.Enabled ? "it is a TCP candidate, and ICE-TCP is disabled"
        : null;

    private static bool HasUfrag(in IceCandidate candidate)
    {
        foreach (IceCandidateAttribute attribute in candidate.ExtensionAttributes.Span)
        {
            if (attribute.Name.Equals("ufrag", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task IgnoreFailureAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private void Raise(in WebRtcPeerConnectionEvent next) => events.Writer.TryWrite(next);

    // ---- candidates ----

    /// <summary>
    /// Reads the ICE factory's candidate events for the connection's life: candidates as gathering finds them (before and
    /// after ICE connected), the end of each gathering, and removals.
    /// </summary>
    private async Task PumpCandidatesAsync()
    {
        await Task.Yield();
        try
        {
            while (await ice.ReadCandidateEventAsync(closing).ConfigureAwait(false) is { } candidateEvent)
            {
                OnCandidateEvent(candidateEvent);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            CompleteGathering(Volatile.Read(ref gatheringGeneration));
        }
    }

    /// <summary>One event of the ICE factory: from the constructor for those reported before it, then from the pump.</summary>
    private void OnCandidateEvent(in IceCandidateEvent candidateEvent)
    {
        switch (candidateEvent.Kind)
        {
            case IceCandidateEventKind.LocalCandidateDiscovered:
                AddLocalCandidate(candidateEvent.Candidate, candidateEvent.SignalingCandidate.Candidate);
                break;
            case IceCandidateEventKind.LocalCandidateGatheringComplete:
                CompleteGathering(Volatile.Read(ref gatheringGeneration));
                break;
            case IceCandidateEventKind.LocalCandidateRemoved:
                RemoveLocalCandidate(candidateEvent.Candidate);
                Raise(new WebRtcPeerConnectionEvent
                {
                    Kind = WebRtcPeerConnectionEventKind.LocalCandidateRemoved,
                    Candidate = SignalingCandidate(candidateEvent.SignalingCandidate.Candidate ?? FormatCandidate(candidateEvent.Candidate)),
                    Message = candidateEvent.Message
                });
                break;
        }
    }

    /// <summary>Completes a gathering that ran past its time plus a grace: what was found is all there is.</summary>
    private void ArmGatheringBackstop(int generation)
    {
        var backstop = new CancellationTokenSource(options.GatheringTimeout + GatheringGrace);
        _ = backstop.Token.Register(() => CompleteGathering(generation));
        CancellationTokenSource? previous;
        lock (candidateGate)
        {
            previous = gatheringBackstop;
            gatheringBackstop = backstop;
        }

        previous?.Dispose();
    }

    /// <summary>
    /// Starts gathering again for an ICE restart when <see cref="SetIceServers"/> replaced the servers: the restart's
    /// description lists what is known now, and the new servers' candidates are trickled, then the end of candidates.
    /// </summary>
    private void BeginRestartGathering()
    {
        int generation;
        lock (candidateGate)
        {
            // Reset under the gate before the factory starts, so none of the new gathering's events is read as the old one's.
            if (!ice.TryBeginRestartGathering())
            {
                return;
            }

            generation = ++gatheringGeneration;
            gathered = false;
            endOfCandidatesRaised = false;
            Volatile.Write(ref gatheringComplete, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        ArmGatheringBackstop(generation);
    }

    private void AddLocalCandidate(in IceCandidate candidate, string text)
    {
        bool trickle;
        lock (candidateGate)
        {
            localCandidates.Add(candidate);
            trickle = writtenCandidates >= 0;
        }

        // Candidates found after a description was written are trickled, also after ICE connected (a relay that took
        // longer than the checks); earlier ones are in the description.
        if (trickle)
        {
            Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.LocalCandidate, Candidate = SignalingCandidate(text) });
        }
    }

    private void RemoveLocalCandidate(in IceCandidate removed)
    {
        IPEndPoint? endPoint = removed.EndPoint;
        IceCandidateType type = removed.CandidateType;
        lock (candidateGate)
        {
            _ = localCandidates.RemoveAll(candidate => candidate.CandidateType == type && Equals(candidate.EndPoint, endPoint));
        }
    }

    private void CompleteGathering(int generation)
    {
        bool raise;
        TaskCompletionSource completed;
        lock (candidateGate)
        {
            if (gathered || generation != gatheringGeneration)
            {
                return;
            }

            gathered = true;
            raise = writtenCandidates >= 0 && !endOfCandidatesRaised;
            endOfCandidatesRaised |= raise;
            completed = gatheringComplete;
        }

        completed.TrySetResult();
        if (raise)
        {
            Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.LocalCandidatesComplete, Candidate = SignalingCandidate(string.Empty) });
        }
    }

    private static string FormatCandidate(in IceCandidate candidate)
    {
        var writer = new System.Buffers.ArrayBufferWriter<char>();
        _ = IceCandidateParser.TryWrite(candidate, writer);
        return new string(writer.WrittenSpan);
    }

    /// <summary>Takes the candidates for a description being written; later ones are trickled, and the end of candidates is raised once.</summary>
    private IceCandidate[] TakeCandidatesForDescription(out bool complete)
    {
        bool raise;
        IceCandidate[] snapshot;
        lock (candidateGate)
        {
            snapshot = [.. localCandidates];
            complete = gathered;
            bool first = writtenCandidates < 0;
            writtenCandidates = snapshot.Length;
            raise = first && gathered && !endOfCandidatesRaised;
            endOfCandidatesRaised |= raise;
        }

        if (raise)
        {
            Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.LocalCandidatesComplete, Candidate = SignalingCandidate(string.Empty) });
        }

        return snapshot;
    }

    /// <summary>A local candidate as signaling carries it: the bundle's first mid and the current username fragment.</summary>
    private WebRtcIceCandidate SignalingCandidate(string text) => new()
    {
        Candidate = text,
        SdpMid = BundleTag,
        SdpMLineIndex = 0,
        UsernameFragment = LocalIceCredentials.UsernameFragment
    };

    // ---- transport ----

    /// <summary>Starts ICE, then DTLS, after the first exchange.</summary>
    private void StartTransport()
    {
        connectStop = CancellationTokenSource.CreateLinkedTokenSource(closing);
        CancellationToken token = connectStop.Token;
        SetState(WebRtcPeerConnectionState.Connecting);
        connectTask = RunTransportAsync(ct => ice.ConnectAsync(ct), token, iceSettled: null);
    }

    private async Task RunTransportAsync(Func<CancellationToken, ValueTask<IDatagramPath>> connect, CancellationToken cancellationToken, TaskCompletionSource? iceSettled)
    {
        IDatagramPath selected;
        try
        {
            // Checks start at once with the candidates known now; gathering goes on, and each later candidate is paired as
            // it arrives (RFC 8838), so a slow or unreachable server never delays connecting over what already works.
            selected = await connect(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            iceSettled?.TrySetResult();
            return;
        }
        catch (Exception ex)
        {
            iceSettled?.TrySetResult();
            WebRtcPeerConnectionLog.IceFailed(logger, ex);
            Fail(WebRtcPeerConnectionFailure.IceFailed, "ICE found no working candidate pair: " + ex.Message, ex);
            return;
        }

        iceSettled?.TrySetResult();
        await InstallPathAsync(selected).ConfigureAwait(false);
        if (logger.IsEnabled(LogLevel.Debug))
        {
            WebRtcPeerConnectionLog.IceConnected(logger, selected.LocalEndPoint, selected.RemoteEndPoint, iceRole ?? IceRole.Controlled);
        }

        Raise(new WebRtcPeerConnectionEvent
        {
            Kind = WebRtcPeerConnectionEventKind.IceConnected,
            LocalEndPoint = selected.LocalEndPoint,
            RemoteEndPoint = selected.RemoteEndPoint
        });
        await KeyAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs DTLS in the negotiated role, checks the peer's fingerprint, and keys SRTP for every stream.</summary>
    private async Task KeyAsync(CancellationToken cancellationToken)
    {
        DtlsRole role = dtlsRole ?? DtlsRole.Client;
        SecureHandshakeResult result;
        Volatile.Write(ref dtlsTransportState, (int)WebRtcDtlsTransportState.Connecting);
        try
        {
            ISecureHandshake provider = options.Dtls(role);
            result = await provider.HandshakeAsync(
                dtlsView,
                localCertificate,
                new SecureHandshakeOptions { PreferredLocalRole = role, SrtpProfiles = options.SrtpProfiles.ToArray(), ApplicationData = true },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            FailDtls(role, "The DTLS-SRTP handshake failed: " + ex.Message, ex);
            return;
        }

        if (peerIdentity is not { } expected ||
            !new CertificateFingerprintPeerIdentityVerifier().Verify(result.PeerProof, expected).IsVerified)
        {
            if (result.ApplicationData is { } rejected)
            {
                await rejected.DisposeAsync().ConfigureAwait(false);
            }

            FailDtls(role, "The peer's certificate does not match the fingerprint in its description.", null);
            return;
        }

        // The association is always kept (W3C section 5.5: the DTLS transport closes on the peer's close_notify), so its records are
        // read after the handshake: by SCTP when the data channel section is negotiated, otherwise by the drain loop. A provider that
        // returns no application data keeps today's behaviour: nothing reads, and a peer close is not seen.
        if (result.ApplicationData is null)
        {
            if (sctp is not null)
            {
                WebRtcPeerConnectionLog.DataChannelsUnavailable(logger, "the DTLS provider does not keep the association open for application data");
            }
        }
        else if (Volatile.Read(ref disposed) != 0)
        {
            await result.ApplicationData.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            Volatile.Write(ref applicationData, result.ApplicationData);
        }

        IPacketProtectorFactory factory;
        try
        {
            factory = options.Srtp.Create(new WebRtcSrtpKeySchedule().Derive(result), SrtpReplayWindowSize);
        }
        catch (Exception ex)
        {
            FailDtls(role, "The SRTP keys could not be derived: " + ex.Message, ex);
            return;
        }

        Volatile.Write(ref handshake, new HandshakeBox(result));
        try
        {
            // Media that beat the handshake is held by the transport and replayed in order once it is keyed; a later handshake
            // (an ICE restart before the first pair) rekeys with the grace period of RFC 4568 section 7.1.4.
            await transport.UpdateKeyingAsync(RtpKeying.Srtp(factory), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            return;
        }

        WebRtcPeerConnectionLog.DtlsConnected(logger, result.LocalRole, result.NegotiatedSrtpProfile);
        SetState(WebRtcPeerConnectionState.Connected);
        // A close that beat the Connected event stays Closed.
        _ = Interlocked.CompareExchange(ref dtlsTransportState, (int)WebRtcDtlsTransportState.Connected, (int)WebRtcDtlsTransportState.Connecting);
        connected.TrySetResult();
        Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.Connected, DtlsRole = result.LocalRole });
        TryStartSctp();
        StartDrain();
    }

    /// <summary>
    /// Starts the SCTP association once both hold: DTLS kept its application data, and the data channel section is
    /// negotiated on both sides. Either may come last (a renegotiation can add the section after DTLS is up).
    /// </summary>
    private void TryStartSctp()
    {
        WebRtcDataChannelSection? section = DataChannel;
        if (sctp is null || section is not { Accepted: true } || Volatile.Read(ref applicationData) is not { } transport ||
            Interlocked.Exchange(ref sctpStarted, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref applicationData, null);
        Task? draining = TakeDrain();

        // RFC 8841: no a=max-message-size means 64 KiB; 0 means no limit.
        sctp.SetRemoteMaxMessageSize(section.RemoteMaxMessageSize ?? 65536);
        ushort remotePort = section.RemoteSctpPort is >= 1 and <= 65535 ? (ushort)section.RemoteSctpPort.Value : (ushort)5000;
        if (draining is null)
        {
            StartSctp(transport, remotePort, section.RemoteMaxMessageSize ?? 65536);
        }
        else
        {
            // The drain loop was reading until this section arrived; the association has one reader at a time.
            _ = StartSctpAfterDrainAsync(draining, transport, remotePort, section.RemoteMaxMessageSize ?? 65536);
        }
    }

    private async Task StartSctpAfterDrainAsync(Task draining, ISecureApplicationDataTransport transport, ushort remotePort, long remoteMaxMessageSize)
    {
        await IgnoreFailureAsync(draining).ConfigureAwait(false);
        StartSctp(transport, remotePort, remoteMaxMessageSize);
    }

    private void StartSctp(ISecureApplicationDataTransport transport, ushort remotePort, long remoteMaxMessageSize)
    {
        // SCTP reads through an observer, so the peer's close_notify or alert reaches the same handler as in the drain loop.
        var observed = new ObservedApplicationData(transport, this);
        try
        {
            sctp!.Start(observed, remotePort);
            WebRtcPeerConnectionLog.SctpStarted(logger, options.SctpPort, remotePort, remoteMaxMessageSize);
        }
        catch (ObjectDisposedException)
        {
            _ = transport.DisposeAsync();
        }
    }

    /// <summary>
    /// Starts the loop that reads the DTLS association while SCTP does not (no data channel section, or not negotiated yet). It discards
    /// application records, none of which are expected, and ends on the association's close. One receive buffer is rented for its life.
    /// </summary>
    private void StartDrain()
    {
        lock (drainGate)
        {
            if (drainStop is not null || Volatile.Read(ref applicationData) is not { } held || Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            drainStop = new CancellationTokenSource();
            drainTask = DrainAsync(held, drainStop.Token);
        }
    }

    /// <summary>Stops the drain loop for a hand-over to SCTP; returns the loop's task, or null when none ran.</summary>
    private Task? TakeDrain()
    {
        lock (drainGate)
        {
            if (drainStop is not { } stop)
            {
                return null;
            }

            stop.Cancel();
            drainStop = null;
            return drainTask;
        }
    }

    private async Task StopDrainAsync()
    {
        Task? draining;
        CancellationTokenSource? stop;
        lock (drainGate)
        {
            stop = drainStop;
            draining = drainTask;
            drainStop = null;
        }

        if (stop is not null)
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await IgnoreFailureAsync(draining).ConfigureAwait(false);
        }
    }

    private async Task DrainAsync(ISecureApplicationDataTransport source, CancellationToken cancellationToken)
    {
        await Task.Yield();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DrainBufferBytes);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SecureApplicationDataReceiveResult result = await source.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.IsClosed)
                {
                    OnApplicationDataEnded(result.CloseKind, result.CloseReason);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            WebRtcPeerConnectionLog.DtlsDrainFaulted(logger, ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The peer ended the DTLS association (W3C WebRTC section 5.5): the DTLS transport becomes closed and
    /// <see cref="WebRtcPeerConnectionEventKind.RemoteClosed"/> is raised once. Only <c>close_notify</c> and a fatal alert count; this side's own
    /// disposal and the loss of the datagram path below do not.
    /// </summary>
    private void OnApplicationDataEnded(SecureApplicationDataCloseKind kind, string? reason)
    {
        if (kind is not (SecureApplicationDataCloseKind.CloseNotify or SecureApplicationDataCloseKind.Alert) ||
            Volatile.Read(ref disposed) != 0 || closing.IsCancellationRequested ||
            Interlocked.Exchange(ref remoteClosed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref dtlsTransportState, (int)WebRtcDtlsTransportState.Closed);
        string text = reason ?? "no reason given";
        WebRtcPeerConnectionLog.DtlsRemoteClosed(logger, kind, text);
        Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.RemoteClosed, DtlsClose = kind, Message = text });
    }

    /// <summary>
    /// An alert of the connection's transport, on the transport's alert work item (never under one of its locks). The circuit breaker's stop is final for the
    /// transport (design section 4.5), so it is raised once as <see cref="WebRtcPeerConnectionEventKind.CircuitBreakerStopped"/>; the owner replaces the connection.
    /// The other alerts concern timeouts and keys the connection does not configure or renews itself.
    /// </summary>
    private void OnTransportAlert(RtpTransportAlert alert)
    {
        if (alert != RtpTransportAlert.CircuitBreaker || Volatile.Read(ref disposed) != 0 || closing.IsCancellationRequested ||
            Interlocked.Exchange(ref breakerStopped, 1) != 0)
        {
            return;
        }

        RtpCircuitBreakerTrip? trip = transport.CircuitBreakerTrip;
        WebRtcPeerConnectionLog.CircuitBreakerStopped(logger, trip?.Reason ?? default, trip?.TriggeringInterval.TotalMilliseconds ?? 0);
        Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.CircuitBreakerStopped, CircuitBreakerTrip = trip, Message = "The circuit breaker stopped the RTP transport." });
    }

    /// <summary>Delivers an alert as the transport's alert work item does (a test seam: the breaker itself needs fifteen seconds of RTCP silence).</summary>
    internal void RaiseTransportAlertForTesting(RtpTransportAlert alert) => OnTransportAlert(alert);

    /// <summary>Passes the association to SCTP and reports the peer's close to the peer connection when SCTP reads it.</summary>
    private sealed class ObservedApplicationData(ISecureApplicationDataTransport inner, WebRtcPeerConnection owner) : ISecureApplicationDataTransport
    {
        public int MaximumPayloadSize => inner.MaximumPayloadSize;

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => inner.SendAsync(payload, cancellationToken);

        public async ValueTask<SecureApplicationDataReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            SecureApplicationDataReceiveResult result = await inner.ReceiveAsync(destination, cancellationToken).ConfigureAwait(false);
            if (result.IsClosed)
            {
                owner.OnApplicationDataEnded(result.CloseKind, result.CloseReason);
            }

            return result;
        }

        public ValueTask DisposeAsync() => owner.OnSctpReleasedAsync(inner);
    }

    /// <summary>
    /// SCTP ended and disposes the association's transport (an ABORT from the peer, a shutdown, or a failure). The DTLS association is
    /// not SCTP's to close (W3C section 5.5: the DTLS transport has its own state): it goes back to the drain loop, so the peer's
    /// <c>close_notify</c> that follows its ABORT is still seen, and it closes with the connection.
    /// </summary>
    private async ValueTask OnSctpReleasedAsync(ISecureApplicationDataTransport released)
    {
        if (Volatile.Read(ref disposed) == 0 && Volatile.Read(ref remoteClosed) == 0)
        {
            Volatile.Write(ref applicationData, released);
            StartDrain();
            if (Volatile.Read(ref disposed) == 0)
            {
                return;
            }

            // The connection was disposed meanwhile: its disposal may already have passed the association.
            await StopDrainAsync().ConfigureAwait(false);
            if (Interlocked.Exchange(ref applicationData, null) is { } late)
            {
                await late.DisposeAsync().ConfigureAwait(false);
            }

            return;
        }

        await released.DisposeAsync().ConfigureAwait(false);
    }

    private void FailDtls(DtlsRole role, string message, Exception? exception)
    {
        _ = Interlocked.CompareExchange(ref dtlsTransportState, (int)WebRtcDtlsTransportState.Failed, (int)WebRtcDtlsTransportState.Connecting);
        WebRtcPeerConnectionLog.DtlsFailed(logger, role, message, exception);
        Fail(WebRtcPeerConnectionFailure.DtlsFailed, message, exception);
    }

    private void Fail(WebRtcPeerConnectionFailure reason, string message, Exception? exception)
    {
        if (closing.IsCancellationRequested || State is WebRtcPeerConnectionState.Failed or WebRtcPeerConnectionState.Closed)
        {
            return;
        }

        failure = reason;
        SetState(WebRtcPeerConnectionState.Failed);
        connected.TrySetException(new WebRtcPeerConnectionException(reason, message, exception));
        Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.Failed, Failure = reason, Message = message });
    }

    private void SetState(WebRtcPeerConnectionState next) => state = next;

    /// <summary>
    /// Makes a newly selected path current: its receive loop and consent watch start, the previous path's stop, and the
    /// transport moves to it (<see cref="RtpTransport.ReplacePathAsync"/>), which also disposes the previous one.
    /// </summary>
    private async ValueTask InstallPathAsync(IDatagramPath selected)
    {
        // The selected pair's consent checks measure the path's round trip: the transport ranks it below the sender-report round trip (design section 3.8).
        if (selected is IceControlledDatagramPath measured)
        {
            measured.SetRoundTripListener(transport.ReportIceRoundTrip);
        }

        selected = SelectedPathWrapperForTesting?.Invoke(selected) ?? selected;
        var stop = CancellationTokenSource.CreateLinkedTokenSource(closing);
        Volatile.Write(ref path, selected);
        pathStop = stop;
        pathState = PathState.Ready;
        receiveLoop = ReceiveLoopAsync(selected, stop.Token);
        _ = WatchPathAsync(selected, stop.Token);
        _ = await transport.ReplacePathAsync(_ => ValueTask.FromResult(selected)).ConfigureAwait(false);

        // The checks that selected the path were answered on it: it is not silent.
        await SetMediaHeldAsync(held: false, silent: null).ConfigureAwait(false);
    }

    /// <summary>
    /// Holds the media while <paramref name="silent"/>, the path in use, is silent, or releases it
    /// (<see cref="WebRtcPeerConnectionOptions.HoldMediaWhilePathSilent"/>). The owner of the media hears of it before RTP stops
    /// and after RTP may leave again.
    /// </summary>
    private async ValueTask SetMediaHeldAsync(bool held, IDatagramPath? silent)
    {
        if (!options.HoldMediaWhilePathSilent)
        {
            return;
        }

        await holdGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (held == mediaHeld || Volatile.Read(ref disposed) != 0 || (held && !ReferenceEquals(silent, CurrentPath)))
            {
                return;
            }

            if (!held)
            {
                transport.SetMediaHeld(false);
            }

            await NotifyMediaHeldAsync(held).ConfigureAwait(false);
            if (held)
            {
                if (!ReferenceEquals(silent, CurrentPath))
                {
                    // A restart selected another path meanwhile.
                    await NotifyMediaHeldAsync(false).ConfigureAwait(false);
                    return;
                }

                transport.SetMediaHeld(true);
            }

            mediaHeld = held;
            if (held)
            {
                WebRtcPeerConnectionLog.MediaHeld(logger);
            }
            else
            {
                WebRtcPeerConnectionLog.MediaReleased(logger);
            }
        }
        finally
        {
            holdGate.Release();
        }
    }

    private async ValueTask NotifyMediaHeldAsync(bool held)
    {
        if (options.MediaHeldChanged is not { } changed)
        {
            return;
        }

        try
        {
            await changed(held).AsTask().WaitAsync(MediaHeldTimeout, closing).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The media is held or released all the same.
            WebRtcPeerConnectionLog.MediaHeldHandlerFailed(logger, ex);
        }
    }

    /// <summary>The one receive loop: RFC 7983 demultiplexing of DTLS, SRTP and SRTCP on the selected path.</summary>
    private async Task ReceiveLoopAsync(IDatagramPath source, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[ReceiveBufferBytes];
        while (!cancellationToken.IsCancellationRequested)
        {
            DatagramReceiveResult result;
            try
            {
                result = await source.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException or InvalidOperationException)
            {
                return;
            }

            if (!result.HasDatagram)
            {
                return;
            }

            switch (result.Hint)
            {
                case DatagramProtocolHint.Dtls:
                    dtlsView.Deliver(buffer.AsSpan(0, result.BytesWritten));
                    break;
                case DatagramProtocolHint.SrtpOrSrtcp:
                    // The transport unprotects with the SSRC's context and routes it; media that beat the handshake is held there.
                    transport.ProcessDatagram(buffer, result.BytesWritten, result.RemoteEndPoint);
                    break;
            }
        }
    }

    /// <summary>Maps ICE consent on the selected path to Disconnected, Connected and Failed.</summary>
    private async Task WatchPathAsync(IDatagramPath watched, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                PathStateChange? change = await watched.ReadStateChangeAsync(cancellationToken).ConfigureAwait(false);
                if (change is not { } next || !ReferenceEquals(watched, CurrentPath))
                {
                    return;
                }

                switch (next.State)
                {
                    case PathState.Degraded:
                        pathState = PathState.Degraded;
                        await SetMediaHeldAsync(held: true, watched).ConfigureAwait(false);
                        if (!ReferenceEquals(watched, CurrentPath))
                        {
                            return;
                        }

                        if (State == WebRtcPeerConnectionState.Connected)
                        {
                            WebRtcPeerConnectionLog.ConsentDegraded(logger);
                            SetState(WebRtcPeerConnectionState.Disconnected);
                            Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.Disconnected, Message = next.Reason });
                        }

                        break;
                    case PathState.Ready:
                        pathState = PathState.Ready;
                        await SetMediaHeldAsync(held: false, silent: null).ConfigureAwait(false);
                        if (State == WebRtcPeerConnectionState.Disconnected)
                        {
                            WebRtcPeerConnectionLog.ConsentRecovered(logger);
                            SetState(WebRtcPeerConnectionState.Connected);
                            Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.Reconnected });
                        }

                        break;
                    case PathState.Failed:
                        pathState = PathState.Failed;
                        WebRtcPeerConnectionLog.ConsentExpired(logger);
                        Fail(WebRtcPeerConnectionFailure.ConsentExpired, "ICE consent expired.", null);
                        return;
                    case PathState.Closed:
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Restarts ICE with new credentials on both sides. Media stays on the old pair, whose datagrams the new agent hands
    /// over, until a new pair is selected; a restart before the first pair was selected starts connecting afresh.
    /// The caller holds <see cref="restartGate"/>; this releases it when the restart settles.
    /// </summary>
    private void BeginIceRestart(IceCredentials remote, IceCredentials local, bool locallyInitiated)
    {
        WebRtcPeerConnectionLog.IceRestartStarted(logger, locallyInitiated ? "local" : "remote");
        Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.IceRestartStarted });
        var request = new IceRestartRequest { RemoteCredentials = remote, RestartId = remote.UsernameFragment, LocalCredentials = local };
        var stop = CancellationTokenSource.CreateLinkedTokenSource(closing);
        Volatile.Write(ref restartStop, stop);
        if (CurrentPath is null)
        {
            restartTask = RestartBeforeConnectedAsync(request, stop);
            return;
        }

        ValueTask<IDatagramPath> next;
        try
        {
            next = ice.RestartAsync(request, stop.Token);
        }
        catch (Exception ex)
        {
            EndRestartStop(stop);
            restartGate.Release();
            WebRtcPeerConnectionLog.IceRestartFailed(logger, ex);
            Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.IceRestartFailed, Message = ex.Message });
            return;
        }

        restartTask = CompleteRestartAsync(next, stop);
    }

    private async Task CompleteRestartAsync(ValueTask<IDatagramPath> pending, CancellationTokenSource stop)
    {
        try
        {
            IDatagramPath next = await pending.ConfigureAwait(false);
            CancellationTokenSource? oldStop = pathStop;
            oldStop?.Cancel();
            await IgnoreFailureAsync(receiveLoop).ConfigureAwait(false);
            await InstallPathAsync(next).ConfigureAwait(false);

            // The association carries on over the new path; its congestion state starts over (RFC 8261 section 6.1).
            sctp?.OnPathChanged();

            // A restart that repairs a connection whose consent was failing makes it connected again, as recovered consent does.
            if (State == WebRtcPeerConnectionState.Disconnected)
            {
                WebRtcPeerConnectionLog.ConsentRecovered(logger);
                SetState(WebRtcPeerConnectionState.Connected);
                Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.Reconnected });
            }
            oldStop?.Dispose();

            // The transport disposed the old path when it moved: it shares the socket and does not own it, and disposing it stops its consent checks.
            WebRtcPeerConnectionLog.IceRestartCompleted(logger, next.RemoteEndPoint);
            Raise(new WebRtcPeerConnectionEvent
            {
                Kind = WebRtcPeerConnectionEventKind.IceRestartCompleted,
                LocalEndPoint = next.LocalEndPoint,
                RemoteEndPoint = next.RemoteEndPoint
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (!closing.IsCancellationRequested)
            {
                WebRtcPeerConnectionLog.IceRestartReplaced(logger);
            }
        }
        catch (Exception ex)
        {
            if (!closing.IsCancellationRequested)
            {
                WebRtcPeerConnectionLog.IceRestartFailed(logger, ex);
                Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.IceRestartFailed, Message = ex.Message });
            }
        }
        finally
        {
            EndRestartStop(stop);
            ReleaseRestartGate();
        }
    }

    private async Task RestartBeforeConnectedAsync(IceRestartRequest request, CancellationTokenSource stop)
    {
        try
        {
            connectStop?.Cancel();
            await IgnoreFailureAsync(connectTask).ConfigureAwait(false);
            if (stop.IsCancellationRequested)
            {
                return;
            }

            CancellationTokenSource connect = CancellationTokenSource.CreateLinkedTokenSource(closing);
            connectStop = connect;
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connectTask = RunTransportAsync(ct => ice.RestartAsync(request, ct), connect.Token, settled);

            // A newer restart stops this one's ICE only: the handshake that follows runs on after the gate is free.
            using (stop.Token.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), connect))
            {
                await settled.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            EndRestartStop(stop);
            ReleaseRestartGate();
        }
    }

    private void EndRestartStop(CancellationTokenSource stop)
    {
        Interlocked.CompareExchange(ref restartStop, null, stop);
        stop.Dispose();
    }

    private void ReleaseRestartGate()
    {
        try
        {
            restartGate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed record HandshakeBox(SecureHandshakeResult Result);

    /// <summary>
    /// The DTLS association's view of the path: only DTLS-class datagrams (RFC 7983) reach it, sends go to the current
    /// path. It stays open after the handshake, so a server that lingers can answer a retransmitted final flight, and DTLS
    /// application data (SCTP data channels) keeps flowing through it across ICE restarts.
    /// </summary>
    private sealed class DtlsView(WebRtcPeerConnection owner, int capacity) : IDatagramPath
    {
        private static readonly IPEndPoint Unbound = new(IPAddress.Any, 0);
        private readonly Channel<(byte[] Buffer, int Length)> datagrams = Channel.CreateBounded<(byte[] Buffer, int Length)>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            static dropped => System.Buffers.ArrayPool<byte>.Shared.Return(dropped.Buffer));

        public IPEndPoint LocalEndPoint => owner.CurrentPath?.LocalEndPoint ?? Unbound;

        public IPEndPoint RemoteEndPoint => owner.CurrentPath?.RemoteEndPoint ?? Unbound;

        public PathState State => owner.pathState;

        public void Deliver(ReadOnlySpan<byte> datagram)
        {
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(datagram.Length);
            datagram.CopyTo(buffer);
            if (!datagrams.Writer.TryWrite((buffer, datagram.Length)))
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public void Complete() => datagrams.Writer.TryComplete();

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            owner.CurrentPath?.ReadStateChangeAsync(cancellationToken) ?? ValueTask.FromResult<PathStateChange?>(null);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            (byte[] Buffer, int Length) datagram;
            while (true)
            {
                if (!await datagrams.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return new DatagramReceiveResult { HasDatagram = false };
                }

                if (datagrams.Reader.TryRead(out datagram))
                {
                    break;
                }
            }

            int length = Math.Min(datagram.Length, destination.Length);
            datagram.Buffer.AsSpan(0, length).CopyTo(destination.Span);
            System.Buffers.ArrayPool<byte>.Shared.Return(datagram.Buffer);
            return new DatagramReceiveResult
            {
                HasDatagram = true,
                BytesWritten = length,
                LocalEndPoint = LocalEndPoint,
                RemoteEndPoint = RemoteEndPoint,
                ReceivedAt = DateTimeOffset.UtcNow,
                Hint = DatagramProtocolHint.Dtls
            };
        }

        /// <summary>
        /// Sends on the current path. When an ICE restart replaced and disposed that path while the record was on its way,
        /// the record goes on the new one: the DTLS record layer treats a failed send as fatal (it sends an
        /// <c>internal_error</c> alert and ends the association), so a restart must never surface as a send failure.
        /// </summary>
        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
        public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            IDatagramPath path = owner.CurrentPath ?? throw new InvalidOperationException("The peer connection has no selected path.");
            try
            {
                await path.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (owner.CurrentPath is { } current && !ReferenceEquals(current, path))
            {
                await current.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            }
        }

        // The connection owns the path; the handshake must not dispose it.
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// The path the connection's <see cref="RtpTransport"/> holds until ICE selects one: it takes no datagram and refuses every send,
/// which the transport counts as dropped.
/// </summary>
internal sealed class UnselectedPath : IDatagramPath
{
    private static readonly IPEndPoint Unbound = new(IPAddress.Any, 0);

    public static readonly UnselectedPath Instance = new();

    public IPEndPoint LocalEndPoint => Unbound;

    public IPEndPoint RemoteEndPoint => Unbound;

    public PathState State => PathState.Created;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<PathStateChange?>(null);

    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new DatagramReceiveResult { HasDatagram = false });

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("ICE has not selected a path yet.");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

