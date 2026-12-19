#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC;

public sealed partial class WebRtcPeerConnection
{
    private const string RtpProtocol = "UDP/TLS/RTP/SAVPF";
    private const string DataChannelProtocol = "UDP/DTLS/SCTP";
    private const string DataChannelFormat = "webrtc-datachannel";

    private readonly object stateGate = new();
    private readonly WebRtcSessionState sessionState;
    private readonly SemaphoreSlim negotiation = new(1, 1);
    private readonly List<Line> lines = [];
    private readonly HashSet<string> usedMids = new(StringComparer.Ordinal);
    private readonly long sessionId = BinaryPrimitives.ReadInt64BigEndian(RandomNumberGenerator.GetBytes(8)) & long.MaxValue;
    private long descriptionVersion;
    private int nextMid;
    private string? dataMid;
    private WebRtcDataChannelSection? dataChannel;
    private List<Offered>? pendingLocalOffer;
    private List<Remote>? pendingRemoteOffer;
    private WebRtcParsedSessionDescription pendingRemoteParsed;
    private long latestOfferId;
    private IceCredentials? pendingLocalCredentials;
    private IceCredentials? committedLocalCredentials;
    private bool localRestartPending;
    private bool remoteRestartPending;
    private bool restartReserved;
    private IceCredentials? remoteCredentials;
    private IceRole? iceRole;
    private DtlsRole? dtlsRole;
    private ExpectedPeerIdentity? peerIdentity;
    private bool transportStarted;
    private int negotiationRequests;
    private bool negotiationNeededRaised;
    private bool negotiating;

    /// <summary>Gets the transceivers in m-line order, stopped ones included.</summary>
    public IReadOnlyList<WebRtcTransceiver> Transceivers
    {
        get
        {
            lock (stateGate)
            {
                return [.. lines.Where(line => line.Transceiver is not null).Select(line => line.Transceiver!)];
            }
        }
    }

    /// <summary>Gets the data channel section's latest negotiation, or null when none was negotiated.</summary>
    public WebRtcDataChannelSection? DataChannel
    {
        get
        {
            lock (stateGate)
            {
                return dataChannel;
            }
        }
    }

    /// <summary>Gets the offer/answer state.</summary>
    public WebRtcNegotiationState NegotiationState
    {
        get
        {
            lock (stateGate)
            {
                return sessionState.NegotiationState;
            }
        }
    }

    /// <summary>Gets the latest completed exchange, or null before one completes.</summary>
    public WebRtcMediaGeneration? CurrentGeneration
    {
        get
        {
            lock (stateGate)
            {
                return sessionState.CurrentGeneration;
            }
        }
    }

    /// <summary>Gets the DTLS role the first exchange set, or null before it.</summary>
    public DtlsRole? LocalDtlsRole => dtlsRole;

    /// <summary>Gets the ICE role, or null before the first exchange: controlling when this side offered first, controlled when it answered.</summary>
    public IceRole? LocalIceRole => iceRole;

    /// <summary>Gets the media identifier that tags the bundle (the first m-line not rejected), or null before a description.</summary>
    internal string? BundleTag
    {
        get
        {
            lock (stateGate)
            {
                foreach (Line line in lines)
                {
                    if (line.Transceiver is not { IsStopped: true })
                    {
                        return line.Mid;
                    }
                }

                return null;
            }
        }
    }

    /// <summary>
    /// Adds an audio transceiver with a new media identifier (<c>"0"</c>, <c>"1"</c>, …, never reused) and a random SSRC,
    /// and asks for negotiation.
    /// </summary>
    /// <exception cref="ArgumentException">The direction is not defined, or the SSRC is in use.</exception>
    public WebRtcTransceiver AddTransceiver(WebRtcTransceiverInit? init = null)
    {
        init ??= new WebRtcTransceiverInit();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ValidateDirection(init.Direction, nameof(init));
        WebRtcTransceiver transceiver;
        lock (stateGate)
        {
            if (init.LocalSsrc is { } requested && lines.Any(line => line.Transceiver?.LocalSsrc == requested))
            {
                throw new ArgumentException($"SSRC {requested} is already used by a transceiver of this connection.", nameof(init));
            }

            string mid = AllocateMidLocked();
            uint ssrc = init.LocalSsrc ?? NewSsrcLocked();
            SdpMsid? msid = init.TrackId is { } track ? new SdpMsid { StreamId = init.StreamId ?? "-", TrackId = track } : null;
            transceiver = CreateTransceiverLocked(mid, init.Direction, ssrc, msid, init.Audio ?? options.Audio, remoteOffered: false);
        }

        WebRtcPeerConnectionLog.TransceiverAdded(logger, transceiver.Mid, init.Direction, transceiver.LocalSsrc);
        RequestNegotiation();
        return transceiver;
    }

    /// <summary>
    /// Asks for a new offer. Raises <see cref="WebRtcPeerConnectionEventKind.NegotiationNeeded"/> once now when no
    /// negotiation is running, or once when the running one ends; requests meanwhile are coalesced into that one event.
    /// A signaling server that asks for a renegotiation without a change (LiveKit's <c>MediaSectionsRequirement</c> with no
    /// sections) calls this.
    /// </summary>
    public void RequestNegotiation()
    {
        bool raise;
        int coalesced;
        lock (stateGate)
        {
            if (sessionState.NegotiationState == WebRtcNegotiationState.Closed)
            {
                return;
            }

            negotiationRequests++;
            raise = TryRaiseNegotiationNeededLocked(out coalesced);
        }

        if (raise)
        {
            RaiseNegotiationNeeded(coalesced);
        }
    }

