#nullable enable

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Calls.WebRTC;

/// <summary>
/// Configures <see cref="WebRtcCall"/>: the WebRTC half of the options, on top of the RTP and
/// call options every kind shares. A record, so ready-made defaults can be adjusted with
/// <c>with { ... }</c>.
/// </summary>
public sealed record WebRtcCallOptions : RtpCallOptions
{
    /// <summary>
    /// Gets the DTLS-SRTP handshake for a call in the given role. The role follows the SDP, so the
    /// factory can, for example, linger as a server to answer a retransmitted final flight.
    /// </summary>
    public required Func<DtlsRole, ISecureHandshake> Dtls { get; init; }

    /// <summary>
    /// Gets STUN and TURN servers: <c>stun:</c>, <c>turn:</c> over UDP or TCP (<c>?transport=tcp</c>), and <c>turns:</c>
    /// over TLS. UDP relays are preferred over TCP, and TCP over TLS.
    /// </summary>
    public ReadOnlyMemory<IceServerOptions> IceServers { get; init; }

    /// <summary>
    /// Gets which local candidates are gathered and paired; <see cref="IceGatheringPolicy.RelayOnly"/> gathers and pairs only
    /// relay candidates, so the host is never revealed.
    /// </summary>
    public IceGatheringPolicy IcePolicy { get; init; } = IceGatheringPolicy.All;

    /// <summary>
    /// Gets whether ICE also runs over TCP (RFC 6544, active side: connections to the peer's <c>tcp passive</c> candidates).
    /// <see cref="IceTcpPolicy.Disabled"/> by default: browsers offer no passive TCP candidate this side could connect to,
    /// so it only matters for a peer that listens for ICE over TCP. <see cref="IceGatheringPolicy.RelayOnly"/> excludes it.
    /// </summary>
    public IceTcpPolicy IceTcp { get; init; } = IceTcpPolicy.Disabled;

    /// <summary>Gets the DTLS certificate, or null for a fresh self-signed ECDSA P-256 certificate per call.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>Gets the SRTP profiles, in preference order.</summary>
    public IReadOnlyList<SrtpProtectionProfile> SrtpProfiles { get; init; } =
        [SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80];

    /// <summary>
    /// Gets how long gathering candidates from STUN and TURN servers may take. Every server is queried at once within this
    /// time; the description is then written with every candidate found so far (host candidates are always there), and
    /// the servers that did not answer are logged as a warning. Creating the call fails only when no candidate at all was
    /// gathered, as with <see cref="IceGatheringPolicy.RelayOnly"/> and no TURN server answering. Five seconds by default.
    /// </summary>
    public TimeSpan GatheringTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the factory of the loggers of calls created with these options and of the <see cref="WebRtcCallEndpoint"/>
    /// that admits them, or null for <see cref="NullLoggerFactory"/> (no logging). Calls log under
    /// <c>HPD.Calls.WebRTC.WebRtcCall</c>, the endpoint under <c>HPD.Calls.WebRTC.WebRtcCallEndpoint</c>, their
    /// audio pipelines under <c>HPD.Audio.Rtp.AudioPipeline</c>, their RTP transports under <c>HPD.Media.RtpTransport.*</c>, and
    /// candidate gathering under <c>HPD.Media.WebRTC.FullIceDatagramPathFactory</c>. Event ids are 5000-5199 for WebRTC,
    /// 5200-5399 for the audio pipeline, and 5800-5899 for the RTP transport.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }
}

