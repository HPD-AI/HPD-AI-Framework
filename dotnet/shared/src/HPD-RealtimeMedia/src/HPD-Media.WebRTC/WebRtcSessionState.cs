#nullable enable

using System.Globalization;
using HPD.Media.Sdp;

namespace HPD.Media.WebRTC;

/// <summary>
/// Identifies the offer/answer state of a WebRTC session, following the JSEP signaling states
/// that matter to a single peer connection.
/// </summary>
public enum WebRtcNegotiationState
{
    /// <summary>No offer is outstanding.</summary>
    Stable = 0,

    /// <summary>A local offer was sent and its answer has not been applied.</summary>
    HaveLocalOffer = 1,

    /// <summary>A remote offer was applied and the local answer has not been produced.</summary>
    HaveRemoteOffer = 2,

    /// <summary>The session is closed and accepts no further descriptions or candidates.</summary>
    Closed = 3
}

/// <summary>
/// Identifies which side of an offer/answer exchange the local peer took.
/// </summary>
public enum WebRtcNegotiationRole
{
    /// <summary>The local peer sent the offer.</summary>
    Offerer = 0,

    /// <summary>The local peer answered a remote offer.</summary>
    Answerer = 1
}

/// <summary>
/// Classifies session-state transitions without relying on exceptions for expected signaling races.
/// </summary>
public enum WebRtcSessionStatus
{
    /// <summary>The transition was applied.</summary>
    Success = 0,

    /// <summary>The description had the wrong type or did not parse as WebRTC SDP.</summary>
    InvalidDescription = 1,

    /// <summary>The transition is not allowed in the current negotiation state.</summary>
    InvalidState = 2,

    /// <summary>The answer belongs to an offer older than the latest local offer and was ignored.</summary>
    StaleAnswer = 3,

    /// <summary>The answer repeats one that was already applied and was ignored.</summary>
    DuplicateAnswer = 4,

    /// <summary>A remote offer collided with a local offer and this impolite peer ignored it.</summary>
    Glare = 5,

    /// <summary>The session is closed.</summary>
    Closed = 6
}

/// <summary>
/// Describes what the session state did with a remote ICE candidate or end-of-candidates signal.
/// </summary>
public enum WebRtcRemoteCandidateDisposition
{
    /// <summary>The candidate belongs to the current ICE generation and should be passed to ICE now.</summary>
    Accepted = 0,

    /// <summary>
    /// The candidate was held until a remote description is applied or a local ICE restart
    /// completes. Drain it with <see cref="WebRtcSessionState.TryTakePendingRemoteCandidate"/>.
    /// </summary>
    Queued = 1,

    /// <summary>The candidate belongs to a retired ICE generation and was dropped.</summary>
    Stale = 2
}

/// <summary>
/// Configures a <see cref="WebRtcSessionState"/>.
/// </summary>
public sealed class WebRtcSessionStateOptions
{
    /// <summary>Gets the AOT-safe SDP parser used for local and remote descriptions.</summary>
    public required ISdpParser SdpParser { get; init; }

    /// <summary>
    /// Gets a value indicating whether this peer yields when a remote offer collides with its own
    /// offer. A polite peer rolls its offer back and answers; an impolite peer ignores the remote
    /// offer. Exactly one side of a connection must be polite. Servers usually are.
    /// </summary>
    public bool Polite { get; init; } = true;

    /// <summary>Gets the most remote candidates held while they cannot be applied. Older ones are dropped first.</summary>
    public int MaxPendingRemoteCandidates { get; init; } = 256;

    /// <summary>
    /// Gets the check applied to a parsed remote offer before any state changes (RFC 9429 section 5.10): false makes the offer
    /// <see cref="WebRtcSessionStatus.InvalidDescription"/>. Null for none.
    /// </summary>
    internal Func<WebRtcParsedSessionDescription, bool>? RemoteOfferValidator { get; init; }

    /// <summary>
    /// Gets the check applied to a parsed remote answer and the local offer it answers before any state changes (RFC 9429
    /// section 5.11): false makes the answer <see cref="WebRtcSessionStatus.InvalidDescription"/>. Null for none.
    /// </summary>
    internal Func<WebRtcParsedSessionDescription, WebRtcParsedSessionDescription, bool>? RemoteAnswerValidator { get; init; }
}

