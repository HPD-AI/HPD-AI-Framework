#nullable enable

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Primitives;
using HPD.Media.Rtcp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Audio.WebRTC;

/// <summary>An audio codec a call may negotiate: its SDP description and the factory that runs it.</summary>
public sealed class WebRtcAudioCodec
{
    /// <summary>Gets the SDP rtpmap, which carries the payload type, encoding, clock rate, and channels.</summary>
    public required SdpRtpMap RtpMap { get; init; }

    /// <summary>Gets the SDP fmtp parameters, or null.</summary>
    public string? FmtpParameters { get; init; }

    /// <summary>Gets the factory that creates the encoder and decoder.</summary>
    public required IAudioCodecFactory Factory { get; init; }

    /// <summary>Opus at 48 kHz on payload type 111 with in-band FEC, as browsers offer it.</summary>
    public static WebRtcAudioCodec Opus(IAudioCodecFactory opus) => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
        FmtpParameters = "minptime=10;useinbandfec=1",
        Factory = opus
    };

    /// <summary>G.711 µ-law on its static payload type 0.</summary>
    public static WebRtcAudioCodec Pcmu() => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
        Factory = new G711CodecFactory()
    };

    /// <summary>G.711 A-law on its static payload type 8.</summary>
    public static WebRtcAudioCodec Pcma() => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = 8, EncodingName = "PCMA", ClockRate = 8000 },
        Factory = new G711CodecFactory()
    };
}

/// <summary>
/// Configures <see cref="WebRtcAudioCall"/>. A record, so ready-made defaults can be adjusted with
/// <c>with { ... }</c>.
/// </summary>
public sealed record WebRtcAudioCallOptions
{
    /// <summary>
    /// Gets the DTLS-SRTP handshake for a call in the given role. The role follows the SDP, so the
    /// factory can, for example, linger as a server to answer a retransmitted final flight.
    /// </summary>
    public required Func<DtlsRole, ISecureHandshake> Dtls { get; init; }

    /// <summary>Gets the codecs to offer or accept, in preference order. PCMU by default.</summary>
    public IReadOnlyList<WebRtcAudioCodec> Codecs { get; init; } = [WebRtcAudioCodec.Pcmu()];

    /// <summary>Gets STUN and TURN servers.</summary>
    public ReadOnlyMemory<IceServerOptions> IceServers { get; init; }

    /// <summary>Gets which local candidates are gathered; <see cref="IceGatheringPolicy.RelayOnly"/> hides the host.</summary>
    public IceGatheringPolicy IcePolicy { get; init; } = IceGatheringPolicy.All;

    /// <summary>Gets the local address to bind; any by default.</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Any;

    /// <summary>Gets the address to advertise in the host candidate when the bind address is a wildcard.</summary>
    public IPAddress? AdvertisedAddress { get; init; }

    /// <summary>Gets the DTLS certificate, or null for a fresh self-signed ECDSA P-256 certificate per call.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>Gets the SRTP profiles, in preference order.</summary>
    public IReadOnlyList<SrtpProtectionProfile> SrtpProfiles { get; init; } =
        [SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80];

    /// <summary>Gets the mean RTCP report interval.</summary>
    public TimeSpan RtcpInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets a sink that receives decoded inbound frames directly, with no copy and no queue, on the
    /// receive loop; frames are valid only during the call. When set, <see cref="WebRtcAudioCall.InboundAudio"/> is null.
    /// </summary>
    public IAudioFrameViewSink? InboundAudioSink { get; init; }

    /// <summary>Gets how many decoded frames <see cref="WebRtcAudioCall.InboundAudio"/> buffers before dropping.</summary>
    public int InboundFrameCapacity { get; init; } = 50;

