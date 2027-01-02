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
using HPD.Media.Rtp.Video.Sdp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.Video.Codecs;
using HPD.Video.Pipeline;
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
    /// Gets how the call sends and receives video (<see cref="Call.Video"/> and <see cref="Call.Screen"/>), or null, the
    /// default, for a call without video: an offer's video sections are rejected and none is offered. A server that did not
    /// ask for video should not decode whatever a page sends it.
    /// </summary>
    public RtpVideoOptions? Video { get; init; }

    /// <summary>
    /// Gets a value indicating whether a call this side offers (<see cref="WebRtcCall.OfferAsync"/>) offers audio. True by
    /// default; false offers video only, which needs <see cref="Video"/>. It does not change how an offer is answered.
    /// </summary>
    public bool OfferAudio { get; init; } = true;

    /// <summary>
    /// Gets how long a connected call waits for a peer that has stopped answering, such as a browser without a network,
    /// before that connection is over: 30 seconds by default, which is also the most (RFC 7675), and
    /// more than the 8 seconds after which the call is <see cref="CallState.Disconnected"/>. Connecting and an ICE restart have
    /// their own limit of 16 seconds.
    /// <para>
    /// While the peer does not answer, the call sends no RTP: playbacks wait and go on where they were, audio written live is
    /// dropped, and pictures start again with a keyframe. RTCP and consent checks go on. An ICE restart brings the same call
    /// back, and a newer one replaces one still running.
    /// </para>
    /// </summary>
    public TimeSpan ReconnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how long the call waits for its peer after the last answer before it fails with
    /// <see cref="CallFailure.IceFailed"/>, or null to fail with <see cref="ReconnectTimeout"/>: 60 seconds by default.
    /// <para>
    /// Past <see cref="ReconnectTimeout"/> the connection is over, and nothing is sent on it. The call itself stays
    /// <see cref="CallState.Disconnected"/>, with its endpoints, playbacks and whoever holds it, and a peer that returns in time
    /// brings it a new connection (<see cref="WebRtcCall.ReturnAsync"/>). The same holds for a connection the peer's side reports as
    /// broken (a fatal DTLS alert). A hang-up of the peer ends the call at once.
    /// </para>
    /// </summary>
    public TimeSpan? ReturnTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets the factory of the loggers of calls created with these options and of the <see cref="WebRtcCallEndpoint"/>
    /// that admits them, or null for <see cref="NullLoggerFactory"/> (no logging). Calls log under
    /// <c>HPD.Calls.WebRTC.WebRtcCall</c>, the endpoint under <c>HPD.Calls.WebRTC.WebRtcCallEndpoint</c>, their
    /// audio pipelines under <c>HPD.Audio.Rtp.AudioPipeline</c>, their video pipelines under
    /// <c>HPD.Video.Pipeline.VideoPipeline</c> (event ids 7200-7299), their RTP transports under <c>HPD.Media.RtpTransport.*</c>, and
    /// candidate gathering under <c>HPD.Media.WebRTC.FullIceDatagramPathFactory</c>. Event ids are 5000-5199 for WebRTC,
    /// 5200-5399 for the audio pipeline, and 5800-5899 for the RTP transport.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }
}

/// <summary>
/// One WebRTC call, assembled from the HPD-RealtimeMedia primitives: a <see cref="WebRtcPeerConnection"/> (ICE with STUN
/// and TURN, offer/answer, DTLS-SRTP, and the RTP transport that carries RTP and RTCP), an <see cref="AudioPipeline"/> on the
/// section of its voice (the codecs, the jitter buffer, and DTMF) and, with <see cref="WebRtcCallOptions.Video"/>, the video
/// pipelines of a camera and a screen share (<see cref="RtpVideoChannel"/>) and an audio pipeline for the sound of what is
/// shared (<see cref="Call.ScreenAudio"/>). Answer a browser's offer with
/// <see cref="AnswerAsync"/>, or offer with <see cref="OfferAsync"/> and <see cref="AcceptAnswerAsync"/>; a later offer from
/// the peer, such as one that turns a camera on or after <c>pc.restartIce()</c>, goes to <see cref="RenegotiateAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// The call connects in the background as soon as both descriptions are known. <see cref="CallAudio.Inbound"/>
/// and <see cref="CallAudio.Outbound"/> exist from the start: inbound audio arrives once connected, and
/// outbound frames written before that are dropped. Await <see cref="WaitForConnectedAsync"/> to know
/// the outcome; failures carry a <see cref="CallFailure"/>. A call needs at least one section of the voice, the camera or the
/// screen that it can take; one with video only gains the voice when the peer adds it, and <see cref="Call.Media"/> says what
/// is negotiated now.
/// </para>
/// <para>
/// A section gets its role when it first appears and keeps it: what its <see cref="WebRtcCallDescription"/> names it, and,
/// unnamed, the voice or the camera when no living section is that. So the order of the sections says nothing. A stopped
/// section gives its role back before the offer's new sections take theirs.
/// </para>
/// <para>
/// The sound of a shared screen has a section of its own, in one stream with the screen's picture, encoded as its options say
/// and in stereo (its section, and no other, says <c>stereo=1</c>). It never reaches the voice, the voice's sink or the
/// detector of phone keys, and when it fails or stops, the voice goes on.
/// </para>
/// <para>
/// Local candidates are gathered before the description is written, so the description carries them
/// all and ends with end-of-candidates. Remote candidates may come in the description or later through
/// <see cref="AddRemoteCandidateAsync"/>. The sent voice carries the RFC 6464 audio level and the MID header extension when the
/// peer negotiates them, and is resent on NACK when negotiated. <see cref="PeerConnection"/> and
/// <see cref="RtpCall.GetPipeline"/> expose the running connection and audio pipelines.
/// </para>
/// </remarks>
public sealed class WebRtcCall : RtpCall
{
    private readonly WebRtcCallOptions options;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken ending;
    private readonly SemaphoreSlim negotiation = new(1, 1);
    private readonly ILoggerFactory loggerFactory;
    private readonly ILogger logger;

    // The connection the call's media runs on, with what belongs to it alone, and the one of a peer that returned, until it is
    // connected and takes the place of the first. Both, and what they hold, are changed under the negotiation lock.
    private volatile Line current;
    private volatile Line? returning;

    // What the call tells its peer over the control channel, whichever connection it has.
    private readonly VideoControlState? controlState;
    private readonly RtpVideoChannel? camera;
    private readonly RtpVideoChannel? screen;
    private readonly AudioRun voice;
    private readonly AudioRun? screenSound;
    private readonly string screenSoundParameters = string.Empty;
    private readonly string mediaStream = "hpd-" + RandomToken();
    private readonly string screenStream = "hpd-" + RandomToken();
    private bool stopped;
    private volatile CallMediaKinds media = CallMediaKinds.Audio;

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

        // Kept apart from the source, which closing disposes, so late waits still see the end.
        ending = lifetime.Token;
        current = new Line(connection, ending);
        voice = new AudioRun(Voice, SectionRole.Audio, options.Audio.Encoding);

