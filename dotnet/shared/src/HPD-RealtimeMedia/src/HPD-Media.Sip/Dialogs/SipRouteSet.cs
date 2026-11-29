#nullable enable

using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace HPD.Media.Sip;

/// <summary>
/// An ordered, immutable route set (RFC 3261 section 12): the proxies a request traverses to reach the peer, as Route
/// values with all their URI and header parameters. Built from Record-Route when a dialog is created, or preloaded for
/// requests outside a dialog (RFC 3261 section 8.1.2, RFC 3608).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Apply"/> writes the Request-URI and Route headers of a request per RFC 3261 section 12.2.1.1: with an empty
/// set the Request-URI is the target and no Route is added; when the first route has <c>lr</c> (loose routing) the
/// Request-URI is the target and Route is the whole set; otherwise the first route is a strict (RFC 2543) router: it
/// becomes the Request-URI, without the parameters a Request-URI cannot carry, and Route is the rest of the set followed
/// by the target (<c>pj/sip_util.c:937-1101</c>; <c>sg/dialog_client.go:150-154</c>).
/// </para>
/// <para>
/// The next hop (RFC 3261 section 8.1.2) is the Request-URI for a strict-routed request, else the first Route, else the
/// Request-URI; <see cref="Apply"/> returns it.
/// </para>
/// </remarks>
internal sealed class SipRouteSet : IReadOnlyList<SipNameAddress>
{
    private readonly SipNameAddress[] routes;

    private SipRouteSet(SipNameAddress[] routes)
    {
        this.routes = routes;
    }

    /// <summary>Gets the empty route set.</summary>
    public static SipRouteSet Empty { get; } = new([]);

    /// <summary>Gets the number of routes.</summary>
    public int Count => routes.Length;

    /// <summary>Gets the route at <paramref name="index"/>.</summary>
    public SipNameAddress this[int index] => routes[index];

    /// <summary>Gets whether the first route is a strict router (no <c>lr</c> parameter, RFC 3261 section 19.1.1).</summary>
    public bool IsStrict => routes.Length > 0 && !routes[0].Uri.LooseRouting;

    /// <summary>
    /// Creates a route set from the given routes, in order.
    /// </summary>
    /// <exception cref="ArgumentException">A route is null or is not a sip or sips URI (RFC 3261 section 16.6).</exception>
    public static SipRouteSet Create(IEnumerable<SipNameAddress> routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        SipNameAddress[] copy = routes.ToArray();
        foreach (SipNameAddress route in copy)
        {
            if (route is null || !route.Uri.IsSip)
            {
                throw new ArgumentException("Every route must be a sip or sips URI.", nameof(routes));
            }
        }

        return copy.Length == 0 ? Empty : new SipRouteSet(copy);
    }

    /// <summary>
    /// Creates the route set of a user agent server's dialog (RFC 3261 section 12.1.1): the Record-Route values of the
    /// dialog-creating request, in order, with all parameters (<c>pj/sip_dialog.c:566-599</c>; <c>re/sip/dialog.c:249</c>).
    /// </summary>
    /// <param name="request">The dialog-creating request.</param>
    /// <param name="routeSet">The route set; empty when the request has no Record-Route.</param>
    /// <returns>
    /// False when a Record-Route value is malformed or is not a sip or sips URI (RFC 3261 section 16.6); the request is
    /// then answered 400, as pjsip does (<c>pj/sip_dialog.c:575-581</c>).
    /// </returns>
    public static bool TryFromRequest(SipRequest request, [NotNullWhen(true)] out SipRouteSet? routeSet)
    {
        ArgumentNullException.ThrowIfNull(request);
        routeSet = null;
        if (!request.Headers.Contains(SipHeaderNames.RecordRoute))
        {
            routeSet = Empty;
            return true;
        }

        if (!request.Headers.TryGet(SipHeaderFields.RecordRoute, out IReadOnlyList<SipNameAddress>? values))
        {
            return false;
        }

        var routes = new SipNameAddress[values.Count];
        for (int i = 0; i < routes.Length; i++)
        {
            if (!values[i].Uri.IsSip)
            {
                return false;
            }

            routes[i] = values[i];
        }

        routeSet = routes.Length == 0 ? Empty : new SipRouteSet(routes);
        return true;
    }

    /// <summary>
    /// Creates the route set of a user agent client's dialog (RFC 3261 section 12.1.2): the Record-Route values of the
    /// response, in reverse order, with all parameters (<c>pj/sip_dialog.c:2297-2316</c>; <c>re/sip/dialog.c:315-316</c>;
    /// <c>sg/dialog_client.go:138-148</c>). Values that are not sip or sips URIs are skipped, as pjsip does
    /// (<c>pj/sip_dialog.c:2302-2310</c>): a response cannot be rejected.
    /// </summary>
    /// <param name="response">A 1xx or 2xx response to the dialog-creating request.</param>
    /// <param name="routeSet">The route set; empty when the response has no Record-Route.</param>
    /// <returns>False when the Record-Route header is malformed.</returns>
    public static bool TryFromResponse(SipResponse response, [NotNullWhen(true)] out SipRouteSet? routeSet)
    {
        ArgumentNullException.ThrowIfNull(response);
        routeSet = null;
        if (!response.Headers.Contains(SipHeaderNames.RecordRoute))
        {
            routeSet = Empty;
            return true;
        }

        if (!response.Headers.TryGet(SipHeaderFields.RecordRoute, out IReadOnlyList<SipNameAddress>? values))
        {
            return false;
        }

        var routes = new List<SipNameAddress>(values.Count);
        for (int i = values.Count - 1; i >= 0; i--)
        {
            if (values[i].Uri.IsSip)
            {
                routes.Add(values[i]);
            }
        }

        routeSet = routes.Count == 0 ? Empty : new SipRouteSet(routes.ToArray());
        return true;
    }

