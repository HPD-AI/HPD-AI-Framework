#nullable enable

using System.Diagnostics.CodeAnalysis;

namespace HPD.Media.Sip;

/// <summary>
/// The offer/answer boundary of an INVITE session: the session carries session
/// descriptions as opaque bodies and calls this handler to create offers, answer remote offers, and apply remote answers
/// (RFC 3264). The SIP core never looks inside a description; an implementation over an SDP negotiator lives above it.
/// </summary>
/// <remarks>
/// <para>
/// One handler serves one session. Its methods run on the session's executor, one at a time and never concurrently, so an
/// implementation needs no locking. They should not wait on the network; a handler method that does delays every message
/// of the session.
/// </para>
/// <para>
/// When a call reaches the handler (RFC 3261 section 13.2.1, RFC 3264, RFC 6337):
/// <list type="bullet">
/// <item><see cref="CreateOfferAsync"/>: the initial INVITE (unless it is sent without an offer), a re-INVITE or UPDATE with
/// an offer, a 2xx to an INVITE or re-INVITE that arrived without an offer, a reliable provisional to an offer-less
/// INVITE, and session refreshes. Each call starts an offer that ends in exactly one of
/// <see cref="ApplyAnswerAsync"/> with <see cref="SipAnswerContext.Provisional"/> false, or <see cref="OfferFailed"/>.</item>
/// <item><see cref="AnswerAsync"/>: a remote offer in an INVITE, re-INVITE, UPDATE, 2xx (to an offer-less INVITE or
/// re-INVITE), reliable provisional, or PRACK.</item>
/// <item><see cref="ApplyAnswerAsync"/>: a remote answer to our offer, in a provisional (a preview when unreliable), a 2xx,
/// an ACK, or a PRACK. Answers repeated byte for byte from the same dialog are not passed again; answers from different
/// forks are passed with their fork's tag.</item>
/// <item><see cref="OfferFailed"/>: our outstanding offer will not be answered.</item>
/// </list>
/// </para>
/// </remarks>
public interface ISipSessionDescriptionHandler
{
    /// <summary>
    /// Gets the body types the handler understands, in preference order; normally <c>["application/sdp"]</c>. A received
    /// request whose session body has another type is answered 415 with these in <c>Accept</c> (RFC 3261 section 21.4.16);
    /// from a <c>multipart/mixed</c> body the first part of one of these types is used (RFC 5621).
    /// </summary>
    IReadOnlyList<string> ContentTypes { get; }

