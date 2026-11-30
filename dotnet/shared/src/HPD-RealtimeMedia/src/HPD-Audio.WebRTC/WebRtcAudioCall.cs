#nullable enable

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Audio.WebRTC;

/// <summary>
/// Configures <see cref="WebRtcAudioCall"/>: the WebRTC half of the options, on top of the RTP and
/// call options every kind shares. A record, so ready-made defaults can be adjusted with
/// <c>with { ... }</c>.
/// </summary>
public sealed record WebRtcAudioCallOptions : RtpAudioCallOptions
{
    /// <summary>
    /// Gets the DTLS-SRTP handshake for a call in the given role. The role follows the SDP, so the
    /// factory can, for example, linger as a server to answer a retransmitted final flight.
    /// </summary>
    public required Func<DtlsRole, ISecureHandshake> Dtls { get; init; }

    /// <summary>Gets STUN and TURN servers.</summary>
    public ReadOnlyMemory<IceServerOptions> IceServers { get; init; }

    /// <summary>Gets which local candidates are gathered; <see cref="IceGatheringPolicy.RelayOnly"/> hides the host.</summary>
    public IceGatheringPolicy IcePolicy { get; init; } = IceGatheringPolicy.All;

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
    /// Gets the factory of the loggers of calls created with these options and of the <see cref="WebRtcAudioCallEndpoint"/>
    /// that admits them, or null for <see cref="NullLoggerFactory"/> (no logging). Calls log under
    /// <c>HPD.Audio.WebRTC.WebRtcAudioCall</c>, the endpoint under <c>HPD.Audio.WebRTC.WebRtcAudioCallEndpoint</c>, their
    /// media sessions under <c>HPD.Audio.Rtp.RtpAudioSession</c>, and candidate gathering under
    /// <c>HPD.Media.WebRTC.FullIceDatagramPathFactory</c>. Event ids are 5000-5199 for WebRTC and 5200-5399 for RTP.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }
}

/// <summary>
/// One WebRTC audio call, assembled from the HPD-RealtimeMedia primitives: ICE (with STUN and TURN),
/// offer/answer, DTLS-SRTP, RTP, RTCP, and the codecs. Answer a browser's offer with
/// <see cref="AnswerAsync"/>, or offer with <see cref="OfferAsync"/> and <see cref="AcceptAnswerAsync"/>;
/// a later offer from the peer, such as after <c>pc.restartIce()</c>, goes to <see cref="RenegotiateAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// The call connects in the background as soon as both descriptions are known. <see cref="InboundAudio"/>
/// and <see cref="OutboundAudio"/> exist from the start: inbound audio arrives once connected, and
/// outbound frames written before that are dropped. Await <see cref="WaitForConnectedAsync"/> to know
/// the outcome; failures carry an <see cref="AudioCallFailure"/>.
/// </para>
/// <para>
/// Local candidates are gathered before the description is written, so the description carries them
/// all and ends with end-of-candidates. Remote candidates may come in the description or later through
/// <see cref="AddRemoteCandidateAsync"/>. The primitives stay available for anything this does not cover,
/// and <see cref="RtpAudioCall.Session"/> exposes the running media session.
/// </para>
/// </remarks>
public sealed class WebRtcAudioCall : RtpAudioCall
{
    private readonly WebRtcAudioCallOptions options;
    private readonly FullIceDatagramPathFactory ice;
    private readonly WebRtcSessionState state = new(new WebRtcSessionStateOptions { SdpParser = new SdpParser() });
    private readonly X509Certificate2 certificate;
    private readonly bool ownsCertificate;
    private readonly IReadOnlyList<IceCandidate> localCandidates;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken ending;
    private readonly SemaphoreSlim negotiation = new(1, 1);
    private readonly ILoggerFactory loggerFactory;
    private readonly ILogger logger;
    private RtpAudioMediaMap? map;
    private string? pendingNegotiationId;
    private string remoteUfrag = string.Empty;
    private Task connectTask = Task.CompletedTask;

