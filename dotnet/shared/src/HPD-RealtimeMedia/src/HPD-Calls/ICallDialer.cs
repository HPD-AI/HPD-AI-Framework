#nullable enable

namespace HPD.Calls;

/// <summary>
/// A call to place with <see cref="ICallDialer.DialAsync"/>: who to call, from which caller ID, on which route, and
/// what the call carries to the far end.
/// </summary>
public sealed record CallDialRequest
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

    /// <summary>Gets how long the call may ring before it fails with <see cref="CallFailure.NoAnswer"/>, or null for the route's default.</summary>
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

    /// <summary>
    /// Gets the kinds of media the call must carry. The default is <see cref="CallMediaKinds.Audio"/>. A route that does not
    /// carry every kind named here refuses the call with <see cref="CallFailure.MediaNotSupported"/>.
    /// </summary>
    public CallMediaKinds Media { get; init; } = CallMediaKinds.Audio;

    /// <summary>Throws when <see cref="Media"/> names a kind that <paramref name="carried"/> does not hold.</summary>
    /// <param name="carried">The kinds of media the route carries (<see cref="ICallDialer.Media"/>).</param>
    /// <exception cref="ArgumentException"><see cref="Media"/> names no media.</exception>
    /// <exception cref="CallException">The route does not carry every requested kind; the reason is <see cref="CallFailure.MediaNotSupported"/>.</exception>
    public void RequireMedia(CallMediaKinds carried)
    {
        if (Media == CallMediaKinds.None)
        {
            throw new ArgumentException("The call request names no media; ask for audio, video, or both.", nameof(Media));
        }

        if ((Media & ~carried) != CallMediaKinds.None)
        {
            throw new CallException(CallFailure.MediaNotSupported, $"The route carries {carried} and the call asks for {Media}.");
        }
    }
}

/// <summary>
/// Places calls the same way on every route that can dial. The returned call is admitted to the host and still connecting;
/// the host's handler runs for it like any other call.
/// </summary>
public interface ICallDialer
{
    /// <summary>Gets the names of the routes this dialer can place calls on.</summary>
    IReadOnlyList<string> Routes { get; }

    /// <summary>Gets the kinds of media the calls of this dialer carry. A request for a kind outside it is refused with <see cref="CallFailure.MediaNotSupported"/>.</summary>
    CallMediaKinds Media { get; }

    /// <summary>
    /// Places a call and returns it once it is admitted, in <see cref="CallState.Connecting"/>. A busy, unanswered, or
    /// failed call ends later with <see cref="CallFailure.RemoteBusy"/>, <see cref="CallFailure.NoAnswer"/>, or the
    /// route's failure; await <see cref="Call.WaitForConnectedAsync"/> to know the outcome.
    /// </summary>
    /// <param name="request">The call to place.</param>
    /// <param name="cancellationToken">A token that cancels placing the call before it is admitted.</param>
    /// <exception cref="ArgumentException">The request names a route this dialer does not have, or names none while several can dial.</exception>
    /// <exception cref="CallException">
    /// The call was refused before anything was sent, such as by a call limit (<see cref="CallFailure.Busy"/>), or because the
    /// request asks for a kind of media the dialer does not carry (<see cref="CallFailure.MediaNotSupported"/>).
    /// </exception>
    ValueTask<Call> DialAsync(CallDialRequest request, CancellationToken cancellationToken = default);
}