    /// <summary>Creates an offer.</summary>
    /// <param name="context">Why the offer is made, in which dialog, for which request.</param>
    /// <param name="cancellationToken">
    /// Cancelled when the session stops, or when the peer cancels the INVITE or re-INVITE whose response carries the offer
    /// (a cancelled INVITE ends the session; a cancelled re-INVITE leaves it as it was).
    /// </param>
    /// <returns>The offer body; its content type should be one of <see cref="ContentTypes"/>.</returns>
    ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken);

    /// <summary>Answers a remote offer, or rejects it (488 with a Warning, and the session stays as it was).</summary>
    /// <param name="offer">The offer: the message body, or the matching part of a multipart body.</param>
    /// <param name="context">Where the offer came from.</param>
    /// <param name="cancellationToken">
    /// Cancelled when the session stops, or when the peer cancels the INVITE or re-INVITE that carries the offer (no
    /// answer is sent: a cancelled INVITE ends the session, a cancelled re-INVITE leaves it as it was).
    /// </param>
    ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken);

    /// <summary>
    /// Applies a remote answer to our outstanding offer. A rejected final answer is a protocol failure, not a rejection
    /// of the offer: the session acknowledges the 2xx (when the answer came in one) and ends with BYE carrying
    /// <c>Reason: SIP;cause=488</c>.
    /// </summary>
    /// <param name="answer">The answer.</param>
    /// <param name="context">Where the answer came from and whether it is provisional.</param>
    /// <param name="cancellationToken">Cancelled when the session stops.</param>
    ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken);

    /// <summary>
    /// Our outstanding offer will not be answered (a rejected re-INVITE or UPDATE, 491, a timeout, a cancelled INVITE, a
    /// failed initial INVITE, an ACK without the answer): roll back to the session as it was before the offer.
    /// </summary>
    /// <param name="context">The offer's context, as given to <see cref="CreateOfferAsync"/>.</param>
    /// <param name="response">The response that ended it, or null (cancelled, missing answer, session ended).</param>
    void OfferFailed(SipOfferContext context, SipResponse? response);

    /// <summary>
    /// An answer this handler produced (an accepted <see cref="AnswerAsync"/> result) will never reach the peer: release
    /// what it reserved (RTP ports, codecs, crypto keys) and keep the session as it was before the offer. Called on the
    /// session's executor, exactly once per such answer, when the INVITE or re-INVITE is cancelled after the handler
    /// returned, when a BYE arrives in the early dialog before the 2xx, or when the session ends or is disposed before the
    /// answer goes out.
    /// </summary>
    /// <remarks>
    /// An answer counts as delivered once a 2xx or a reliable provisional response (RFC 3262) carrying it has been sent,
    /// and then this method is never called for it, even when the call ends later; releasing resources then is the work
    /// of the session's end. An answer that only went out in an unreliable provisional response is a preview (RFC 6337
    /// section 3.1), not yet delivered. An answer carried in an ACK, a PRACK, or the 2xx of a PRACK or UPDATE counts as
    /// delivered once it is sent. A rejected offer (<see cref="SipAnswerResult.Accepted"/> false) is not an answer and is
    /// never discarded.
    /// </remarks>
    /// <param name="context">The context the answer was produced for, as given to <see cref="AnswerAsync"/>.</param>
    void AnswerDiscarded(SipOfferContext context);
}

/// <summary>Why an offer is made or received.</summary>
public enum SipOfferKind
{
    /// <summary>The offer of the initial INVITE.</summary>
    InitialInvite = 0,

    /// <summary>An offer in a 2xx, because the INVITE or re-INVITE it answers carried none; the answer comes in the ACK.</summary>
    OfferInFinalResponse = 1,

    /// <summary>An offer in a reliable provisional (RFC 3262) to an offer-less INVITE; the answer comes in the PRACK.</summary>
    OfferInReliableProvisional = 2,

    /// <summary>An offer in a re-INVITE.</summary>
    Reinvite = 3,

    /// <summary>An offer in an UPDATE (RFC 3311).</summary>
    Update = 4,

    /// <summary>An offer in a session refresh (RFC 4028): normally the unchanged current description.</summary>
    SessionRefresh = 5,

    /// <summary>An offer in a PRACK (RFC 3262 section 5), after the reliable provisional completed the first exchange.</summary>
    Prack = 6
}

/// <summary>The context of an offer.</summary>
/// <param name="Kind">Why the offer is made or received.</param>
/// <param name="Dialog">The dialog, or null for the initial INVITE before any dialog exists.</param>
/// <param name="Request">The request that carries the offer, or that the offer answers (a re-INVITE without offer), or null.</param>
public sealed record SipOfferContext(SipOfferKind Kind, SipDialog? Dialog, SipRequest? Request);

/// <summary>The context of a remote answer.</summary>
/// <param name="OfferKind">The kind of our offer it answers.</param>
/// <param name="Response">The response that carries it (provisional or 2xx), or null when a request carries it.</param>
/// <param name="Request">The request that carries it (ACK, PRACK), or null.</param>
/// <param name="Provisional">Whether it is a preview in an unreliable provisional: a later answer from the same dialog may replace it (RFC 6337 section 3.1).</param>
/// <param name="Reliable">Whether it arrived reliably (2xx, ACK, reliable provisional, PRACK).</param>
/// <param name="RemoteTag">The To tag of the fork that answered (user agent client, forking), or the dialog's remote tag.</param>
public sealed record SipAnswerContext(SipOfferKind OfferKind, SipResponse? Response, SipRequest? Request, bool Provisional, bool Reliable, string? RemoteTag);

