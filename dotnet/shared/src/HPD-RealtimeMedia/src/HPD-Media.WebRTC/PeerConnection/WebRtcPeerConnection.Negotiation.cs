#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC;

// The type and its namespace share a name; inside HPD.Media the namespace would win.
using RtpTransport = HPD.Media.RtpTransport.RtpTransport;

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
    private bool extmapAllowMixed;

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
                    if (line.Transceiver is not { IsStopped: true } && line.Rejected is null)
                    {
                        return line.Mid;
                    }
                }

                return null;
            }
        }
    }

    /// <summary>
    /// Adds a transceiver (W3C <c>addTransceiver</c>) with a new media identifier (<c>"0"</c>, <c>"1"</c>, …, never reused) and a
    /// sender and receiver on the connection's <see cref="Transport"/>, and asks for negotiation. The sender's SSRC is random
    /// unless <see cref="WebRtcTransceiverInit.LocalSsrc"/> says otherwise.
    /// </summary>
    /// <param name="init">What the transceiver carries and how.</param>
    /// <exception cref="ArgumentException">The direction is not defined, the SSRC is in use, or an encoding is invalid (<see cref="RtpTransport.AddSender"/>).</exception>
    /// <exception cref="NotSupportedException">The connection has no codecs of the kind, the encodings are more than the kind takes, or an encoding sets a scalability mode.</exception>
    public WebRtcTransceiver AddTransceiver(WebRtcTransceiverInit init)
    {
        ArgumentNullException.ThrowIfNull(init);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ValidateDirection(init.Direction, nameof(init));
        ArgumentNullException.ThrowIfNull(init.StreamIds, nameof(init));
        if (!Enum.IsDefined(init.Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(init), init.Kind, "The media kind is not defined.");
        }

        if (options.Codecs.For(init.Kind).Count == 0)
        {
            throw new NotSupportedException($"The connection has no codecs of the kind {init.Kind} (WebRtcPeerConnectionOptions.Codecs).");
        }

        WebRtcTransceiver transceiver;
        lock (stateGate)
        {
            string mid = AllocateMidLocked();
            SdpMsid[] msids = Msids(init.StreamIds, init.TrackId);
            transceiver = CreateTransceiverLocked(mid, init.Kind, init.Direction, init.LocalSsrc, init.SendEncodings, msids, remoteOffered: false);
        }

        WebRtcPeerConnectionLog.TransceiverAdded(logger, transceiver.Mid, init.Direction, transceiver.Sender.CurrentEncoding(0).Ssrc!.Value);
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
                    RecycleSectionsLocked();
                    if (options.EnableDataChannelSection && dataMid is null &&
                        (!options.DataChannelSectionRequiresVideo ||
                         lines.Exists(line => line.Transceiver is { Kind: RtpMediaKind.Video, IsStopping: false, IsStopped: false })))
                    {
                        dataMid = AllocateMidLocked();
                        lines.Add(new Line(dataMid, null));
                    }

                    bool tagged = false;
                    foreach (Line line in lines)
                    {
                        bool associates = false;
                        SdpMediaSection section;
                        if (line.Transceiver is { } transceiver)
                        {
                            // A transceiver stopped before any description named it has no line, so it is not here (RFC 9429 section 5.2.2).
                            associates |= !transceiver.Associated;
                            transceiver.Associated = true;
                            section = transceiver.IsStopping || transceiver.IsStopped ? StoppedSection(line) : OfferSection(transceiver);
                        }
                        else
                        {
                            section = line.Rejected ?? DataChannelSection(line.Mid);
                        }

                        bool live = section.Port != 0;
                        if (live)
                        {
                            section = WithProfile(section, WebRtcDtlsSetup.ActPass, tagged ? [] : candidates, !tagged && complete, line.Transceiver is not null);
                            bundle.Add(line.Mid);
                            tagged = true;
                        }

                        sections.Add(section);
                        offered.Add(new Offered(line.Mid, line.Transceiver, section, associates));
                    }

                    if (sections.Count == 0)
                    {
                        throw new InvalidOperationException("An offer needs at least one transceiver or the data channel section.");
                    }

                    WebRtcSessionDescription description = WriteDescription(WebRtcSessionDescriptionType.Offer, sections, bundle, credentials, extmapAllowMixed: true);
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
    /// Applies a peer's offer. Audio and video m-lines of existing transceivers update them; new ones create transceivers (in
    /// <see cref="WebRtcRemoteOfferResult.Added"/>, in m-line order) that are answered inactive unless their direction is set before
    /// <see cref="CreateAnswerAsync"/>; m-lines the offer shows as rejected (port 0 without <c>a=bundle-only</c>) stop their transceivers
    /// here, before the answer, with no <see cref="WebRtcTransceiver.RejectionReason"/>. A transceiver this side cannot answer has
    /// <see cref="WebRtcTransceiver.CanAccept"/> false and, once answered, a rejection reason. Offers with new ICE credentials
    /// restart ICE once answered; a restart waits for a running one to settle first, or replaces it
    /// (<see cref="WebRtcPeerConnectionOptions.ReplaceRunningRestart"/>). On glare a polite connection rolls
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
                    UnassociateLocked(pendingLocalOffer);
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
    /// Answers the applied remote offer: each audio and video m-line with its transceiver's direction (accepted ones with the
    /// codecs both sides share for that direction and the peer's payload types and extension identifiers; a direction for which
    /// they share none is narrowed), the data channel section when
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
                    else if (remote.Transceiver is { IsStopped: false, IsStopping: false } transceiver && !offered.IsRejected &&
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

                KeepOneCongestionMechanism(sections);

                answer = WriteDescription(WebRtcSessionDescriptionType.Answer, sections, bundle, LocalIceCredentials, SdpMediaNegotiator.AnswersExtmapAllowMixed(offer.Sdp, true));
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

                UnassociateLocked(pendingLocalOffer);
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

    // A rolled-back offer associated nothing (W3C setLocalDescription "rollback"): the peer's offer may take its new transceivers, by kind.
    private static void UnassociateLocked(List<Offered>? offered)
    {
        foreach (Offered line in offered ?? [])
        {
            if (line.Associates && line.Transceiver is { } transceiver)
            {
                transceiver.Associated = false;
            }
        }
    }

    // A transceiver no description has named holds its media identifier only until the peer uses it for a section of its own.
    private void FreeMidsLocked(in WebRtcParsedSessionDescription offer)
    {
        var offered = new HashSet<string>(StringComparer.Ordinal);
        foreach (WebRtcMediaDescription media in offer.MediaDescriptions.Span)
        {
            if (media.Mid is { } mid)
            {
                offered.Add(mid);
                usedMids.Add(mid);
            }
        }

        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Transceiver is { Associated: false } transceiver && offered.Contains(lines[i].Mid))
            {
                transceiver.Mid = AllocateMidLocked();
                lines[i] = new Line(transceiver.Mid, transceiver);
            }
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
            if (transceiver.IsStopping || transceiver.IsStopped)
            {
                throw new InvalidOperationException("The transceiver is stopped; its direction cannot change.");
            }

            if (transceiver.Direction == direction)
            {
                return;
            }

            transceiver.SetDirectionCore(direction);

            // A transceiver of the pending remote offer is answered with the new direction; any other needs a new offer.
            request = !(pendingRemoteOffer is not null && pendingRemoteOffer.Any(remote => ReferenceEquals(remote.Transceiver, transceiver)));
        }

        if (request)
        {
            RequestNegotiation();
        }
    }

    internal void SetFormatParameters(WebRtcTransceiver transceiver, string mimeType, string? parameters)
    {
        string prefix = transceiver.Kind == RtpMediaKind.Audio ? "audio/" : "video/";
        if (!mimeType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || mimeType.Length == prefix.Length)
        {
            throw new ArgumentException($"A {transceiver.Kind} transceiver takes parameters of a {prefix}* codec.", nameof(mimeType));
        }

        foreach (string parameter in (parameters ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (parameter.IndexOf('=') <= 0 || parameter.AsSpan().ContainsAny('\r', '\n'))
            {
                throw new ArgumentException($"'{parameter}' is not a name=value format parameter.", nameof(parameters));
            }
        }

        bool request;
        lock (stateGate)
        {
            if (transceiver.IsStopping || transceiver.IsStopped)
            {
                throw new InvalidOperationException("The transceiver is stopped; its format parameters cannot change.");
            }

            KeyValuePair<string, string>[] next =
            [
                .. transceiver.FormatParameters.Where(entry => !entry.Key.Equals(mimeType, StringComparison.OrdinalIgnoreCase)),
                .. string.IsNullOrWhiteSpace(parameters) ? [] : new[] { KeyValuePair.Create(mimeType, parameters) }
            ];
            if (next.AsSpan().SequenceEqual(transceiver.FormatParameters))
            {
                return;
            }

            transceiver.FormatParameters = next;
            request = !(pendingRemoteOffer is not null && pendingRemoteOffer.Any(remote => ReferenceEquals(remote.Transceiver, transceiver)));
        }

        if (request)
        {
            RequestNegotiation();
        }
    }

    /// <summary>
    /// A section's <c>a=fmtp</c> lines with what its transceiver states beside the codecs' own
    /// (<see cref="WebRtcTransceiver.SetFormatParameters"/>).
    /// </summary>
    private static SdpMediaSection WithFormatParameters(in SdpMediaSection section, WebRtcTransceiver transceiver)
    {
        KeyValuePair<string, string>[] wanted = transceiver.FormatParameters;
        if (wanted.Length == 0)
        {
            return section;
        }

        var fmtps = new List<SdpFmtp>(section.Fmtps.ToArray());
        foreach (SdpRtpMap map in section.RtpMaps.Span)
        {
            foreach ((string mimeType, string parameters) in wanted)
            {
                if (!mimeType.AsSpan(mimeType.IndexOf('/') + 1).Equals(map.EncodingName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int index = fmtps.FindIndex(fmtp => fmtp.PayloadType == map.PayloadType);
                var merged = new SdpFmtp { PayloadType = map.PayloadType, Parameters = Merge(index < 0 ? null : fmtps[index].Parameters, parameters) };
                if (index < 0)
                {
                    fmtps.Add(merged);
                }
                else
                {
                    fmtps[index] = merged;
                }
            }
        }

        return section with { Fmtps = fmtps.ToArray() };

        static string Merge(string? stated, string added)
        {
            static ReadOnlySpan<char> Name(string parameter) => parameter.AsSpan(0, Math.Max(parameter.IndexOf('='), 0)).Trim();

            string[] replacing = added.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            IEnumerable<string> kept = (stated ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(parameter =>
                {
                    foreach (string other in replacing)
                    {
                        if (Name(parameter).Equals(Name(other), StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }

                    return true;
                });
            return string.Join(';', kept.Concat(replacing));
        }
    }

    internal void SetStreams(WebRtcTransceiver transceiver, IReadOnlyList<string> streamIds)
    {
        bool request;
        lock (stateGate)
        {
            if (transceiver.IsStopping || transceiver.IsStopped)
            {
                throw new InvalidOperationException("The transceiver is stopped; its streams cannot change.");
            }

            SdpMsid[] msids = Msids(streamIds, transceiver.Msid?.TrackId ?? Guid.NewGuid().ToString());
            if (msids.AsSpan().SequenceEqual(transceiver.Msids))
            {
                return;
            }

            transceiver.Msids = msids;
            request = !(pendingRemoteOffer is not null && pendingRemoteOffer.Any(remote => ReferenceEquals(remote.Transceiver, transceiver)));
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
            if (transceiver.IsStopping || transceiver.IsStopped)
            {
                return;
            }

            BeginStopLocked(transceiver);
        }

        WebRtcPeerConnectionLog.TransceiverStopped(logger, transceiver.Mid);
        RequestNegotiation();
    }

    /// <summary>
    /// The codecs a transceiver's preferences name, after the checks of W3C <c>setCodecPreferences</c> and RFC 9429 section 4.2.6:
    /// duplicates are removed, a codec the connection does not list is refused, and a list of nothing but telephone-event,
    /// comfort noise, RED, FEC, or RTX is refused. An empty list resets to the connection's codecs.
    /// </summary>
    internal IReadOnlyList<RtpCodecCapability> ValidateCodecPreferences(WebRtcTransceiver transceiver, IReadOnlyList<RtpCodecCapability> codecs)
    {
        if (transceiver.IsStopping || transceiver.IsStopped)
        {
            throw new InvalidOperationException("The transceiver is stopped; its codec preferences cannot change.");
        }

        var chosen = new List<RtpCodecCapability>(codecs.Count);
        bool media = false;
        for (int i = 0; i < codecs.Count; i++)
        {
            RtpCodecCapability codec = codecs[i] ?? throw new ArgumentNullException(nameof(codecs));
            if (codec.Kind != transceiver.Kind || codecTable.Find(codec) is not { } known)
            {
                throw new ArgumentException($"The codec {codec.MimeType} is not one the connection offers for {transceiver.Kind}.", nameof(codecs));
            }

            if (chosen.Any(existing => existing.SameCodec(known)))
            {
                continue;
            }

            chosen.Add(known);
            media |= !known.IsAuxiliary;
        }

        if (chosen.Count != 0 && !media)
        {
            throw new ArgumentException("The preferences hold only telephone-event, comfort noise, RED, FEC, or RTX; at least one codec that carries media is required.", nameof(codecs));
        }

        return chosen;
    }

    internal void OnCodecPreferencesChanged(WebRtcTransceiver transceiver)
    {
        // The preferences apply from the next description; a transceiver already negotiated needs one.
        if (transceiver.Negotiation is not null)
        {
            RequestNegotiation();
        }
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

    // Only a section that receives asks for the send time: the estimate behind REMB (draft-alvestrand-rmcat-remb-03) reads it from what
    // arrives. goog-remb itself stays on every section: bundled sections that share a payload type list it with identical feedback
    // (RFC 9143 section 9.1.1), and what is sent does not take it (WebRtcNegotiatedMedia).
    private static SdpMediaSection AskSendTimeToReceive(SdpMediaSection offer) =>
        offer.Direction is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly
            ? offer
            : offer with { ExtMaps = offer.ExtMaps.ToArray().Where(static map => !map.Uri.Equals(RtpHeaderExtension.AbsoluteSendTimeUri, StringComparison.Ordinal)).ToArray() };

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

    /// <summary>
    /// Waits until no ICE restart runs, and holds the restart slot for this one; with
    /// <see cref="WebRtcPeerConnectionOptions.ReplaceRunningRestart"/> the running one is stopped first.
    /// </summary>
    private async Task ReserveRestartAsync(CancellationToken cancellationToken)
    {
        if (options.ReplaceRunningRestart && Volatile.Read(ref restartStop) is { } running)
        {
            try
            {
                await running.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // It settled meanwhile.
            }
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closing);
        try
        {
            await restartGate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(WebRtcPeerConnection), "The peer connection closed while an ICE restart was waiting.");
        }

        // Closing stops the running restart too, and it may free the gate before this wait hears of the close.
        if (closing.IsCancellationRequested)
        {
            ReleaseRestartGate();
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

    private static SdpMsid[] Msids(IReadOnlyList<string> streamIds, string? trackId)
    {
        // a=msid (RFC 8830) names a track, so it is written only with a track id; a track in no stream is "-".
        if (trackId is null)
        {
            return [];
        }

        if (streamIds.Count == 0)
        {
            return [new SdpMsid { StreamId = "-", TrackId = trackId }];
        }

        var msids = new SdpMsid[streamIds.Count];
        for (int i = 0; i < msids.Length; i++)
        {
            msids[i] = new SdpMsid { StreamId = streamIds[i] ?? throw new ArgumentNullException(nameof(streamIds)), TrackId = trackId };
        }

        return msids;
    }

    private WebRtcTransceiver CreateTransceiverLocked(string mid, RtpMediaKind kind, SdpMediaDirection direction, uint? ssrc, IReadOnlyList<RtpEncodingParameters>? encodings, SdpMsid[] msids, bool remoteOffered)
    {
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = kind, Ssrc = ssrc, Encodings = encodings });
        RtpReceiver receiver;
        try
        {
            receiver = transport.AddReceiver(new RtpReceiverInit { Kind = kind });
        }
        catch
        {
            _ = transport.RemoveSender(sender);
            throw;
        }

        var transceiver = new WebRtcTransceiver(this, mid, kind, direction, msids, remoteOffered, sender, receiver)
        {
            Associated = remoteOffered
        };
        usedMids.Add(mid);
        lines.Add(new Line(mid, transceiver));
        return transceiver;
    }

    /// <summary>
    /// Stops a transceiver (W3C <c>stop()</c>): the sender says BYE and nothing more is sent or received. One that no description
    /// named is stopped for good and leaves the connection; one that did is stopped once the exchange that rejects its m-line is applied.
    /// </summary>
    private void BeginStopLocked(WebRtcTransceiver transceiver)
    {
        transceiver.IsStopping = true;
        transceiver.Negotiation = null;
        ReleaseMediaLocked(transceiver);
        if (!transceiver.Associated)
        {
            transceiver.IsStopped = true;
            lines.RemoveAll(line => ReferenceEquals(line.Transceiver, transceiver));
        }
    }

    /// <summary>Ends a transceiver whose m-line was rejected in an applied exchange, by this side or by the peer.</summary>
    private void StopLocked(WebRtcTransceiver transceiver)
    {
        transceiver.IsStopping = true;
        transceiver.IsStopped = true;
        transceiver.Negotiation = null;
        ReleaseMediaLocked(transceiver);
    }

    /// <summary>Takes the transceiver's sender and receiver off the transport: the sender's SSRC ends with an RTCP BYE, and reading the receiver completes.</summary>
    private void ReleaseMediaLocked(WebRtcTransceiver transceiver)
    {
        if (transceiver.SenderOrNull is { } sender)
        {
            _ = transport.RemoveSender(sender);
        }

        if (transceiver.ReceiverOrNull is { } receiver)
        {
            _ = transport.RemoveReceiver(receiver);
        }
    }

    /// <summary>
    /// Gives new transceivers the m-sections that were rejected in an applied exchange, in order, each with its new media identifier
    /// (RFC 9429 section 5.2.2: a zero-port section is recycled, not reopened).
    /// </summary>
    private void RecycleSectionsLocked()
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Transceiver is not { Associated: false, IsStopping: false })
            {
                continue;
            }

            int slot = lines.FindIndex(0, i, IsRecyclable);
            if (slot < 0)
            {
                continue;
            }

            Line moved = lines[i];
            lines.RemoveAt(i);
            lines[slot] = moved;
            i--;
        }
    }

    /// <summary>A section rejected in an applied exchange, which a new one may take the place of (RFC 9429 section 5.2.2).</summary>
    private static bool IsRecyclable(Line line) =>
        line.Transceiver is { IsStopped: true, Associated: true } || (line.Transceiver is null && line.Rejected is not null);

    private IReadOnlyList<RtpCodecCapability> Selection(WebRtcTransceiver transceiver) =>
        transceiver.CodecPreferences.Count != 0 ? transceiver.CodecPreferences : options.Codecs.For(transceiver.Kind);

    /// <summary>The codecs of a selection a section of a direction lists (design V-S5 section 3.2): an inactive one lists what either way uses.</summary>
    private static RtpCodecCapability[] ForDirection(IReadOnlyList<RtpCodecCapability> selection, SdpMediaDirection direction) =>
    [
        .. selection.Where(codec => direction switch
        {
            SdpMediaDirection.SendRecv => codec.CanEncode && codec.CanDecode,
            SdpMediaDirection.SendOnly => codec.CanEncode,
            SdpMediaDirection.RecvOnly => codec.CanDecode,
            _ => true
        })
    ];

    /// <summary>
    /// A direction and the ones it narrows to when the codecs for it give nothing: a section is acceptable when any direction has a codec,
    /// and receiving comes before sending.
    /// </summary>
    private static SdpMediaDirection[] Narrowings(SdpMediaDirection direction) => direction switch
    {
        SdpMediaDirection.SendRecv => [SdpMediaDirection.SendRecv, SdpMediaDirection.RecvOnly, SdpMediaDirection.SendOnly, SdpMediaDirection.Inactive],
        SdpMediaDirection.SendOnly => [SdpMediaDirection.SendOnly, SdpMediaDirection.Inactive],
        SdpMediaDirection.RecvOnly => [SdpMediaDirection.RecvOnly, SdpMediaDirection.Inactive],
        _ => [SdpMediaDirection.Inactive]
    };

    private static SdpMediaKind SdpKind(RtpMediaKind kind) => kind == RtpMediaKind.Audio ? SdpMediaKind.Audio : SdpMediaKind.Video;

    /// <summary>
    /// The sources this side sends: the media SSRC with its cname and msid, and, when <paramref name="withRtx"/> and the sender has an RTX stream
    /// (RFC 4588 section 4), the RTX SSRC with its own (RFC 5576 section 4.2). The RTX SSRC is the transport's: it is reserved for the offer or answer
    /// that names it before the negotiated format is applied. A section with simulcast names its streams by rid and lists no sources; where this is
    /// called for a sender with several encodings without simulcast, the source is that of the largest size, the one that is sent.
    /// </summary>
    private SdpSsrcAttribute[] SsrcAttributes(WebRtcTransceiver transceiver, bool withRtx = false)
    {
        RtpEncodingParameters encoding = transceiver.Sender.CurrentEncoding(transceiver.Sender.LargestEncoding);
        var attributes = new List<SdpSsrcAttribute>(4);
        AddSource(attributes, encoding.Ssrc!.Value, transceiver);
        if (withRtx && encoding.RtxSsrc is { } rtx)
        {
            AddSource(attributes, rtx, transceiver);
        }

        return [.. attributes];
    }

    private void AddSource(List<SdpSsrcAttribute> attributes, uint ssrc, WebRtcTransceiver transceiver)
    {
        attributes.Add(new SdpSsrcAttribute { Ssrc = ssrc, Attribute = "cname", Value = cname });
        if (transceiver.Msid is { } msid)
        {
            attributes.Add(new SdpSsrcAttribute { Ssrc = ssrc, Attribute = "msid", Value = msid.StreamId + " " + msid.TrackId });
        }
    }

    /// <summary>The <c>a=ssrc-group:FID</c> of the sender and its RTX stream, or none while it has no RTX stream.</summary>
    private static SdpSsrcGroup[] SsrcGroups(WebRtcTransceiver transceiver)
    {
        RtpEncodingParameters encoding = transceiver.Sender.CurrentEncoding(transceiver.Sender.LargestEncoding);
        return encoding.RtxSsrc is not { } rtx
            ? []
            : [new SdpSsrcGroup { Semantics = SdpSsrcGroup.FlowIdentification, Ssrcs = new[] { encoding.Ssrc!.Value, rtx } }];
    }

    /// <summary>
    /// The offered section of a transceiver: the codecs of its direction, narrowed when the selection has none for it, and for video the RTX
    /// formats with the stream they are sent on.
    /// </summary>
    private SdpMediaSection OfferSection(WebRtcTransceiver transceiver)
    {
        IReadOnlyList<RtpCodecCapability> selection = Selection(transceiver);
        SdpMediaDirection direction = transceiver.Direction;
        RtpCodecCapability[] codecs = [];
        foreach (SdpMediaDirection candidate in Narrowings(transceiver.Direction))
        {
            codecs = ForDirection(selection, candidate);
            direction = candidate;
            if (codecs.Any(codec => !codec.IsAuxiliary))
            {
                break;
            }
        }

        SdpMediaFormat[] formats = codecTable.OfferFormats(codecs);
        bool withRtx = transceiver.Kind == RtpMediaKind.Video && Sends(direction) &&
            formats.Any(format => format.RtpMap.EncodingName.Equals("rtx", StringComparison.OrdinalIgnoreCase));
        if (withRtx)
        {
            transport.ReserveRtxSsrc(transceiver.Sender);
        }

        bool named = Sends(direction) || transceiver.HasBeenNegotiatedToSend;
        bool namesRtx = withRtx || KeepsRtx(transceiver, Sends(direction));

        // RFC 8853 section 5.1, and RFC 9429 section 5.2.2: the rids and their order stay as they are in every offer of the section.
        SdpRid[] rids = [];
        SdpSimulcast? simulcast = null;
        if (transceiver.Sender.EncodingCount > 1)
        {
            rids = new SdpRid[transceiver.Sender.EncodingCount];
            for (int i = 0; i < rids.Length; i++)
            {
                rids[i] = new SdpRid { Id = transceiver.Sender.CurrentEncoding(i).Rid!, Direction = SdpRidDirection.Send };
            }

            simulcast = new SdpSimulcast { Send = string.Join(';', rids.Select(rid => rid.Id)) };
        }

        var local = new SdpMediaOfferOptions
        {
            Kind = SdpKind(transceiver.Kind),
            Formats = formats,
            Mid = transceiver.Mid,
            Port = 9,
            Direction = direction,
            ExtMaps = simulcast is null ? extensionRegistry.Offer(transceiver.Kind) : extensionRegistry.OfferSimulcast(transceiver.Kind),
            SsrcAttributes = named && simulcast is null ? SsrcAttributes(transceiver, namesRtx) : [],
            SsrcGroups = namesRtx && simulcast is null ? SsrcGroups(transceiver) : [],
            Rids = rids,
            Simulcast = simulcast
        };
        SdpMediaSection section = WithFormatParameters(AskSendTimeToReceive(SdpMediaNegotiator.CreateOffer(local, RtpProtocol)), transceiver);
        return transceiver.Msids.Length != 0 && named ? section with { Msids = transceiver.Msids } : section;
    }

    /// <summary>A rejected section (port 0, no <c>a=msid</c>): the peer's own for a section this side never offered, else the formats this side offers.</summary>
    private SdpMediaSection StoppedSection(Line line)
    {
        WebRtcTransceiver transceiver = line.Transceiver!;
        if (line.Rejected is { } rejected)
        {
            return rejected;
        }

        SdpMediaFormat[] formats = codecTable.All(transceiver.Kind);
        return new SdpMediaSection
        {
            Kind = SdpKind(transceiver.Kind),
            Mid = transceiver.Mid,
            Protocol = RtpProtocol,
            Port = 0,
            Direction = SdpMediaDirection.Inactive,
            PayloadTypes = formats.Select(format => format.PayloadType).ToArray(),
            RtpMaps = formats.Select(format => format.RtpMap).ToArray()
        };
    }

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


    private static readonly SdpConnectionData DummyConnection = new()
    {
        AddressType = SdpAddressType.IP4,
        Address = "0.0.0.0"
    };

    private static bool TryCreateFingerprint(LocalCertificate certificate, CertificateFingerprintAlgorithm algorithm, out SdpFingerprint fingerprint)
    {
        fingerprint = default;
        byte[] rawData = certificate.Certificate.RawData;
        (string name, byte[] hash) = algorithm switch
        {
            CertificateFingerprintAlgorithm.Sha256 => ("sha-256", SHA256.HashData(rawData)),
            CertificateFingerprintAlgorithm.Sha384 => ("sha-384", SHA384.HashData(rawData)),
            CertificateFingerprintAlgorithm.Sha512 => ("sha-512", SHA512.HashData(rawData)),
            _ => (string.Empty, [])
        };

        if (hash.Length == 0)
        {
            return false;
        }

        fingerprint = new SdpFingerprint { Algorithm = name, Fingerprint = hash };
        return true;
    }

    private static bool TryFormatSetup(WebRtcDtlsSetup setup, out string value)
    {
        value = setup switch
        {
            WebRtcDtlsSetup.Active => "active",
            WebRtcDtlsSetup.Passive => "passive",
            WebRtcDtlsSetup.ActPass => "actpass",
            WebRtcDtlsSetup.HoldConn => "holdconn",
            _ => string.Empty
        };
        return value.Length != 0;
    }

    private static bool TryFormatLocalCandidates(ReadOnlySpan<IceCandidate> candidates, out string[] formattedCandidates)
    {
        formattedCandidates = new string[candidates.Length];
        for (int i = 0; i < candidates.Length; i++)
        {
            var writer = new ArrayBufferWriter<char>();
            if (!IceCandidateParser.TryWrite(candidates[i], writer))
            {
                formattedCandidates = [];
                return false;
            }

            ReadOnlySpan<char> candidate = writer.WrittenSpan;
            const string Prefix = "candidate:";
            formattedCandidates[i] = candidate.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                ? candidate[Prefix.Length..].ToString()
                : candidate.ToString();
        }

        return true;
    }

    /// <summary>Adds the WebRTC transport attributes: DTLS setup, rtcp-mux, the dummy connection, and the bundle's candidates.</summary>
    private static SdpMediaSection WithProfile(in SdpMediaSection section, WebRtcDtlsSetup setup, ReadOnlySpan<IceCandidate> candidates, bool endOfCandidates, bool rtp)
    {
        if (!TryFormatSetup(setup, out string setupText) ||
            !TryFormatLocalCandidates(candidates, out string[] formatted))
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

    private WebRtcSessionDescription WriteDescription(WebRtcSessionDescriptionType type, IReadOnlyList<SdpMediaSection> sections, List<string> bundle, IceCredentials credentials, bool extmapAllowMixed)
    {
        if (!TryCreateFingerprint(localCertificate, CertificateFingerprintAlgorithm.Sha256, out SdpFingerprint fingerprint))
        {
            throw new InvalidOperationException("The certificate fingerprint could not be computed.");
        }

        var connectedSections = new SdpMediaSection[sections.Count];
        for (int i = 0; i < connectedSections.Length; i++)
        {
            connectedSections[i] = sections[i] with { Connection = DummyConnection };
        }

        var session = new SdpSessionDescription
        {
            Origin = $"- {sessionId.ToString(CultureInfo.InvariantCulture)} {(++descriptionVersion).ToString(CultureInfo.InvariantCulture)} IN IP4 127.0.0.1",
            SessionName = "-",
            BundleMids = bundle.ToArray(),
            Fingerprints = new[] { fingerprint },
            IceUsernameFragment = credentials.UsernameFragment,
            IcePassword = credentials.Password,
            Attributes = extmapAllowMixed
                ? new[] { new SdpAttribute { Name = "ice-options", Value = "trickle" }, new SdpAttribute { Name = SdpMediaNegotiator.ExtmapAllowMixedAttribute } }
                : new[] { new SdpAttribute { Name = "ice-options", Value = "trickle" } },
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

    /// <summary>Answers one offered audio or video m-line with a transceiver's direction and formats.</summary>
    private bool TryAnswerSection(WebRtcTransceiver transceiver, in WebRtcMediaDescription offered, out SdpMediaSection answered, out WebRtcDtlsSetup setup)
    {
        answered = default;
        setup = AnswerSetup(offered.Setup);
        if (setup == WebRtcDtlsSetup.Unknown)
        {
            return false;
        }

        SdpMediaDirection wanted = SdpMediaNegotiator.AnswerDirection(offered.SdpMedia.Direction, transceiver.Direction);
        if (!TryMatchSection(transceiver, offered.SdpMedia, Narrowings(wanted), offered.Mid ?? transceiver.Mid, out answered))
        {
            return false;
        }

        bool sending = Sends(answered.Direction);
        bool withRtx = sending && AnswersRtx(answered, Selection(transceiver));
        if (withRtx)
        {
            // The answer names the stream RTX will be sent on: its SSRC is drawn now (unique among the transport's, in its collision rules), and the
            // transport keeps it when it applies this answer.
            transport.ReserveRtxSsrc(transceiver.Sender);
        }

        bool named = sending || transceiver.HasBeenNegotiatedToSend;
        bool namesRtx = withRtx || KeepsRtx(transceiver, sending);
        answered = WithFormatParameters(answered, transceiver) with
        {
            SsrcAttributes = named ? SsrcAttributes(transceiver, namesRtx) : ReadOnlyMemory<SdpSsrcAttribute>.Empty,
            SsrcGroups = namesRtx ? SsrcGroups(transceiver) : ReadOnlyMemory<SdpSsrcGroup>.Empty,
            Msids = named && transceiver.Msids.Length != 0 ? transceiver.Msids : ReadOnlyMemory<SdpMsid>.Empty
        };
        return true;
    }

    /// <summary>Whether a section that does not send now still names the RTX stream it sent on before: a source that was named stays.</summary>
    private static bool KeepsRtx(WebRtcTransceiver transceiver, bool sending) =>
        !sending && transceiver.HasBeenNegotiatedToSend && transceiver.Sender.CurrentEncoding(transceiver.Sender.LargestEncoding).RtxSsrc is not null;

    /// <summary>
    /// Whether an answered section negotiates RTX for what this side sends (RFC 4588): its send codec has <c>nack</c> and an RTX format of the answer names it
    /// by <c>apt</c>. Only then does the transport send RTX, so only then does the answer name an RTX stream.
    /// </summary>
    private bool AnswersRtx(in SdpMediaSection answered, IReadOnlyList<RtpCodecCapability> selection)
    {
        RtpCodecParameters? codec = WebRtcNegotiatedMedia.SendCodec(answered, options.FormatRules, codecTable, selection);
        return codec is not null &&
            codec.RtcpFeedback.Contains(RtpRtcpFeedback.Nack) &&
            WebRtcNegotiatedMedia.SendRtx(answered, options.FormatRules, codec) is not null;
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

    private static bool HasVideo(ReadOnlySpan<WebRtcMediaDescription> media)
    {
        foreach (WebRtcMediaDescription section in media)
        {
            if (section.SdpMedia.Kind == SdpMediaKind.Video && !section.IsRejected)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Maps the m-lines of a remote offer to transceivers (RFC 9429 section 5.10): an audio or video section the peer will receive
    /// (sendrecv or recvonly) takes the first transceiver of its kind the application added that no section named; any other new
    /// section of them creates a transceiver, inactive until its direction is set. Without codecs of its kind a new section gets a
    /// transceiver that has nothing to answer with, so the answer rejects it (<see cref="WebRtcRejectionReason.NoCommonCodec"/>). The
    /// connection's m-line order is the offer's afterwards, so a rejected section the peer recycled (section 5.2.2) is gone.
    /// </summary>
    private List<Remote> MapRemoteOfferLocked(in WebRtcParsedSessionDescription offer, List<WebRtcTransceiver> added)
    {
        FreeMidsLocked(offer);
        var mapped = new List<Remote>();
        var order = new List<string>();
        ReadOnlySpan<WebRtcMediaDescription> media = offer.MediaDescriptions.Span;
        bool takesData = options.EnableDataChannelSection && (!options.DataChannelSectionRequiresVideo || dataMid is not null || HasVideo(media));
        for (int i = 0; i < media.Length; i++)
        {
            WebRtcMediaDescription section = media[i];
            WebRtcTransceiver? transceiver = null;
            string mid = section.Mid ?? "m" + i.ToString(CultureInfo.InvariantCulture);
            order.Add(mid);
            usedMids.Add(mid);
            if (!section.IsRejected)
            {
                // A section that was only a placeholder until now, and which the peer offers live under the same identifier.
                lines.RemoveAll(line => line.Transceiver is null && line.Rejected is not null && string.Equals(line.Mid, mid, StringComparison.Ordinal));
            }

            if (section.SdpMedia.Kind is SdpMediaKind.Audio or SdpMediaKind.Video)
            {
                RtpMediaKind kind = section.SdpMedia.Kind == SdpMediaKind.Audio ? RtpMediaKind.Audio : RtpMediaKind.Video;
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
                    if (options.Codecs.For(kind).Count == 0)
                    {
                        transceiver = CreateRejectedTransceiverLocked(mid, kind, section);
                        added.Add(transceiver);
                    }
                    else
                    {
                        transceiver = AssociateOrCreateLocked(mid, kind, section, added);
                    }
                }

                if (transceiver is not null)
                {
                    transceiver.CanAccept = !section.IsRejected && !transceiver.IsStopping && !transceiver.IsStopped &&
                        options.Codecs.For(kind).Count != 0 && CanAnswer(transceiver, section);
                }
            }
            else if (IsDataChannelSection(section) && takesData && !section.IsRejected &&
                     (dataMid is null || string.Equals(dataMid, section.Mid, StringComparison.Ordinal)))
            {
                if (dataMid is null)
                {
                    dataMid = mid;
                    lines.Add(new Line(mid, null));
                }

                mapped.Add(new Remote(i, null, Data: true));
                continue;
            }

            // A section with no transceiver is still an m-line: later offers repeat it rejected (RFC 3264 section 8).
            if (transceiver is null && !lines.Exists(line => string.Equals(line.Mid, mid, StringComparison.Ordinal)))
            {
                lines.Add(new Line(mid, null, SdpMediaNegotiator.CreateRejected(section.SdpMedia)));
            }

            mapped.Add(new Remote(i, transceiver));
        }

        OrderLinesLocked(order);
        return mapped;
    }

    // The m-lines of the next description stay in the offer's order (RFC 3264 section 8), whatever order the application added its
    // transceivers in; the ones no section named follow. A rejected section the offer no longer has was recycled by the peer.
    private void OrderLinesLocked(List<string> order)
    {
        var ordered = new List<Line>(lines.Count);
        foreach (string mid in order)
        {
            int index = lines.FindIndex(line => string.Equals(line.Mid, mid, StringComparison.Ordinal));
            if (index >= 0)
            {
                ordered.Add(lines[index]);
                lines.RemoveAt(index);
            }
        }

        ordered.AddRange(lines.Where(line => !IsRecyclable(line)));
        lines.Clear();
        lines.AddRange(ordered);
    }

    /// <summary>A new section: the first unassociated transceiver of its kind the application added takes it when the peer receives; else one is created.</summary>
    private WebRtcTransceiver AssociateOrCreateLocked(string mid, RtpMediaKind kind, in WebRtcMediaDescription section, List<WebRtcTransceiver> added)
    {
        if (section.SdpMedia.Direction is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly)
        {
            for (int slot = 0; slot < lines.Count; slot++)
            {
                if (lines[slot].Transceiver is { Associated: false, IsStopping: false, IsStopped: false, IsRemoteOffered: false } candidate && candidate.Kind == kind)
                {
                    candidate.Mid = mid;
                    candidate.Associated = true;
                    lines[slot] = new Line(mid, candidate);
                    return candidate;
                }
            }
        }

        WebRtcTransceiver created = CreateTransceiverLocked(mid, kind, SdpMediaDirection.Inactive, null, null, [], remoteOffered: true);
        added.Add(created);
        return created;
    }

    /// <summary>The transceiver of a section this connection has no codecs for: it has no sender or receiver, and the answer rejects it.</summary>
    private WebRtcTransceiver CreateRejectedTransceiverLocked(string mid, RtpMediaKind kind, in WebRtcMediaDescription section)
    {
        var transceiver = new WebRtcTransceiver(this, mid, kind, SdpMediaDirection.Inactive, [], remoteOffered: true, sender: null, receiver: null)
        {
            Associated = true,
            IsStopping = true,
            RejectionReason = WebRtcRejectionReason.NoCommonCodec
        };
        lines.Add(new Line(mid, transceiver, SdpMediaNegotiator.CreateRejected(section.SdpMedia)));
        return transceiver;
    }

    /// <summary>Whether the m-line would be accepted in some direction (a transceiver still inactive answers it inactive).</summary>
    private bool CanAnswer(WebRtcTransceiver transceiver, in WebRtcMediaDescription section) =>
        section.Setup is WebRtcDtlsSetup.Active or WebRtcDtlsSetup.Passive or WebRtcDtlsSetup.ActPass &&
        TryMatchSection(transceiver, section.SdpMedia, Narrowings(SdpMediaDirection.SendRecv), section.Mid ?? transceiver.Mid, out _);

    // Answers with the first of the directions whose codecs share a primary format with the offer. What the connection only answers is
    // added: the other congestion feedback mechanism, and RTX for each primary codec.
    private bool TryMatchSection(WebRtcTransceiver transceiver, in SdpMediaSection offered, SdpMediaDirection[] directions, string mid, out SdpMediaSection answered)
    {
        IReadOnlyList<RtpCodecCapability> selection = Selection(transceiver);
        foreach (SdpMediaDirection direction in directions)
        {
            var local = new SdpMediaOfferOptions
            {
                Kind = SdpKind(transceiver.Kind),
                Formats = codecTable.AnswerFormats(ForDirection(selection, direction)),
                Mid = mid,
                Port = 9,
                Direction = direction,
                ExtMaps = extensionRegistry.Answerable(transceiver.Kind),
                SsrcAttributes = SsrcAttributes(transceiver)
            };
            if (SdpMediaNegotiator.TryAnswer(offered, local, RtpProtocol, SdpAnswerPolicy.Default, options.FormatRules, out answered))
            {
                return true;
            }
        }

        answered = default;
        return false;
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
        extmapAllowMixed = HasAllowMixed(generation.Offer) && HasAllowMixed(generation.Answer);
        LearnLocked(generation.Answer, own: false);
        foreach (Offered line in offered)
        {
            if (line.Section.Port != 0 && line.Section.Kind != SdpMediaKind.Application)
            {
                codecTable.Learn(line.Section, own: true);
            }
        }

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

                bool rejected = answer is not { } found || found.IsRejected || found.SdpMedia.PayloadTypes.IsEmpty;
                if (transceiver.IsStopping)
                {
                    // Stopped once the exchange that rejects its m-line is applied; one that stopped after a live section went out is rejected by the next offer.
                    if (line.Section.Port == 0 || rejected)
                    {
                        StopLocked(transceiver);
                    }

                    continue;
                }

                if (rejected)
                {
                    StopLocked(transceiver);
                    continue;
                }

                WebRtcMediaDescription answered = answer!.Value;
                RtpCodecParameters? codec = WebRtcNegotiatedMedia.SendCodec(answered.SdpMedia, options.FormatRules, codecTable, Selection(transceiver));
                SetNegotiationLocked(transceiver, new WebRtcTransceiverNegotiation(
                    generation.Generation,
                    WebRtcNegotiationRole.Offerer,
                    line.Section,
                    answered.SdpMedia,
                    Reverse(answered.SdpMedia.Direction),
                    extensionRegistry.Negotiated(answered.SdpMedia.ExtMaps.Span, localWroteAnswer: false, transceiver.Kind),
                    codec,
                    WebRtcNegotiatedMedia.SendAuxiliaryCodecs(answered.SdpMedia, options.FormatRules),
                    WebRtcNegotiatedMedia.ReceiveCodecs(line.Section, options.FormatRules),
                    RemoteSources(answered.SdpMedia),
                    WebRtcNegotiatedMedia.SendRtx(answered.SdpMedia, options.FormatRules, codec))
                {
                    // Only an answer that lets this side send says which sizes it takes.
                    SendRids = transceiver.Sender.EncodingCount > 1 && answered.SdpMedia.Direction is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly
                        ? SdpMediaNegotiator.SimulcastReceiveRids(answered.SdpMedia.Attributes.Span)
                        : null
                });
            }
            else if (string.Equals(line.Mid, dataMid, StringComparison.Ordinal))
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

        RecordCongestionMechanismLocked();
        ApplyMediaLocked();
    }

    /// <summary>Records the payload types of a peer's (or the agreed) description's live media sections, and its header extension identifiers.</summary>
    private void LearnLocked(in WebRtcParsedSessionDescription description, bool own)
    {
        foreach (WebRtcMediaDescription media in description.MediaDescriptions.Span)
        {
            if (media.SdpMedia.Kind is SdpMediaKind.Audio or SdpMediaKind.Video)
            {
                extensionRegistry.Learn(media.SdpMedia.ExtMaps.Span);
                if (!media.IsRejected)
                {
                    codecTable.Learn(media.SdpMedia, own);
                }
            }
        }
    }

    /// <summary>Applies this side's answer to the m-lines of the remote offer.</summary>
    private void ApplyRemoteOfferedLocked(WebRtcMediaGeneration generation, List<Remote> remote)
    {
        ReadOnlySpan<WebRtcMediaDescription> offers = generation.Offer.MediaDescriptions.Span;
        ReadOnlySpan<WebRtcMediaDescription> answers = generation.Answer.MediaDescriptions.Span;
        extmapAllowMixed = HasAllowMixed(generation.Offer) && HasAllowMixed(generation.Answer);
        LearnLocked(generation.Answer, own: false);
        LearnLocked(generation.Offer, own: false);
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
            if (answered.IsRejected || transceiver.IsStopping)
            {
                if (answered.IsRejected && !transceiver.IsStopping && !offers[line.Index].IsRejected &&
                    transceiver.RejectionReason == WebRtcRejectionReason.None)
                {
                    // The peer offered the section live and this side had nothing to answer it with.
                    transceiver.RejectionReason = WebRtcRejectionReason.NoCommonCodec;
                }

                StopLocked(transceiver);
                continue;
            }

            RtpCodecParameters? codec = WebRtcNegotiatedMedia.SendCodec(answered.SdpMedia, options.FormatRules, codecTable, Selection(transceiver));
            SetNegotiationLocked(transceiver, new WebRtcTransceiverNegotiation(
                generation.Generation,
                WebRtcNegotiationRole.Answerer,
                answered.SdpMedia,
                offers[line.Index].SdpMedia,
                answered.SdpMedia.Direction,
                extensionRegistry.Negotiated(answered.SdpMedia.ExtMaps.Span, localWroteAnswer: true, transceiver.Kind),
                codec,
                WebRtcNegotiatedMedia.SendAuxiliaryCodecs(answered.SdpMedia, options.FormatRules),
                WebRtcNegotiatedMedia.ReceiveCodecs(answered.SdpMedia, options.FormatRules),
                RemoteSources(offers[line.Index].SdpMedia),
                WebRtcNegotiatedMedia.SendRtx(answered.SdpMedia, options.FormatRules, codec))
            {
                // An answer of this side never agrees to simulcast (design V-S6 section 3.6): a sender with several encodings sends its largest.
                SendRids = []
            });
        }

        if (dtlsRole is null)
        {
            WebRtcDtlsSetup local = FirstLive(answers)?.Setup ?? WebRtcDtlsSetup.Active;
            dtlsRole = local == WebRtcDtlsSetup.Passive ? DtlsRole.Server : DtlsRole.Client;
        }

        RecordCongestionMechanismLocked();
        ApplyMediaLocked();
    }

    /// <summary>
    /// One congestion feedback mechanism for the whole BUNDLE group, chosen in the answer and kept across re-offers (RFC 8888 section 6; design
    /// section 8): the mechanism the connection negotiated before while a section still lists it, else transport-wide feedback when both are listed
    /// (R3). Of the two transport-wide sequence numbers, draft-01 wins when any section lists it (R12).
    /// </summary>
    private void KeepOneCongestionMechanism(SdpMediaSection[] sections)
    {
        SdpCongestionMechanisms listed = SdpCongestionMechanisms.None;
        bool draft01 = false;
        foreach (SdpMediaSection section in sections)
        {
            if (section.Kind is SdpMediaKind.Audio or SdpMediaKind.Video && section.Port != 0)
            {
                listed |= SdpCongestionControl.Of(section);
                draft01 |= SdpCongestionControl.HasDraft01SequenceNumber(section);
            }
        }

        SdpCongestionMechanisms chosen = SdpCongestionControl.Choose(listed, congestionMechanism);
        for (int i = 0; i < sections.Length; i++)
        {
            if (sections[i].Kind is SdpMediaKind.Audio or SdpMediaKind.Video && sections[i].Port != 0)
            {
                sections[i] = SdpCongestionControl.Restrict(sections[i], chosen, draft01);
            }
        }
    }

    /// <summary>Remembers the mechanism the applied exchange settled on, so the next exchange keeps it.</summary>
    private void RecordCongestionMechanismLocked()
    {
        SdpCongestionMechanisms listed = SdpCongestionMechanisms.None;
        foreach (Line line in lines)
        {
            if (line.Transceiver is { IsStopped: false, IsStopping: false, Negotiation: { } negotiated })
            {
                // The answer is the peer's section when this side offered, and this side's own when it answered.
                listed |= SdpCongestionControl.Of(negotiated.LocalRole == WebRtcNegotiationRole.Offerer ? negotiated.RemoteSection : negotiated.LocalSection);
            }
        }

        SdpCongestionMechanisms chosen = SdpCongestionControl.Choose(listed, congestionMechanism);
        if (chosen != congestionMechanism)
        {
            congestionMechanism = chosen;
            WebRtcPeerConnectionLog.CongestionMechanismNegotiated(logger, chosen);
        }
    }

    private static bool HasAllowMixed(in WebRtcParsedSessionDescription description)
    {
        foreach (SdpAttribute attribute in description.Sdp.Attributes.Span)
        {
            if (attribute.Name.Equals(SdpMediaNegotiator.ExtmapAllowMixedAttribute, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void SetNegotiationLocked(WebRtcTransceiver transceiver, WebRtcTransceiverNegotiation negotiated) =>
        transceiver.Negotiation = negotiated;

    /// <summary>
    /// Gives the transport what the exchange settled: the connection's one header-extension space (RFC 9143 section 12), each
    /// sender's codec, auxiliary payload types, and media identifier, and each receiver's payload types, media identifier,
    /// and remote SSRCs. The transport applies it from the next packet and replays the packets it held for SSRCs the descriptions now name.
    /// </summary>
    private void ApplyMediaLocked()
    {
        var extensions = new List<RtpHeaderExtension>();
        var senders = new List<RtpSenderParameters>();
        var receivers = new List<RtpReceiverParameters>();
        bool reducedSize = true;
        foreach (Line line in lines)
        {
            if (line.Transceiver is not { IsStopped: false, IsStopping: false, Negotiation: { } negotiated } transceiver ||
                transceiver.SenderOrNull is not { } sender ||
                transceiver.ReceiverOrNull is not { } receiver)
            {
                continue;
            }

            foreach (RtpHeaderExtension extension in negotiated.Extensions)
            {
                MergeExtension(extensions, extension);
            }

            reducedSize &= negotiated.LocalSection.RtcpReducedSize && negotiated.RemoteSection.RtcpReducedSize;
            senders.Add(new RtpSenderParameters
            {
                Sender = sender,
                CanSend = negotiated.CanSend,
                Codec = negotiated.Codec,
                AuxiliaryCodecs = negotiated.SendAuxiliaryCodecs,
                Rtx = negotiated.SendRtx,
                Mid = transceiver.Mid,
                SendRids = negotiated.SendRids
            });
            receivers.Add(new RtpReceiverParameters
            {
                Receiver = receiver,
                CanReceive = negotiated.CanReceive,
                Codecs = negotiated.ReceiveCodecs,
                Mid = transceiver.Mid,
                RemoteSources = negotiated.RemoteSources.ToArray()
            });
        }

        transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = extensions,
            AllowMixedHeaderExtensions = extmapAllowMixed,
            RtcpMux = true,
            ReducedSizeRtcp = senders.Count != 0 && reducedSize,
            Senders = senders,
            Receivers = receivers
        });
    }

    /// <summary>One identifier names one extension in the whole bundle; sections that differ in direction merge into the widest.</summary>
    private static void MergeExtension(List<RtpHeaderExtension> extensions, RtpHeaderExtension extension)
    {
        for (int i = 0; i < extensions.Count; i++)
        {
            RtpHeaderExtension existing = extensions[i];
            if (!existing.Uri.Equals(extension.Uri, StringComparison.Ordinal))
            {
                continue;
            }

            bool send = existing.Direction != RtpHeaderExtensionDirection.ReceiveOnly || extension.Direction != RtpHeaderExtensionDirection.ReceiveOnly;
            bool receive = existing.Direction != RtpHeaderExtensionDirection.SendOnly || extension.Direction != RtpHeaderExtensionDirection.SendOnly;
            extensions[i] = existing with
            {
                Direction = send && receive ? RtpHeaderExtensionDirection.SendReceive : send ? RtpHeaderExtensionDirection.SendOnly : RtpHeaderExtensionDirection.ReceiveOnly
            };
            return;
        }

        extensions.Add(extension);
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

    /// <summary>
    /// Reads the sources a section names (RFC 5576): the media SSRCs of its <c>a=ssrc</c> lines in order, each with the RTX SSRC an
    /// <c>a=ssrc-group:FID</c> pairs it with (RFC 5576 section 4.2: a FID group has exactly two SSRCs, the original first). The RTX SSRC of a
    /// pair is no media source, so it is not listed on its own: it would otherwise be routed as media and its packets read as skipped
    /// sequence numbers. A FID group of another size, or one that names an SSRC twice, pairs nothing.
    /// </summary>
    private static RtpRemoteSource[] RemoteSources(in SdpMediaSection section)
    {
        var rtxOf = new Dictionary<uint, uint>();
        var rtxSsrcs = new HashSet<uint>();
        foreach (SdpSsrcGroup group in section.SsrcGroups.Span)
        {
            ReadOnlySpan<uint> pair = group.Ssrcs.Span;
            if (group.Semantics.Equals(SdpSsrcGroup.FlowIdentification, StringComparison.Ordinal) &&
                pair.Length == 2 && pair[0] != pair[1] && !rtxSsrcs.Contains(pair[0]) && !rtxOf.ContainsKey(pair[0]) && !rtxOf.ContainsKey(pair[1]))
            {
                rtxOf[pair[0]] = pair[1];
                rtxSsrcs.Add(pair[1]);
            }
        }

        var sources = new List<RtpRemoteSource>();
        var seen = new HashSet<uint>();
        foreach (SdpSsrcAttribute attribute in section.SsrcAttributes.Span)
        {
            if (rtxSsrcs.Contains(attribute.Ssrc) || !seen.Add(attribute.Ssrc))
            {
                continue;
            }

            sources.Add(new RtpRemoteSource(attribute.Ssrc, rtxOf.TryGetValue(attribute.Ssrc, out uint rtx) ? rtx : null));
        }

        // A paired media SSRC the description gives no a=ssrc line for is still a source (RFC 5576 section 4.2 lets a group name it alone).
        foreach ((uint media, uint rtx) in rtxOf)
        {
            if (seen.Add(media))
            {
                sources.Add(new RtpRemoteSource(media, rtx));
            }
        }

        return [.. sources];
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

    /// <summary>One m-line of the connection, in order: a transceiver, the data channel section, or neither. <paramref name="Rejected"/> is the rejected section of a peer's section this side cannot take, which later offers repeat.</summary>
    private sealed record Line(string Mid, WebRtcTransceiver? Transceiver, SdpMediaSection? Rejected = null);

    /// <summary>One m-line of the pending local offer.</summary>
    private sealed record Offered(string Mid, WebRtcTransceiver? Transceiver, SdpMediaSection Section, bool Associates);

    /// <summary>One m-line of the pending remote offer, by index: its transceiver, or the data channel section.</summary>
    private sealed record Remote(int Index, WebRtcTransceiver? Transceiver, bool Data = false);
}
