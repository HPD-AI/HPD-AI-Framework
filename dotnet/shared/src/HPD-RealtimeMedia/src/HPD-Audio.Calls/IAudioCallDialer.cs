#nullable enable

namespace HPD.Audio.Calls;

/// <summary>
/// A call to place with <see cref="IAudioCallDialer.DialAsync"/>: who to call, from which caller ID, on which route, and
/// what the call carries to the far end.
/// </summary>
public sealed record AudioCallDialRequest
{
    private static readonly IReadOnlyDictionary<string, string> NoParameters = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets who to call: an E.164 number (<c>+15551234567</c>) or an address the route understands, such as a <c>sip:</c> URI.</summary>
    public required string To { get; init; }

    /// <summary>Gets the caller ID to present, or null for the route's default.</summary>
    public string? From { get; init; }

    /// <summary>
    /// Gets the route to place the call on, such as <c>twilio</c>, <c>sip:</c> and a trunk name, or <c>sip</c>; null when only
    /// one route can dial.
    /// </summary>
    public string? Route { get; init; }

    /// <summary>Gets how long the call may ring before it fails with <see cref="AudioCallFailure.NoAnswer"/>, or null for the route's default.</summary>
    public TimeSpan? RingingTimeout { get; init; }

    /// <summary>Gets DTMF digits to send once the far end answers, such as an extension, or null.</summary>
    public string? DigitsAfterAnswer { get; init; }

    /// <summary>
    /// Gets values that travel with the call to the far end and back to this side's handler: SIP <c>X-</c> headers, or a
    /// carrier's custom parameters. Empty by default.
    /// </summary>
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = NoParameters;

    /// <summary>Gets the call id to use, or null for one the route assigns.</summary>
    public string? Id { get; init; }
}

/// <summary>
/// Places calls the same way on every route that can dial. The returned call is admitted to the host and still connecting;
/// the host's handler runs for it like any other call.
/// </summary>
public interface IAudioCallDialer
{
    /// <summary>Gets the names of the routes this dialer can place calls on.</summary>
    IReadOnlyList<string> Routes { get; }

    /// <summary>
    /// Places a call and returns it once it is admitted, in <see cref="AudioCallState.Connecting"/>. A busy, unanswered, or
    /// failed call ends later with <see cref="AudioCallFailure.RemoteBusy"/>, <see cref="AudioCallFailure.NoAnswer"/>, or the
    /// route's failure; await <see cref="AudioCall.WaitForConnectedAsync"/> to know the outcome.
    /// </summary>
    /// <param name="request">The call to place.</param>
    /// <param name="cancellationToken">A token that cancels placing the call before it is admitted.</param>
    /// <exception cref="ArgumentException">The request names a route this dialer does not have, or names none while several can dial.</exception>
    /// <exception cref="AudioCallException">The call was refused before anything was sent, such as by a call limit (<see cref="AudioCallFailure.Busy"/>).</exception>
    ValueTask<AudioCall> DialAsync(AudioCallDialRequest request, CancellationToken cancellationToken = default);
}