/// <summary>The handler's answer to a remote offer: an answer body, or a rejection.</summary>
/// <param name="Answer">The answer, or null when rejected.</param>
/// <param name="RejectStatus">The rejection status (300-699), or 0 when accepted.</param>
/// <param name="Warning">
/// The <c>Warning</c> header value to send with the rejection (RFC 3261 section 20.43; codes 304, 305, 370 and the like,
/// for example <c>305 example.com "Incompatible media format"</c>), or null.
/// </param>
public readonly record struct SipAnswerResult(SipBody? Answer, int RejectStatus, string? Warning)
{
    /// <summary>Gets whether the offer was accepted.</summary>
    [MemberNotNullWhen(true, nameof(Answer))]
    public bool Accepted => Answer is not null && RejectStatus == 0;

    /// <summary>Accepts the offer with <paramref name="answer"/>.</summary>
    public static SipAnswerResult Accept(SipBody answer) => new(answer ?? throw new ArgumentNullException(nameof(answer)), 0, null);

    /// <summary>Rejects the offer, by default with 488 Not Acceptable Here.</summary>
    /// <param name="status">The status, 300-699.</param>
    /// <param name="warning">The Warning header value, or null.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="status"/> is not 300-699.</exception>
    public static SipAnswerResult Reject(int status = 488, string? warning = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(status, 300);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(status, 699);
        if (warning is not null && warning.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("A Warning value must not contain CR or LF.", nameof(warning));
        }

        return new SipAnswerResult(null, status, warning);
    }
}

/// <summary>Whether the handler could use a remote answer.</summary>
/// <param name="Accepted">Whether the answer is usable.</param>
/// <param name="Warning">Why it is not, for diagnostics and the BYE's Reason text, or null.</param>
public readonly record struct SipApplyResult(bool Accepted, string? Warning)
{
    /// <summary>Gets the result for a usable answer.</summary>
    public static SipApplyResult Accept() => new(true, null);

    /// <summary>Returns the result for an unusable answer.</summary>
    public static SipApplyResult Reject(string? warning = null) => new(false, warning);
}

/// <summary>
/// The offer/answer state of a dialog (RFC 3261 section 13.2.1, RFC 3264, RFC 6337; libre's <c>sipsess</c> states,
/// <c>reinc/re_sipsess.h:11-17</c>).
/// </summary>
internal enum SipOfferAnswerPhase
{
    /// <summary>No offer is outstanding.</summary>
    Stable = 0,

    /// <summary>Our offer is outstanding.</summary>
    LocalOffer = 1,

    /// <summary>A remote offer is outstanding (not answered yet).</summary>
    RemoteOffer = 2,

    /// <summary>A remote offer was answered in an unreliable provisional; the final answer repeats it (RFC 6337 section 3.1).</summary>
    ProvisionalAnswerSent = 3,

    /// <summary>Our offer got a preview answer in an unreliable provisional; the final answer may replace it.</summary>
    ProvisionalAnswerReceived = 4
}

/// <summary>
/// The offer/answer bookkeeping of one dialog (or, for a user agent client before any response, of the INVITE itself):
/// the phase, the outstanding offer, the preview answers, and the active descriptions. Runs on the session's executor.
/// </summary>
internal sealed class SipOfferAnswerState
{
    /// <summary>Gets the phase.</summary>
    public SipOfferAnswerPhase Phase { get; private set; }

    /// <summary>Gets the kind of the outstanding offer (local or remote), or null when stable.</summary>
    public SipOfferKind? PendingKind { get; private set; }

    /// <summary>Gets the context the outstanding local offer was created with, for <see cref="ISipSessionDescriptionHandler.OfferFailed"/>.</summary>
    public SipOfferContext? PendingContext { get; private set; }