/// <summary>
/// One WebRTC audio call, assembled from the HPD-RealtimeMedia primitives: a <see cref="WebRtcPeerConnection"/> with one
/// audio transceiver (ICE with STUN and TURN, offer/answer, DTLS-SRTP, and the RTP transport that carries RTP and RTCP) and an
/// <see cref="AudioPipeline"/> on the transceiver's sender and receiver (the codecs, the jitter buffer, and DTMF). Answer a browser's offer with <see cref="AnswerAsync"/>, or offer with
/// <see cref="OfferAsync"/> and <see cref="AcceptAnswerAsync"/>; a later offer from the peer, such as after
/// <c>pc.restartIce()</c>, goes to <see cref="RenegotiateAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// The call connects in the background as soon as both descriptions are known. <see cref="CallAudio.Inbound"/>
/// and <see cref="CallAudio.Outbound"/> exist from the start: inbound audio arrives once connected, and
/// outbound frames written before that are dropped. Await <see cref="WaitForConnectedAsync"/> to know
/// the outcome; failures carry a <see cref="CallFailure"/>.
/// </para>
/// <para>
/// Local candidates are gathered before the description is written, so the description carries them
/// all and ends with end-of-candidates. Remote candidates may come in the description or later through
/// <see cref="AddRemoteCandidateAsync"/>. Extra audio m-lines in an offer are answered inactive, and other m-lines
/// rejected. Sent audio carries the RFC 6464 audio level and the MID header extension when the peer negotiates them, and
/// is resent on NACK when negotiated. <see cref="PeerConnection"/> and <see cref="RtpCall.Pipeline"/> expose the
/// running connection and audio pipeline.
/// </para>
/// </remarks>
public sealed class WebRtcCall : RtpCall
{
    private readonly WebRtcCallOptions options;
    private readonly WebRtcPeerConnection connection;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken ending;
    private readonly SemaphoreSlim negotiation = new(1, 1);
    private readonly ILoggerFactory loggerFactory;
    private readonly ILogger logger;
    private WebRtcTransceiver? transceiver;
    private RtpAudioMediaMap? map;
    private long? pendingOfferId;
    private bool answered;
    private Task connectTask = Task.CompletedTask;

    private WebRtcCall(
        string id,
        CallDirection direction,
        CallIdentity identity,
        WebRtcCallOptions options,
        WebRtcPeerConnection connection,
        ILoggerFactory loggerFactory,
        ILogger logger)
        : base(id, direction, identity, options)
    {
        this.options = options;
        this.loggerFactory = loggerFactory;
        this.logger = logger;
        this.connection = connection;

        // Kept apart from the source, which closing disposes, so late waits still see the end.
        ending = lifetime.Token;
    }

    /// <summary>How long past <see cref="WebRtcCallOptions.GatheringTimeout"/> the call waits for the connection to complete gathering.</summary>
    private static readonly TimeSpan GatheringGrace = TimeSpan.FromSeconds(1);

    /// <summary>The route name of WebRTC calls (<see cref="Call.Route"/>).</summary>
    public const string RouteName = "webrtc";