        // A factory with no codec, such as a bundled library that does not load here, leaves the call without video.
        if (options.Video is { Codecs.Capabilities.Count: > 0 } video)
        {
            var budget = new RtpVideoBudget(video.MaxBitrate);
            controlState = new VideoControlState();
            camera = CreateChannel(Video, video, RtpVideoRole.Camera, budget);
            screen = CreateChannel(Screen, video, RtpVideoRole.Screen, budget);

            if (video.ScreenAudio is { } sound)
            {
                // A channel of its own, with no tap: nothing of it passes the voice's sink or its detector of phone keys.
                RtpAudioChannel channel = CreateAudioChannel(ScreenAudio);
                channel.Route.SetInboundOptions(sound.InboundAudioSink, sound.InboundFrameCapacity);
                channel.Route.CreateEndpoints(ScreenSoundFormat(options), canReceive: false, canSend: false);
                screenSound = new AudioRun(channel, SectionRole.ScreenAudio, sound.Encoding);

                // RFC 7587 section 6.1: this side takes and sends stereo here, at this bit rate, and says so on this section only.
                int bitrate = sound.Encoding.Bitrate ?? (sound.Encoding.Content == AudioContent.Music ? 96_000 : 32_000);
                screenSoundParameters = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"stereo=1;sprop-stereo=1;maxaveragebitrate={bitrate}");
            }