    private WebRtcAudioCall(
        string id,
        AudioCallDirection direction,
        AudioCallIdentity identity,
        WebRtcAudioCallOptions options,
        FullIceDatagramPathFactory ice,
        X509Certificate2 certificate,
        bool ownsCertificate,
        IReadOnlyList<IceCandidate> localCandidates,
        ILoggerFactory loggerFactory,
        ILogger logger)
        : base(id, direction, identity, options)
    {
        this.options = options;
        this.loggerFactory = loggerFactory;
        this.logger = logger;
        this.ice = ice;
        this.certificate = certificate;
        this.ownsCertificate = ownsCertificate;
        this.localCandidates = localCandidates;

        // Kept apart from the source, which closing disposes, so late waits still see the end.
        ending = lifetime.Token;
    }

    /// <summary>How long past <see cref="WebRtcAudioCallOptions.GatheringTimeout"/> the call waits for the factory to complete gathering.</summary>
    private static readonly TimeSpan GatheringGrace = TimeSpan.FromSeconds(1);

    /// <summary>The route name of WebRTC calls (<see cref="AudioCall.Route"/>).</summary>
    public const string RouteName = "webrtc";

    /// <summary>Gets the local description to send to the peer: the answer, or the offer.</summary>
    public string LocalDescription { get; private set; } = string.Empty;

    /// <summary>
    /// Answers a remote offer. The call starts connecting at once; send <see cref="LocalDescription"/>
    /// back to the peer. The call's <see cref="AudioCall.Direction"/> is <see cref="AudioCallDirection.Inbound"/>.
    /// </summary>
    /// <remarks>
    /// WebRTC signaling carries no identity, so the call knows its parties only from the application: pass the peer that
    /// offered, such as the authenticated user of the signaling request, as <paramref name="from"/>, and the party it
    /// called, when the application addresses calls to one, as <paramref name="to"/>. Both become the call's
    /// <see cref="AudioCall.From"/> and <see cref="AudioCall.To"/> and are fixed for its life.
    /// </remarks>
    /// <param name="offerSdp">The peer's offer.</param>
    /// <param name="options">The call options.</param>
    /// <param name="id">The call id, or null for a new random one.</param>
    /// <param name="from">The peer that offered (the caller), or null when the application does not know it.</param>
    /// <param name="to">The party the peer called, or null.</param>
    /// <param name="cancellationToken">A token that cancels answering.</param>
    /// <exception cref="AudioCallException">The offer was rejected or shares no codec.</exception>
    public static async Task<WebRtcAudioCall> AnswerAsync(
        string offerSdp,
        WebRtcAudioCallOptions options,
        string? id = null,
        AudioCallParty? from = null,
        AudioCallParty? to = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offerSdp);
        WebRtcAudioCall call = await CreateAsync(id, AudioCallDirection.Inbound, new AudioCallIdentity(RouteName, from, to), options, IceRole.Controlled, cancellationToken).ConfigureAwait(false);
        try
        {
            WebRtcMediaGeneration generation = call.ApplyRemoteOfferAndAnswer(offerSdp, previousMap: null);
            await call.ApplyRemoteIceAsync(generation, cancellationToken).ConfigureAwait(false);
            call.StartConnecting(generation);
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
    /// The call's <see cref="AudioCall.Direction"/> is <see cref="AudioCallDirection.Outbound"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="AudioCall.InboundAudio"/> and <see cref="AudioCall.OutboundAudio"/> exist from the offer on, in the format
    /// of the first available codec. The answer can only narrow what was offered: a different codec is converted at the
    /// call's edge, and an answer that sends or receives in one direction only completes the other direction's endpoint
    /// (<see cref="AudioCall.CanSendAudio"/>, <see cref="AudioCall.CanReceiveAudio"/>).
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
    public static async Task<WebRtcAudioCall> OfferAsync(
        WebRtcAudioCallOptions options,
        string? id = null,
        AudioCallParty? from = null,
        AudioCallParty? to = null,
        CancellationToken cancellationToken = default)
    {
        WebRtcAudioCall call = await CreateAsync(id, AudioCallDirection.Outbound, new AudioCallIdentity(RouteName, from, to), options, IceRole.Controlling, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!WebRtcSessionDescriptionBuilder.TryCreateOffer(call.DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription offer, out SdpStatus status))
            {
                throw new AudioCallException(AudioCallFailure.InvalidState, $"The offer could not be written ({status}).");
            }

            if (call.state.ApplyLocalOffer(offer, out string negotiationId) != WebRtcSessionStatus.Success)
            {
                throw new AudioCallException(AudioCallFailure.InvalidState, "The local offer was not accepted.");
            }

            call.pendingNegotiationId = negotiationId;
            call.LocalDescription = offer.Sdp;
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
            if (pendingNegotiationId is not { } negotiationId || Session is not null)
            {
                throw new AudioCallException(AudioCallFailure.InvalidState, "No offer is waiting for an answer.");
            }

            WebRtcSessionStatus status = state.ApplyRemoteAnswer(
                new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Answer, Sdp = answerSdp },
                negotiationId,
                out WebRtcMediaGeneration? generation);
            if (status != WebRtcSessionStatus.Success || generation is null)
            {
                throw new AudioCallException(AudioCallFailure.AnswerRejected, $"The answer was rejected ({status}).");
            }

            pendingNegotiationId = null;
            RtpAudioMediaMap negotiated = SetMap(generation, previousMap: null);
            WebRtcLog.Negotiated(logger, Id, negotiated.CanReceive, negotiated.CanSend);
            await ApplyRemoteIceAsync(generation, cancellationToken).ConfigureAwait(false);
            StartConnecting(generation);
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
        await negotiation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Session is not { } running)
            {
                throw new AudioCallException(AudioCallFailure.InvalidState, "Renegotiation needs a connected call.");
            }