    /// <summary>
    /// Creates an offer of every transceiver (and the data channel section when enabled) and records it as the pending
    /// local offer; send it with its <see cref="WebRtcLocalOffer.OfferId"/>. With <paramref name="iceRestart"/>, the offer
    /// carries new ICE credentials; media stays on the current pair until the restart selects a new one. A restart waits for
    /// a running one to settle first.
    /// </summary>
    /// <exception cref="InvalidOperationException">An offer or a remote offer is outstanding.</exception>
    /// <exception cref="ObjectDisposedException">The connection closed.</exception>
    public async Task<WebRtcLocalOffer> CreateOfferAsync(bool iceRestart = false, CancellationToken cancellationToken = default)
    {
        await EnterNegotiationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (stateGate)
            {
                if (sessionState.NegotiationState != WebRtcNegotiationState.Stable)
                {
                    throw new InvalidOperationException($"An offer cannot be created in the {sessionState.NegotiationState} state; one negotiation runs at a time.");
                }
            }

            bool restart = iceRestart && sessionState.CurrentGeneration is not null;
            if (restart)
            {
                await ReserveRestartAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (iceRole is null)
                {
                    iceRole = IceRole.Controlling;
                    ice.SetLocalRole(IceRole.Controlling);
                }

                if (restart)
                {
                    pendingLocalCredentials = IceCredentials.CreateRandom();
                    localRestartPending = true;
                    BeginRestartGathering();
                }

                IceCredentials credentials = LocalIceCredentials;
                IceCandidate[] candidates = TakeCandidatesForDescription(out bool complete);
                var offered = new List<Offered>();
                var sections = new List<SdpMediaSection>();
                var bundle = new List<string>();
                lock (stateGate)
                {
                    negotiationRequests = 0;
                    negotiationNeededRaised = false;
                    if (options.EnableDataChannelSection && dataMid is null)
                    {
                        dataMid = AllocateMidLocked();
                        lines.Add(new Line(dataMid, null));
                    }

                    bool tagged = false;
                    foreach (Line line in lines)
                    {
                        SdpMediaSection section;
                        if (line.Transceiver is { } transceiver)
                        {
                            section = transceiver.IsStopped ? StoppedSection(transceiver) : OfferSection(transceiver);
                        }
                        else
                        {
                            section = DataChannelSection(line.Mid);
                        }

                        bool live = section.Port != 0;
                        if (live)
                        {
                            section = WithProfile(section, WebRtcDtlsSetup.ActPass, tagged ? [] : candidates, !tagged && complete, line.Transceiver is not null);
                            bundle.Add(line.Mid);
                            tagged = true;
                        }

                        sections.Add(section);
                        offered.Add(new Offered(line.Mid, line.Transceiver, section));
                    }

                    if (sections.Count == 0)
                    {
                        throw new InvalidOperationException("An offer needs at least one transceiver or the data channel section.");
                    }

                    WebRtcSessionDescription description = WriteDescription(WebRtcSessionDescriptionType.Offer, sections, bundle, credentials);
                    WebRtcSessionStatus status = sessionState.ApplyLocalOffer(description, out string negotiationId);
                    if (status != WebRtcSessionStatus.Success)
                    {
                        throw new InvalidOperationException($"The local offer was not accepted ({status}).");
                    }

                    pendingLocalOffer = offered;
                    latestOfferId = long.Parse(negotiationId, CultureInfo.InvariantCulture);
                    WebRtcPeerConnectionLog.OfferCreated(logger, latestOfferId, sections.Count, restart);
                    return new WebRtcLocalOffer(latestOfferId, description, restart);
                }
            }
            catch
            {
                if (restart)
                {
                    CancelReservedRestart();
                }

                throw;
            }
        }
        finally
        {
            ExitNegotiation();
        }
    }

    /// <summary>
    /// Applies the peer's answer to the pending offer: per m-line the codecs, fmtp, header extensions, NACK, direction
    /// and remote SSRCs; on the first exchange the DTLS role (<c>passive</c> answers make this side the DTLS client) and
    /// ICE, which then connects. An answer to an older offer than the latest is ignored, as is a repeated one.
    /// </summary>
    /// <param name="sdp">The answer.</param>
    /// <param name="offerId">The offer it answers, as signaling echoes it, or null when signaling does not number offers.</param>
    /// <param name="cancellationToken">A token that cancels waiting for another negotiation.</param>
    /// <returns>
    /// <see cref="WebRtcSessionStatus.Success"/>; <see cref="WebRtcSessionStatus.StaleAnswer"/> or
    /// <see cref="WebRtcSessionStatus.DuplicateAnswer"/> when it was ignored; <see cref="WebRtcSessionStatus.InvalidState"/>
    /// without a pending offer; <see cref="WebRtcSessionStatus.InvalidDescription"/>; or <see cref="WebRtcSessionStatus.Closed"/>.
    /// </returns>
    public async Task<WebRtcSessionStatus> SetRemoteAnswerAsync(string sdp, long? offerId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sdp);
        await EnterNegotiationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            WebRtcMediaGeneration? generation;
            List<Offered> offered;
            lock (stateGate)
            {
                WebRtcSessionStatus status = sessionState.ApplyRemoteAnswer(
                    new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Answer, Sdp = sdp },
                    offerId?.ToString(CultureInfo.InvariantCulture),
                    out generation);
                if (status != WebRtcSessionStatus.Success || generation is null)
                {
                    if (status is WebRtcSessionStatus.StaleAnswer or WebRtcSessionStatus.DuplicateAnswer)
                    {
                        WebRtcPeerConnectionLog.AnswerIgnored(logger, offerId, status, latestOfferId);
                    }

                    return status;
                }

                offered = pendingLocalOffer!;
                pendingLocalOffer = null;
                ApplyOfferedLocked(generation, offered);
            }

            await ApplyTransportAsync(generation, cancellationToken).ConfigureAwait(false);
            TryStartSctp();
            WebRtcPeerConnectionLog.AnswerApplied(logger, latestOfferId, generation.Generation);
            return WebRtcSessionStatus.Success;
        }
        finally
        {
            ExitNegotiation();
        }
    }

    /// <summary>
    /// Applies a peer's offer. Audio m-lines of existing transceivers update them; new ones create transceivers (in
    /// <see cref="WebRtcRemoteOfferResult.Added"/>) that are answered inactive unless their direction is set before
    /// <see cref="CreateAnswerAsync"/>; m-lines the peer rejected stop their transceivers. Offers with new ICE credentials
    /// restart ICE once answered; a restart waits for a running one to settle first. On glare a polite connection rolls
    /// its own offer back and asks for negotiation again once this exchange ends.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The connection closed, also while waiting for a running ICE restart.</exception>
    public async Task<WebRtcRemoteOfferResult> SetRemoteOfferAsync(string sdp, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sdp);
        await EnterNegotiationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            WebRtcParsedSessionDescription offer;
            bool hadLocalOffer;
            lock (stateGate)
            {
                hadLocalOffer = sessionState.NegotiationState == WebRtcNegotiationState.HaveLocalOffer;
                WebRtcSessionStatus status = sessionState.ApplyRemoteOffer(
                    new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Offer, Sdp = sdp },
                    null,
                    out offer);
                if (status != WebRtcSessionStatus.Success)
                {
                    if (status == WebRtcSessionStatus.Glare)
                    {
                        WebRtcPeerConnectionLog.Glare(logger, latestOfferId, "this side is not polite and keeps its offer");
                    }

                    return new WebRtcRemoteOfferResult(status, false, []);
                }

                if (hadLocalOffer)
                {
                    // Polite: the local offer was rolled back; its change is negotiated again after this exchange.
                    WebRtcPeerConnectionLog.Glare(logger, latestOfferId, "this side rolled its offer back and answers");
                    pendingLocalOffer = null;
                    negotiationRequests++;
                    if (localRestartPending)
                    {
                        localRestartPending = false;
                        pendingLocalCredentials = null;
                        CancelReservedRestart();
                    }
                }

                if (iceRole is null)
                {
                    iceRole = IceRole.Controlled;
                    ice.SetLocalRole(IceRole.Controlled);
                }
            }

            IceCredentials? offered = FirstCredentials(offer);
            bool restart = remoteCredentials is { } current && offered is { } next &&
                (!string.Equals(current.UsernameFragment, next.UsernameFragment, StringComparison.Ordinal) ||
                 !string.Equals(current.Password, next.Password, StringComparison.Ordinal));
            if (restart)
            {
                try
                {
                    await ReserveRestartAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    lock (stateGate)
                    {
                        _ = sessionState.ApplyRemoteRollback();
                    }

                    throw;
                }

                pendingLocalCredentials = IceCredentials.CreateRandom();
                remoteRestartPending = true;
                BeginRestartGathering();
            }

            var added = new List<WebRtcTransceiver>();
            lock (stateGate)
            {
                pendingRemoteOffer = MapRemoteOfferLocked(offer, added);
                pendingRemoteParsed = offer;
            }

            foreach (WebRtcTransceiver transceiver in added)
            {
                WebRtcPeerConnectionLog.RemoteTransceiverOffered(logger, transceiver.Mid, SdpMediaDirection.Inactive, transceiver.CanAccept);
            }

            WebRtcPeerConnectionLog.RemoteOfferApplied(logger, offer.MediaDescriptions.Length, restart);
            return new WebRtcRemoteOfferResult(WebRtcSessionStatus.Success, restart, added);
        }
        finally
        {
            ExitNegotiation();
        }
    }

    /// <summary>
    /// Answers the applied remote offer: each audio m-line with its transceiver's direction (accepted ones with the
    /// codecs both sides share and the peer's payload types and extension identifiers), the data channel section when
    /// <see cref="WebRtcPeerConnectionOptions.EnableDataChannelSection"/> is on, every other m-line rejected.
    /// The answer takes the DTLS client role for an <c>actpass</c> offer. On the first exchange ICE then connects; for an
    /// offer that restarts ICE, the restart begins.
    /// </summary>
    /// <exception cref="InvalidOperationException">No remote offer is applied, or no m-line of it can be accepted.</exception>
    public async Task<WebRtcSessionDescription> CreateAnswerAsync(CancellationToken cancellationToken = default)
    {
        await EnterNegotiationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            WebRtcMediaGeneration? generation;
            WebRtcSessionDescription answer;
            int acceptedCount;
            lock (stateGate)
            {
                if (sessionState.NegotiationState != WebRtcNegotiationState.HaveRemoteOffer || pendingRemoteOffer is null)
                {
                    throw new InvalidOperationException("No remote offer is waiting for an answer.");
                }
            }

            IceCandidate[] candidates = TakeCandidatesForDescription(out bool complete);
            lock (stateGate)
            {
                WebRtcParsedSessionDescription offer = pendingRemoteParsed;
                ReadOnlySpan<WebRtcMediaDescription> media = offer.MediaDescriptions.Span;
                var sections = new SdpMediaSection[media.Length];
                var bundle = new List<string>();
                bool tagged = false;
                acceptedCount = 0;
                foreach (Remote remote in pendingRemoteOffer!)
                {
                    WebRtcMediaDescription offered = media[remote.Index];
                    SdpMediaSection section = SdpMediaNegotiator.CreateRejected(offered.SdpMedia);
                    if (remote.Data && AnswerSetup(offered.Setup) is var dataSetup && dataSetup != WebRtcDtlsSetup.Unknown)
                    {
                        section = WithProfile(DataChannelSection(offered.Mid ?? dataMid!), dataSetup, tagged ? [] : candidates, !tagged && complete, rtp: false);
                        tagged = true;
                        if (ContainsMid(offer.Sdp.BundleMids.Span, section.Mid))
                        {
                            bundle.Add(section.Mid!);
                        }
                    }
                    else if (remote.Transceiver is { IsStopped: false } transceiver && !offered.IsRejected &&
                        TryAnswerSection(transceiver, offered, out SdpMediaSection answered, out WebRtcDtlsSetup setup))
                    {
                        section = WithProfile(answered, setup, tagged ? [] : candidates, !tagged && complete, rtp: true);
                        tagged = true;
                        acceptedCount += answered.Direction == SdpMediaDirection.Inactive ? 0 : 1;
                        if (ContainsMid(offer.Sdp.BundleMids.Span, section.Mid))
                        {
                            bundle.Add(section.Mid!);
                        }
                    }

                    sections[remote.Index] = section;
                }

                if (!tagged)
                {
                    throw new InvalidOperationException("The offer has no m-line this side can accept.");
                }

                answer = WriteDescription(WebRtcSessionDescriptionType.Answer, sections, bundle, LocalIceCredentials);
                WebRtcSessionStatus status = sessionState.ApplyLocalAnswer(answer, out generation);
                if (status != WebRtcSessionStatus.Success || generation is null)
                {
                    throw new InvalidOperationException($"The local answer was not accepted ({status}).");
                }

                ApplyRemoteOfferedLocked(generation, pendingRemoteOffer);
                pendingRemoteOffer = null;
            }

            await ApplyTransportAsync(generation, cancellationToken).ConfigureAwait(false);
            TryStartSctp();
            WebRtcPeerConnectionLog.AnswerCreated(logger, generation.Generation, acceptedCount);
            return answer;
        }
        finally
        {
            ExitNegotiation();
        }
    }

    /// <summary>Rolls the pending local offer back, as when its answer will never come; any later answer to it is stale.</summary>
    /// <returns>False when no local offer is pending.</returns>
    public async Task<bool> RollbackLocalOfferAsync(CancellationToken cancellationToken = default)
    {
        await EnterNegotiationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (stateGate)
            {
                if (sessionState.RollBackLocalOffer() != WebRtcSessionStatus.Success)
                {
                    return false;
                }

                pendingLocalOffer = null;
                negotiationRequests++;
                if (localRestartPending)
                {
                    localRestartPending = false;
                    pendingLocalCredentials = null;
                    CancelReservedRestart();
                }

                return true;
            }
        }
        finally
        {
            ExitNegotiation();
        }
    }

    internal WebRtcTransceiver? FindTransceiver(string mid)
    {
        lock (stateGate)
        {
            foreach (Line line in lines)
            {
                if (line.Transceiver is { } transceiver && string.Equals(transceiver.Mid, mid, StringComparison.Ordinal))
                {
                    return transceiver;
                }
            }

            return null;
        }
    }

    internal void SetDirection(WebRtcTransceiver transceiver, SdpMediaDirection direction)
    {
        ValidateDirection(direction, nameof(direction));
        bool request;
        lock (stateGate)
        {
            if (transceiver.Direction == direction)
            {
                return;
            }

            transceiver.SetDirectionCore(direction);

            // A transceiver of the pending remote offer is answered with the new direction; any other needs a new offer.
            request = !transceiver.IsStopped &&
                !(pendingRemoteOffer is not null && pendingRemoteOffer.Any(remote => ReferenceEquals(remote.Transceiver, transceiver)));
        }

        if (request)
        {
            RequestNegotiation();
        }
    }

    internal void StopTransceiver(WebRtcTransceiver transceiver)
    {
        lock (stateGate)
        {
            if (transceiver.IsStopped)
            {
                return;
            }

            StopLocked(transceiver);
        }

        WebRtcPeerConnectionLog.TransceiverStopped(logger, transceiver.Mid);
        RequestNegotiation();
    }

    private static void ValidateDirection(SdpMediaDirection direction, string name)
    {
        if (direction is not (SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly or SdpMediaDirection.RecvOnly or SdpMediaDirection.Inactive))
        {
            throw new ArgumentException($"The direction {direction} is not a transceiver direction.", name);
        }
    }

    private static IceCredentials? FirstCredentials(in WebRtcParsedSessionDescription description)
    {
        foreach (WebRtcMediaDescription media in description.MediaDescriptions.Span)
        {
            if (!media.IsRejected && media.IceCredentials is { } credentials)
            {
                return credentials;
            }
        }

        return null;
    }

    private static bool ContainsMid(ReadOnlySpan<string> mids, string? mid)
    {
        if (mid is null)
        {
            return false;
        }

        foreach (string candidate in mids)
        {
            if (string.Equals(candidate, mid, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static SdpMediaDirection Reverse(SdpMediaDirection direction) => direction switch
    {
        SdpMediaDirection.SendOnly => SdpMediaDirection.RecvOnly,
        SdpMediaDirection.RecvOnly => SdpMediaDirection.SendOnly,
        _ => direction
    };

    private static bool Sends(SdpMediaDirection direction) => direction is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly;

    private async Task EnterNegotiationAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closing);
        try
        {
            await negotiation.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(WebRtcPeerConnection));
        }

        lock (stateGate)
        {
            negotiating = true;
        }
    }

    private void ExitNegotiation()
    {
        bool raise;
        int coalesced;
        lock (stateGate)
        {
            negotiating = false;
            raise = TryRaiseNegotiationNeededLocked(out coalesced);
        }

        if (raise)
        {
            RaiseNegotiationNeeded(coalesced);
        }

        try
        {
            negotiation.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool TryRaiseNegotiationNeededLocked(out int coalesced)
    {
        coalesced = negotiationRequests;
        if (negotiationRequests == 0 || negotiationNeededRaised || negotiating ||
            sessionState.NegotiationState != WebRtcNegotiationState.Stable)
        {
            return false;
        }

        negotiationNeededRaised = true;
        return true;
    }

    private void RaiseNegotiationNeeded(int coalesced)
    {
        WebRtcPeerConnectionLog.NegotiationNeeded(logger, coalesced);
        Raise(new WebRtcPeerConnectionEvent { Kind = WebRtcPeerConnectionEventKind.NegotiationNeeded });
    }

    /// <summary>Waits until no ICE restart runs, and holds the restart slot for this one.</summary>
    private async Task ReserveRestartAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closing);
        try
        {
            await restartGate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(WebRtcPeerConnection), "The peer connection closed while an ICE restart was waiting.");
        }

        restartReserved = true;
    }

    private void CancelReservedRestart()
    {
        if (restartReserved)
        {
            restartReserved = false;
            ReleaseRestartGate();
        }
    }

    private string AllocateMidLocked()
    {
        string mid;
        do
        {
            mid = nextMid++.ToString(CultureInfo.InvariantCulture);
        }
        while (usedMids.Contains(mid));

        usedMids.Add(mid);
        return mid;
    }

    private uint NewSsrcLocked()
    {
        Span<byte> bytes = stackalloc byte[4];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            if (ssrc != 0 && !lines.Any(line => line.Transceiver?.LocalSsrc == ssrc))
            {
                return ssrc;
            }
        }
    }

    private WebRtcTransceiver CreateTransceiverLocked(string mid, SdpMediaDirection direction, uint ssrc, SdpMsid? msid, SdpMediaOfferOptions audio, bool remoteOffered)
    {
        var stream = new WebRtcMediaStream(this, mid, ssrc, options.StreamReceiveCapacity);
        var transceiver = new WebRtcTransceiver(this, mid, direction, ssrc, msid, audio, remoteOffered, stream);
        usedMids.Add(mid);
        lines.Add(new Line(mid, transceiver));
        demux.AddTarget(stream);
        if (CurrentPath is not null)
        {
            stream.ReportState(pathState, "The transceiver joined a connected bundle.");
        }

        return transceiver;
    }

    private void StopLocked(WebRtcTransceiver transceiver)
    {
        transceiver.IsStopped = true;
        transceiver.Negotiation = null;
        transceiver.Stream.Apply(null, transceiver.Mid);
        transceiver.Stream.Complete();
        demux.RemoveTarget(transceiver.Stream);
    }

    /// <summary>The local audio of a transceiver, with NACK offered for every codec when enabled.</summary>
    private SdpMediaOfferOptions LocalAudio(WebRtcTransceiver transceiver)
    {
        SdpMediaOfferOptions audio = transceiver.Audio;
        if (!options.EnableNack)
        {
            return audio;
        }

        ReadOnlySpan<SdpMediaFormat> formats = audio.Formats.Span;
        var withNack = new SdpMediaFormat[formats.Length];
        for (int i = 0; i < formats.Length; i++)
        {
            SdpMediaFormat format = formats[i];
            withNack[i] = format;
            if (!options.FormatRules.Find(format.RtpMap.EncodingName).IsAuxiliary(format) &&
                !HasNack(format.RtcpFeedback.Span))
            {
                var feedback = new List<SdpRtcpFeedback>(format.RtcpFeedback.ToArray())
                {
                    new SdpRtcpFeedback { PayloadType = format.PayloadType, Type = "nack" }
                };
                withNack[i] = format with { RtcpFeedback = feedback.ToArray() };
            }
        }

        return audio with { Formats = withNack };
    }

    private static bool HasNack(ReadOnlySpan<SdpRtcpFeedback> feedback)
    {
        foreach (SdpRtcpFeedback item in feedback)
        {
            if (item.Type.Equals("nack", StringComparison.OrdinalIgnoreCase) && item.Parameters is null)
            {
                return true;
            }
        }

        return false;
    }

    private SdpSsrcAttribute[] SsrcAttributes(WebRtcTransceiver transceiver)
    {
        if (transceiver.Msid is { } msid)
        {
            return
            [
                new SdpSsrcAttribute { Ssrc = transceiver.LocalSsrc, Attribute = "cname", Value = cname },
                new SdpSsrcAttribute { Ssrc = transceiver.LocalSsrc, Attribute = "msid", Value = msid.StreamId + " " + msid.TrackId }
            ];
        }

        return [new SdpSsrcAttribute { Ssrc = transceiver.LocalSsrc, Attribute = "cname", Value = cname }];
    }

    private SdpMediaSection OfferSection(WebRtcTransceiver transceiver)
    {
        SdpMediaOfferOptions audio = LocalAudio(transceiver) with
        {
            Mid = transceiver.Mid,
            Port = 9,
            Direction = transceiver.Direction,
            ExtMaps = WebRtcHeaderExtensions.Offered,
            SsrcAttributes = Sends(transceiver.Direction) ? SsrcAttributes(transceiver) : []
        };
        SdpMediaSection section = SdpMediaNegotiator.CreateOffer(audio, RtpProtocol);
        return transceiver.Msid is { } msid && Sends(transceiver.Direction) ? section with { Msids = new[] { msid } } : section;
    }

    private static SdpMediaSection StoppedSection(WebRtcTransceiver transceiver) => new()
    {
        Kind = SdpMediaKind.Audio,
        Mid = transceiver.Mid,
        Protocol = RtpProtocol,
        Port = 0,
        Direction = SdpMediaDirection.Inactive,
        PayloadTypes = transceiver.Audio.Formats.ToArray().Select(format => format.PayloadType).ToArray(),
        RtpMaps = transceiver.Audio.Formats.ToArray().Select(format => format.RtpMap).ToArray()
    };

    private SdpMediaSection DataChannelSection(string mid) => new()
    {
        Kind = SdpMediaKind.Application,
        Mid = mid,
        Protocol = DataChannelProtocol,
        Port = 9,
        Direction = SdpMediaDirection.SendRecv,
        Formats = new[] { DataChannelFormat },
        Attributes = new[]
        {
            new SdpAttribute { Name = "sctp-port", Value = options.SctpPort.ToString(CultureInfo.InvariantCulture) },
            new SdpAttribute { Name = "max-message-size", Value = options.MaxMessageSize.ToString(CultureInfo.InvariantCulture) }
        }
    };

    /// <summary>Adds the WebRTC transport attributes: DTLS setup, rtcp-mux, the dummy connection, and the bundle's candidates.</summary>
    private static SdpMediaSection WithProfile(in SdpMediaSection section, WebRtcDtlsSetup setup, ReadOnlySpan<IceCandidate> candidates, bool endOfCandidates, bool rtp)
    {
        if (!WebRtcSessionDescriptionBuilder.TryFormatSetup(setup, out string setupText) ||
            !WebRtcSessionDescriptionBuilder.TryFormatLocalCandidates(candidates, out string[] formatted))
        {
            throw new InvalidOperationException("The local description could not be written.");
        }

        return section with
        {
            Setup = setupText,
            RtcpMux = rtp,
            RtcpReducedSize = rtp,
            IceCandidates = formatted,
            EndOfCandidates = endOfCandidates
        };
    }

    private WebRtcSessionDescription WriteDescription(WebRtcSessionDescriptionType type, IReadOnlyList<SdpMediaSection> sections, List<string> bundle, IceCredentials credentials)
    {
        if (!WebRtcSessionDescriptionBuilder.TryCreateFingerprint(localCertificate, CertificateFingerprintAlgorithm.Sha256, out SdpFingerprint fingerprint))
        {
            throw new InvalidOperationException("The certificate fingerprint could not be computed.");
        }

        var connectedSections = new SdpMediaSection[sections.Count];
        for (int i = 0; i < connectedSections.Length; i++)
        {
            connectedSections[i] = sections[i] with { Connection = WebRtcSessionDescriptionBuilder.DummyConnection };
        }

        var session = new SdpSessionDescription
        {
            Origin = $"- {sessionId.ToString(CultureInfo.InvariantCulture)} {(++descriptionVersion).ToString(CultureInfo.InvariantCulture)} IN IP4 127.0.0.1",
            SessionName = "-",
            BundleMids = bundle.ToArray(),
            Fingerprints = new[] { fingerprint },
            IceUsernameFragment = credentials.UsernameFragment,
            IcePassword = credentials.Password,
            Attributes = new[] { new SdpAttribute { Name = "ice-options", Value = "trickle" } },
            MediaSections = connectedSections
        };

        var buffer = new ArrayBufferWriter<char>();
        SdpStatus status = new SdpWriter().TryWrite(session, buffer);
        if (status != SdpStatus.Success)
        {
            throw new InvalidOperationException($"The local description could not be written ({status}).");
        }

        return new WebRtcSessionDescription { Type = type, Sdp = new string(buffer.WrittenSpan) };
    }

    /// <summary>Answers one offered audio m-line with a transceiver's direction and formats.</summary>
    private bool TryAnswerSection(WebRtcTransceiver transceiver, in WebRtcMediaDescription offered, out SdpMediaSection answered, out WebRtcDtlsSetup setup)
    {
        answered = default;
        setup = AnswerSetup(offered.Setup);
        if (setup == WebRtcDtlsSetup.Unknown)
        {
            return false;
        }

        SdpMediaOfferOptions audio = LocalAudio(transceiver) with
        {
            Mid = offered.Mid ?? transceiver.Mid,
            Port = 9,
            Direction = transceiver.Direction,
            ExtMaps = WebRtcHeaderExtensions.Offered,
            SsrcAttributes = SsrcAttributes(transceiver)
        };
        if (!SdpMediaNegotiator.TryAnswer(offered.SdpMedia, audio, RtpProtocol, SdpAnswerPolicy.Default, options.FormatRules, out answered))
        {
            return false;
        }

        bool sending = Sends(answered.Direction);
        answered = answered with
        {
            SsrcAttributes = sending ? answered.SsrcAttributes : ReadOnlyMemory<SdpSsrcAttribute>.Empty,
            Msids = sending && transceiver.Msid is { } msid ? new[] { msid } : ReadOnlyMemory<SdpMsid>.Empty
        };
        return true;
    }

    /// <summary>The answer's <c>a=setup</c> for an offered one (RFC 5763 section 5): the DTLS client for <c>actpass</c> unless the first exchange made this side the server.</summary>
    private WebRtcDtlsSetup AnswerSetup(WebRtcDtlsSetup offered) => offered switch
    {
        WebRtcDtlsSetup.Active => WebRtcDtlsSetup.Passive,
        WebRtcDtlsSetup.Passive => WebRtcDtlsSetup.Active,
        WebRtcDtlsSetup.ActPass => dtlsRole == DtlsRole.Server ? WebRtcDtlsSetup.Passive : WebRtcDtlsSetup.Active,
        _ => WebRtcDtlsSetup.Unknown
    };

    /// <summary>Whether an m-line is a WebRTC data channel section (RFC 8841: <c>UDP/DTLS/SCTP</c> or <c>TCP/DTLS/SCTP</c>, format <c>webrtc-datachannel</c>).</summary>
    private static bool IsDataChannelSection(in WebRtcMediaDescription section)
    {
        if (section.SdpMedia.Kind != SdpMediaKind.Application ||
            section.SdpMedia.Protocol is not ({ } protocol) ||
            !protocol.EndsWith("DTLS/SCTP", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string format in section.SdpMedia.Formats.Span)
        {
            if (format.Equals(DataChannelFormat, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Maps the m-lines of a remote offer to transceivers, creating ones for new audio m-lines.</summary>
    private List<Remote> MapRemoteOfferLocked(in WebRtcParsedSessionDescription offer, List<WebRtcTransceiver> added)
    {
        var mapped = new List<Remote>();
        ReadOnlySpan<WebRtcMediaDescription> media = offer.MediaDescriptions.Span;
        for (int i = 0; i < media.Length; i++)
        {
            WebRtcMediaDescription section = media[i];
            WebRtcTransceiver? transceiver = null;
            if (section.SdpMedia.Kind == SdpMediaKind.Audio)
            {
                string mid = section.Mid ?? "m" + i.ToString(CultureInfo.InvariantCulture);
                transceiver = FindTransceiverLocked(mid);
                if (section.IsRejected)
                {
                    if (transceiver is { IsStopped: false })
                    {
                        StopLocked(transceiver);
                    }
                }
                else if (transceiver is null)
                {
                    transceiver = CreateTransceiverLocked(mid, SdpMediaDirection.Inactive, NewSsrcLocked(), null, options.Audio, remoteOffered: true);
                    added.Add(transceiver);
                }

                if (transceiver is not null)
                {
                    transceiver.CanAccept = !section.IsRejected && !transceiver.IsStopped && CanAnswerWithSendRecv(transceiver, section);
                }
            }
            else if (IsDataChannelSection(section) && options.EnableDataChannelSection && !section.IsRejected &&
                     (dataMid is null || string.Equals(dataMid, section.Mid, StringComparison.Ordinal)))
            {
                string mid = section.Mid ?? "m" + i.ToString(CultureInfo.InvariantCulture);
                if (dataMid is null)
                {
                    dataMid = mid;
                    usedMids.Add(mid);
                    lines.Add(new Line(mid, null));
                }

                mapped.Add(new Remote(i, null, Data: true));
                continue;
            }
            else if (section.Mid is { } other)
            {
                usedMids.Add(other);
            }

            mapped.Add(new Remote(i, transceiver));
        }

        return mapped;
    }

    /// <summary>Whether the m-line would be accepted with this side sending and receiving (a transceiver still inactive answers it inactive).</summary>
    private bool CanAnswerWithSendRecv(WebRtcTransceiver transceiver, in WebRtcMediaDescription section)
    {
        SdpMediaOfferOptions audio = LocalAudio(transceiver) with { Mid = section.Mid ?? transceiver.Mid, Direction = SdpMediaDirection.SendRecv };
        return section.Setup is WebRtcDtlsSetup.Active or WebRtcDtlsSetup.Passive or WebRtcDtlsSetup.ActPass &&
            SdpMediaNegotiator.TryAnswer(section.SdpMedia, audio, RtpProtocol, SdpAnswerPolicy.Default, options.FormatRules, out _);
    }

    private WebRtcTransceiver? FindTransceiverLocked(string mid)
    {
        foreach (Line line in lines)
        {
            if (line.Transceiver is { } transceiver && string.Equals(transceiver.Mid, mid, StringComparison.Ordinal))
            {
                return transceiver;
            }
        }

        return null;
    }


    /// <summary>Applies an answer to this side's offer to every offered m-line.</summary>
    private void ApplyOfferedLocked(WebRtcMediaGeneration generation, List<Offered> offered)
    {
        ReadOnlySpan<WebRtcMediaDescription> answers = generation.Answer.MediaDescriptions.Span;
        for (int i = 0; i < offered.Count; i++)
        {
            Offered line = offered[i];
            WebRtcMediaDescription? answer = FindSection(answers, line.Mid, i);
            if (line.Transceiver is { } transceiver)
            {
                if (transceiver.IsStopped)
                {
                    continue;
                }

                if (answer is not { } answered || answered.IsRejected || answered.SdpMedia.PayloadTypes.IsEmpty)
                {
                    StopLocked(transceiver);
                    continue;
                }

                SetNegotiationLocked(transceiver, new WebRtcTransceiverNegotiation(
                    generation.Generation,
                    WebRtcNegotiationRole.Offerer,
                    line.Section,
                    answered.SdpMedia,
                    Reverse(answered.SdpMedia.Direction),
                    WebRtcHeaderExtensions.FindId(answered.SdpMedia.ExtMaps.Span, WebRtcHeaderExtensions.AudioLevelUri),
                    WebRtcHeaderExtensions.FindId(answered.SdpMedia.ExtMaps.Span, WebRtcHeaderExtensions.MidUri),
                    HasNack(answered.SdpMedia),
                    RemoteSsrcs(answered.SdpMedia)));
            }
            else
            {
                dataChannel = answer is { } answered
                    ? new WebRtcDataChannelSection(line.Mid, !answered.IsRejected, IntAttribute(answered.SdpMedia, "sctp-port"), LongAttribute(answered.SdpMedia, "max-message-size"))
                    : new WebRtcDataChannelSection(line.Mid, false, null, null);
            }
        }

        if (dtlsRole is null)
        {
            WebRtcDtlsSetup remote = FirstLive(answers)?.Setup ?? WebRtcDtlsSetup.Passive;
            dtlsRole = remote == WebRtcDtlsSetup.Active ? DtlsRole.Server : DtlsRole.Client;
        }

        RefreshRoutingLocked();
    }

    /// <summary>Applies this side's answer to the m-lines of the remote offer.</summary>
    private void ApplyRemoteOfferedLocked(WebRtcMediaGeneration generation, List<Remote> remote)
    {
        ReadOnlySpan<WebRtcMediaDescription> offers = generation.Offer.MediaDescriptions.Span;
        ReadOnlySpan<WebRtcMediaDescription> answers = generation.Answer.MediaDescriptions.Span;
        foreach (Remote line in remote)
        {
            if (line.Data)
            {
                SdpMediaSection offeredData = offers[line.Index].SdpMedia;
                dataChannel = new WebRtcDataChannelSection(
                    dataMid!,
                    !answers[line.Index].IsRejected,
                    IntAttribute(offeredData, "sctp-port"),
                    LongAttribute(offeredData, "max-message-size"));
                continue;
            }

            if (line.Transceiver is not { } transceiver || transceiver.IsStopped)
            {
                continue;
            }

            WebRtcMediaDescription answered = answers[line.Index];
            if (answered.IsRejected)
            {
                StopLocked(transceiver);
                continue;
            }

            SetNegotiationLocked(transceiver, new WebRtcTransceiverNegotiation(
                generation.Generation,
                WebRtcNegotiationRole.Answerer,
                answered.SdpMedia,
                offers[line.Index].SdpMedia,
                answered.SdpMedia.Direction,
                WebRtcHeaderExtensions.FindId(answered.SdpMedia.ExtMaps.Span, WebRtcHeaderExtensions.AudioLevelUri),
                WebRtcHeaderExtensions.FindId(answered.SdpMedia.ExtMaps.Span, WebRtcHeaderExtensions.MidUri),
                HasNack(answered.SdpMedia),
                RemoteSsrcs(offers[line.Index].SdpMedia)));
        }

        if (dtlsRole is null)
        {
            WebRtcDtlsSetup local = FirstLive(answers)?.Setup ?? WebRtcDtlsSetup.Active;
            dtlsRole = local == WebRtcDtlsSetup.Passive ? DtlsRole.Server : DtlsRole.Client;
        }

        RefreshRoutingLocked();
    }

    private void SetNegotiationLocked(WebRtcTransceiver transceiver, WebRtcTransceiverNegotiation negotiated)
    {
        transceiver.Negotiation = negotiated;
        transceiver.Stream.Apply(negotiated, transceiver.Mid);
    }

    /// <summary>Rebuilds the SSRC table and MID extension identifiers from the negotiations, and replays held packets.</summary>
    private void RefreshRoutingLocked()
    {
        var named = new List<(uint, IWebRtcStreamTarget)>();
        var midIds = new HashSet<int>();
        foreach (Line line in lines)
        {
            if (line.Transceiver is { IsStopped: false, Negotiation: { } negotiated } transceiver)
            {
                foreach (uint ssrc in negotiated.RemoteSsrcs.Span)
                {
                    named.Add((ssrc, transceiver.Stream));
                }

                if (negotiated.MidExtensionId > 0)
                {
                    midIds.Add(negotiated.MidExtensionId);
                }
            }
        }

        demux.SetMidExtensionIds(midIds);
        demux.SetDescriptionSsrcs(named);
    }

    /// <summary>ICE after an exchange: credentials and candidates; the first connect or a restart.</summary>
    private async Task ApplyTransportAsync(WebRtcMediaGeneration generation, CancellationToken cancellationToken)
    {
        WebRtcParsedSessionDescription remote = generation.RemoteDescription;
        bool first = !transportStarted;
        bool restart = !first && (localRestartPending || remoteRestartPending || generation.IceRestart);
        if (first)
        {
            peerIdentity = FirstLive(remote.MediaDescriptions.Span)?.ExpectedPeerIdentity;
            await ice.SetRemoteCredentialsAsync(generation.RemoteIceCredentials, cancellationToken).ConfigureAwait(false);
        }

        // A lite peer (a=ice-lite) only answers checks: this side is controlling and nominates (RFC 8445 section 6.1.1).
        await ice.SetRemoteIceLiteAsync(generation.RemoteIceLite, cancellationToken).ConfigureAwait(false);
        remoteCredentials = generation.RemoteIceCredentials;
        if (restart)
        {
            // A peer that changed only its own credentials restarts against this side's current ones.
            IceCredentials local = LocalIceCredentials;

            // The description carried these: candidates trickled from now on name them, even before the agent restarts.
            committedLocalCredentials = local;
            localRestartPending = false;
            remoteRestartPending = false;
            pendingLocalCredentials = null;
            if (!restartReserved)
            {
                await ReserveRestartAsync(cancellationToken).ConfigureAwait(false);
            }

            restartReserved = false;
            BeginIceRestart(generation.RemoteIceCredentials, local, generation.LocalRole == WebRtcNegotiationRole.Offerer);
        }
        else
        {
            pendingLocalCredentials = null;
            if (restartReserved)
            {
                CancelReservedRestart();
            }
        }

        bool end = false;
        int ignored = 0;
        foreach (WebRtcMediaDescription media in remote.MediaDescriptions.ToArray())
        {
            ignored += media.IgnoredCandidateCount;
            if (media.IsRejected)
            {
                continue;
            }

            foreach (IceCandidate candidate in media.IceCandidates.ToArray())
            {
                if (candidate.IsTcp && !UsesIceTcp)
                {
                    // A tcp passive candidate with ICE-TCP off (or relay-only): ignored like any unusable line.
                    ignored++;
                    continue;
                }

                await ice.AddRemoteCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
            }

            end |= media.SdpMedia.EndOfCandidates;
        }

        if (ignored != 0)
        {
            WebRtcPeerConnectionLog.RemoteCandidatesIgnored(logger, ignored);
        }

        var held = new List<IceCandidate>();
        bool heldEnd;
        lock (stateGate)
        {
            while (sessionState.TryTakePendingRemoteCandidate(out IceCandidate candidate))
            {
                held.Add(candidate);
            }

            heldEnd = sessionState.TryTakePendingEndOfCandidates();
        }

        foreach (IceCandidate candidate in held)
        {
            await ice.AddRemoteCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
        }

        if (end || heldEnd)
        {
            await ice.EndRemoteCandidatesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (first)
        {
            transportStarted = true;
            StartTransport();
        }
    }

    private static WebRtcMediaDescription? FindSection(ReadOnlySpan<WebRtcMediaDescription> media, string mid, int index)
    {
        foreach (WebRtcMediaDescription candidate in media)
        {
            if (string.Equals(candidate.Mid, mid, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return (uint)index < (uint)media.Length && media[index].Mid is null ? media[index] : null;
    }

    private static WebRtcMediaDescription? FirstLive(ReadOnlySpan<WebRtcMediaDescription> media)
    {
        foreach (WebRtcMediaDescription candidate in media)
        {
            if (!candidate.IsRejected)
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool HasNack(in SdpMediaSection section)
    {
        foreach (SdpRtcpFeedback feedback in section.RtcpFeedback.Span)
        {
            if (feedback.Type.Equals("nack", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(feedback.Parameters))
            {
                return true;
            }
        }

        return false;
    }

    private static uint[] RemoteSsrcs(in SdpMediaSection section)
    {
        var ssrcs = new List<uint>();
        foreach (SdpSsrcAttribute attribute in section.SsrcAttributes.Span)
        {
            if (!ssrcs.Contains(attribute.Ssrc))
            {
                ssrcs.Add(attribute.Ssrc);
            }
        }

        return [.. ssrcs];
    }

    private static int? IntAttribute(in SdpMediaSection section, string name) =>
        LongAttribute(section, name) is { } value and >= int.MinValue and <= int.MaxValue ? (int)value : null;

    private static long? LongAttribute(in SdpMediaSection section, string name)
    {
        foreach (SdpAttribute attribute in section.Attributes.Span)
        {
            if (attribute.Name.Equals(name, StringComparison.Ordinal) &&
                long.TryParse(attribute.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>One m-line of the connection, in order: a transceiver, or the data channel section.</summary>
    private sealed record Line(string Mid, WebRtcTransceiver? Transceiver);

    /// <summary>One m-line of the pending local offer.</summary>
    private sealed record Offered(string Mid, WebRtcTransceiver? Transceiver, SdpMediaSection Section);

    /// <summary>One m-line of the pending remote offer, by index: its transceiver for audio, or the data channel section.</summary>
    private sealed record Remote(int Index, WebRtcTransceiver? Transceiver, bool Data = false);
}