    /// <summary>Gets the outstanding offer: ours in <see cref="SipOfferAnswerPhase.LocalOffer"/>, the peer's in <see cref="SipOfferAnswerPhase.RemoteOffer"/>.</summary>
    public SipBody? PendingOffer { get; private set; }

    /// <summary>Gets the answer we sent in an unreliable provisional (user agent server), reused byte for byte in the 2xx.</summary>
    public SipBody? PreviewAnswerSent { get; private set; }

    /// <summary>Gets the last answer received from this dialog for the outstanding offer (a preview or the final).</summary>
    public SipBody? LastAnswerReceived { get; private set; }

    /// <summary>Gets the active local description (our last offer or answer of a completed exchange), or null.</summary>
    public SipBody? LocalDescription { get; private set; }

    /// <summary>Gets the active remote description (the peer's last offer or answer of a completed exchange), or null.</summary>
    public SipBody? RemoteDescription { get; private set; }

    /// <summary>Gets whether at least one exchange completed.</summary>
    public bool Negotiated { get; private set; }

    /// <summary>
    /// Gets whether an exchange completed reliably (2xx/ACK or a reliable provisional/PRACK), which allows UPDATE with an
    /// offer in an early dialog (RFC 3311 section 5.1; <c>pjua/sip_inv.c:4184-4188</c>).
    /// </summary>
    public bool NegotiatedReliably { get; private set; }

    /// <summary>Gets whether our offer is outstanding (with or without a preview answer).</summary>
    public bool HasLocalOffer => Phase is SipOfferAnswerPhase.LocalOffer or SipOfferAnswerPhase.ProvisionalAnswerReceived;

    /// <summary>Gets whether a remote offer is outstanding (with or without a preview answer).</summary>
    public bool HasRemoteOffer => Phase is SipOfferAnswerPhase.RemoteOffer or SipOfferAnswerPhase.ProvisionalAnswerSent;

    /// <summary>Copies the state (a new fork starts from the INVITE's state).</summary>
    public SipOfferAnswerState Clone() => (SipOfferAnswerState)MemberwiseClone();

    /// <summary>Records our offer as outstanding.</summary>
    /// <exception cref="InvalidOperationException">An offer is already outstanding.</exception>
    public void BeginLocalOffer(SipOfferContext context, SipBody offer)
    {
        if (Phase != SipOfferAnswerPhase.Stable)
        {
            throw new InvalidOperationException($"An offer is outstanding ({Phase}); a new offer waits for it (RFC 3261 section 13.2.1).");
        }

        Phase = SipOfferAnswerPhase.LocalOffer;
        PendingKind = context.Kind;
        PendingContext = context;
        PendingOffer = offer;
        LastAnswerReceived = null;
    }

    /// <summary>Records a preview answer to our offer (unreliable provisional).</summary>
    public void PreviewAnswerReceived(SipBody answer)
    {
        if (HasLocalOffer)
        {
            Phase = SipOfferAnswerPhase.ProvisionalAnswerReceived;
            LastAnswerReceived = answer;
        }
    }

    /// <summary>Records the final answer to our offer; the exchange completes.</summary>
    public void AnswerReceived(SipBody answer, bool reliable)
    {
        if (!HasLocalOffer)
        {
            return;
        }

        LocalDescription = PendingOffer;
        RemoteDescription = answer;
        LastAnswerReceived = answer;
        Complete(reliable);
    }

    /// <summary>Records that our outstanding offer will not be answered; the descriptions stay as they were.</summary>
    /// <returns>The offer's context, or null when no local offer was outstanding.</returns>
    public SipOfferContext? LocalOfferFailed()
    {
        if (!HasLocalOffer)
        {
            return null;
        }

        SipOfferContext? context = PendingContext;
        Reset();
        return context;
    }