    /// <summary>
    /// Creates a preloaded route set for requests outside a dialog (RFC 3261 section 8.1.2): the
    /// locally configured routes first (an outbound proxy, then per-request routes), then the Service-Route learned
    /// from a registration, in its order (RFC 3608 section 6.1: "the service route set is appended to any locally
    /// configured route"). A local route without <c>lr</c> is kept as written and is strict-routed by
    /// <see cref="Apply"/>; Service-Route values are kept with their parameters.
    /// </summary>
    /// <param name="localRoutes">The locally configured routes in order (outbound proxy first), or null.</param>
    /// <param name="serviceRoute">The Service-Route values of the last 2xx to REGISTER, or null.</param>
    /// <exception cref="ArgumentException">A route is not a sip or sips URI.</exception>
    public static SipRouteSet CreatePreloaded(IEnumerable<SipUri>? localRoutes, IReadOnlyList<SipNameAddress>? serviceRoute)
    {
        var routes = new List<SipNameAddress>();
        if (localRoutes is not null)
        {
            foreach (SipUri uri in localRoutes)
            {
                ArgumentNullException.ThrowIfNull(uri, nameof(localRoutes));
                routes.Add(new SipNameAddress(uri));
            }
        }

        if (serviceRoute is not null)
        {
            routes.AddRange(serviceRoute);
        }

        return Create(routes);
    }

    /// <summary>
    /// Writes the Request-URI and Route headers of <paramref name="request"/> for sending to <paramref name="target"/>
    /// through this route set (RFC 3261 section 12.2.1.1). Existing Route headers are replaced.
    /// </summary>
    /// <param name="request">A request built by the application (not received).</param>
    /// <param name="target">The remote target (in a dialog) or the request's destination URI (outside a dialog).</param>
    /// <returns>
    /// The URI whose resolution (RFC 3263) gives the next hop (RFC 3261 section 8.1.2): the Request-URI when the first
    /// route is a strict router, else the first route, else the target.
    /// </returns>
    /// <exception cref="InvalidOperationException">The request is a received message.</exception>
    public SipUri Apply(SipRequest request, SipUri target)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(target);
        if (request.IsReceived)
        {
            throw new InvalidOperationException("A received request cannot be rewritten; use Clone() for a writable copy.");
        }

        request.Headers.Remove(SipHeaderNames.Route);
        if (routes.Length == 0)
        {
            request.RequestUri = target;
            return target;
        }

        if (!IsStrict)
        {
            request.RequestUri = target;
            foreach (SipNameAddress route in routes)
            {
                request.Headers.Add(SipHeaderNames.Route, route.ToString());
            }

            return routes[0].Uri;
        }

        // Strict router: it becomes the Request-URI, and the target travels as the last Route so that the first loose
        // router after the strict one restores it (RFC 3261 section 12.2.1.1, example; section 16.12.1.2).
        SipUri requestUri = ToRequestUri(routes[0].Uri);
        request.RequestUri = requestUri;
        for (int i = 1; i < routes.Length; i++)
        {
            request.Headers.Add(SipHeaderNames.Route, routes[i].ToString());
        }

        request.Headers.Add(SipHeaderNames.Route, new SipNameAddress(target).ToString());
        return requestUri;
    }

    /// <summary>
    /// Returns the next-hop URI <see cref="Apply"/> would return for <paramref name="target"/>, without changing a request.
    /// </summary>
    public SipUri GetNextHop(SipUri target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (routes.Length == 0)
        {
            return target;
        }

        return IsStrict ? ToRequestUri(routes[0].Uri) : routes[0].Uri;
    }

    /// <inheritdoc />
    public IEnumerator<SipNameAddress> GetEnumerator() => ((IEnumerable<SipNameAddress>)routes).GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => routes.GetEnumerator();

    /// <summary>Returns the routes as a Route header value, comma-separated.</summary>
    public override string ToString() => string.Join(", ", routes.Select(static route => route.ToString()));

    /// <summary>
    /// Strips what a Request-URI cannot carry (RFC 3261 section 19.1.1, table 1): the <c>method</c> parameter and URI
    /// headers. Every other parameter (<c>lr</c>, <c>maddr</c>, <c>transport</c>, <c>ttl</c>, others) is allowed.
    /// </summary>
    private static SipUri ToRequestUri(SipUri uri)
    {
        SipUri result = uri.Parameters.Contains("method") ? uri.WithoutParameter("method") : uri;
        return result.Headers.Count > 0 ? result.WithHeaders(SipParameters.Empty) : result;
    }
}