    /// <summary>Gets how long gathering local candidates may take before the description is written without the rest.</summary>
    public TimeSpan GatheringTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>The state of a call, named as <c>RTCPeerConnectionState</c> names it.</summary>
public enum WebRtcAudioCallState
{
    New,
    Connecting,
    Connected,
    Disconnected,
    Failed,
    Closed
}

/// <summary>Why a call operation failed. On the wire each reason is a snake_case string, such as <c>unknown_call</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WebRtcAudioCallFailure>))]
public enum WebRtcAudioCallFailure
{
    /// <summary>The remote offer could not be parsed or applied.</summary>
    [JsonStringEnumMemberName("offer_rejected")]
    OfferRejected,

    /// <summary>The remote answer could not be parsed or applied.</summary>
    [JsonStringEnumMemberName("answer_rejected")]
    AnswerRejected,

    /// <summary>The peer offered no audio codec this call accepts.</summary>
    [JsonStringEnumMemberName("no_common_codec")]
    NoCommonCodec,

    /// <summary>ICE found no working candidate pair.</summary>
    [JsonStringEnumMemberName("ice_failed")]
    IceFailed,

    /// <summary>The DTLS-SRTP handshake or the certificate fingerprint check failed.</summary>
    [JsonStringEnumMemberName("dtls_failed")]
    DtlsFailed,

    /// <summary>A renegotiation asked for something a running call cannot change, such as the sending codec.</summary>
    [JsonStringEnumMemberName("renegotiation_rejected")]
    RenegotiationRejected,

    /// <summary>The operation does not fit the call's current state.</summary>
    [JsonStringEnumMemberName("invalid_state")]
    InvalidState,

    /// <summary>An endpoint request named a call it does not have.</summary>
    [JsonStringEnumMemberName("unknown_call")]
    UnknownCall,

    /// <summary>An endpoint in single-call mode already has a call.</summary>
    [JsonStringEnumMemberName("busy")]
    Busy,

    /// <summary>A signaling request was not valid JSON or lacked a required member.</summary>
    [JsonStringEnumMemberName("invalid_request")]
    InvalidRequest
}

/// <summary>A failed call operation, with the reason.</summary>
public sealed class WebRtcAudioCallException(WebRtcAudioCallFailure reason, string message) : Exception(message)
{
    /// <summary>Gets why the operation failed.</summary>
    public WebRtcAudioCallFailure Reason { get; } = reason;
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
/// the outcome; failures carry a <see cref="WebRtcAudioCallFailure"/>.
/// </para>
/// <para>
/// Local candidates are gathered before the description is written, so the description carries them
/// all and ends with end-of-candidates. Remote candidates may come in the description or later through
/// <see cref="AddRemoteCandidateAsync"/>. The primitives stay available for anything this does not cover,
/// and <see cref="Session"/> exposes the running media session.
/// </para>
/// </remarks>
public sealed class WebRtcAudioCall : IAsyncDisposable
{
    private readonly WebRtcAudioCallOptions options;
    private readonly FullIceDatagramPathFactory ice;
    private readonly WebRtcSessionState state = new(new WebRtcSessionStateOptions { SdpParser = new SdpParser() });
    private readonly X509Certificate2 certificate;
    private readonly bool ownsCertificate;
    private readonly IReadOnlyList<IceCandidate> localCandidates;
    private readonly Channel<WebRtcAudioCallState> stateChanges = Channel.CreateUnbounded<WebRtcAudioCallState>();
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim negotiation = new(1, 1);
    private readonly object gate = new();
    private BoundedAudioFramePipe? inbound;
    private OutboundProxy? outbound;
    private WebRtcAudioMediaMap? map;
    private WebRtcAudioMediaSession? session;
    private string? pendingNegotiationId;
    private string remoteUfrag = string.Empty;
    private WebRtcAudioCallState current = WebRtcAudioCallState.New;
    private WebRtcAudioCallFailure? failure;
    private Task connectTask = Task.CompletedTask;
    private bool disposed;

    private WebRtcAudioCall(
        WebRtcAudioCallOptions options,
        FullIceDatagramPathFactory ice,
        X509Certificate2 certificate,
        bool ownsCertificate,
        IReadOnlyList<IceCandidate> localCandidates)
    {
        this.options = options;
        this.ice = ice;
        this.certificate = certificate;
        this.ownsCertificate = ownsCertificate;
        this.localCandidates = localCandidates;
    }