            if (state.ApplyRemoteOffer(Offer(offerSdp), null, out WebRtcParsedSessionDescription offer) != WebRtcSessionStatus.Success)
            {
                throw new AudioCallException(AudioCallFailure.OfferRejected, "The offer was rejected.");
            }

            IceCredentials remote = offer.MediaDescriptions.Span[0].IceCredentials
                ?? throw new AudioCallException(AudioCallFailure.OfferRejected, "The offer has no ICE credentials.");
            if (remote.UsernameFragment != remoteUfrag)
            {
                // The answer needs the rotated local credentials, which exist once the restart has begun.
                // The wait also ends when the session never runs the restart (the call is closing) or
                // the restart throws before it begins, so a call disposed mid-restart cannot hang here.
                var rotated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bool started = false;
                Task<bool> moved = running.ReplacePathAsync(ct =>
                {
                    try
                    {
                        ValueTask<IDatagramPath> next = ice.RestartAsync(
                            new IceRestartRequest { RemoteCredentials = remote, RestartId = remote.UsernameFragment }, ct);
                        started = true;
                        return next;
                    }
                    finally
                    {
                        rotated.TrySetResult();
                    }
                }, ending).AsTask();
                _ = moved.ContinueWith(_ => rotated.TrySetResult(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                try
                {
                    await rotated.Task.WaitAsync(ending).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ending.IsCancellationRequested)
                {
                }

                if (!Volatile.Read(ref started) || IsClosing)
                {
                    _ = moved.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
                    throw new AudioCallException(AudioCallFailure.InvalidState, "The call ended or the ICE restart could not begin.");
                }

                WebRtcLog.IceRestartStarted(logger, Id);
                _ = ReportRestartAsync(moved);
                remoteUfrag = remote.UsernameFragment;
            }

            if (!WebRtcSessionDescriptionBuilder.TryCreateAnswer(offer, DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription answer, out SdpStatus answerStatus))
            {
                throw new AudioCallException(
                    answerStatus == SdpStatus.UnsupportedMediaProfile ? AudioCallFailure.NoCommonCodec : AudioCallFailure.OfferRejected,
                    $"The renegotiated offer could not be answered ({answerStatus}).");
            }

            if (state.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation) != WebRtcSessionStatus.Success || generation is null)
            {
                throw new AudioCallException(AudioCallFailure.InvalidState, "The local answer was not accepted.");
            }

            RtpAudioMediaMap previous = map!;
            RtpAudioMediaMap next = SetMap(generation, previous);
            if (!running.UpdateMediaMap(next))
            {
                throw new AudioCallException(AudioCallFailure.RenegotiationRejected, "The offer changes the sending codec, which needs a new call.");
            }

            await AddRemoteCandidatesAsync(generation, cancellationToken).ConfigureAwait(false);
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
    /// Adds a trickled remote candidate (the <c>candidate:</c> line from the peer). An empty candidate,
    /// the browser's end-of-candidates marker, ends the remote candidates: once every candidate pair
    /// has failed, the call fails with <see cref="AudioCallFailure.IceFailed"/> at once.
    /// </summary>
    public async Task AddRemoteCandidateAsync(string candidate, string? sdpMid = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ThrowIfClosing();
        string value = candidate.StartsWith("candidate:", StringComparison.Ordinal) ? candidate : candidate.Replace("a=", string.Empty, StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Equals("end-of-candidates", StringComparison.Ordinal))
        {
            // An empty candidate is the browser's end-of-candidates marker (RFC 8838): once every
            // candidate pair has failed, the call fails at once instead of at the ICE failed timeout.
            await ice.EndRemoteCandidatesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!IceCandidateParser.TryParse(value, sdpMid, out IceCandidate parsed, out IceCandidateRejectReason reason))
        {
            throw new ArgumentException($"The candidate could not be parsed ({reason}).", nameof(candidate));
        }

        await ice.AddRemoteCandidateAsync(parsed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops media, releases the TURN allocation, and closes the socket.</summary>
    protected override async ValueTask OnClosingAsync()
    {
        // Closing runs on whichever flow ended the call; the media session's final events still name the call.
        using IDisposable? scope = logger.BeginScope(new CallLogScope(Id));
        await lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await connectTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        if (Session is { } running)
        {
            await running.DisposeAsync().ConfigureAwait(false);
            await running.Path.DisposeAsync().ConfigureAwait(false);
        }

        await ice.DisposeAsync().ConfigureAwait(false);
        if (ownsCertificate)
        {
            certificate.Dispose();
        }

        lifetime.Dispose();
    }

    /// <summary>Creates a random call id, such as <c>pc_3f9a0c51d2e87b46</c>.</summary>
    public static string NewId() => "pc_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private static async Task<WebRtcAudioCall> CreateAsync(string? id, AudioCallDirection direction, AudioCallIdentity identity, WebRtcAudioCallOptions options, IceRole role, CancellationToken cancellationToken)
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
        FullIceDatagramPathFactory ice;
        try
        {
            ice = new FullIceDatagramPathFactory(new IceDatagramPathOptions
            {
                Mode = IceMode.Full,
                BindEndPoint = new IPEndPoint(options.BindAddress, 0),
                Ports = options.Ports,
                AdvertisedAddress = options.AdvertisedAddress,
                Role = role,
                GatheringPolicy = options.IcePolicy,
                IceServers = options.IceServers,
                GatheringTimeout = options.GatheringTimeout,
                LoggerFactory = options.LoggerFactory
            });
        }
        catch (IOException ex)
        {
            // Every port in options.Ports is in use; the message names the range.
            throw new AudioCallException(AudioCallFailure.IceFailed, ex.Message);
        }

        var candidates = new List<IceCandidate>();
        long gatheringStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            // The factory completes gathering by GatheringTimeout itself; this is only a backstop.
            using var gathering = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            gathering.CancelAfter(options.GatheringTimeout + GatheringGrace);
            try
            {
                while (await ice.ReadCandidateEventAsync(gathering.Token).ConfigureAwait(false) is { } candidateEvent &&
                    candidateEvent.Kind != IceCandidateEventKind.LocalCandidateGatheringComplete)
                {
                    if (candidateEvent.Kind == IceCandidateEventKind.LocalCandidateDiscovered)
                    {
                        candidates.Add(candidateEvent.Candidate);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Gathering ran long; describe what was found.
                WebRtcLog.GatheringTimedOut(logger, callId, options.GatheringTimeout + GatheringGrace, candidates.Count);
            }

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
                throw new AudioCallException(AudioCallFailure.IceFailed, "No local ICE candidate was gathered; with relay-only, check the TURN server.");
            }
        }
        catch
        {
            await ice.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        X509Certificate2 certificate = options.Certificate ?? CreateCertificate();
        return new WebRtcAudioCall(callId, direction, identity, options, ice, certificate, ownsCertificate: options.Certificate is null, candidates, loggerFactory, logger);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=HPD WebRTC", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static WebRtcSessionDescription Offer(string sdp) => new() { Type = WebRtcSessionDescriptionType.Offer, Sdp = sdp };

    private WebRtcMediaGeneration ApplyRemoteOfferAndAnswer(string offerSdp, RtpAudioMediaMap? previousMap)
    {
        if (state.ApplyRemoteOffer(Offer(offerSdp), null, out WebRtcParsedSessionDescription offer) != WebRtcSessionStatus.Success)
        {
            throw new AudioCallException(AudioCallFailure.OfferRejected, "The offer was rejected.");
        }

        if (!WebRtcSessionDescriptionBuilder.TryCreateAnswer(offer, DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription answer, out SdpStatus status))
        {
            throw new AudioCallException(
                status == SdpStatus.UnsupportedMediaProfile ? AudioCallFailure.NoCommonCodec : AudioCallFailure.OfferRejected,
                status == SdpStatus.UnsupportedMediaProfile
                    ? "The offer has no audio section with a codec this call accepts."
                    : $"The offer could not be answered ({status}).");
        }

        if (state.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation) != WebRtcSessionStatus.Success || generation is null)
        {
            throw new AudioCallException(AudioCallFailure.InvalidState, "The local answer was not accepted.");
        }

        RtpAudioMediaMap negotiated = SetMap(generation, previousMap);
        LocalDescription = answer.Sdp;
        WebRtcLog.Negotiated(logger, Id, negotiated.CanReceive, negotiated.CanSend);
        return generation;
    }

    private RtpAudioMediaMap SetMap(WebRtcMediaGeneration generation, RtpAudioMediaMap? previousMap)
    {
        // Both sections take part: receive with the local one, send with the remote one (RFC 3264 section 6.1).
        bool answerer = generation.LocalRole == WebRtcNegotiationRole.Answerer;
        if (!TrySelectAudio(generation.Answer.MediaDescriptions.Span, out WebRtcMediaDescription audio, out int index) ||
            !TryFindSection(generation.Offer.MediaDescriptions.Span, audio.Mid, index, out WebRtcMediaDescription offered) ||
            RtpAudioMediaMap.TryCreate(
                answerer ? audio.SdpMedia : offered.SdpMedia,
                answerer ? offered.SdpMedia : audio.SdpMedia,
                answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
                answerer ? audio.SdpMedia.Direction : Reverse(audio.SdpMedia.Direction),
                audio.Mid,
                generation.Generation,
                previousMap,
                out RtpAudioMediaMap? created) != RtpAudioMediaMapStatus.Success ||
            created is null)
        {
            throw new AudioCallException(AudioCallFailure.NoCommonCodec, "The negotiated audio has no usable codec.");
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
                // The offer path created the endpoints at offer time; the answer narrows the directions.
                RestrictAudioDirections(created.CanReceive, created.CanSend);
            }
        }

        return created;
    }

    /// <summary>The PCM format of the first available codec, as it decodes: the endpoint format of an offer.</summary>
    private static AudioFormat OfferFormat(WebRtcAudioCallOptions options)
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

    private static bool TrySelectAudio(ReadOnlySpan<WebRtcMediaDescription> media, out WebRtcMediaDescription audio, out int index)
    {
        for (index = 0; index < media.Length; index++)
        {
            WebRtcMediaDescription candidate = media[index];
            if (candidate.SdpMedia.Kind == SdpMediaKind.Audio && !candidate.IsRejected)
            {
                audio = candidate;
                return true;
            }
        }

        audio = default;
        return false;
    }

    /// <summary>Finds the offer's section for an answered m-line: by mid, else at the same index (RFC 3264 section 6).</summary>
    private static bool TryFindSection(ReadOnlySpan<WebRtcMediaDescription> media, string? mid, int index, out WebRtcMediaDescription section)
    {
        if (mid is not null)
        {
            foreach (WebRtcMediaDescription candidate in media)
            {
                if (string.Equals(candidate.Mid, mid, StringComparison.Ordinal))
                {
                    section = candidate;
                    return true;
                }
            }
        }

        if ((uint)index < (uint)media.Length && media[index].SdpMedia.Kind == SdpMediaKind.Audio)
        {
            section = media[index];
            return true;
        }

        section = default;
        return false;
    }

    private static SdpMediaDirection Reverse(SdpMediaDirection direction) => direction switch
    {
        SdpMediaDirection.SendOnly => SdpMediaDirection.RecvOnly,
        SdpMediaDirection.RecvOnly => SdpMediaDirection.SendOnly,
        _ => direction
    };

    private async Task ApplyRemoteIceAsync(WebRtcMediaGeneration generation, CancellationToken cancellationToken)
    {
        await ice.SetRemoteCredentialsAsync(generation.RemoteIceCredentials, cancellationToken).ConfigureAwait(false);
        remoteUfrag = generation.RemoteIceCredentials.UsernameFragment;

        // Both sides apply the other's candidates; through a relay nothing is learned peer-reflexively.
        await AddRemoteCandidatesAsync(generation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Applies the remote description's candidates, and its <c>a=end-of-candidates</c> (RFC 8840).</summary>
    private async Task AddRemoteCandidatesAsync(WebRtcMediaGeneration generation, CancellationToken cancellationToken)
    {
        WebRtcMediaDescription remote = generation.RemoteDescription.MediaDescriptions.Span[0];
        foreach (IceCandidate candidate in remote.IceCandidates.ToArray())
        {
            await ice.AddRemoteCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
        }

        if (remote.SdpMedia.EndOfCandidates)
        {
            await ice.EndRemoteCandidatesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void StartConnecting(WebRtcMediaGeneration generation)
    {
        Transition(AudioCallState.Connecting);
        connectTask = ConnectAsync(generation, lifetime.Token);
    }

    private async Task ConnectAsync(WebRtcMediaGeneration generation, CancellationToken cancellationToken)
    {
        // Everything the call and its media session log from here on carries the call id and route, including the
        // session's own loops, which start inside this scope.
        using IDisposable? scope = logger.BeginScope(new CallLogScope(Id));
        IDatagramPath path;
        try
        {
            path = await ice.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            WebRtcLog.IceFailed(logger, Id, ex);
            Fail(AudioCallFailure.IceFailed, "ICE found no working candidate pair: " + ex.Message);
            return;
        }

        if (logger.IsEnabled(LogLevel.Debug))
        {
            WebRtcLog.IceConnected(logger, Id, path.LocalEndPoint, path.RemoteEndPoint);
        }

        // The session starts reading the path at once, so the peer's checks are answered.
        DtlsRole role = ResolveDtlsRole(generation);
        RtpAudioSession started;
        try
        {
            started = await RtpAudioSession.StartAsync(new RtpAudioSessionOptions
            {
                Path = path,
                Keying = new DtlsSrtpKeying
                {
                    Handshake = options.Dtls(role),
                    Certificate = new LocalCertificate { Certificate = certificate },
                    Options = new SecureHandshakeOptions
                    {
                        PreferredLocalRole = role,
                        SrtpProfiles = options.SrtpProfiles.ToArray()
                    },
                    ExpectedPeerIdentity = generation.RemoteDescription.MediaDescriptions.Span[0].ExpectedPeerIdentity!.Value
                },
                MediaMap = map!,
                Codecs = RtpAudioCodec.Combine(options.Codecs),
                RtcpInterval = options.RtcpInterval,
                InboundAudioSink = SessionInboundAudioSink,
                JitterBuffer = options.JitterBuffer,
                Pacing = options.Pacing,
                Dtmf = options.Dtmf,
                TelephoneEventReceived = TelephoneEventHandler,
                Alert = SessionAlertHandler,
                LoggerFactory = loggerFactory
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await path.DisposeAsync().ConfigureAwait(false);
            return;
        }
        catch (AudioCallException ex)
        {
            await path.DisposeAsync().ConfigureAwait(false);
            WebRtcLog.DtlsFailed(logger, Id, ex.Reason, ex);
            Fail(ex.Reason, ex.Message);
            return;
        }
        catch (Exception ex)
        {
            await path.DisposeAsync().ConfigureAwait(false);
            WebRtcLog.DtlsFailed(logger, Id, AudioCallFailure.DtlsFailed, ex);
            Fail(AudioCallFailure.DtlsFailed, "The DTLS-SRTP handshake failed: " + ex.Message);
            return;
        }

        WebRtcLog.MediaStarted(logger, Id, role);
        SetSession(started);
        OpenOutbound();
        SetConnected();
        await WatchPathAsync(started, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Maps ICE consent on the current path to Connected, Disconnected, and Failed.</summary>
    private async Task WatchPathAsync(RtpAudioSession running, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                IDatagramPath watched = running.Path;
                PathStateChange? change = await watched.ReadStateChangeAsync(cancellationToken).ConfigureAwait(false);
                if (!ReferenceEquals(watched, running.Path))
                {
                    // An ICE restart replaced the path; watch the new one.
                    continue;
                }

                switch (change?.State)
                {
                    case PathState.Ready:
                        if (State == AudioCallState.Disconnected)
                        {
                            WebRtcLog.PathRecovered(logger, Id);
                        }

                        Transition(AudioCallState.Connected);
                        break;
                    case PathState.Degraded:
                        WebRtcLog.PathDegraded(logger, Id);
                        Transition(AudioCallState.Disconnected);
                        break;
                    case PathState.Failed:
                        WebRtcLog.ConsentExpired(logger, Id);
                        Fail(AudioCallFailure.IceFailed, "ICE consent expired.");
                        return;
                    case null:
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ReportRestartAsync(Task<bool> moved)
    {
        Transition(AudioCallState.Connecting);
        bool ok;
        try
        {
            ok = await moved.ConfigureAwait(false);
        }
        catch (Exception)
        {
            ok = false;
        }

        // A failed restart leaves the call on its old path, which is still valid while consent holds.
        if (ok)
        {
            WebRtcLog.IceRestartCompleted(logger, Id);
        }
        else if (!IsClosing)
        {
            WebRtcLog.IceRestartFailed(logger, Id);
        }

        Transition(AudioCallState.Connected);
    }

    /// <summary>RFC 5763 section 5: active is the DTLS client, passive the server; the offerer's actpass follows the answer.</summary>
    private static DtlsRole ResolveDtlsRole(WebRtcMediaGeneration generation)
    {
        WebRtcDtlsSetup local = generation.LocalDescription.MediaDescriptions.Span[0].Setup;
        WebRtcDtlsSetup remote = generation.RemoteDescription.MediaDescriptions.Span[0].Setup;
        return local switch
        {
            WebRtcDtlsSetup.Active => DtlsRole.Client,
            WebRtcDtlsSetup.Passive => DtlsRole.Server,
            _ => remote == WebRtcDtlsSetup.Passive ? DtlsRole.Client : DtlsRole.Server
        };
    }

    private IEnumerable<RtpAudioCodec> AvailableCodecs() => options.Codecs.Where(codec => codec.IsAvailable());

    private WebRtcDescriptionOptions DescriptionOptions()
    {
        var payloadTypes = new List<byte>();
        var rtpMaps = new List<SdpRtpMap>();
        var fmtps = new List<SdpFmtp>();
        foreach (RtpAudioCodec codec in AvailableCodecs())
        {
            payloadTypes.Add(codec.RtpMap.PayloadType);
            rtpMaps.Add(codec.RtpMap);
            if (codec.FmtpParameters is not null)
            {
                fmtps.Add(new SdpFmtp { PayloadType = codec.RtpMap.PayloadType, Parameters = codec.FmtpParameters });
            }
        }

        if (options.TelephoneEvents)
        {
            // Chrome's numbers: telephone-event/48000 on 110 beside Opus, telephone-event/8000 on 126 beside G.711.
            // An answer keeps only the event types whose clock matches a chosen codec (pjmedia sdp_neg.c:1715-1780),
            // which is what Chrome's RTCDTMFSender sends on and NetEq plays.
            AddTelephoneEvent(payloadTypes, rtpMaps, fmtps, 48000, 110, codec => codec.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase));
            AddTelephoneEvent(payloadTypes, rtpMaps, fmtps, 8000, 126, codec =>
                codec.EncodingName.Equals("PCMU", StringComparison.OrdinalIgnoreCase) || codec.EncodingName.Equals("PCMA", StringComparison.OrdinalIgnoreCase));
        }

        return new WebRtcDescriptionOptions
        {
            Audio = new SdpAudioOfferOptions
            {
                PayloadTypes = payloadTypes.ToArray(),
                RtpMaps = rtpMaps.ToArray(),
                Fmtps = fmtps.ToArray()
            },
            LocalIceCredentials = ice.LocalCredentials,
            LocalCertificate = new LocalCertificate { Certificate = certificate },
            LocalCandidates = localCandidates.ToArray(),
            EndOfCandidates = true
        };
    }

    /// <summary>
    /// Appends telephone-event at <paramref name="clockRate"/> (fmtp <c>0-15</c>, RFC 4733) when a codec that runs at
    /// that clock is listed, on <paramref name="preferred"/> or, when a codec already uses that number, the first free
    /// dynamic payload type.
    /// </summary>
    private static void AddTelephoneEvent(List<byte> payloadTypes, List<SdpRtpMap> rtpMaps, List<SdpFmtp> fmtps, int clockRate, byte preferred, Func<SdpRtpMap, bool> isCompanion)
    {
        if (!rtpMaps.Any(map => isCompanion(map) && map.ClockRate == clockRate) ||
            rtpMaps.Any(map => map.EncodingName.Equals("telephone-event", StringComparison.OrdinalIgnoreCase) && map.ClockRate == clockRate))
        {
            return;
        }

        byte payloadType = preferred;
        if (payloadTypes.Contains(payloadType))
        {
            payloadType = 0;
            for (byte candidate = 96; candidate <= 127; candidate++)
            {
                if (!payloadTypes.Contains(candidate))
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

        payloadTypes.Add(payloadType);
        rtpMaps.Add(new SdpRtpMap { PayloadType = payloadType, EncodingName = "telephone-event", ClockRate = clockRate });
        fmtps.Add(new SdpFmtp { PayloadType = payloadType, Parameters = "0-15" });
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
