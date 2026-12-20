#nullable enable

using HPD.Calls;

namespace HPD.Calls.Sip;

/// <summary>The endpoint as an <see cref="ICallDialer"/>: the same way to place a call as every other route (design section 4.4).</summary>
public sealed partial class SipEndpoint
{
    /// <summary>The route of SIP URIs dialed without a trunk.</summary>
    private const string DirectRoute = "sip";

    /// <summary>The prefix of <see cref="CallDialRequest.Parameters"/> keys that become INVITE headers as they are.</summary>
    private const string ExtensionHeaderPrefix = "X-";

    private readonly IReadOnlyList<string> routes;

    /// <summary>
    /// Gets the routes the endpoint places calls on: <c>sip:</c> and the name of each trunk that can place calls (one with an
    /// <see cref="SipTrunk.Outbound"/> or <see cref="SipTrunk.Registration"/> part), in trunk order, then <c>sip</c> when a
    /// SIP URI can be dialed without a trunk, which is when the endpoint does not have exactly one such trunk (with exactly
    /// one, <see cref="PlaceCallAsync"/> sends every call through it).
    /// </summary>
    public IReadOnlyList<string> Routes => routes;

    /// <summary>Gets the kinds of media the endpoint's calls carry: <see cref="CallMediaKinds.Audio"/>.</summary>
    public CallMediaKinds Media => CallMediaKinds.Audio;

    /// <summary>
    /// Places a call on one of <see cref="Routes"/> and returns it admitted and connecting, as <see cref="PlaceCallAsync"/>
    /// does: <c>sip:</c> and a trunk name places it through that trunk, <c>sip</c> dials a SIP URI directly, and no route
    /// picks the only route there is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="CallDialRequest.To"/>, <see cref="CallDialRequest.From"/>, <see cref="CallDialRequest.RingingTimeout"/>,
    /// <see cref="CallDialRequest.DigitsAfterAnswer"/>, and <see cref="CallDialRequest.Id"/> map to the same members of
    /// <see cref="SipDialRequest"/>.
    /// </para>
    /// <para>
    /// <see cref="CallDialRequest.Parameters"/> become INVITE headers, so the far end receives them: a key that starts with
    /// <c>X-</c> (in any case) is the header name as it is, and any other key gets the <c>X-</c> prefix (<c>customerId</c>
    /// travels as <c>X-customerId</c>), so the same parameters work on carrier routes and SIP routes and can never set a
    /// header the SIP stack owns. A key that is not a valid header name, or two keys that name the same header, throw
    /// <see cref="ArgumentException"/>. Use <see cref="PlaceCallAsync"/> for other headers and for SIP-only options such as
    /// <see cref="SipDialRequest.AssertIdentity"/> and <see cref="SipDialRequest.Anonymous"/>.
    /// </para>
    /// </remarks>
    /// <param name="request">The call to place.</param>
    /// <param name="cancellationToken">Cancels the wait for a calls-per-second slot; the INVITE, once sent, is not cancelled by it.</param>
    /// <returns>The call, admitted and calling (a <see cref="SipCall"/>).</returns>
    /// <exception cref="ArgumentException">
    /// The route is not one of <see cref="Routes"/>, no route is named while several can dial, a parameter is not a valid
    /// header name, or the request is invalid for its route (see <see cref="PlaceCallAsync"/>).
    /// </exception>
    /// <exception cref="CallException">
    /// The call is refused before anything is sent (see <see cref="PlaceCallAsync"/>), or the request asks for a kind of media
    /// the endpoint does not carry (<see cref="CallFailure.MediaNotSupported"/>).
    /// </exception>
    /// <exception cref="InvalidOperationException">The endpoint is not started.</exception>
    /// <exception cref="ObjectDisposedException">The endpoint is disposed.</exception>
    public async ValueTask<Call> DialAsync(CallDialRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.RequireMedia(Media);
        var dial = new SipDialRequest
        {
            To = request.To,
            Trunk = TrunkOfRoute(request.Route),
            From = request.From,
            Headers = HeadersOf(request.Parameters),
            RingingTimeout = request.RingingTimeout,
            DigitsAfterAnswer = request.DigitsAfterAnswer,
            Id = request.Id
        };

        return await PlaceCallAsync(dial, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The trunk name of a route, or null for the direct route; checks that the route is one of <see cref="Routes"/>.</summary>
    private string? TrunkOfRoute(string? route)
    {
        if (route is null)
        {
            return routes.Count switch
            {
                1 => routes[0] == DirectRoute ? null : routes[0][4..],
                0 => throw new ArgumentException("The SIP endpoint has no route that can place calls.", "request.Route"),
                _ => throw new ArgumentException(
                    $"Name the route to place the call on; the SIP endpoint has several: {string.Join(", ", routes)}.", "request.Route")
            };
        }

        foreach (string candidate in routes)
        {
            if (string.Equals(candidate, route, StringComparison.OrdinalIgnoreCase))
            {
                return candidate == DirectRoute ? null : candidate[4..];
            }
        }

        throw new ArgumentException(
            route.Equals(DirectRoute, StringComparison.OrdinalIgnoreCase)
                ? $"The route '{DirectRoute}' (SIP URIs without a trunk) is not available: the endpoint sends every call through its one trunk. Use '{routes[0]}'."
                : $"The SIP endpoint has no route '{route}'; its routes are {(routes.Count == 0 ? "none" : string.Join(", ", routes))}.",
            "request.Route");
    }

    /// <summary>The INVITE headers of dial parameters: <c>X-</c> headers, with the prefix added where it is missing.</summary>
    internal static IReadOnlyDictionary<string, string> HeadersOf(IReadOnlyDictionary<string, string> parameters)
    {
        if (parameters is null)
        {
            throw new ArgumentException("Parameters must not be null; use an empty dictionary.", "request.Parameters");
        }

        var headers = new Dictionary<string, string>(parameters.Count, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> parameter in parameters)
        {
            if (string.IsNullOrEmpty(parameter.Key))
            {
                throw new ArgumentException("A parameter name must not be empty.", "request.Parameters");
            }

            string header = parameter.Key.StartsWith(ExtensionHeaderPrefix, StringComparison.OrdinalIgnoreCase)
                ? parameter.Key
                : ExtensionHeaderPrefix + parameter.Key;
            if (!headers.TryAdd(header, parameter.Value))
            {
                throw new ArgumentException(
                    $"The parameters '{parameter.Key}' and another name the same header, {header}; SIP sends parameters as X- headers.", "request.Parameters");
            }
        }

        // Names and values: tokens, no line breaks. X- headers are never reserved.
        SipOutboundTrunk.ValidateHeaders(headers, "The dial request's Parameters", "request.Parameters");
        return headers;
    }

    private string[] CreateRoutes()
    {
        var list = new List<string>();
        foreach (SipTrunk trunk in matcher.Trunks)
        {
            if (trunk.Outbound is not null || trunk.Registration is not null)
            {
                list.Add(SipCall.RouteName(trunk.Name));
            }
        }

        if (!matcher.TryGetOutboundTrunk(null, out _))
        {
            list.Add(DirectRoute);
        }

        return [.. list];
    }
}