    /// <summary>Gets the local description to send to the peer: the answer, or the offer.</summary>
    public string LocalDescription { get; private set; } = string.Empty;

    /// <summary>Gets the call state.</summary>
    public WebRtcAudioCallState State
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    /// <summary>Gets why the call failed, or null.</summary>
    public WebRtcAudioCallFailure? Failure
    {
        get
        {
            lock (gate)
            {
                return failure;
            }
        }
    }

    /// <summary>Gets decoded audio from the peer, or null with <see cref="WebRtcAudioCallOptions.InboundAudioSink"/>.</summary>
    public IAudioSource? InboundAudio => inbound;

    /// <summary>Gets the sink for audio to send, or null when the negotiated direction does not send.</summary>
    public IAudioSink? OutboundAudio => outbound;

    /// <summary>Gets the running media session once connected, for anything the call does not expose.</summary>
    public WebRtcAudioMediaSession? Session => Volatile.Read(ref session);

    /// <summary>Gets the round-trip time from the peer's RTCP reports, or null before one.</summary>
    public TimeSpan? RoundTripTime => Session?.RoundTripTime;

    /// <summary>Gets the peer's latest RTCP report about the audio this call sends, or null before one.</summary>
    public RtcpReceptionReportBlock? RemoteReceptionReport => Session?.RemoteReceptionReport;

    /// <summary>Gets the number of RTP packets received and decoded.</summary>
    public long ReceivedRtpPackets => Session?.ReceivedRtpPackets ?? 0;

    /// <summary>Gets the number of RTP packets dropped.</summary>
    public long DroppedRtpPackets => Session?.DroppedRtpPackets ?? 0;

    /// <summary>Reads state changes until the call closes.</summary>
    public IAsyncEnumerable<WebRtcAudioCallState> ReadStateChangesAsync(CancellationToken cancellationToken = default) =>
        stateChanges.Reader.ReadAllAsync(cancellationToken);

    /// <summary>
    /// Answers a remote offer. The call starts connecting at once; send <see cref="LocalDescription"/>
    /// back to the peer.
    /// </summary>
    /// <exception cref="WebRtcAudioCallException">The offer was rejected or shares no codec.</exception>
    public static async Task<WebRtcAudioCall> AnswerAsync(
        string offerSdp,
        WebRtcAudioCallOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offerSdp);
        WebRtcAudioCall call = await CreateAsync(options, IceRole.Controlled, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Creates an offer; send <see cref="LocalDescription"/>, then pass the answer to <see cref="AcceptAnswerAsync"/>.</summary>
    public static async Task<WebRtcAudioCall> OfferAsync(
        WebRtcAudioCallOptions options,
        CancellationToken cancellationToken = default)
    {
        WebRtcAudioCall call = await CreateAsync(options, IceRole.Controlling, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!WebRtcSessionDescriptionBuilder.TryCreateOffer(call.DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription offer, out SdpStatus status))
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.InvalidState, $"The offer could not be written ({status}).");
            }

            if (call.state.ApplyLocalOffer(offer, out string negotiationId) != WebRtcSessionStatus.Success)
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.InvalidState, "The local offer was not accepted.");
            }