/// <summary>
/// Represents one completed offer/answer exchange: the negotiated media and ICE state that
/// media pipelines own until the next generation replaces it.
/// </summary>
public sealed class WebRtcMediaGeneration
{
    internal WebRtcMediaGeneration(
        ulong generation,
        string negotiationId,
        WebRtcNegotiationRole localRole,
        WebRtcParsedSessionDescription offer,
        WebRtcParsedSessionDescription answer,
        IceCredentials remoteIceCredentials,
        ulong iceGeneration,
        bool iceRestart)
    {
        Generation = generation;
        NegotiationId = negotiationId;
        LocalRole = localRole;
        Offer = offer;
        Answer = answer;
        RemoteIceCredentials = remoteIceCredentials;
        IceGeneration = iceGeneration;
        IceRestart = iceRestart;
    }

    /// <summary>Gets the media generation number. It increases by one for every completed exchange.</summary>
    public ulong Generation { get; }

    /// <summary>Gets the negotiation identifier that correlated the offer and answer.</summary>
    public string NegotiationId { get; }

    /// <summary>Gets the role the local peer took in this exchange.</summary>
    public WebRtcNegotiationRole LocalRole { get; }

    /// <summary>Gets the parsed offer.</summary>
    public WebRtcParsedSessionDescription Offer { get; }

    /// <summary>Gets the parsed answer. Its media sections are the negotiated result.</summary>
    public WebRtcParsedSessionDescription Answer { get; }

    /// <summary>Gets the local description of this exchange.</summary>
    public WebRtcParsedSessionDescription LocalDescription => LocalRole == WebRtcNegotiationRole.Offerer ? Offer : Answer;

    /// <summary>Gets the remote description of this exchange.</summary>
    public WebRtcParsedSessionDescription RemoteDescription => LocalRole == WebRtcNegotiationRole.Offerer ? Answer : Offer;

    /// <summary>Gets the remote ICE credentials in force for this generation.</summary>
    public IceCredentials RemoteIceCredentials { get; }

    /// <summary>
    /// Gets a value indicating whether the remote agent is ICE-lite (<c>a=ice-lite</c> in the remote description); pass it
    /// to <see cref="IIceDatagramPathFactory.SetRemoteIceLiteAsync"/> with the credentials.
    /// </summary>
    public bool RemoteIceLite => RemoteDescription.IceLite;

    /// <summary>Gets the remote ICE generation. It increases by one each time the remote ICE credentials change.</summary>
    public ulong IceGeneration { get; }

    /// <summary>Gets a value indicating whether this exchange restarted ICE.</summary>
    public bool IceRestart { get; }
}

/// <summary>
/// Tracks offer/answer negotiation, ICE generations, and pending remote candidates for one
/// WebRTC session. It performs no I/O: callers send what it returns and apply what it accepts.
/// </summary>
/// <remarks>
/// <para>
/// Local offers are numbered, and an answer that names an older offer or repeats an applied
/// answer is ignored rather than applied. An answer without a negotiation identifier is not
/// checked for staleness.
/// </para>
/// <para>
/// Remote candidates are held until a remote description supplies ICE credentials, and while a
/// local ICE restart is waiting for its answer. Candidates tagged with the <c>ufrag</c> of a
/// retired ICE generation are dropped instead of being sent to the wrong credentials.
/// </para>
/// <para>This type is not thread-safe; serialize calls from one signaling loop.</para>
/// </remarks>
public sealed class WebRtcSessionState
{
    private readonly WebRtcSessionStateOptions options;
    private readonly Queue<IceCandidate> pendingCandidates = new();
    private readonly HashSet<string> retiredRemoteUsernameFragments = new(StringComparer.Ordinal);