    /// <summary>Gets the local description to send to the peer: the answer, or the offer.</summary>
    public string LocalDescription { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the call's peer connection: its <see cref="WebRtcPeerConnection.Handshake"/> says what DTLS negotiated (role and
    /// SRTP profile), and its <see cref="WebRtcPeerConnection.Transport"/> counts packets, NACKs and retransmissions.
    /// </summary>
    public WebRtcPeerConnection PeerConnection => connection;

    /// <summary>
    /// Answers a remote offer. The call starts connecting at once; send <see cref="LocalDescription"/>
    /// back to the peer. The call's <see cref="Call.Direction"/> is <see cref="CallDirection.Inbound"/>.
    /// </summary>
    /// <remarks>
    /// WebRTC signaling carries no identity, so the call knows its parties only from the application: pass the peer that
    /// offered, such as the authenticated user of the signaling request, as <paramref name="from"/>, and the party it
    /// called, when the application addresses calls to one, as <paramref name="to"/>. Both become the call's
    /// <see cref="Call.From"/> and <see cref="Call.To"/> and are fixed for its life.
    /// </remarks>
    /// <param name="offerSdp">The peer's offer.</param>
    /// <param name="options">The call options.</param>
    /// <param name="id">The call id, or null for a new random one.</param>
    /// <param name="from">The peer that offered (the caller), or null when the application does not know it.</param>
    /// <param name="to">The party the peer called, or null.</param>
    /// <param name="cancellationToken">A token that cancels answering.</param>
    /// <exception cref="CallException">The offer was rejected or shares no codec.</exception>
    public static async Task<WebRtcCall> AnswerAsync(
        string offerSdp,
        WebRtcCallOptions options,
        string? id = null,
        CallParty? from = null,
        CallParty? to = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offerSdp);
        WebRtcCall call = await CreateAsync(id, CallDirection.Inbound, new CallIdentity(RouteName, from, to), options, cancellationToken).ConfigureAwait(false);
        try
        {
            await call.AnswerOfferAsync(offerSdp, cancellationToken).ConfigureAwait(false);
            call.StartConnecting();
            return call;
        }
        catch
        {
            await call.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Creates an offer; send <see cref="LocalDescription"/>, then pass the answer to <see cref="AcceptAnswerAsync"/>.
    /// The call's <see cref="Call.Direction"/> is <see cref="CallDirection.Outbound"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="CallAudio.Inbound"/> and <see cref="CallAudio.Outbound"/> exist from the offer on, in the format
    /// of the first available codec. The answer can only narrow what was offered: a different codec is converted at the
    /// call's edge, and an answer that sends or receives in one direction only completes the other direction's endpoint
    /// (<see cref="CallAudio.State"/>).
    /// <para>
    /// WebRTC signaling carries no identity: pass this side as <paramref name="from"/> and the peer being called as
    /// <paramref name="to"/> when the application knows them. Both are fixed for the life of the call.
    /// </para>
    /// </remarks>
    /// <param name="options">The call options.</param>
    /// <param name="id">The call id, or null for a new random one.</param>
    /// <param name="from">This side (the caller), or null.</param>
    /// <param name="to">The peer being called, or null when the application does not know it.</param>
    /// <param name="cancellationToken">A token that cancels creating the offer.</param>
    public static async Task<WebRtcCall> OfferAsync(
        WebRtcCallOptions options,
        string? id = null,
        CallParty? from = null,
        CallParty? to = null,
        CancellationToken cancellationToken = default)
    {
        WebRtcCall call = await CreateAsync(id, CallDirection.Outbound, new CallIdentity(RouteName, from, to), options, cancellationToken).ConfigureAwait(false);
        try
        {
            call.transceiver = call.connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.SendRecv });
            WebRtcLocalOffer offer;
            try
            {
                offer = await call.connection.CreateOfferAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new CallException(CallFailure.InvalidState, "The offer could not be written: " + ex.Message);
            }

            call.pendingOfferId = offer.OfferId;
            call.LocalDescription = offer.Description.Sdp;
            call.CreateAudioEndpoints(OfferFormat(options), canReceive: true, canSend: true);
            return call;
        }
        catch
        {
            await call.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Applies the peer's answer to an offer from <see cref="OfferAsync"/>; the call starts connecting.</summary>
    public async Task AcceptAnswerAsync(string answerSdp, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(answerSdp);
        ThrowIfClosing();
        await negotiation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (pendingOfferId is not { } offerId || answered)
            {
                throw new CallException(CallFailure.InvalidState, "No offer is waiting for an answer.");
            }

            WebRtcSessionStatus status = await connection.SetRemoteAnswerAsync(answerSdp, offerId, cancellationToken).ConfigureAwait(false);
            if (status != WebRtcSessionStatus.Success)
            {
                throw new CallException(CallFailure.AnswerRejected, $"The answer was rejected ({status}).");
            }

            pendingOfferId = null;
            answered = true;
            RtpAudioMediaMap negotiated = SetMap(previousMap: null);
            WebRtcLog.Negotiated(logger, Id, negotiated.CanReceive, negotiated.CanSend);
            StartConnecting();
        }
        finally
        {
            negotiation.Release();
        }
    }

    /// <summary>
    /// Answers a later offer from the peer. New ICE credentials (an ICE restart) move the call to a
    /// new path while audio keeps flowing on the old one; other changes apply to the running call.
    /// </summary>
    /// <returns>The answer to send back.</returns>
    public async Task<string> RenegotiateAsync(string offerSdp, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offerSdp);
        ThrowIfClosing();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ending);
        try
        {
            await negotiation.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new CallException(CallFailure.InvalidState, "The call ended.");
        }