            call.pendingNegotiationId = negotiationId;
            call.LocalDescription = offer.Sdp;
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
        ThrowIfDisposed();
        await negotiation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (pendingNegotiationId is not { } negotiationId || Session is not null)
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.InvalidState, "No offer is waiting for an answer.");
            }

            WebRtcSessionStatus status = state.ApplyRemoteAnswer(
                new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Answer, Sdp = answerSdp },
                negotiationId,
                out WebRtcMediaGeneration? generation);
            if (status != WebRtcSessionStatus.Success || generation is null)
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.AnswerRejected, $"The answer was rejected ({status}).");
            }

            pendingNegotiationId = null;
            SetMap(generation, previousMap: null);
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
        ThrowIfDisposed();
        await negotiation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Session is not { } running)
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.InvalidState, "Renegotiation needs a connected call.");
            }

            if (state.ApplyRemoteOffer(Offer(offerSdp), null, out WebRtcParsedSessionDescription offer) != WebRtcSessionStatus.Success)
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.OfferRejected, "The offer was rejected.");
            }

            IceCredentials remote = offer.MediaDescriptions.Span[0].IceCredentials
                ?? throw new WebRtcAudioCallException(WebRtcAudioCallFailure.OfferRejected, "The offer has no ICE credentials.");
            if (remote.UsernameFragment != remoteUfrag)
            {
                // The answer needs the rotated local credentials, which exist once the restart has begun.
                var rotated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Task<bool> moved = running.ReplacePathAsync(ct =>
                {
                    ValueTask<IDatagramPath> next = ice.RestartAsync(
                        new IceRestartRequest { RemoteCredentials = remote, RestartId = remote.UsernameFragment }, ct);
                    rotated.TrySetResult();
                    return next;
                }, lifetime.Token).AsTask();
                await rotated.Task.ConfigureAwait(false);
                _ = ReportRestartAsync(moved);
                remoteUfrag = remote.UsernameFragment;
            }

            if (!WebRtcSessionDescriptionBuilder.TryCreateAnswer(offer, DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription answer, out SdpStatus answerStatus))
            {
                throw new WebRtcAudioCallException(
                    answerStatus == SdpStatus.UnsupportedMediaProfile ? WebRtcAudioCallFailure.NoCommonCodec : WebRtcAudioCallFailure.OfferRejected,
                    $"The renegotiated offer could not be answered ({answerStatus}).");
            }

            if (state.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation) != WebRtcSessionStatus.Success || generation is null)
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.InvalidState, "The local answer was not accepted.");
            }

            WebRtcAudioMediaMap previous = map!;
            WebRtcAudioMediaMap next = SetMap(generation, previous);
            if (!running.UpdateMediaMap(next))
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.RenegotiationRejected, "The offer changes the sending codec, which needs a new call.");
            }

            foreach (IceCandidate candidate in generation.RemoteDescription.MediaDescriptions.Span[0].IceCandidates.ToArray())
            {
                await ice.AddRemoteCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
            }

            LocalDescription = answer.Sdp;
            return answer.Sdp;
        }
        finally
        {
            negotiation.Release();
        }
    }

    /// <summary>Adds a trickled remote candidate (the <c>candidate:</c> line from the peer).</summary>
    public async Task AddRemoteCandidateAsync(string candidate, string? sdpMid = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ThrowIfDisposed();
        string value = candidate.StartsWith("candidate:", StringComparison.Ordinal) ? candidate : candidate.Replace("a=", string.Empty, StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
        {
            // An empty candidate is the browser's end-of-candidates marker.
            return;
        }

        if (!IceCandidateParser.TryParse(value, sdpMid, out IceCandidate parsed, out IceCandidateRejectReason reason))
        {
            throw new ArgumentException($"The candidate could not be parsed ({reason}).", nameof(candidate));
        }

        await ice.AddRemoteCandidateAsync(parsed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits until the call has connected, or throws why it could not.</summary>
    public async Task WaitForConnectedAsync(CancellationToken cancellationToken = default)
    {
        await connected.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends the call: stops media, releases the TURN allocation, and closes the socket.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await connectTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        if (Volatile.Read(ref session) is { } running)
        {
            await running.DisposeAsync().ConfigureAwait(false);
            await running.Path.DisposeAsync().ConfigureAwait(false);
        }

        if (inbound is not null)
        {
            // Completion lets a reader take what already arrived and then see the end; disposal
            // does not wait for that reader, which may never come back for the rest.
            _ = inbound.CompleteAsync().AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }

        await ice.DisposeAsync().ConfigureAwait(false);
        if (ownsCertificate)
        {
            certificate.Dispose();
        }

        connected.TrySetException(new WebRtcAudioCallException(WebRtcAudioCallFailure.InvalidState, "The call was closed before it connected."));
        _ = connected.Task.Exception;
        Transition(WebRtcAudioCallState.Closed);
        stateChanges.Writer.TryComplete();
        lifetime.Dispose();
    }

    private static async Task<WebRtcAudioCall> CreateAsync(WebRtcAudioCallOptions options, IceRole role, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Dtls);
        if (options.Codecs.Count == 0)
        {
            throw new ArgumentException("At least one codec is required.", nameof(options));
        }

        var ice = new FullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.Full,
            BindEndPoint = new IPEndPoint(options.BindAddress, 0),
            AdvertisedAddress = options.AdvertisedAddress,
            Role = role,
            GatheringPolicy = options.IcePolicy,
            IceServers = options.IceServers
        });
        var candidates = new List<IceCandidate>();
        try
        {
            using var gathering = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            gathering.CancelAfter(options.GatheringTimeout);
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
            }

            if (candidates.Count == 0)
            {
                throw new WebRtcAudioCallException(WebRtcAudioCallFailure.IceFailed, "No local ICE candidate was gathered; with relay-only, check the TURN server.");
            }
        }
        catch
        {
            await ice.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        X509Certificate2 certificate = options.Certificate ?? CreateCertificate();
        return new WebRtcAudioCall(options, ice, certificate, ownsCertificate: options.Certificate is null, candidates);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=HPD WebRTC", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static WebRtcSessionDescription Offer(string sdp) => new() { Type = WebRtcSessionDescriptionType.Offer, Sdp = sdp };

    private WebRtcMediaGeneration ApplyRemoteOfferAndAnswer(string offerSdp, WebRtcAudioMediaMap? previousMap)
    {
        if (state.ApplyRemoteOffer(Offer(offerSdp), null, out WebRtcParsedSessionDescription offer) != WebRtcSessionStatus.Success)
        {
            throw new WebRtcAudioCallException(WebRtcAudioCallFailure.OfferRejected, "The offer was rejected.");
        }

        if (!WebRtcSessionDescriptionBuilder.TryCreateAnswer(offer, DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription answer, out SdpStatus status))
        {
            throw new WebRtcAudioCallException(
                status == SdpStatus.UnsupportedMediaProfile ? WebRtcAudioCallFailure.NoCommonCodec : WebRtcAudioCallFailure.OfferRejected,
                status == SdpStatus.UnsupportedMediaProfile
                    ? "The offer has no audio section with a codec this call accepts."
                    : $"The offer could not be answered ({status}).");
        }

        if (state.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation) != WebRtcSessionStatus.Success || generation is null)
        {
            throw new WebRtcAudioCallException(WebRtcAudioCallFailure.InvalidState, "The local answer was not accepted.");
        }

        SetMap(generation, previousMap);
        LocalDescription = answer.Sdp;
        return generation;
    }

    private WebRtcAudioMediaMap SetMap(WebRtcMediaGeneration generation, WebRtcAudioMediaMap? previousMap)
    {
        if (WebRtcAudioMediaMap.TryCreate(generation, previousMap, null, out WebRtcAudioMediaMap? created) != WebRtcAudioMediaMapStatus.Success || created is null)
        {
            throw new WebRtcAudioCallException(WebRtcAudioCallFailure.NoCommonCodec, "The negotiated audio has no usable codec.");
        }

        map = created;
        if (previousMap is null)
        {
            CreateAudioEndpoints(created);
        }

        return created;
    }

    /// <summary>Creates the inbound pipe and outbound proxy up front, so callers can wire audio before connecting.</summary>
    private void CreateAudioEndpoints(WebRtcAudioMediaMap negotiated)
    {
        ReadOnlySpan<byte> payloadTypes = negotiated.NegotiatedMedia.PayloadTypes.Span;
        if (payloadTypes.IsEmpty || !negotiated.FormatMap.TryGetFormat(payloadTypes[0], out RtpAudioFormatBinding binding))
        {
            return;
        }

        var pcm = new AudioFormat
        {
            SampleFormat = AudioSampleFormat.Pcm16,
            SampleRate = binding.EncodedFormat.SampleRate,
            ChannelCount = binding.EncodedFormat.ChannelCount
        };
        if (negotiated.CanReceive && options.InboundAudioSink is null)
        {
            inbound = new BoundedAudioFramePipe(pcm, options.InboundFrameCapacity);
        }

        if (negotiated.CanSend)
        {
            outbound = new OutboundProxy(pcm);
        }
    }

    private async Task ApplyRemoteIceAsync(WebRtcMediaGeneration generation, CancellationToken cancellationToken)
    {
        await ice.SetRemoteCredentialsAsync(generation.RemoteIceCredentials, cancellationToken).ConfigureAwait(false);
        remoteUfrag = generation.RemoteIceCredentials.UsernameFragment;

        // Both sides apply the other's candidates; through a relay nothing is learned peer-reflexively.
        foreach (IceCandidate candidate in generation.RemoteDescription.MediaDescriptions.Span[0].IceCandidates.ToArray())
        {
            await ice.AddRemoteCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
        }
    }

    private void StartConnecting(WebRtcMediaGeneration generation)
    {
        Transition(WebRtcAudioCallState.Connecting);
        connectTask = ConnectAsync(generation, lifetime.Token);
    }

    private async Task ConnectAsync(WebRtcMediaGeneration generation, CancellationToken cancellationToken)
    {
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
            Fail(WebRtcAudioCallFailure.IceFailed, "ICE found no working candidate pair: " + ex.Message);
            return;
        }

        // The session starts reading the path at once, so the peer's checks are answered.
        DtlsRole role = ResolveDtlsRole(generation);
        WebRtcAudioMediaSession? started;
        try
        {
            started = await WebRtcAudioMediaSession.StartAsync(new WebRtcAudioMediaSessionOptions
            {
                Path = path,
                SecureHandshake = options.Dtls(role),
                LocalCertificate = new LocalCertificate { Certificate = certificate },
                HandshakeOptions = new SecureHandshakeOptions
                {
                    PreferredLocalRole = role,
                    SrtpProfiles = options.SrtpProfiles.ToArray()
                },
                KeySchedule = new WebRtcSrtpKeySchedule(),
                PacketProtectorFactoryProvider = DefaultSrtpProvider.Instance,
                PeerIdentityVerifier = new CertificateFingerprintPeerIdentityVerifier(),
                ExpectedPeerIdentity = generation.RemoteDescription.MediaDescriptions.Span[0].ExpectedPeerIdentity!.Value,
                MediaMap = map!,
                CodecFactory = new CodecSet(options.Codecs),
                RtcpInterval = options.RtcpInterval,
                InboundAudioSink = options.InboundAudioSink ?? (inbound is null ? null : new CopyingSink(inbound))
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await path.DisposeAsync().ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            await path.DisposeAsync().ConfigureAwait(false);
            Fail(WebRtcAudioCallFailure.DtlsFailed, "The DTLS-SRTP handshake failed: " + ex.Message);
            return;
        }

        if (started is null)
        {
            await path.DisposeAsync().ConfigureAwait(false);
            Fail(WebRtcAudioCallFailure.DtlsFailed, "The DTLS-SRTP handshake or the certificate fingerprint check failed.");
            return;
        }

        Volatile.Write(ref session, started);
        outbound?.Attach(started.OutboundAudio);
        Transition(WebRtcAudioCallState.Connected);
        connected.TrySetResult();
        await WatchPathAsync(started, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Maps ICE consent on the current path to Connected, Disconnected, and Failed.</summary>
    private async Task WatchPathAsync(WebRtcAudioMediaSession running, CancellationToken cancellationToken)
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
                        Transition(WebRtcAudioCallState.Connected);
                        break;
                    case PathState.Degraded:
                        Transition(WebRtcAudioCallState.Disconnected);
                        break;
                    case PathState.Failed:
                        Fail(WebRtcAudioCallFailure.IceFailed, "ICE consent expired.");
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
        Transition(WebRtcAudioCallState.Connecting);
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
        Transition(WebRtcAudioCallState.Connected);
        _ = ok;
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

    private WebRtcAudioSessionDescriptionOptions DescriptionOptions() => new()
    {
        LocalIceCredentials = ice.LocalCredentials,
        LocalCertificate = new LocalCertificate { Certificate = certificate },
        PayloadTypes = options.Codecs.Select(codec => codec.RtpMap.PayloadType).ToArray(),
        RtpMaps = options.Codecs.Select(codec => codec.RtpMap).ToArray(),
        Fmtps = options.Codecs
            .Where(codec => codec.FmtpParameters is not null)
            .Select(codec => new SdpFmtp { PayloadType = codec.RtpMap.PayloadType, Parameters = codec.FmtpParameters! })
            .ToArray(),
        LocalCandidates = localCandidates.ToArray(),
        EndOfCandidates = true
    };

    private void Fail(WebRtcAudioCallFailure reason, string message)
    {
        lock (gate)
        {
            failure ??= reason;
        }

        Transition(WebRtcAudioCallState.Failed);
        connected.TrySetException(new WebRtcAudioCallException(reason, message));
    }

    private void Transition(WebRtcAudioCallState next)
    {
        lock (gate)
        {
            if (current == next || current is WebRtcAudioCallState.Closed ||
                (current is WebRtcAudioCallState.Failed && next is not WebRtcAudioCallState.Closed))
            {
                return;
            }

            current = next;
        }

        stateChanges.Writer.TryWrite(next);
    }

    private void ThrowIfDisposed()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
        }
    }

    /// <summary>The configured codecs as one factory: the first that can make the format wins.</summary>
    private sealed class CodecSet(IReadOnlyList<WebRtcAudioCodec> codecs) : IAudioCodecFactory
    {
        public bool TryCreateDecoder(in EncodedAudioFormat format, out IAudioDecoder decoder)
        {
            foreach (WebRtcAudioCodec codec in codecs)
            {
                if (codec.Factory.TryCreateDecoder(format, out decoder))
                {
                    return true;
                }
            }

            decoder = null!;
            return false;
        }

        public bool TryCreateEncoder(in AudioFormat inputFormat, in EncodedAudioFormat outputFormat, out IAudioEncoder encoder)
        {
            foreach (WebRtcAudioCodec codec in codecs)
            {
                if (codec.Factory.TryCreateEncoder(inputFormat, outputFormat, out encoder))
                {
                    return true;
                }
            }

            encoder = null!;
            return false;
        }
    }

    private sealed class DefaultSrtpProvider : IWebRtcAudioPacketProtectorFactoryProvider
    {
        public static readonly DefaultSrtpProvider Instance = new();

        public IPacketProtectorFactory Create(SrtpProtectionMaterial material) =>
            new AesCmSha1SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
    }

    /// <summary>Copies decoded views into the call's inbound pipe.</summary>
    private sealed class CopyingSink(BoundedAudioFramePipe pipe) : IAudioFrameViewSink
    {
        public bool TryWrite(in AudioFrameView frame) => pipe.TryWrite(new AudioFrame
        {
            Data = frame.Data.ToArray(),
            Format = frame.Format,
            SamplesPerChannel = frame.SamplesPerChannel,
            RecoveryKind = frame.RecoveryKind,
            ObservedAt = DateTimeOffset.UtcNow
        });
    }

    /// <summary>The call's outbound sink: frames go to the session once connected and are dropped before.</summary>
    private sealed class OutboundProxy(AudioFormat format) : IAudioSink
    {
        private IAudioSink? target;
        private bool completed;
        private bool disposed;

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => disposed ? AudioSinkState.Disposed : completed ? AudioSinkState.Completed : AudioSinkState.Open;

        public void Attach(IAudioSink? sink) => Volatile.Write(ref target, sink);

        public bool TryWrite(in AudioFrame frame)
        {
            if (completed || disposed)
            {
                return false;
            }

            // Before the call connects there is nowhere to send; real-time audio is dropped, not queued.
            return Volatile.Read(ref target) is not { } sink || sink.TryWrite(frame);
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryWrite(frame))
            {
                throw new InvalidOperationException("The outbound audio frame could not be encoded and sent; check its format and frame size.");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            completed = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
