#nullable enable

namespace HPD.Audio.Calls;

/// <summary>
/// One side of a call, as the route that carries it knows it: a phone number, a URI, a display name, or an application
/// identity. Every member is optional, because each route knows different things about a party.
/// </summary>
/// <remarks>
/// A phone number or URI identifies a person; applications that log or store parties decide how to protect them.
/// </remarks>
public sealed record AudioCallParty
{
    /// <summary>Gets the party's phone number in E.164 form with its plus (<c>+15551234567</c>), or null when the route knows no number.</summary>
    public string? Number { get; init; }

    /// <summary>
    /// Gets the party's URI, such as <c>sip:alice@example.com</c>, or null. A carrier party whose address is not a phone
    /// number carries the carrier's text here, such as <c>client:alice</c>.
    /// </summary>
    public string? Uri { get; init; }

    /// <summary>Gets the party's display name, or null.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets an application identity, such as the authenticated user of a browser call, or null.</summary>
    public string? UserId { get; init; }

    /// <summary>Returns the most specific identity the party has: <see cref="Number"/>, <see cref="Uri"/>, <see cref="UserId"/>, <see cref="DisplayName"/>, or <c>unknown</c>.</summary>
    public override string ToString() => Number ?? Uri ?? UserId ?? DisplayName ?? "unknown";
}

/// <summary>
/// Who a call is from and to, and the route that carries it: the identity every call kind passes to
/// <see cref="AudioCall"/> when it is created. It is fixed for the life of the call.
/// </summary>
/// <param name="Route">
/// The route that carries the call: <c>webrtc</c>, a carrier name such as <c>twilio</c>, <c>sip:</c> and a trunk name, or
/// <c>sip</c>. Route names come from configuration, so they are safe to use as log and metric values.
/// </param>
/// <param name="From">The caller, whatever the direction, or null when the route does not know it.</param>
/// <param name="To">The called party, or null when the route does not know it.</param>
public sealed record AudioCallIdentity(string Route, AudioCallParty? From = null, AudioCallParty? To = null);