        try
        {
            if (Pipeline is not { } running)
            {
                throw new CallException(CallFailure.InvalidState, "Renegotiation needs a connected call.");
            }

            WebRtcRemoteOfferResult result;
            try
            {
                result = await connection.SetRemoteOfferAsync(offerSdp, linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException || (ex is OperationCanceledException && ending.IsCancellationRequested && !cancellationToken.IsCancellationRequested))
            {
                // The call ended while the offer waited for an ICE restart still running.
                throw new CallException(CallFailure.InvalidState, "The call ended or the ICE restart could not begin.");
            }

            if (result.Status != WebRtcSessionStatus.Success)
            {
                throw new CallException(CallFailure.OfferRejected, $"The offer was rejected ({result.Status}).");
            }

            if (result.IceRestart)
            {
                WebRtcLog.IceRestartStarted(logger, Id);
                Transition(CallState.Connecting);
            }

            WebRtcSessionDescription answer;
            try
            {
                answer = await connection.CreateAnswerAsync(linked.Token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new CallException(CallFailure.NoCommonCodec, "The renegotiated offer could not be answered: " + ex.Message);
            }

            if (transceiver!.Negotiation is null)
            {
                throw new CallException(CallFailure.NoCommonCodec, "The renegotiated offer has no audio this call can take.");
            }

            RtpAudioMediaMap previous = map!;
            RtpAudioMediaMap next = SetMap(previous);
            if (!running.UpdateMediaMap(next))
            {
                throw new CallException(CallFailure.RenegotiationRejected, "The offer changes the sending codec, which needs a new call.");
            }

            SetAudioDirections(next.CanReceive, next.CanSend);
            LocalDescription = answer.Sdp;
            WebRtcLog.Renegotiated(logger, Id, next.CanReceive, next.CanSend);
            return answer.Sdp;
        }
        finally
        {
            negotiation.Release();
        }
    }

    /// <summary>
    /// Adds a trickled remote candidate (the <c>candidate:</c> line from the peer). A candidate of a transport other
    /// than UDP, or one that does not parse, is ignored and logged at Debug (RFC 8839 section 5.1). An empty candidate,
    /// the browser's end-of-candidates marker, ends the remote candidates: once every candidate pair
    /// has failed, the call fails with <see cref="CallFailure.IceFailed"/> at once.
    /// </summary>
    public async Task AddRemoteCandidateAsync(string candidate, string? sdpMid = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ThrowIfClosing();
        await connection.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = candidate, SdpMid = sdpMid }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops media, closes the peer connection (releasing its TURN allocations), and closes the socket.</summary>
    protected override async ValueTask OnClosingAsync()
    {
        // Closing runs on whichever flow ended the call; the audio pipeline's final events still name the call.
        using IDisposable? scope = logger.BeginScope(new CallLogScope(Id));
        await lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await connectTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        if (Pipeline is { } running)
        {
            await running.DisposeAsync().ConfigureAwait(false);
        }

        await connection.DisposeAsync().ConfigureAwait(false);
        lifetime.Dispose();
    }

    /// <summary>Creates a random call id, such as <c>pc_3f9a0c51d2e87b46</c>.</summary>
    public static string NewId() => "pc_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private static async Task<WebRtcCall> CreateAsync(string? id, CallDirection direction, CallIdentity identity, WebRtcCallOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Dtls);
        if (!options.Codecs.Any(codec => codec.IsAvailable()))
        {
            throw new ArgumentException("At least one available codec is required.", nameof(options));
        }

        // Media options are checked here, where a bad value is the caller's mistake, rather than when
        // the session starts after ICE, where it would read as a failed connection.
        ValidateMediaOptions(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.GatheringTimeout, TimeSpan.Zero, "options.GatheringTimeout");

        string callId = id ?? NewId();
        ILoggerFactory loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        ILogger logger = loggerFactory.CreateLogger(WebRtcLog.CallCategory);
        WebRtcPeerConnection connection;
        try
        {
            connection = WebRtcPeerConnection.Create(new WebRtcPeerConnectionOptions
            {
                Dtls = options.Dtls,
                Srtp = SrtpProtectors.Instance,
                Codecs = new RtpCodecCapabilities { Audio = AudioCapabilities(options) },
                FormatRules = AudioSdpFormatRules.WithRtx,
                Transport = new WebRtcTransportOptions { Rtcp = new RtpRtcpOptions { Interval = options.RtcpInterval } },
                Certificate = options.Certificate,
                SrtpProfiles = options.SrtpProfiles,
                BindAddress = options.BindAddress,
                Ports = options.Ports,
                AdvertisedAddress = options.AdvertisedAddress,
                IceServers = options.IceServers,
                IcePolicy = options.IcePolicy,
                IceTcp = options.IceTcp,
                GatheringTimeout = options.GatheringTimeout,
                LoggerFactory = options.LoggerFactory
            });
        }
        catch (IOException ex)
        {
            // Every port in options.Ports is in use; the message names the range.
            throw new CallException(CallFailure.IceFailed, ex.Message);
        }

        long gatheringStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            // The connection completes gathering by GatheringTimeout itself; this is only a backstop.
            using var gathering = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            gathering.CancelAfter(options.GatheringTimeout + GatheringGrace);
            try
            {
                await connection.WaitForGatheringCompleteAsync(gathering.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Gathering ran long; describe what was found.
                WebRtcLog.GatheringTimedOut(logger, callId, options.GatheringTimeout + GatheringGrace, connection.LocalCandidates.Count);
            }

            IReadOnlyList<IceCandidate> candidates = connection.LocalCandidates;
            if (logger.IsEnabled(LogLevel.Debug))
            {
                WebRtcLog.CandidatesGathered(
                    logger,
                    callId,
                    candidates.Count(candidate => candidate.CandidateType == IceCandidateType.Host),
                    candidates.Count(candidate => candidate.CandidateType == IceCandidateType.ServerReflexive),
                    candidates.Count(candidate => candidate.CandidateType == IceCandidateType.Relay),
                    System.Diagnostics.Stopwatch.GetElapsedTime(gatheringStarted).TotalMilliseconds);
            }

            if (candidates.Count == 0)
            {
                throw new CallException(CallFailure.IceFailed, "No local ICE candidate was gathered; with relay-only, check the TURN server.");
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new WebRtcCall(callId, direction, identity, options, connection, loggerFactory, logger);
    }

    /// <summary>Applies the peer's offer and answers it with one transceiver: the first audio m-line this call can take.</summary>
    private async Task AnswerOfferAsync(string offerSdp, CancellationToken cancellationToken)
    {
        WebRtcRemoteOfferResult result = await connection.SetRemoteOfferAsync(offerSdp, cancellationToken).ConfigureAwait(false);
        if (result.Status != WebRtcSessionStatus.Success)
        {
            throw new CallException(CallFailure.OfferRejected, $"The offer was rejected ({result.Status}).");
        }

        transceiver = result.Added.FirstOrDefault(candidate => candidate.CanAccept)
            ?? throw new CallException(CallFailure.NoCommonCodec, "The offer has no audio section with a codec this call accepts.");
        transceiver.Direction = SdpMediaDirection.SendRecv;

        WebRtcSessionDescription answer;
        try
        {
            answer = await connection.CreateAnswerAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new CallException(CallFailure.OfferRejected, "The offer could not be answered: " + ex.Message);
        }

        if (transceiver.Negotiation is null)
        {
            throw new CallException(CallFailure.NoCommonCodec, "The offer has no audio section with a codec this call accepts.");
        }

        answered = true;
        RtpAudioMediaMap negotiated = SetMap(previousMap: null);
        LocalDescription = answer.Sdp;
        WebRtcLog.Negotiated(logger, Id, negotiated.CanReceive, negotiated.CanSend);
    }

    /// <summary>Builds the media map of the transceiver's latest negotiation (RFC 3264 section 6.1: receive with the local section, send with the remote one).</summary>
    private RtpAudioMediaMap SetMap(RtpAudioMediaMap? previousMap)
    {
        if (transceiver?.Negotiation is not { } negotiated ||
            RtpAudioMediaMap.TryCreate(
                RtpAudioMediaMapSide.FromSdp(negotiated.LocalSection),
                RtpAudioMediaMapSide.FromSdp(negotiated.RemoteSection),
                negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
                negotiated.Direction,
                transceiver.Mid,
                negotiated.Generation,
                previousMap,
                out RtpAudioMediaMap? created) != RtpAudioMediaMapStatus.Success ||
            created is null)
        {
            throw new CallException(CallFailure.NoCommonCodec, "The negotiated audio has no usable codec.");
        }

        map = created;
        if (previousMap is null)
        {
            if (AudioEndpointFormat is null)
            {
                CreateAudioEndpoints(created);
            }
            else
            {
                // The offer path created the endpoints at offer time; the answer says which directions run.
                SetAudioDirections(created.CanReceive, created.CanSend);
            }
        }

        return created;
    }

    /// <summary>The PCM format of the first available codec, as it decodes: the endpoint format of an offer.</summary>
    private static AudioFormat OfferFormat(WebRtcCallOptions options)
    {
        RtpAudioCodec first = options.Codecs.First(codec => codec.IsAvailable());
        bool opus = first.RtpMap.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase);
        return new AudioFormat
        {
            SampleFormat = AudioSampleFormat.Pcm16,
            SampleRate = first.RtpMap.EncodingName.Equals("G722", StringComparison.OrdinalIgnoreCase) ? 16000 : first.RtpMap.ClockRate,
            ChannelCount = first.RtpMap.ChannelCount ?? (opus ? 2 : 1)
        };
    }

    /// <summary>Creates the inbound pipe and outbound proxy up front, so callers can wire audio before connecting.</summary>
    private void CreateAudioEndpoints(RtpAudioMediaMap negotiated)
    {
        RtpAudioFormatBinding binding = negotiated.PrimaryFormat;
        var pcm = new AudioFormat
        {
            SampleFormat = AudioSampleFormat.Pcm16,
            SampleRate = binding.EncodedFormat.SampleRate,
            ChannelCount = binding.EncodedFormat.ChannelCount
        };
        CreateAudioEndpoints(pcm, negotiated.CanReceive, negotiated.CanSend);
    }

    private void StartConnecting()
    {
        Transition(CallState.Connecting);
        connectTask = RunAsync(lifetime.Token);
    }

    /// <summary>
    /// Follows the peer connection: once it is keyed, starts the audio pipeline on the transceiver's sender and receiver; then maps
    /// consent and ICE restarts to the call's states.
    /// </summary>
    private async Task RunAsync(CancellationToken cancellationToken)
    {
        // Everything the call and its audio pipeline log from here on carries the call id and route, including the
        // pipeline's own loops, which start inside this scope.
        using IDisposable? scope = logger.BeginScope(new CallLogScope(Id));
        try
        {
            await connection.WaitForConnectedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (WebRtcPeerConnectionException ex) when (ex.Failure == WebRtcPeerConnectionFailure.DtlsFailed)
        {
            LogIceConnected();
            WebRtcLog.DtlsFailed(logger, Id, CallFailure.DtlsFailed, ex);
            Fail(CallFailure.DtlsFailed, ex.Message);
            return;
        }
        catch (WebRtcPeerConnectionException ex)
        {
            if (ex.Failure == WebRtcPeerConnectionFailure.ConsentExpired)
            {
                WebRtcLog.ConsentExpired(logger, Id);
                Fail(CallFailure.IceFailed, "ICE consent expired.");
            }
            else if (!cancellationToken.IsCancellationRequested)
            {
                WebRtcLog.IceFailed(logger, Id, ex);
                Fail(CallFailure.IceFailed, ex.Message);
            }

            return;
        }

        LogIceConnected();
        AudioPipeline started;
        try
        {
            started = AudioPipeline.Start(new AudioPipelineOptions
            {
                Sender = transceiver!.Sender,
                Receivers = [transceiver.Receiver],
                MediaMap = map!,
                Codecs = RtpAudioCodec.Combine(options.Codecs),
                InboundAudioSink = PipelineInboundAudioSink,
                JitterBuffer = options.JitterBuffer,
                Scheduling = options.Scheduling,
                Dtmf = options.Dtmf,
                TelephoneEventReceived = TelephoneEventHandler,
                LoggerFactory = loggerFactory
            });
        }
        catch (InvalidOperationException ex)
        {
            // The sender's negotiated codec is not the media map's sending codec: the description and the map disagree.
            Fail(CallFailure.NoCommonCodec, ex.Message);
            return;
        }

        DtlsRole role = connection.Handshake?.LocalRole ?? connection.LocalDtlsRole ?? DtlsRole.Client;
        WebRtcLog.MediaStarted(logger, Id, role);
        SetPipeline(started, connection.Transport);
        OpenOutbound();
        SetConnected();
        await WatchAsync(cancellationToken).ConfigureAwait(false);
    }

    private void LogIceConnected()
    {
        if (logger.IsEnabled(LogLevel.Debug) && connection.LocalEndPoint is { } local && connection.RemoteEndPoint is { } remote)
        {
            WebRtcLog.IceConnected(logger, Id, local, remote);
        }
    }

    /// <summary>Maps the connection's consent, ICE restart, DTLS close and circuit breaker events to Connected, Disconnected, Connecting, Failed and a remote hang-up.</summary>
    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await connection.ReadEventAsync(cancellationToken).ConfigureAwait(false) is { } next)
            {
                switch (next.Kind)
                {
                    case WebRtcPeerConnectionEventKind.Disconnected:
                        WebRtcLog.PathDegraded(logger, Id);
                        Transition(CallState.Disconnected);
                        break;
                    case WebRtcPeerConnectionEventKind.Reconnected:
                        WebRtcLog.PathRecovered(logger, Id);
                        Transition(CallState.Connected);
                        break;
                    case WebRtcPeerConnectionEventKind.Failed:
                        WebRtcLog.ConsentExpired(logger, Id);
                        Fail(CallFailure.IceFailed, next.Message ?? "ICE consent expired.");
                        return;
                    case WebRtcPeerConnectionEventKind.CircuitBreakerStopped:
                        // The RFC 8083 breaker stopped the transport's RTP, which is final (design section 4.5): consent would keep the call up with no media.
                        if (!IsClosing)
                        {
                            WebRtcLog.MediaCongested(logger, Id);
                            Fail(CallFailure.MediaCongested, "The circuit breaker stopped the media: the path could not carry what was sent (RFC 8083).");
                        }

                        return;
                    case WebRtcPeerConnectionEventKind.IceRestartCompleted:
                        WebRtcLog.IceRestartCompleted(logger, Id);
                        Transition(CallState.Connected);
                        break;
                    case WebRtcPeerConnectionEventKind.IceRestartFailed:
                        // A failed restart leaves the call on its old path, which is still valid while consent holds.
                        if (!IsClosing)
                        {
                            WebRtcLog.IceRestartFailed(logger, Id);
                        }

                        Transition(CallState.Connected);
                        break;
                    case WebRtcPeerConnectionEventKind.RemoteClosed:
                        // The peer closed DTLS (close_notify or a fatal alert), as a closed browser tab does: a remote hang-up, not a failure.
                        // The close is not awaited here: it waits for this watch to end.
                        _ = HangUpAsync(CallEnd.RemoteHungUp).AsTask();
                        return;
                    case WebRtcPeerConnectionEventKind.Closed:
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>The codecs the call offers and accepts: its available codecs with generic NACK (and transport-cc for Opus), then telephone events beside them.</summary>
    private static List<RtpCodecCapability> AudioCapabilities(WebRtcCallOptions options)
    {
        var codecs = new List<RtpCodecCapability>();
        foreach (RtpAudioCodec codec in options.Codecs.Where(codec => codec.IsAvailable()))
        {
            codecs.Add(new RtpCodecCapability
            {
                Kind = RtpMediaKind.Audio,
                MimeType = "audio/" + codec.RtpMap.EncodingName,
                ClockRate = codec.RtpMap.ClockRate,
                Channels = codec.RtpMap.ChannelCount ?? 0,
                SdpFmtpLine = codec.FmtpParameters,

                // The peer can ask for lost packets of the sent audio, which are resent from the last 512. Opus also asks for transport-wide
                // congestion control feedback, as Chrome does (design section 7); HPD keeps nack in its offer for HPD and LiveKit peers.
                RtcpFeedback = codec.RtpMap.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase)
                    ? [RtpRtcpFeedback.Nack, RtpRtcpFeedback.TransportCc]
                    : [RtpRtcpFeedback.Nack],
                PayloadType = codec.RtpMap.PayloadType
            });
        }

        if (options.TelephoneEvents)
        {
            // Chrome's numbers: telephone-event/48000 on 110 beside Opus, telephone-event/8000 on 126 beside G.711.
            // An answer keeps only the event types whose clock matches a chosen codec (pjmedia sdp_neg.c:1715-1780),
            // which is what Chrome's RTCDTMFSender sends on and NetEq plays.
            AddTelephoneEvent(codecs, 48000, 110, codec => codec.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase));
            AddTelephoneEvent(codecs, 8000, 126, codec =>
                codec.EncodingName.Equals("PCMU", StringComparison.OrdinalIgnoreCase) || codec.EncodingName.Equals("PCMA", StringComparison.OrdinalIgnoreCase));
        }

        return codecs;
    }

    /// <summary>SRTP from this library's implementation (RFC 3711, RFC 7714) for the peer connection.</summary>
    private sealed class SrtpProtectors : IWebRtcPacketProtectorFactoryProvider
    {
        public static readonly SrtpProtectors Instance = new();

        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize) =>
            new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions { ReplayWindowSize = replayWindowSize });
    }

    /// <summary>
    /// Appends telephone-event at <paramref name="clockRate"/> (fmtp <c>0-15</c>, RFC 4733) when a codec that runs at
    /// that clock is listed, on <paramref name="preferred"/> or, when a codec already uses that number, the first free
    /// dynamic payload type.
    /// </summary>
    private static void AddTelephoneEvent(List<RtpCodecCapability> codecs, int clockRate, byte preferred, Func<RtpCodecCapability, bool> isCompanion)
    {
        if (!codecs.Any(codec => isCompanion(codec) && codec.ClockRate == clockRate) ||
            codecs.Any(codec => codec.EncodingName.Equals("telephone-event", StringComparison.OrdinalIgnoreCase) && codec.ClockRate == clockRate))
        {
            return;
        }

        byte payloadType = preferred;
        if (codecs.Any(codec => codec.PayloadType == payloadType))
        {
            payloadType = 0;
            for (byte candidate = 96; candidate <= 127; candidate++)
            {
                if (!codecs.Any(codec => codec.PayloadType == candidate))
                {
                    payloadType = candidate;
                    break;
                }
            }

            if (payloadType == 0)
            {
                return;
            }
        }

        codecs.Add(new RtpCodecCapability
        {
            Kind = RtpMediaKind.Audio,
            MimeType = "audio/telephone-event",
            ClockRate = clockRate,
            SdpFmtpLine = "0-15",
            PayloadType = payloadType
        });
    }

    /// <summary>The log scope of a call's own work: <c>CallId</c> and <c>Route</c>.</summary>
    private sealed class CallLogScope(string callId) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => 2;

        public KeyValuePair<string, object?> this[int index] => index switch
        {
            0 => new("CallId", callId),
            1 => new("Route", RouteName),
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            yield return this[0];
            yield return this[1];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => $"CallId:{callId} Route:{RouteName}";
    }
}
