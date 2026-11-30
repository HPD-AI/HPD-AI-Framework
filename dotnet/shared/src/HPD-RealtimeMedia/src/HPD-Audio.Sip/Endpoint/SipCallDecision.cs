#nullable enable

using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>What <see cref="SipEndpointOptions.IncomingCall"/> decided for an incoming call.</summary>
public enum SipCallDecisionKind
{
    /// <summary>Admit the call and answer it at once: 200 OK, and the handler runs on a connected call.</summary>
    Answer = 0,

    /// <summary>
    /// Admit the call and ring: 180 Ringing (refreshed while it rings), and the handler runs on a connecting call and answers,
    /// refuses, redirects, or starts early media itself. Not answered within <see cref="SipEndpointOptions.RingingTimeout"/>,
    /// the call is refused with 480 Temporarily Unavailable and fails with <see cref="HPD.Audio.Calls.AudioCallFailure.NoAnswer"/>.
    /// Ringing needs a host whose handler starts on admission (<see cref="HPD.Audio.Calls.AudioCallHandlerStart.Admitted"/>): under
    /// the default <see cref="HPD.Audio.Calls.AudioCallHandlerStart.Connected"/> nothing could answer the call, so the endpoint
    /// refuses it at once with 500 <c>Ringing Needs HandlerStart Admitted</c> and logs an Error, rather than letting it ring
    /// into the ringing timeout.
    /// </summary>
    Ring = 1,

    /// <summary>Refuse the call with a final response; it is never admitted and no handler runs.</summary>
    Reject = 2,

    /// <summary>Redirect the call with a 3xx carrying the target in <c>Contact</c>; it is never admitted and no handler runs.</summary>
    Redirect = 3
}

/// <summary>
/// The decision for an incoming SIP call, returned by <see cref="SipEndpointOptions.IncomingCall"/>:
/// <see cref="Answer"/>, <see cref="Ring"/>, <see cref="Reject"/>, or <see cref="Redirect"/>.
/// </summary>
public sealed record SipCallDecision
{
    private SipCallDecision(SipCallDecisionKind kind, int statusCode, string? reasonPhrase, SipUri? target)
    {
        Kind = kind;
        StatusCode = statusCode;
        ReasonPhrase = reasonPhrase;
        Target = target;
    }

    /// <summary>Gets the decision to admit the call and answer it at once (200 OK). This is the default.</summary>
    public static SipCallDecision Answer { get; } = new(SipCallDecisionKind.Answer, 200, null, null);

    /// <summary>
    /// Gets the decision to admit the call and ring (180 Ringing); the handler answers it, so the host's handler must start on
    /// admission (<see cref="HPD.Audio.Calls.AudioCallHandlerStart.Admitted"/>; see <see cref="SipCallDecisionKind.Ring"/>).
    /// </summary>
    public static SipCallDecision Ring { get; } = new(SipCallDecisionKind.Ring, 180, null, null);

    /// <summary>Gets what was decided.</summary>
    public SipCallDecisionKind Kind { get; }

    /// <summary>Gets the status the INVITE is answered with: 200 for <see cref="Answer"/>, 180 for <see cref="Ring"/>, the final status otherwise.</summary>
    public int StatusCode { get; }

    /// <summary>Gets the reason phrase of a rejection, or null for the standard one.</summary>
    public string? ReasonPhrase { get; }

    /// <summary>Gets the redirect target, or null for other decisions.</summary>
    public SipUri? Target { get; }

    /// <summary>Refuses the call with a final response; it is never admitted and no handler runs.</summary>
    /// <param name="statusCode">The status, 300-699 (3xx needs <see cref="Redirect"/>, which carries the Contact): 486 Busy Here by default, 480, 603, 404.</param>
    /// <param name="reasonPhrase">The reason phrase, or null for the standard one.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not 400-699.</exception>
    /// <exception cref="ArgumentException"><paramref name="reasonPhrase"/> contains CR or LF.</exception>
    public static SipCallDecision Reject(int statusCode = 486, string? reasonPhrase = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 400);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 699);
        if (reasonPhrase is not null && (reasonPhrase.Length == 0 || reasonPhrase.AsSpan().IndexOfAny('\r', '\n') >= 0))
        {
            throw new ArgumentException("A reason phrase must be non-empty and must not contain CR or LF.", nameof(reasonPhrase));
        }

        return new SipCallDecision(SipCallDecisionKind.Reject, statusCode, reasonPhrase, null);
    }

    /// <summary>Redirects the call: a 3xx with <c>Contact: &lt;target&gt;</c>; it is never admitted and no handler runs.</summary>
    /// <param name="target">Where the caller should call instead: a <c>sip:</c>, <c>sips:</c>, or <c>tel:</c> URI.</param>
    /// <param name="statusCode">The status, 300-399; 302 Moved Temporarily by default.</param>
    /// <exception cref="ArgumentException"><paramref name="target"/> has the host 0.0.0.0 or ::, which never goes into a header.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not 300-399.</exception>
    public static SipCallDecision Redirect(SipUri target, int statusCode = 302)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 300);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 399);
        if (target.IsSip && SipTrunkValidation.IsUnspecified(target))
        {
            throw new ArgumentException("A redirect target must not have the host 0.0.0.0 or ::.", nameof(target));
        }

        return new SipCallDecision(SipCallDecisionKind.Redirect, statusCode, null, target);
    }
}
