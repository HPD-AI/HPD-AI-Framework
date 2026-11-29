#nullable enable

using System.Collections.Frozen;

namespace HPD.Audio.Sip;

/// <summary>An outbound call for <see cref="SipEndpoint.PlaceCallAsync"/>: whom to call, through which trunk, and as whom.</summary>
public sealed record SipDialRequest
{
    /// <summary>
    /// Gets the target: a telephone number (<c>+15551234567</c>, <c>tel:+1-555-123-4567</c>), sent as
    /// <c>sip:&lt;number&gt;@&lt;trunk address&gt;</c> in the trunk's number format, or a <c>sip:</c>/<c>sips:</c> URI (a PBX
    /// extension, a SIP address), used as given with the trunk supplying routing, credentials, and limits.
    /// </summary>
    public required string To { get; init; }

    /// <summary>
    /// Gets the name of the trunk to call through, or null for the endpoint's only trunk that can place calls; with no such
    /// trunk, a SIP URI target is called directly (RFC 3263 routing to its host).
    /// </summary>
    public string? Trunk { get; init; }

    /// <summary>
    /// Gets the caller ID: a number, which must be one of the trunk's <see cref="SipOutboundTrunk.Numbers"/> when it lists any,
    /// or a SIP user name; null for the trunk's first number (else its registration's address-of-record user).
    /// </summary>
    public string? From { get; init; }

    /// <summary>
    /// Gets the From display name, or null for none, which lets the network supply the caller name (CNAM). Livekit's rule
    /// (<c>sip/pkg/sip/client.go:260-276</c>): a name is sent only when one is given.
    /// </summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets whether to add <c>P-Asserted-Identity</c> with the caller's identity (RFC 3325; trusted trunks only).</summary>
    public bool AssertIdentity { get; init; }

    /// <summary>Gets whether to hide the caller: From <c>"Anonymous" &lt;sip:anonymous@anonymous.invalid&gt;</c> and <c>Privacy: id</c> (RFC 3323).</summary>
    public bool Anonymous { get; init; }

    /// <summary>
    /// Gets extra headers for the INVITE (<c>X-</c> headers and the like), added after the trunk's
    /// <see cref="SipOutboundTrunk.Headers"/>. Headers the SIP stack writes (Via, From, To, Call-ID, CSeq, Contact, Route,
    /// Max-Forwards, authorization, Content-*) are refused.
    /// </summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>Gets how long to wait for the answer before cancelling, or null for <see cref="SipEndpointOptions.RingingTimeout"/>.</summary>
    public TimeSpan? RingingTimeout { get; init; }

    /// <summary>
    /// Gets digits to send as RFC 4733 events once the call connects (an extension, a conference PIN): <c>0</c>-<c>9</c>,
    /// <c>*</c>, <c>#</c>, <c>A</c>-<c>D</c>, and <c>w</c> for a 0.5 s pause (livekit's <c>dtmf</c> field); or null.
    /// </summary>
    public string? DigitsAfterAnswer { get; init; }

    /// <summary>Gets the call id, or null for a new one; it must not be in use in the endpoint's host.</summary>
    public string? Id { get; init; }

    /// <summary>Checks the request's own values; the trunk-dependent checks happen when the call is placed.</summary>
    /// <exception cref="ArgumentException">A value is missing or malformed.</exception>
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(To))
        {
            throw new ArgumentException("The dial request needs a target (To).", "request.To");
        }

        if (Trunk is { } trunk && string.IsNullOrWhiteSpace(trunk))
        {
            throw new ArgumentException("The trunk name must not be empty; pass null for the default trunk.", "request.Trunk");
        }

        if (Headers is null)
        {
            throw new ArgumentException("Headers must not be null; use an empty dictionary.", "request.Headers");
        }

        SipOutboundTrunk.ValidateHeaders(Headers, "The dial request", "request.Headers");
        if (RingingTimeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("request.RingingTimeout", timeout, "The ringing timeout must be positive.");
        }

        if (Id is not null && (Id.Length == 0 || Id.Any(char.IsControl)))
        {
            throw new ArgumentException("The call id must be non-empty text without control characters.", "request.Id");
        }

        if (DigitsAfterAnswer is { } digits)
        {
            if (digits.Length == 0)
            {
                throw new ArgumentException("DigitsAfterAnswer must not be empty; pass null for none.", "request.DigitsAfterAnswer");
            }

            for (int i = 0; i < digits.Length; i++)
            {
                char c = digits[i];
                if (c is not ('w' or 'W') && !HPD.Audio.Calls.DtmfDigits.TryParse(c, out _))
                {
                    throw new ArgumentException(
                        $"'{c}' at index {i} of DigitsAfterAnswer is neither a DTMF digit (0-9, *, #, A-D) nor 'w' (a 0.5 s pause).",
                        "request.DigitsAfterAnswer");
                }
            }
        }
    }
}