    /// <summary>Records a remote offer as outstanding.</summary>
    /// <exception cref="InvalidOperationException">An offer is already outstanding.</exception>
    public void RemoteOfferReceived(SipOfferKind kind, SipBody offer)
    {
        if (Phase != SipOfferAnswerPhase.Stable)
        {
            throw new InvalidOperationException($"An offer is outstanding ({Phase}).");
        }

        Phase = SipOfferAnswerPhase.RemoteOffer;
        PendingKind = kind;
        PendingContext = null;
        PendingOffer = offer;
        PreviewAnswerSent = null;
    }

    /// <summary>Records the answer we sent in an unreliable provisional (cached for the 2xx).</summary>
    public void PreviewAnswerSentInProvisional(SipBody answer)
    {
        if (HasRemoteOffer)
        {
            Phase = SipOfferAnswerPhase.ProvisionalAnswerSent;
            PreviewAnswerSent = answer;
        }
    }

    /// <summary>Records the final answer we sent to the remote offer; the exchange completes.</summary>
    public void AnswerSent(SipBody answer, bool reliable)
    {
        if (!HasRemoteOffer)
        {
            return;
        }

        RemoteDescription = PendingOffer;
        LocalDescription = answer;
        PreviewAnswerSent = null;
        Complete(reliable);
    }

    /// <summary>Records that we rejected the remote offer; the descriptions stay as they were.</summary>
    public void RemoteOfferRejected()
    {
        if (HasRemoteOffer)
        {
            Reset();
        }
    }

    /// <summary>Gets whether two bodies are the same description: same content type (ignoring case) and identical bytes.</summary>
    public static bool SameDescription(SipBody? left, SipBody? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return SameType(left.ContentType, right.ContentType) && left.Content.Span.SequenceEqual(right.Content.Span);
    }