            OpenControl(current);
        }
    }

    // Opened at once, so that nothing the peer sends on it can arrive before it: it is served once the peer connection has
    // negotiated the data channel section, which an exchange with video brings.
    private void OpenControl(Line line)
    {
        if (controlState is null)
        {
            return;
        }

        using (logger.BeginScope(new CallLogScope(Id)))
        {
            line.Control = new VideoControlChannel(controlState, ApplyPeerRequest, TimeProvider, logger, Id).RunAsync(line.Connection, line.Ending);
        }
    }

    /// <summary>Gets the kinds of media negotiated now; before the first exchange of an offer, those offered.</summary>
    public override CallMediaKinds Media => media;

    private RtpVideoChannel CreateChannel(CallVideo video, RtpVideoOptions options, RtpVideoRole role, RtpVideoBudget budget) =>
        new(SupportVideo(video, options.InboundFrameCapacity), options, role, budget, CaptureTimeline, TimeProvider, loggerFactory,
            askPeer: wanted => controlState!.Want(role, wanted), pictureEnded: ended => controlState!.PictureEnded(role, ended));

    // What the peer asks of the picture this side sends it.
    private void ApplyPeerRequest(RtpVideoRole role, VideoReceiveRequest request) =>
        (role == RtpVideoRole.Camera ? camera : screen)!.SetPeerRequest(request);

    private static string RandomToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    /// <summary>How long past <see cref="WebRtcCallOptions.GatheringTimeout"/> the call waits for the connection to complete gathering.</summary>
    private static readonly TimeSpan GatheringGrace = TimeSpan.FromSeconds(1);

    /// <summary>The route name of WebRTC calls (<see cref="Call.Route"/>).</summary>
    public const string RouteName = "webrtc";

    /// <summary>Gets the local description to send to the peer, the answer or the offer, with the names of its sections.</summary>
    public WebRtcCallDescription LocalDescription { get; private set; } = new() { Sdp = string.Empty };

    /// <summary>
    /// Gets the peer connection the call's media runs on, another one after the peer returned (<see cref="ReturnAsync"/>): its <see cref="WebRtcPeerConnection.Handshake"/> says what DTLS negotiated (role and
    /// SRTP profile), and its <see cref="WebRtcPeerConnection.Transport"/> counts packets, NACKs and retransmissions.
    /// </summary>
    public WebRtcPeerConnection PeerConnection => current.Connection;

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
    /// <param name="offer">The peer's offer, with what it names its sections.</param>
    /// <param name="options">The call options.</param>
    /// <param name="id">The call id, or null for a new random one.</param>
    /// <param name="from">The peer that offered (the caller), or null when the application does not know it.</param>
    /// <param name="to">The party the peer called, or null.</param>
    /// <param name="cancellationToken">A token that cancels answering.</param>
    /// <exception cref="CallException">
    /// The offer was rejected or shares no codec, or it names its sections wrongly (<see cref="CallFailure.InvalidRequest"/>,
    /// <see cref="WebRtcCallDescription"/>).
    /// </exception>
    public static async Task<WebRtcCall> AnswerAsync(
        WebRtcCallDescription offer,
        WebRtcCallOptions options,
        string? id = null,
        CallParty? from = null,
        CallParty? to = null,
        CancellationToken cancellationToken = default)
    {
        Require(offer);
        CheckNames(offer, []);
        WebRtcCall call = await CreateAsync(id, CallDirection.Inbound, new CallIdentity(RouteName, from, to), options, cancellationToken).ConfigureAwait(false);
        try
        {
            await call.AnswerOfferAsync(offer, cancellationToken).ConfigureAwait(false);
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
    /// <para>
    /// The offer has a section for the voice unless <see cref="WebRtcCallOptions.OfferAudio"/> is false and, with
    /// <see cref="WebRtcCallOptions.Video"/>, one for the camera, one for the screen and, unless
    /// <see cref="RtpVideoOptions.ScreenAudio"/> is null, one for the screen's sound, all sending and receiving and all named in
    /// <see cref="LocalDescription"/>.
    /// </para>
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
        ArgumentNullException.ThrowIfNull(options);
        if (!options.OfferAudio && options.Video is null)
        {
            throw new ArgumentException("A call that offers no audio needs video.", nameof(options));
        }

        WebRtcCall call = await CreateAsync(id, CallDirection.Outbound, new CallIdentity(RouteName, from, to), options, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!options.OfferAudio && call.camera is null)
            {
                throw new CallException(CallFailure.NoCommonCodec, "The video codecs of a call that offers no audio are unavailable.");
            }

            call.AddOfferedSections(call.current);
            WebRtcLocalOffer offer;
            try
            {
                offer = await call.current.Connection.CreateOfferAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new CallException(CallFailure.InvalidState, "The offer could not be written: " + ex.Message);
            }

            call.current.PendingOfferId = offer.OfferId;
            call.LocalDescription = Describe(call.current, offer.Description.Sdp);
            call.Voice.Route.CreateEndpoints(OfferFormat(options), canReceive: options.OfferAudio, canSend: options.OfferAudio);
            return call;
        }
        catch
        {
            await call.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Applies the peer's answer to an offer from <see cref="OfferAsync"/>; the call starts connecting.</summary>
    /// <param name="answer">The peer's answer. It need not name any section; a name it does give must be the offer's.</param>
    /// <param name="cancellationToken">A token that cancels applying it.</param>
    /// <exception cref="CallException">The answer was rejected, or names a section wrongly (<see cref="CallFailure.InvalidRequest"/>).</exception>
    public async Task AcceptAnswerAsync(WebRtcCallDescription answer, CancellationToken cancellationToken = default)
    {
        Require(answer);
        ThrowIfClosing();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ending);
        await EnterNegotiationAsync(linked.Token, cancellationToken).ConfigureAwait(false);
        try
        {
            if (current.PendingOfferId is not { } offerId || current.Answered)
            {
                throw new CallException(CallFailure.InvalidState, "No offer is waiting for an answer.");
            }

            CheckNames(answer, current.Sections);
            WebRtcSessionStatus status = await current.Connection.SetRemoteAnswerAsync(answer.Sdp, offerId, linked.Token).ConfigureAwait(false);
            if (status != WebRtcSessionStatus.Success)
            {
                throw new CallException(CallFailure.AnswerRejected, $"The answer was rejected ({status}).");
            }

            current.PendingOfferId = null;
            current.Answered = true;
            ReleaseRefusedRoles(current);
            RequireMedia(current, "answer");
            using (logger.BeginScope(new CallLogScope(Id)))
            {
                await ApplyMediaAsync(current).ConfigureAwait(false);
            }

            CallAudioState state = Audio.State;
            WebRtcLog.Negotiated(logger, Id, state.CanReceive, state.CanSend);
            StartConnecting();
        }
        finally
        {
            negotiation.Release();
        }
    }

    /// <summary>
    /// Answers a later offer from the peer, also one that arrives before the call connected. New ICE credentials (an ICE
    /// restart) move the call to a new path while media keeps flowing on the old one; other changes, such as a camera turned
    /// on or off, a screen share, or audio added to a video call, apply to the running call.
    /// </summary>
    /// <param name="offer">The offer, with what it names its sections; it may leave out the names it gave before.</param>
    /// <param name="cancellationToken">A token that cancels answering.</param>
    /// <returns>The answer to send back.</returns>
    /// <exception cref="CallException">
    /// The offer was rejected, or it names its sections wrongly (<see cref="CallFailure.InvalidRequest"/>,
    /// <see cref="WebRtcCallDescription"/>); then nothing of the call has changed.
    /// </exception>
    public async Task<WebRtcCallDescription> RenegotiateAsync(WebRtcCallDescription offer, CancellationToken cancellationToken = default)
    {
        Require(offer);
        ThrowIfClosing();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ending);
        await EnterNegotiationAsync(linked.Token, cancellationToken).ConfigureAwait(false);
        try
        {
            // A peer that returned negotiates for the connection it returned with.
            Line line = returning ?? current;
            if (!line.Answered)
            {
                throw new CallException(CallFailure.InvalidState, "Renegotiation follows the first exchange of descriptions.");
            }

            // Checked before anything of the offer is applied: a refused one changes nothing.
            CheckNames(offer, line.Sections);
            WebRtcRemoteOfferResult result;
            try
            {
                result = await line.Connection.SetRemoteOfferAsync(offer.Sdp, linked.Token).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                throw new CallException(CallFailure.InvalidState, "The call ended or the ICE restart could not begin.");
            }

            if (result.Status != WebRtcSessionStatus.Success)
            {
                throw new CallException(CallFailure.OfferRejected, $"The offer was rejected ({result.Status}).");
            }

            if (result.IceRestart)
            {
                // The state stays: Connected while the old path answers, and Disconnected from when it does not until one does.
                WebRtcLog.IceRestartStarted(logger, Id);
            }

            TakeRoles(line, result.Added, offer.Sections);
            WebRtcSessionDescription answer;
            try
            {
                answer = await line.Connection.CreateAnswerAsync(linked.Token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new CallException(CallFailure.NoCommonCodec, "The renegotiated offer could not be answered: " + ex.Message);
            }

            ReleaseRefusedRoles(line);
            RequireMedia(line, "renegotiated offer");
            if (ReferenceEquals(line, current))
            {
                using (logger.BeginScope(new CallLogScope(Id)))
                {
                    await ApplyMediaAsync(line).ConfigureAwait(false);
                }
            }

            WebRtcCallDescription described = Describe(line, answer.Sdp);
            LocalDescription = described;
            CallAudioState state = Audio.State;
            WebRtcLog.Renegotiated(logger, Id, state.CanReceive, state.CanSend);
            return described;
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The call ended while the offer waited for an ICE restart still running, or was being answered.
            throw new CallException(CallFailure.InvalidState, "The call ended.");
        }
        finally
        {
            negotiation.Release();
        }
    }

    // The connection is over while the call waits: only a new one brings its peer back.
    internal bool ConnectionIsOver => current.Over;

    /// <summary>Gets whether the call was connected and has not ended, so that its peer can return to it (<see cref="ReturnAsync"/>).</summary>
    public bool CanReturn => current.Running && !IsClosing && State is not (CallState.Failed or CallState.Closed);

    /// <summary>
    /// Answers the offer of a peer that lost its connection to this call and comes back with a new one: a browser that was
    /// without a network, or whose connection broke. The call goes on: its endpoints, its running playbacks, its handler and a bridge
    /// it is in stay. Its media moves to the new connection once that is connected; until then it stays where it is, so an offer
    /// that is refused, or a connection that fails, changes nothing.
    /// <para>
    /// Whoever passes an offer here has made sure that it is the same peer. A peer may return while its old connection still
    /// answers, and a later return takes the place of one under way.
    /// </para>
    /// </summary>
    /// <param name="offer">The first offer of the new connection, with what it names its sections.</param>
    /// <param name="cancellationToken">A token that cancels answering.</param>
    /// <returns>The answer to send back.</returns>
    /// <exception cref="CallException">
    /// The offer was rejected, or the call cannot be returned to (<see cref="CallFailure.InvalidState"/>,
    /// <see cref="CanReturn"/>); then nothing of the call has changed.
    /// </exception>
    public async Task<WebRtcCallDescription> ReturnAsync(WebRtcCallDescription offer, CancellationToken cancellationToken = default)
    {
        Require(offer);
        CheckNewCallNames(offer);
        if (!CanReturn)
        {
            throw new CallException(CallFailure.InvalidState, "The call was not connected, or it ended.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ending);
        Line? line = null;
        try
        {
            line = new Line(await ConnectionAsync(options, Id, OnMediaHeldAsync, logger, linked.Token).ConfigureAwait(false), ending);
            await EnterNegotiationAsync(linked.Token, cancellationToken).ConfigureAwait(false);
            Line? overtaken;
            WebRtcCallDescription described;
            try
            {
                WebRtcSessionDescription answer = await TakeFirstOfferAsync(line, offer, linked.Token).ConfigureAwait(false);
                described = Describe(line, answer.Sdp);
                overtaken = returning;
                returning = line;
                LocalDescription = described;
                OpenControl(line);
                line.Connecting = RunReturnedAsync(line);
            }
            finally
            {
                negotiation.Release();
            }

            WebRtcLog.CallReturning(logger, Id);
            overtaken?.Cancel();
            return described;
        }
        catch (Exception exception)
        {
            if (line is not null && !ReferenceEquals(returning, line) && !ReferenceEquals(current, line))
            {
                await line.DisposeAsync().ConfigureAwait(false);
            }

            if (exception is OperationCanceledException && ending.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new CallException(CallFailure.InvalidState, "The call ended.");
            }

            throw;
        }
    }

    // Connects the connection of a peer that returned, moves the call to it, and follows it from then on.
    private async Task RunReturnedAsync(Line line)
    {
        using IDisposable? scope = logger.BeginScope(new CallLogScope(Id));
        Line? left = null;
        try
        {
            await line.Connection.WaitForConnectedAsync(line.Ending).ConfigureAwait(false);
            LogIceConnected(line.Connection);
            await negotiation.WaitAsync(line.Ending).ConfigureAwait(false);
            try
            {
                if (stopped || !ReferenceEquals(returning, line))
                {
                    return;
                }

                // The playbacks take back what the old connection has not sent, and go on with the new one.
                await HoldPlaybacksAsync(held: true).ConfigureAwait(false);
                left = current;
                left.Cancel();
                current = line;
                returning = null;
                line.Running = true;
                SetTransport(line.Connection.Transport);
                CaptureTimeline.ResetRemote();
                await ApplyMediaAsync(line).ConfigureAwait(false);
            }
            finally
            {
                negotiation.Release();
            }
        }
        catch (Exception exception) when (left is null && exception is OperationCanceledException or WebRtcPeerConnectionException or ObjectDisposedException)
        {
            // Overtaken by a later return, the end of the call, or a connection that did not come about: the call waits on.
            if (exception is WebRtcPeerConnectionException)
            {
                WebRtcLog.ReturnFailed(logger, Id, exception);
            }
        }
        catch (Exception exception) when (exception is CallException or InvalidOperationException)
        {
            Fail(exception is CallException { Reason: var reason } ? reason : CallFailure.NoCommonCodec, exception.Message);
        }
        finally
        {
            if (left is null)
            {
                await ForgetReturnAsync(line).ConfigureAwait(false);
            }

            line.Settle();
        }

        if (left is null)
        {
            return;
        }

        Voice.Route.OpenOutbound();
        Transition(CallState.Connected);
        await HoldPlaybacksAsync(held: false).ConfigureAwait(false);
        WebRtcLog.CallReturned(logger, Id);

        await left.Connecting.ConfigureAwait(false);
        await left.DisposeAsync().ConfigureAwait(false);
        await WatchAsync(line, line.Ending).ConfigureAwait(false);
    }

    private async Task ForgetReturnAsync(Line line)
    {
        line.Cancel();
        await negotiation.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        if (ReferenceEquals(returning, line))
        {
            returning = null;
        }

        negotiation.Release();
        await line.DisposeAsync().ConfigureAwait(false);
    }

    // The connection is over and the call is not: its peer may return until the time is up. A return under way then has its own.
    private async Task WaitForReturnAsync(Line line, TimeSpan time)
    {
        line.Over = true;
        Transition(CallState.Disconnected);
        WebRtcLog.WaitingForReturn(logger, Id, time.TotalSeconds);
        await Task.Delay(time, line.Ending).ConfigureAwait(false);
        while (returning is { } late)
        {
            await late.Settled.WaitAsync(line.Ending).ConfigureAwait(false);
        }

        line.Ending.ThrowIfCancellationRequested();
        Fail(CallFailure.IceFailed, "The peer did not come back.");
    }

    // Takes the negotiation lock, which closing takes too: nothing starts a pipeline once it has disposed them.
    private async Task EnterNegotiationAsync(CancellationToken linked, CancellationToken callers)
    {
        try
        {
            await negotiation.WaitAsync(linked).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested && !callers.IsCancellationRequested)
        {
            throw new CallException(CallFailure.InvalidState, "The call ended.");
        }

        if (stopped || IsClosing)
        {
            negotiation.Release();
            throw new CallException(CallFailure.InvalidState, "The call ended.");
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
        await (returning ?? current).Connection.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = candidate, SdpMid = sdpMid }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops media, closes the peer connection (releasing its TURN allocations), and closes the socket.</summary>
    protected override async ValueTask OnClosingAsync()
    {
        // Closing runs on whichever flow ended the call; the audio pipeline's final events still name the call.
        using IDisposable? scope = logger.BeginScope(new CallLogScope(Id));
        await lifetime.CancelAsync().ConfigureAwait(false);
        await EndTasksAsync().ConfigureAwait(false);

        // Under the negotiation lock, so that no exchange under way starts a pipeline after these are disposed.
        await negotiation.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            stopped = true;
            if (camera is not null)
            {
                await camera.DisposeAsync().ConfigureAwait(false);
                await screen!.DisposeAsync().ConfigureAwait(false);
            }

            foreach (RtpAudioChannel channel in AudioChannels)
            {
                if (channel.Pipeline is { } audio)
                {
                    await audio.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            negotiation.Release();
        }

        // Again: a return that was being answered as the call closed came after the first time.
        await EndTasksAsync().ConfigureAwait(false);
        foreach (Line? line in new[] { current, returning })
        {
            if (line is not null)
            {
                await line.DisposeAsync().ConfigureAwait(false);
            }
        }

        lifetime.Dispose();
    }

    private async Task EndTasksAsync()
    {
        foreach (Line? line in new[] { current, returning })
        {
            if (line is null)
            {
                continue;
            }

            try
            {
                await line.Connecting.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            await line.Control.ConfigureAwait(false);
        }
    }

    /// <summary>Creates a random call id, such as <c>pc_3f9a0c51d2e87b46</c>.</summary>
    public static string NewId() => "pc_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private static async Task<WebRtcCall> CreateAsync(string? id, CallDirection direction, CallIdentity identity, WebRtcCallOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Dtls);
        options.Video?.Validate();
        if (!options.Codecs.Any(codec => codec.IsAvailable()))
        {
            throw new ArgumentException("At least one available codec is required.", nameof(options));
        }

        // Media options are checked here, where a bad value is the caller's mistake, rather than when
        // the session starts after ICE, where it would read as a failed connection.
        ValidateMediaOptions(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.GatheringTimeout, TimeSpan.Zero, "options.GatheringTimeout");

        if (options.ReturnTimeout is { } returns)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(returns, options.ReconnectTimeout, "options.ReturnTimeout");
        }

        string callId = id ?? NewId();
        ILoggerFactory loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        ILogger logger = loggerFactory.CreateLogger(WebRtcLog.CallCategory);
        WebRtcCall? created = null;
        WebRtcPeerConnection connection = await ConnectionAsync(
            options,
            callId,
            (own, held) => Volatile.Read(ref created)?.OnMediaHeldAsync(own, held) ?? ValueTask.CompletedTask,
            logger,
            cancellationToken).ConfigureAwait(false);
        var call = new WebRtcCall(callId, direction, identity, options, connection, loggerFactory, logger);
        Volatile.Write(ref created, call);
        return call;
    }

    // A connection with its candidates gathered. mediaHeld is told as the path falls silent and answers again.
    private static async Task<WebRtcPeerConnection> ConnectionAsync(
        WebRtcCallOptions options,
        string callId,
        Func<WebRtcPeerConnection, bool, ValueTask> mediaHeld,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        WebRtcPeerConnection? connection = null;
        try
        {
            connection = WebRtcPeerConnection.Create(new WebRtcPeerConnectionOptions
            {
                Dtls = options.Dtls,
                Srtp = SrtpProtectors.Instance,
                Codecs = new RtpCodecCapabilities { Audio = AudioCapabilities(options), Video = VideoCapabilities(options.Video, screen: false) },
                FormatRules = AudioSdpFormatRules.WithRtx.With(VideoSdpFormatRules.Default),

                // A browser keeps the lips in step only once it has sender reports of both streams: a call with video reports
                // each within its first second (design V-S5 section 5.1).
                Transport = new WebRtcTransportOptions { Rtcp = new RtpRtcpOptions { Interval = options.RtcpInterval, ReducedMinimum = options.Video is not null } },
                Certificate = options.Certificate,
                SrtpProfiles = options.SrtpProfiles,
                BindAddress = options.BindAddress,
                Ports = options.Ports,
                AdvertisedAddress = options.AdvertisedAddress,
                IceServers = options.IceServers,
                IcePolicy = options.IcePolicy,
                IceTcp = options.IceTcp,
                GatheringTimeout = options.GatheringTimeout,

                // A browser without a network: the call waits for it and sends it nothing meanwhile (design V-S8 section 5.4).
                ReconnectTimeout = options.ReconnectTimeout,
                HoldMediaWhilePathSilent = true,
                ReplaceRunningRestart = true,
                MediaHeldChanged = held => Volatile.Read(ref connection) is { } own ? mediaHeld(own, held) : ValueTask.CompletedTask,
                LoggerFactory = options.LoggerFactory,

                // A call with video has a data channel for receive requests (design V-S6 section 7.1); an audio call has none.
                EnableDataChannelSection = options.Video is { Codecs.Capabilities.Count: > 0 },
                DataChannelSectionRequiresVideo = true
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

        return connection;
    }

    // A connection that no longer carries the call says nothing about its playbacks.
    private ValueTask OnMediaHeldAsync(WebRtcPeerConnection connection, bool held) =>
        ReferenceEquals(current.Connection, connection) ? HoldPlaybacksAsync(held) : ValueTask.CompletedTask;

    /// <summary>Applies the peer's offer and answers it.</summary>
    private async Task AnswerOfferAsync(WebRtcCallDescription offer, CancellationToken cancellationToken)
    {
        await negotiation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            WebRtcSessionDescription answer = await TakeFirstOfferAsync(current, offer, cancellationToken).ConfigureAwait(false);
            await ApplyMediaAsync(current).ConfigureAwait(false);
            LocalDescription = Describe(current, answer.Sdp);
            CallAudioState state = Audio.State;
            WebRtcLog.Negotiated(logger, Id, state.CanReceive, state.CanSend);
        }
        finally
        {
            negotiation.Release();
        }
    }

    // The first exchange of a connection: the sections of the offer take their roles and are answered. Under the negotiation lock.
    private async Task<WebRtcSessionDescription> TakeFirstOfferAsync(Line line, WebRtcCallDescription offer, CancellationToken cancellationToken)
    {
        WebRtcRemoteOfferResult result = await line.Connection.SetRemoteOfferAsync(offer.Sdp, cancellationToken).ConfigureAwait(false);
        if (result.Status != WebRtcSessionStatus.Success)
        {
            throw new CallException(CallFailure.OfferRejected, $"The offer was rejected ({result.Status}).");
        }

        TakeRoles(line, result.Added, offer.Sections);
        if (!line.Sections.Exists(section => IsServed(section.Role) && section.Transceiver.CanAccept))
        {
            throw new CallException(CallFailure.NoCommonCodec, "The offer has no audio or video section with a codec this call accepts.");
        }

        WebRtcSessionDescription answer;
        try
        {
            answer = await line.Connection.CreateAnswerAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new CallException(CallFailure.OfferRejected, "The offer could not be answered: " + ex.Message);
        }

        ReleaseRefusedRoles(line);
        RequireMedia(line, "offer");
        line.Answered = true;
        return answer;
    }

    // A call this side offers: its sections, with the roles they have for the life of the call.
    private void AddOfferedSections(Line line)
    {
        if (options.OfferAudio)
        {
            Add(RtpMediaKind.Audio, SectionRole.Audio);
        }

        if (camera is not null)
        {
            Add(RtpMediaKind.Video, SectionRole.Camera);
            Add(RtpMediaKind.Video, SectionRole.Screen);
        }

        if (screenSound is not null)
        {
            Add(RtpMediaKind.Audio, SectionRole.ScreenAudio);
        }

        media = (options.OfferAudio ? CallMediaKinds.Audio : CallMediaKinds.None) | (camera is not null ? CallMediaKinds.Video : CallMediaKinds.None);

        void Add(RtpMediaKind kind, SectionRole role)
        {
            var section = new Section(line.Connection.AddTransceiver(new WebRtcTransceiverInit { Kind = kind, Direction = SdpMediaDirection.SendRecv }), role);
            line.Sections.Add(section);
            Serve(section);
        }
    }

    // Gives the sections of a remote offer their roles (design V-S8 section 3.2), once, when they first appear. It is the one
    // place that does; it runs before the answer, which the direction and the stream it sets go into. The names were checked.
    private void TakeRoles(Line line, IReadOnlyList<WebRtcTransceiver> added, IReadOnlyDictionary<string, WebRtcSectionKind> names)
    {
        // A section the offer shows as stopped gives its role back before the new ones are taken: a page may stop its
        // microphone and add another in one offer, and Chrome puts a new audio section into the place of a stopped video one.
        line.Sections.RemoveAll(section => section.Transceiver.IsStopped);

        // The named ones first: an unnamed section is the voice or the camera only if no living section is named so.
        foreach (bool named in (ReadOnlySpan<bool>)[true, false])
        {
            foreach (WebRtcTransceiver transceiver in added)
            {
                if ((transceiver.IsStopped && transceiver.RejectionReason == WebRtcRejectionReason.None) ||
                    names.TryGetValue(transceiver.Mid, out WebRtcSectionKind kind) != named)
                {
                    continue;
                }

                SectionRole unnamed = transceiver.Kind == RtpMediaKind.Audio ? SectionRole.Audio : SectionRole.Camera;
                SectionRole role = named ? RoleOf(kind)
                    : transceiver.CanAccept && !line.Sections.Exists(section => section.Role == unnamed) ? unnamed
                    : SectionRole.None;
                var taken = new Section(transceiver, role);
                line.Sections.Add(taken);
                if (transceiver.CanAccept)
                {
                    Serve(taken);
                }
            }
        }
    }

    private static SectionRole RoleOf(WebRtcSectionKind kind) => kind switch
    {
        WebRtcSectionKind.Voice => SectionRole.Audio,
        WebRtcSectionKind.Camera => SectionRole.Camera,
        WebRtcSectionKind.Screen => SectionRole.Screen,
        _ => SectionRole.ScreenAudio
    };

    private static void Require(WebRtcCallDescription description)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(description.Sdp, "description.Sdp");
        ArgumentNullException.ThrowIfNull(description.Sections, "description.Sections");
    }

    /// <summary>
    /// Refuses a description of a new call that names its sections wrongly, before anything is done with it (the endpoint ends
    /// no running call for one).
    /// </summary>
    internal static void CheckNewCallNames(WebRtcCallDescription description) => CheckNames(description, []);

    // The rules of the names (design V-S8 section 3.2), against the sections that hold a role. It changes nothing.
    private static void CheckNames(WebRtcCallDescription description, IReadOnlyList<Section> known)
    {
        // An SDP that does not parse is refused by the connection, for what is wrong with it.
        if (description.Sections.Count == 0 || new SdpParser().TryParse(description.Sdp, out SdpSessionDescription parsed) != SdpStatus.Success)
        {
            return;
        }

        var offered = new Dictionary<string, (SdpMediaKind Kind, bool Living)>(StringComparer.Ordinal);
        foreach (SdpMediaSection section in parsed.MediaSections.Span)
        {
            if (section.Mid is { } mid)
            {
                offered[mid] = (section.Kind, section.Port != 0 || HasAttribute(section, "bundle-only"));
            }
        }

        var taken = new HashSet<SectionRole>();
        foreach (Section section in known)
        {
            if (section.Role != SectionRole.None && offered.TryGetValue(section.Transceiver.Mid, out (SdpMediaKind Kind, bool Living) now) && now.Living)
            {
                if (description.Sections.TryGetValue(section.Transceiver.Mid, out WebRtcSectionKind renamed) && RoleOf(renamed) != section.Role)
                {
                    throw Misnamed($"Section '{section.Transceiver.Mid}' already has another name.");
                }

                taken.Add(section.Role);
            }
        }

        foreach ((string mid, WebRtcSectionKind kind) in description.Sections)
        {
            if (!Enum.IsDefined(kind))
            {
                throw Misnamed($"Section '{mid}' has a name that is not one.");
            }

            if (!offered.TryGetValue(mid, out (SdpMediaKind Kind, bool Living) section))
            {
                throw Misnamed($"The description has no section '{mid}'.");
            }

            bool audio = kind is WebRtcSectionKind.Voice or WebRtcSectionKind.ScreenAudio;
            if (section.Kind != (audio ? SdpMediaKind.Audio : SdpMediaKind.Video))
            {
                throw Misnamed($"Section '{mid}' is not {(audio ? "audio" : "video")}.");
            }

            // A name counts when its mid first appears.
            if (section.Living && !known.Any(existing => existing.Transceiver.Mid == mid) && !taken.Add(RoleOf(kind)))
            {
                throw Misnamed($"Two living sections have the name of section '{mid}'.");
            }
        }

        static bool HasAttribute(in SdpMediaSection section, string name)
        {
            foreach (SdpAttribute attribute in section.Attributes.Span)
            {
                if (attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        static CallException Misnamed(string message) => new(CallFailure.InvalidRequest, message);
    }

    // The local description with the names of the sections that hold a role.
    private static WebRtcCallDescription Describe(Line line, string sdp)
    {
        var names = new Dictionary<string, WebRtcSectionKind>(StringComparer.Ordinal);
        foreach (Section section in line.Sections)
        {
            if (section.Role != SectionRole.None)
            {
                names[section.Transceiver.Mid] = section.Role switch
                {
                    SectionRole.Audio => WebRtcSectionKind.Voice,
                    SectionRole.Camera => WebRtcSectionKind.Camera,
                    SectionRole.Screen => WebRtcSectionKind.Screen,
                    _ => WebRtcSectionKind.ScreenAudio
                };
            }
        }

        return new WebRtcCallDescription { Sdp = sdp, Sections = names };
    }

    // A section HPD refused gives its role back after the exchange, so that in an offer with a refused camera and a screen,
    // the screen is still the screen.
    private static void ReleaseRefusedRoles(Line line) =>
        line.Sections.RemoveAll(section => section.Transceiver.IsStopped || section.Transceiver.RejectionReason != WebRtcRejectionReason.None);

    private bool IsServed(SectionRole role) =>
        role == SectionRole.Audio ||
        (camera is not null && role is SectionRole.Camera or SectionRole.Screen) ||
        (screenSound is not null && role == SectionRole.ScreenAudio);

    // Sets what the call wants of a section it carries media on; any other stays inactive.
    private void Serve(Section section)
    {
        if (!IsServed(section.Role))
        {
            return;
        }

        WebRtcTransceiver transceiver = section.Transceiver;
        transceiver.Direction = SdpMediaDirection.SendRecv;

        // A browser keeps in step what shares a stream: the voice and the camera do, the screen and its sound have their own,
        // one sound and one picture, since Chrome keeps in step only the first pair of a stream. A call without video has
        // nothing to keep in step and states no stream.
        if (camera is not null)
        {
            transceiver.SetStreams([section.Role is SectionRole.Screen or SectionRole.ScreenAudio ? screenStream : mediaStream]);
        }

        // The voice first on a bad path, then the screen and its sound, then the camera (design V-S8 section 3.2); the video
        // channels set the priority of their own senders.
        if (section.Role == SectionRole.Audio)
        {
            transceiver.Sender.UpdateEncodings(static encoding => encoding with { Priority = RtpPriority.High });
        }
        else if (section.Role == SectionRole.ScreenAudio)
        {
            transceiver.Sender.UpdateEncodings(static encoding => encoding with { Priority = RtpPriority.Medium });
            transceiver.SetFormatParameters("audio/opus", screenSoundParameters);
        }
        else if (section.Role == SectionRole.Screen && VideoCapabilities(options.Video, screen: true) is { Count: > 0 } ordered)
        {
            transceiver.SetCodecPreferences(ordered);
        }
    }

    private static Section? Live(Line line, SectionRole role) =>
        line.Sections.Find(section => section.Role == role && section.Transceiver.Negotiation is not null);

    private void RequireMedia(Line line, string description)
    {
        if (Live(line, SectionRole.Audio) is null && (camera is null || (Live(line, SectionRole.Camera) is null && Live(line, SectionRole.Screen) is null)))
        {
            throw new CallException(CallFailure.NoCommonCodec, $"The {description} has no audio or video section this call can take.");
        }
    }

    // Brings the call's media in step with the latest exchange. Called with the negotiation lock held; the transport already
    // has the exchange's parameters, which the peer connection applied with the descriptions.
    private async Task ApplyMediaAsync(Line line)
    {
        Section? audio = Live(line, SectionRole.Audio);
        RtpAudioMediaMap? next = audio is null ? null : AudioMap(audio) ?? throw new CallException(CallFailure.NoCommonCodec, "The negotiated audio has no usable codec.");

        // Screen sound with no usable codec carries nothing; the call goes on without it.
        Section? sound = screenSound is null ? null : Live(line, SectionRole.ScreenAudio);
        RtpAudioMediaMap? soundMap = sound is null ? null : AudioMap(sound);
        sound = soundMap is null ? null : sound;
        Section? video = camera is null ? null : Live(line, SectionRole.Camera);
        Section? shared = camera is null ? null : Live(line, SectionRole.Screen);
        media = (audio is null ? CallMediaKinds.None : CallMediaKinds.Audio) |
            (video is null && shared is null ? CallMediaKinds.None : CallMediaKinds.Video);
        if (Voice.Route.Format is null)
        {
            Voice.Route.CreateEndpoints(next is null ? OfferFormat(options) : EndpointFormat(next), next?.CanReceive ?? false, next?.CanSend ?? false);
        }

        if (camera is not null)
        {
            await UpdateAsync(camera, video).ConfigureAwait(false);
            await UpdateAsync(screen!, shared).ConfigureAwait(false);
        }

        if (line.Running)
        {
            await RunAudioAsync(voice, audio, next).ConfigureAwait(false);
        }

        if (audio is not null)
        {
            audio.AudioMap = next;
        }

        Voice.Route.SetDirections(next?.CanReceive ?? false, next?.CanSend ?? false);

        // After the voice, so that nothing about the screen's sound can keep the voice from its own.
        if (screenSound is not null)
        {
            if (sound is not null)
            {
                sound.AudioMap = soundMap;
            }

            if (line.Running && !await TryRunScreenSoundAsync(sound, soundMap).ConfigureAwait(false))
            {
                soundMap = null;
            }

            screenSound.Channel.Route.SetDirections(soundMap?.CanReceive ?? false, soundMap?.CanSend ?? false);
        }
    }

    private static Task UpdateAsync(RtpVideoChannel channel, Section? section) =>
        section is not null && VideoMap(section) is { } map
            ? channel.UpdateAsync((map, section.Transceiver.Sender), (map, section.Transceiver.Receiver))
            : channel.UpdateAsync(null, null);

    // The audio pipeline of an audio's section: started when a negotiation first has it, updated while the section stays, and
    // disposed with it.
    private async Task RunAudioAsync(AudioRun run, Section? section, RtpAudioMediaMap? next)
    {
        if (run.Section is not null && !ReferenceEquals(run.Section, section))
        {
            await StopAudioAsync(run).ConfigureAwait(false);
        }

        if (section is null)
        {
            return;
        }

        if (run.Section is not null)
        {
            if (run.Channel.Pipeline!.UpdateMediaMap(next!))
            {
                run.Channel.UpdatePipeline(run.Channel.Pipeline);
                return;
            }

            if (run.Role == SectionRole.Audio)
            {
                throw new CallException(CallFailure.RenegotiationRejected, "The offer changes the sending codec, which needs a new call.");
            }

            // The screen's sound has no call to lose over it: its pipeline is replaced, on the same endpoints.
            await StopAudioAsync(run).ConfigureAwait(false);
        }

        StartAudio(run, section, next!);
    }

    private static async Task StopAudioAsync(AudioRun run)
    {
        run.Section = null;
        if (run.Channel.DetachPipeline() is { } old)
        {
            await old.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The screen's sound failing to start leaves the call as it is, without it.
    private async Task<bool> TryRunScreenSoundAsync(Section? section, RtpAudioMediaMap? next)
    {
        try
        {
            await RunAudioAsync(screenSound!, section, next).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            WebRtcLog.ScreenSoundFailed(logger, Id, exception);
            await StopAudioAsync(screenSound!).ConfigureAwait(false);
            return false;
        }
    }

    private void StartAudio(AudioRun run, Section section, RtpAudioMediaMap map)
    {
        bool callers = run.Role == SectionRole.Audio;
        AudioPipeline started = AudioPipeline.Start(new AudioPipelineOptions
        {
            Sender = section.Transceiver.Sender,
            Receivers = [section.Transceiver.Receiver],
            MediaMap = map,
            Codecs = RtpAudioCodec.Combine(options.Codecs),
            Encoding = run.Encoding,
            InboundAudioSink = run.Channel.InboundSink,
            JitterBuffer = options.JitterBuffer,
            Scheduling = options.Scheduling,
            Dtmf = options.Dtmf,

            // Phone keys are the caller's: none are read from the sound of a screen.
            TelephoneEventReceived = callers ? TelephoneEventHandler : null,
            CaptureTimeline = CaptureTimeline,
            LoggerFactory = loggerFactory
        });
        run.Section = section;
        run.Channel.UpdatePipeline(started);
        if (!callers)
        {
            run.Channel.Route.OpenOutbound();
        }
    }

    /// <summary>Builds the audio map of a section's latest negotiation (RFC 3264 section 6.1: receive with the local section, send with the remote one), or null when it has no usable codec.</summary>
    private static RtpAudioMediaMap? AudioMap(Section section)
    {
        WebRtcTransceiverNegotiation negotiated = section.Transceiver.Negotiation!;
        return RtpAudioMediaMap.TryCreate(
                RtpAudioMediaMapSide.FromSdp(negotiated.LocalSection),
                RtpAudioMediaMapSide.FromSdp(negotiated.RemoteSection),
                negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
                negotiated.Direction,
                section.Transceiver.Mid,
                negotiated.Generation,
                section.AudioMap,
                out RtpAudioMediaMap? created) == RtpAudioMediaMapStatus.Success
            ? created
            : null;
    }

    // The video map of a section's latest negotiation, or null when it shares no format: the section then carries no video.
    private static RtpVideoMediaMap? VideoMap(Section section)
    {
        WebRtcTransceiverNegotiation negotiated = section.Transceiver.Negotiation!;
        RtpVideoMediaMap? created = RtpVideoChannel.CreateMediaMap(
            negotiated.LocalSection,
            negotiated.RemoteSection,
            negotiated.LocalRole == WebRtcNegotiationRole.Answerer,
            negotiated.Direction,
            section.Transceiver.Mid,
            negotiated.Generation,
            section.VideoMap);
        section.VideoMap = created ?? section.VideoMap;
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

    // The format of the screen's sound, fixed before any negotiation: stereo as Opus decodes it, which carries it; a call
    // without Opus has the voice's.
    private static AudioFormat ScreenSoundFormat(WebRtcCallOptions options) =>
        options.Codecs.Any(codec => codec.RtpMap.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase) && codec.IsAvailable())
            ? new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48000, ChannelCount = 2 }
            : OfferFormat(options);

    /// <summary>The PCM format of a negotiated map's codec, as it decodes.</summary>
    private static AudioFormat EndpointFormat(RtpAudioMediaMap negotiated)
    {
        RtpAudioFormatBinding binding = negotiated.PrimaryFormat;
        return new AudioFormat
        {
            SampleFormat = AudioSampleFormat.Pcm16,
            SampleRate = binding.EncodedFormat.SampleRate,
            ChannelCount = binding.EncodedFormat.ChannelCount
        };
    }

    // While the path is silent the playbacks of every audio wait, as on a held SIP call: what they queued is taken back before
    // the transport holds its RTP, and they go on once it may leave again.
    private async ValueTask HoldPlaybacksAsync(bool held)
    {
        foreach (RtpAudioChannel channel in AudioChannels)
        {
            if (held)
            {
                await channel.Route.PauseForCallKindAsync(ending).ConfigureAwait(false);
            }
            else
            {
                channel.Route.ResumeForCallKind();
            }
        }
    }

    private void StartConnecting()
    {
        Transition(CallState.Connecting);
        current.Connecting = RunAsync(current, current.Ending);
    }

    /// <summary>
    /// Follows the peer connection: once it is keyed, starts the media pipelines of the latest exchange; then maps
    /// consent and ICE restarts to the call's states.
    /// </summary>
    private async Task RunAsync(Line line, CancellationToken cancellationToken)
    {
        // Everything the call and its audio pipeline log from here on carries the call id and route, including the
        // pipeline's own loops, which start inside this scope.
        using IDisposable? scope = logger.BeginScope(new CallLogScope(Id));
        try
        {
            await line.Connection.WaitForConnectedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (WebRtcPeerConnectionException ex) when (ex.Failure == WebRtcPeerConnectionFailure.DtlsFailed)
        {
            LogIceConnected(line.Connection);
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

        LogIceConnected(line.Connection);
        try
        {
            await negotiation.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            CaptureTimeline.Connected();
            SetTransport(line.Connection.Transport);
            line.Running = true;
            Section? audio = Live(line, SectionRole.Audio);
            await RunAudioAsync(voice, audio, audio?.AudioMap).ConfigureAwait(false);
            if (screenSound is not null && Live(line, SectionRole.ScreenAudio) is { AudioMap: { } soundMap } sound &&
                !await TryRunScreenSoundAsync(sound, soundMap).ConfigureAwait(false))
            {
                screenSound.Channel.Route.SetDirections(canReceive: false, canSend: false);
            }

            camera?.Start();
            screen?.Start();
        }
        catch (InvalidOperationException ex)
        {
            // The sender's negotiated codec is not the media map's sending codec: the description and the map disagree.
            Fail(CallFailure.NoCommonCodec, ex.Message);
            return;
        }
        finally
        {
            negotiation.Release();
        }

        DtlsRole role = line.Connection.Handshake?.LocalRole ?? line.Connection.LocalDtlsRole ?? DtlsRole.Client;
        WebRtcLog.MediaStarted(logger, Id, role);
        Voice.Route.OpenOutbound();
        SetConnected();
        await WatchAsync(line, cancellationToken).ConfigureAwait(false);
    }

    private void LogIceConnected(WebRtcPeerConnection connection)
    {
        if (logger.IsEnabled(LogLevel.Debug) && connection.LocalEndPoint is { } local && connection.RemoteEndPoint is { } remote)
        {
            WebRtcLog.IceConnected(logger, Id, local, remote);
        }
    }

    /// <summary>Maps the connection's consent, DTLS close and circuit breaker events to Connected, Disconnected, Failed and a remote hang-up.</summary>
    private async Task WatchAsync(Line line, CancellationToken cancellationToken)
    {
        try
        {
            while (await line.Connection.ReadEventAsync(cancellationToken).ConfigureAwait(false) is { } next)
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
                        if (options.ReturnTimeout is { } timeout)
                        {
                            await WaitForReturnAsync(line, timeout - options.ReconnectTimeout).ConfigureAwait(false);
                            return;
                        }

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
                        break;
                    case WebRtcPeerConnectionEventKind.IceRestartFailed:
                        // A failed restart leaves the call on its old path, which is still valid while consent holds.
                        if (!IsClosing)
                        {
                            WebRtcLog.IceRestartFailed(logger, Id);
                        }

                        break;
                    case WebRtcPeerConnectionEventKind.RemoteClosed:
                        // A fatal alert says that the connection broke, and a close while the peer is on its way back is of the one it
                        // leaves: neither is a goodbye (design V-S9 section 3.1).
                        if (options.ReturnTimeout is { } wait && (next.DtlsClose == SecureApplicationDataCloseKind.Alert || returning is not null))
                        {
                            await HoldPlaybacksAsync(held: true).ConfigureAwait(false);
                            line.Connection.Transport.SetMediaHeld(true);
                            await WaitForReturnAsync(line, wait).ConfigureAwait(false);
                            return;
                        }

                        // The peer closed DTLS (close_notify), as a closed browser tab does: a remote hang-up, not a failure.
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

    /// <summary>The video codecs a section offers and accepts, in its order: the factory's formats, H.264 in both packetization modes.</summary>
    private static List<RtpCodecCapability> VideoCapabilities(RtpVideoOptions? video, bool screen)
    {
        var codecs = new List<RtpCodecCapability>();
        foreach (VideoCodecCapability capability in video?.CapabilitiesInOrder(screen) ?? [])
        {
            foreach (SdpMediaFormat format in VideoSdpCapabilities.CreateFormats([capability], 96))
            {
                codecs.Add(new RtpCodecCapability
                {
                    Kind = RtpMediaKind.Video,
                    MimeType = "video/" + format.RtpMap.EncodingName,
                    ClockRate = format.RtpMap.ClockRate,
                    SdpFmtpLine = format.Fmtp,
                    CanEncode = capability.CanEncode,
                    CanDecode = capability.CanDecode,
                    RtcpFeedback = [.. format.RtcpFeedback.ToArray().Select(item => new RtpRtcpFeedback(item.Type, string.IsNullOrEmpty(item.Parameters) ? null : item.Parameters))]
                });
            }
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

    // What a section is for, for as long as it lives.
    private enum SectionRole
    {
        Audio,

        // The sound of a shared screen, never heard as the caller.
        ScreenAudio,
        Camera,
        Screen,

        // An unnamed section beside the voice or the camera: answered inactive.
        None
    }

    // One connection to the peer and what ends with it: its sections, the exchange that made them, and the tasks that follow it.
    private sealed class Line : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop;
        private int disposed;
        private bool over;
        private readonly TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Line(WebRtcPeerConnection connection, CancellationToken call)
        {
            Connection = connection;
            stop = CancellationTokenSource.CreateLinkedTokenSource(call);
            Ending = stop.Token;
        }

        public WebRtcPeerConnection Connection { get; }

        // Cancelled when the call ends or leaves this connection.
        public CancellationToken Ending { get; }

        // For a peer that returned: completes when the call has moved to this connection, or it came to nothing.
        public Task Settled => settled.Task;

        // Those that hold a role.
        public List<Section> Sections { get; } = [];

        // The offer of this side that waits for its answer.
        public long? PendingOfferId { get; set; }

        // Whether its first exchange of descriptions is complete.
        public bool Answered { get; set; }

        // Whether the call's media runs on it: it is connected, and its pipelines are started.
        public bool Running { get; set; }

        // Whether nothing more can come over it while the call waits for its peer.
        public bool Over { get => Volatile.Read(ref over); set => Volatile.Write(ref over, value); }

        // Connects it and follows it until it ends.
        public Task Connecting { get; set; } = Task.CompletedTask;

        // Serves its control channel.
        public Task Control { get; set; } = Task.CompletedTask;

        public void Cancel()
        {
            if (Volatile.Read(ref disposed) == 0)
            {
                stop.Cancel();
            }
        }

        public void Settle() => settled.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            await stop.CancelAsync().ConfigureAwait(false);
            await Control.ConfigureAwait(false);
            await Connection.DisposeAsync().ConfigureAwait(false);
            stop.Dispose();
        }
    }

    private sealed class Section(WebRtcTransceiver transceiver, SectionRole role)
    {
        public WebRtcTransceiver Transceiver { get; } = transceiver;

        public SectionRole Role { get; } = role;

        public RtpAudioMediaMap? AudioMap { get; set; }

        public RtpVideoMediaMap? VideoMap { get; set; }
    }

    // One audio of the call: what runs it, and the section its pipeline is on.
    private sealed class AudioRun(RtpAudioChannel channel, SectionRole role, AudioEncodingOptions encoding)
    {
        public RtpAudioChannel Channel { get; } = channel;

        public SectionRole Role { get; } = role;

        public AudioEncodingOptions Encoding { get; } = encoding;

        public Section? Section { get; set; }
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