    private ulong localOfferCount;
    private ulong remoteOfferCount;
    private ulong mediaGeneration;
    private ulong iceGeneration;
    private string? latestLocalOfferId;
    private string? answeredLocalOfferId;
    private WebRtcParsedSessionDescription pendingLocalOffer;
    private WebRtcParsedSessionDescription pendingRemoteOffer;
    private string? pendingRemoteNegotiationId;
    private IceCredentials? remoteIceCredentials;
    private IceCredentials? localIceCredentials;
    private bool localIceRestartPending;
    private bool pendingRemoteIceRestart;
    private IceCredentials? remoteIceBeforePendingOffer;
    private ulong iceGenerationBeforePendingOffer;
    private bool pendingEndOfCandidates;
    private bool negotiationRequested;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebRtcSessionState"/> class.
    /// </summary>
    public WebRtcSessionState(WebRtcSessionStateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.SdpParser);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxPendingRemoteCandidates);
        this.options = options;
    }

    /// <summary>Gets the current negotiation state.</summary>
    public WebRtcNegotiationState NegotiationState { get; private set; }

    /// <summary>Gets the most recent completed media generation, or null before the first exchange completes.</summary>
    public WebRtcMediaGeneration? CurrentGeneration { get; private set; }

    /// <summary>Gets the identifier of the latest local offer that can still be answered, or null.</summary>
    public string? PendingLocalOfferId => NegotiationState == WebRtcNegotiationState.HaveLocalOffer ? latestLocalOfferId : null;

    /// <summary>
    /// Gets a value indicating whether a renegotiation was requested while an exchange was in
    /// progress, and the session is now stable so the caller should create a new local offer.
    /// </summary>
    public bool NegotiationNeeded => negotiationRequested && NegotiationState == WebRtcNegotiationState.Stable;

    /// <summary>Gets the number of remote candidates currently held.</summary>
    public int PendingRemoteCandidateCount => pendingCandidates.Count;

    /// <summary>
    /// Requests a renegotiation. Returns true when the session is stable and the caller should
    /// create a local offer now; otherwise the request is held and reported by
    /// <see cref="NegotiationNeeded"/> once the current exchange completes.
    /// </summary>
    public bool RequestNegotiation()
    {
        if (NegotiationState == WebRtcNegotiationState.Closed)
        {
            return false;
        }

        if (NegotiationState == WebRtcNegotiationState.Stable)
        {
            return true;
        }

        negotiationRequested = true;
        return false;
    }

    /// <summary>
    /// Records a local offer that the caller is about to send and assigns its negotiation identifier.
    /// </summary>
    public WebRtcSessionStatus ApplyLocalOffer(in WebRtcSessionDescription offer, out string negotiationId)
    {
        negotiationId = string.Empty;
        if (NegotiationState == WebRtcNegotiationState.Closed)
        {
            return WebRtcSessionStatus.Closed;
        }

        if (NegotiationState != WebRtcNegotiationState.Stable)
        {
            return WebRtcSessionStatus.InvalidState;
        }

        if (offer.Type != WebRtcSessionDescriptionType.Offer ||
            !TryParse(offer, out WebRtcParsedSessionDescription parsed) ||
            !TryGetIceCredentials(parsed, out IceCredentials localCredentials))
        {
            return WebRtcSessionStatus.InvalidDescription;
        }

        localIceRestartPending = localIceCredentials is { } previous && !SameCredentials(previous, localCredentials);
        localIceCredentials = localCredentials;
        localOfferCount++;
        negotiationId = localOfferCount.ToString(CultureInfo.InvariantCulture);
        latestLocalOfferId = negotiationId;
        pendingLocalOffer = parsed;
        negotiationRequested = false;
        NegotiationState = WebRtcNegotiationState.HaveLocalOffer;
        return WebRtcSessionStatus.Success;
    }

    /// <summary>
    /// Applies a remote answer to the outstanding local offer and completes a media generation.
    /// </summary>
    /// <param name="answer">The remote answer.</param>
    /// <param name="negotiationId">The negotiation identifier the answer names, or null when the signaling does not number offers.</param>
    /// <param name="generation">The completed media generation on success.</param>
    public WebRtcSessionStatus ApplyRemoteAnswer(
        in WebRtcSessionDescription answer,
        string? negotiationId,
        out WebRtcMediaGeneration? generation)
    {
        generation = null;
        if (NegotiationState == WebRtcNegotiationState.Closed)
        {
            return WebRtcSessionStatus.Closed;
        }

        if (answer.Type != WebRtcSessionDescriptionType.Answer)
        {
            return WebRtcSessionStatus.InvalidDescription;
        }

        if (negotiationId is not null)
        {
            if (NegotiationState == WebRtcNegotiationState.Stable &&
                string.Equals(negotiationId, answeredLocalOfferId, StringComparison.Ordinal))
            {
                return WebRtcSessionStatus.DuplicateAnswer;
            }

            if (!string.Equals(negotiationId, latestLocalOfferId, StringComparison.Ordinal))
            {
                return WebRtcSessionStatus.StaleAnswer;
            }
        }

        if (NegotiationState != WebRtcNegotiationState.HaveLocalOffer)
        {
            return WebRtcSessionStatus.InvalidState;
        }

        if (!TryParse(answer, out WebRtcParsedSessionDescription parsed) ||
            !TryGetIceCredentials(parsed, out IceCredentials remoteCredentials) ||
            options.RemoteAnswerValidator?.Invoke(pendingLocalOffer, parsed) == false)
        {
            return WebRtcSessionStatus.InvalidDescription;
        }

        bool iceRestart = InstallRemoteIceCredentials(remoteCredentials);
        localIceRestartPending = false;
        string completedId = latestLocalOfferId!;
        answeredLocalOfferId = completedId;
        generation = CompleteGeneration(
            completedId,
            WebRtcNegotiationRole.Offerer,
            pendingLocalOffer,
            parsed,
            remoteCredentials,
            iceRestart);
        pendingLocalOffer = default;
        return WebRtcSessionStatus.Success;
    }

    /// <summary>
    /// Applies a remote offer. A polite peer rolls back a colliding local offer first; an impolite
    /// peer returns <see cref="WebRtcSessionStatus.Glare"/> and keeps its own offer.
    /// </summary>
    /// <param name="offer">The remote offer.</param>
    /// <param name="negotiationId">The remote negotiation identifier, or null to have one assigned.</param>
    /// <param name="parsedOffer">The parsed offer on success, for answer generation.</param>
    public WebRtcSessionStatus ApplyRemoteOffer(
        in WebRtcSessionDescription offer,
        string? negotiationId,
        out WebRtcParsedSessionDescription parsedOffer)
    {
        parsedOffer = default;
        if (NegotiationState == WebRtcNegotiationState.Closed)
        {
            return WebRtcSessionStatus.Closed;
        }

        if (NegotiationState == WebRtcNegotiationState.HaveRemoteOffer)
        {
            return WebRtcSessionStatus.InvalidState;
        }

        if (offer.Type != WebRtcSessionDescriptionType.Offer ||
            !TryParse(offer, out WebRtcParsedSessionDescription parsed) ||
            !TryGetIceCredentials(parsed, out IceCredentials remoteCredentials) ||
            options.RemoteOfferValidator?.Invoke(parsed) == false)
        {
            return WebRtcSessionStatus.InvalidDescription;
        }

        if (NegotiationState == WebRtcNegotiationState.HaveLocalOffer)
        {
            if (!options.Polite)
            {
                return WebRtcSessionStatus.Glare;
            }

            // The rolled-back offer's change still needs negotiating after this exchange.
            RollBackLocalOfferCore();
            negotiationRequested = true;
        }

        remoteIceBeforePendingOffer = remoteIceCredentials;
        iceGenerationBeforePendingOffer = iceGeneration;
        pendingRemoteIceRestart = InstallRemoteIceCredentials(remoteCredentials);
        remoteOfferCount++;
        pendingRemoteNegotiationId = negotiationId ??
            "remote-" + remoteOfferCount.ToString(CultureInfo.InvariantCulture);
        pendingRemoteOffer = parsed;
        parsedOffer = parsed;
        NegotiationState = WebRtcNegotiationState.HaveRemoteOffer;
        return WebRtcSessionStatus.Success;
    }

    /// <summary>
    /// Records the local answer to the applied remote offer and completes a media generation.
    /// </summary>
    public WebRtcSessionStatus ApplyLocalAnswer(
        in WebRtcSessionDescription answer,
        out WebRtcMediaGeneration? generation)
    {
        generation = null;
        if (NegotiationState == WebRtcNegotiationState.Closed)
        {
            return WebRtcSessionStatus.Closed;
        }

        if (NegotiationState != WebRtcNegotiationState.HaveRemoteOffer)
        {
            return WebRtcSessionStatus.InvalidState;
        }

        if (answer.Type != WebRtcSessionDescriptionType.Answer ||
            !TryParse(answer, out WebRtcParsedSessionDescription parsed) ||
            !TryGetIceCredentials(parsed, out IceCredentials localCredentials))
        {
            return WebRtcSessionStatus.InvalidDescription;
        }

        localIceCredentials = localCredentials;
        generation = CompleteGeneration(
            pendingRemoteNegotiationId!,
            WebRtcNegotiationRole.Answerer,
            pendingRemoteOffer,
            parsed,
            remoteIceCredentials!.Value,
            pendingRemoteIceRestart);
        pendingRemoteOffer = default;
        pendingRemoteNegotiationId = null;
        pendingRemoteIceRestart = false;
        return WebRtcSessionStatus.Success;
    }

    /// <summary>
    /// Applies a remote rollback of the remote offer that has not been answered yet, restoring the
    /// previous remote ICE credentials.
    /// </summary>
    public WebRtcSessionStatus ApplyRemoteRollback()
    {
        if (NegotiationState == WebRtcNegotiationState.Closed)
        {
            return WebRtcSessionStatus.Closed;
        }

        if (NegotiationState != WebRtcNegotiationState.HaveRemoteOffer)
        {
            return WebRtcSessionStatus.InvalidState;
        }

        if (pendingRemoteIceRestart && remoteIceCredentials is { } rolledBack)
        {
            retiredRemoteUsernameFragments.Add(rolledBack.UsernameFragment);
        }

        remoteIceCredentials = remoteIceBeforePendingOffer;
        iceGeneration = iceGenerationBeforePendingOffer;
        if (remoteIceCredentials is { } restored)
        {
            retiredRemoteUsernameFragments.Remove(restored.UsernameFragment);
        }

        pendingRemoteOffer = default;
        pendingRemoteNegotiationId = null;
        pendingRemoteIceRestart = false;
        NegotiationState = WebRtcNegotiationState.Stable;
        return WebRtcSessionStatus.Success;
    }

    /// <summary>
    /// Rolls back the outstanding local offer. Any answer that later names it is stale.
    /// </summary>
    public WebRtcSessionStatus RollBackLocalOffer()
    {
        if (NegotiationState == WebRtcNegotiationState.Closed)
        {
            return WebRtcSessionStatus.Closed;
        }

        if (NegotiationState != WebRtcNegotiationState.HaveLocalOffer)
        {
            return WebRtcSessionStatus.InvalidState;
        }

        RollBackLocalOfferCore();
        return WebRtcSessionStatus.Success;
    }

    /// <summary>
    /// Classifies one remote trickle candidate. Accepted candidates should be passed to ICE now;
    /// queued candidates are released by <see cref="TryTakePendingRemoteCandidate"/>.
    /// </summary>
    public WebRtcSessionStatus AddRemoteCandidate(
        in IceCandidate candidate,
        out WebRtcRemoteCandidateDisposition disposition)
    {
        disposition = WebRtcRemoteCandidateDisposition.Stale;
        if (NegotiationState == WebRtcNegotiationState.Closed)
        {
            return WebRtcSessionStatus.Closed;
        }

        string? usernameFragment = GetUsernameFragment(candidate);
        if (usernameFragment is not null &&
            retiredRemoteUsernameFragments.Contains(usernameFragment) &&
            !IsCurrentRemoteUsernameFragment(usernameFragment))
        {
            return WebRtcSessionStatus.Success;
        }

        if (CanApplyRemoteCandidates() &&
            (usernameFragment is null || IsCurrentRemoteUsernameFragment(usernameFragment)))
        {
            disposition = WebRtcRemoteCandidateDisposition.Accepted;
            return WebRtcSessionStatus.Success;
        }

        if (pendingCandidates.Count >= options.MaxPendingRemoteCandidates)
        {
            pendingCandidates.Dequeue();
        }

        pendingCandidates.Enqueue(candidate);
        disposition = WebRtcRemoteCandidateDisposition.Queued;
        return WebRtcSessionStatus.Success;
    }

    /// <summary>
    /// Classifies a remote end-of-candidates signal. A queued signal is released by
    /// <see cref="TryTakePendingEndOfCandidates"/> after the queued candidates.
    /// </summary>
    public WebRtcSessionStatus AddRemoteEndOfCandidates(out WebRtcRemoteCandidateDisposition disposition)
    {
        disposition = WebRtcRemoteCandidateDisposition.Stale;
        if (NegotiationState == WebRtcNegotiationState.Closed)
        {
            return WebRtcSessionStatus.Closed;
        }

        if (CanApplyRemoteCandidates())
        {
            disposition = WebRtcRemoteCandidateDisposition.Accepted;
            return WebRtcSessionStatus.Success;
        }

        pendingEndOfCandidates = true;
        disposition = WebRtcRemoteCandidateDisposition.Queued;
        return WebRtcSessionStatus.Success;
    }

    /// <summary>
    /// Takes the next held remote candidate that now matches the current ICE generation. Held
    /// candidates from other generations are discarded. Returns false while candidates still
    /// cannot be applied or when none remain.
    /// </summary>
    public bool TryTakePendingRemoteCandidate(out IceCandidate candidate)
    {
        candidate = default;
        if (!CanApplyRemoteCandidates())
        {
            return false;
        }

        while (pendingCandidates.TryDequeue(out IceCandidate next))
        {
            string? usernameFragment = GetUsernameFragment(next);
            if (usernameFragment is null || IsCurrentRemoteUsernameFragment(usernameFragment))
            {
                candidate = next;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Takes a held end-of-candidates signal once candidates can be applied and no held
    /// candidates remain ahead of it.
    /// </summary>
    public bool TryTakePendingEndOfCandidates()
    {
        if (!pendingEndOfCandidates || !CanApplyRemoteCandidates() || pendingCandidates.Count != 0)
        {
            return false;
        }

        pendingEndOfCandidates = false;
        return true;
    }

    /// <summary>Closes the session and discards held candidates.</summary>
    public void Close()
    {
        NegotiationState = WebRtcNegotiationState.Closed;
        pendingCandidates.Clear();
        pendingEndOfCandidates = false;
        negotiationRequested = false;
    }

    private WebRtcMediaGeneration CompleteGeneration(
        string negotiationId,
        WebRtcNegotiationRole role,
        in WebRtcParsedSessionDescription offer,
        in WebRtcParsedSessionDescription answer,
        IceCredentials remoteCredentials,
        bool iceRestart)
    {
        mediaGeneration++;
        var generation = new WebRtcMediaGeneration(
            mediaGeneration,
            negotiationId,
            role,
            offer,
            answer,
            remoteCredentials,
            iceGeneration,
            iceRestart);
        CurrentGeneration = generation;
        NegotiationState = WebRtcNegotiationState.Stable;
        return generation;
    }

    private void RollBackLocalOfferCore()
    {
        pendingLocalOffer = default;
        latestLocalOfferId = null;
        localIceRestartPending = false;
        NegotiationState = WebRtcNegotiationState.Stable;
    }

    private bool InstallRemoteIceCredentials(IceCredentials credentials)
    {
        if (remoteIceCredentials is not { } current)
        {
            remoteIceCredentials = credentials;
            iceGeneration = 1;
            return false;
        }

        if (SameCredentials(current, credentials))
        {
            return false;
        }

        retiredRemoteUsernameFragments.Add(current.UsernameFragment);
        retiredRemoteUsernameFragments.Remove(credentials.UsernameFragment);
        remoteIceCredentials = credentials;
        iceGeneration++;
        return true;
    }

    private bool CanApplyRemoteCandidates()
    {
        return remoteIceCredentials is not null && !localIceRestartPending;
    }

    private bool IsCurrentRemoteUsernameFragment(string usernameFragment)
    {
        return remoteIceCredentials is { } current &&
            string.Equals(current.UsernameFragment, usernameFragment, StringComparison.Ordinal);
    }

    private bool TryParse(in WebRtcSessionDescription description, out WebRtcParsedSessionDescription parsed)
    {
        return WebRtcSdpNegotiation.TryParse(description, options.SdpParser, out parsed, out SdpStatus status) &&
            status == SdpStatus.Success;
    }

    private static bool TryGetIceCredentials(in WebRtcParsedSessionDescription description, out IceCredentials credentials)
    {
        foreach (WebRtcMediaDescription media in description.MediaDescriptions.Span)
        {
            if (!media.IsRejected && media.IceCredentials is { } mediaCredentials)
            {
                credentials = mediaCredentials;
                return true;
            }
        }

        credentials = default;
        return false;
    }

    private static string? GetUsernameFragment(in IceCandidate candidate)
    {
        foreach (IceCandidateAttribute attribute in candidate.ExtensionAttributes.Span)
        {
            if (attribute.Name.Equals("ufrag", StringComparison.Ordinal))
            {
                return attribute.Value;
            }
        }

        return null;
    }

    private static bool SameCredentials(IceCredentials left, IceCredentials right)
    {
        return string.Equals(left.UsernameFragment, right.UsernameFragment, StringComparison.Ordinal) &&
            string.Equals(left.Password, right.Password, StringComparison.Ordinal);
    }
}