    /// <summary>
    /// Extracts the session description of a message: none when the body is empty; the body when its
    /// type is one of <paramref name="contentTypes"/>; for a <c>multipart/*</c> body, the first part of one of those types
    /// (one nested multipart level searched, RFC 5621), skipping parts whose disposition is not <c>session</c>. Fails
    /// with 415 and <c>Accept-Encoding: identity</c> for a <c>Content-Encoding</c> other than identity, and with 415 and
    /// <c>Accept</c> listing <paramref name="contentTypes"/> when no usable description is present, unless the unusable
    /// body or every unusable part is marked <c>handling=optional</c> (RFC 3261 section 20.11), which counts as no body.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="contentTypes">The handler's types.</param>
    /// <param name="description">The description, or null when there is none.</param>
    /// <param name="rejectStatus">415 on failure, else 0.</param>
    /// <param name="decorate">The 415's extra header on failure, else null.</param>
    public static bool TryExtract(
        SipMessage message,
        IReadOnlyList<string> contentTypes,
        out SipBody? description,
        out int rejectStatus,
        out Action<SipResponse>? decorate)
    {
        description = null;
        rejectStatus = 0;
        decorate = null;
        if (message.Body.IsEmpty)
        {
            return true;
        }

        if (message.Headers.TryGet(SipHeaderFields.ContentEncoding, out IReadOnlyList<string>? encodings) &&
            encodings.Any(static encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
        {
            rejectStatus = 415;
            decorate = static response => response.Headers.Set(SipHeaderNames.AcceptEncoding, "identity");
            return false;
        }

        SipBody body = message.GetBody()!;
        if (TryFind(body, contentTypes, depth: 0, out description, out bool optionalOnly))
        {
            return true;
        }

        if (optionalOnly)
        {
            return true;
        }

        rejectStatus = 415;
        string accept = string.Join(", ", contentTypes);
        decorate = response => response.Headers.Set(SipHeaderNames.Accept, accept);
        return false;
    }

    /// <summary>Gets whether a request's <c>Accept</c> admits at least one of <paramref name="contentTypes"/> (absent: yes; RFC 3261 section 20.1).</summary>
    public static bool Accepts(SipRequest request, IReadOnlyList<string> contentTypes)
    {
        if (!request.Headers.Contains(SipHeaderNames.Accept))
        {
            return true;
        }

        if (!request.Headers.TryGet(SipHeaderFields.Accept, out IReadOnlyList<SipMediaType>? accepted) || accepted.Count == 0)
        {
            // An empty Accept means no body is acceptable (RFC 3261 section 20.1); a malformed one is not held against the peer.
            return request.Headers.Get(SipHeaderNames.Accept) is { } raw && raw.Trim().Length != 0;
        }

        foreach (string type in contentTypes)
        {
            if (!SipMediaType.TryParse(type, out SipMediaType? mediaType))
            {
                continue;
            }

            foreach (SipMediaType range in accepted)
            {
                if (range.Accepts(mediaType))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryFind(SipBody body, IReadOnlyList<string> contentTypes, int depth, out SipBody? description, out bool optionalOnly)
    {
        description = null;
        optionalOnly = false;
        if (!SipMediaType.TryParse(body.ContentType, out SipMediaType? type))
        {
            optionalOnly = IsOptional(body);
            return false;
        }

        if (IsSessionDisposition(body) && Matches(type, contentTypes))
        {
            description = body;
            return true;
        }

        if (type.Type.Equals("multipart", StringComparison.OrdinalIgnoreCase) && depth < 2 && SipMultipart.TryParse(body, out SipMultipart? multipart))
        {
            bool allOptional = true;
            foreach (SipBody part in multipart.Parts)
            {
                if (TryFind(part, contentTypes, depth + 1, out description, out bool partOptional))
                {
                    return true;
                }

                // A part we do not use is fine when it is not a session description (ISUP, render): only an unusable
                // session part makes the body unacceptable.
                allOptional &= partOptional || !IsSessionDisposition(part) || !LooksLikeSession(part, contentTypes);
            }

            optionalOnly = allOptional;
            return false;
        }

        optionalOnly = IsOptional(body);
        return false;
    }

    private static bool LooksLikeSession(SipBody part, IReadOnlyList<string> contentTypes)
    {
        // A part with an explicit session disposition, or of a type the handler could use, is a session description.
        return part.ContentDisposition is { } disposition
            ? SipContentDisposition.TryParse(disposition, out SipContentDisposition? parsed) && parsed.Type.Equals("session", StringComparison.OrdinalIgnoreCase)
            : SipMediaType.TryParse(part.ContentType, out SipMediaType? type) && Matches(type, contentTypes);
    }

    private static bool Matches(SipMediaType type, IReadOnlyList<string> contentTypes)
    {
        foreach (string candidate in contentTypes)
        {
            if (SipMediaType.TryParse(candidate, out SipMediaType? wanted) && type.Is(wanted.Type, wanted.Subtype))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSessionDisposition(SipBody body) =>
        body.ContentDisposition is not { } disposition ||
        !SipContentDisposition.TryParse(disposition, out SipContentDisposition? parsed) ||
        parsed.Type.Equals("session", StringComparison.OrdinalIgnoreCase);

    private static bool IsOptional(SipBody body) =>
        body.ContentDisposition is { } disposition &&
        SipContentDisposition.TryParse(disposition, out SipContentDisposition? parsed) &&
        parsed.IsOptional;

    private static bool SameType(string left, string right)
    {
        if (SipMediaType.TryParse(left, out SipMediaType? l) && SipMediaType.TryParse(right, out SipMediaType? r))
        {
            return l.Is(r.Type, r.Subtype);
        }

        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private void Complete(bool reliable)
    {
        Negotiated = true;
        NegotiatedReliably |= reliable;
        Reset();
    }

    private void Reset()
    {
        Phase = SipOfferAnswerPhase.Stable;
        PendingKind = null;
        PendingContext = null;
        PendingOffer = null;
        PreviewAnswerSent = null;
    }
}
