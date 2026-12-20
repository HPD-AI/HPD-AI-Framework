#nullable enable

using HPD.Calls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.RealtimeMedia.Hosting;

/// <summary>The application's front ends, resolved once and in registration order.</summary>
internal sealed class CallsRuntime(IServiceProvider services, IEnumerable<CallFrontEndRegistration> registrations)
{
    private readonly object gate = new();
    private ICallFrontEnd[]? frontEnds;

    /// <summary>Gets every front end, creating them on first use (a front end's options are validated when it is created).</summary>
    /// <exception cref="InvalidOperationException">Two front ends have the same name.</exception>
    public IReadOnlyList<ICallFrontEnd> FrontEnds
    {
        get
        {
            lock (gate)
            {
                if (frontEnds is null)
                {
                    var created = new List<ICallFrontEnd>();
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (CallFrontEndRegistration registration in registrations)
                    {
                        ICallFrontEnd frontEnd = registration.Factory(services)
                            ?? throw new InvalidOperationException("An call front end factory returned null.");
                        if (!names.Add(frontEnd.Name))
                        {
                            throw new InvalidOperationException(
                                $"Two call routes are named '{frontEnd.Name}'. Give each AddSip a distinct Name and each AddLiveKit a distinct RouteName, and add each other route once.");
                        }

                        created.Add(frontEnd);
                    }

                    frontEnds = [.. created];
                }

                return frontEnds;
            }
        }
    }
}

/// <summary>
/// Starts the host and every front end with the application, in registration order, and stops them in reverse: each front end
/// stops admitting and ends its calls with <see cref="CallEnd.HostStopped"/>, then the host is disposed.
/// </summary>
internal sealed partial class CallsHostedService(IServiceProvider services, CallsRuntime runtime) : IHostedService
{
    private readonly ILogger logger = (services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger("HPD.RealtimeMedia.Hosting.Calls");
    private readonly List<ICallFrontEnd> started = [];
    private CallHost? host;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        host = services.GetRequiredService<CallHost>();

        // Every front end exists before any starts, so invalid options fail the start before anything listens.
        IReadOnlyList<ICallFrontEnd> frontEnds = runtime.FrontEnds;
        foreach (ICallFrontEnd frontEnd in frontEnds)
        {
            try
            {
                await frontEnd.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Log.FrontEndStartFailed(logger, frontEnd.Name, exception);
                await StopStartedAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            lock (started)
            {
                started.Add(frontEnd);
            }

            Log.FrontEndStarted(logger, frontEnd.Name);
        }

        int? maxCalls = services.GetRequiredService<CallHost>().MaxCalls;
        Log.Started(logger, frontEnds.Count, maxCalls is { } limit ? limit.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none");
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => StopStartedAsync(cancellationToken);

    private async Task StopStartedAsync(CancellationToken cancellationToken)
    {
        ICallFrontEnd[] stopping;
        lock (started)
        {
            stopping = [.. started];
            started.Clear();
        }

        for (int i = stopping.Length - 1; i >= 0; i--)
        {
            try
            {
                await stopping[i].StopAsync(cancellationToken).ConfigureAwait(false);
                Log.FrontEndStopped(logger, stopping[i].Name);
            }
            catch (Exception exception)
            {
                Log.FrontEndStopFailed(logger, stopping[i].Name, exception);
            }
        }

        if (Interlocked.Exchange(ref host, null) is { } running)
        {
            int remaining = running.ActiveCalls;
            await running.DisposeAsync().ConfigureAwait(false);
            Log.Stopped(logger, remaining);
        }
    }

    // Event ids: HPD.RealtimeMedia.Hosting owns 6000-6099.
    private static partial class Log
    {
        [LoggerMessage(EventId = 6000, Level = LogLevel.Information, Message = "Calls started: {FrontEnds} route(s), call limit {MaxCalls}.")]
        public static partial void Started(ILogger logger, int frontEnds, string maxCalls);

        [LoggerMessage(EventId = 6001, Level = LogLevel.Information, Message = "Calls stopped; {Remaining} call(s) ended by the host.")]
        public static partial void Stopped(ILogger logger, int remaining);

        [LoggerMessage(EventId = 6002, Level = LogLevel.Debug, Message = "Route {FrontEnd} started.")]
        public static partial void FrontEndStarted(ILogger logger, string frontEnd);

        [LoggerMessage(EventId = 6003, Level = LogLevel.Debug, Message = "Route {FrontEnd} stopped.")]
        public static partial void FrontEndStopped(ILogger logger, string frontEnd);

        [LoggerMessage(EventId = 6004, Level = LogLevel.Error, Message = "Route {FrontEnd} failed to start; the routes already started are stopped.")]
        public static partial void FrontEndStartFailed(ILogger logger, string frontEnd, Exception exception);

        [LoggerMessage(EventId = 6005, Level = LogLevel.Error, Message = "Route {FrontEnd} failed to stop.")]
        public static partial void FrontEndStopFailed(ILogger logger, string frontEnd, Exception exception);
    }
}

/// <summary>
/// The application's <see cref="ICallDialer"/>: places a call on the one route that serves
/// <see cref="CallDialRequest.Route"/>, across every route that can dial (SIP endpoints, carriers).
/// </summary>
internal sealed class CallRouter(CallsRuntime runtime) : ICallDialer
{
    /// <inheritdoc />
    public IReadOnlyList<string> Routes
    {
        get
        {
            var routes = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ICallDialer dialer in Dialers())
            {
                foreach (string route in dialer.Routes)
                {
                    if (seen.Add(route))
                    {
                        routes.Add(route);
                    }
                }
            }

            return routes;
        }
    }

    /// <inheritdoc />
    /// <remarks>The kinds of media that any route that can dial carries; none while no route can dial.</remarks>
    public CallMediaKinds Media
    {
        get
        {
            CallMediaKinds media = CallMediaKinds.None;
            foreach (ICallDialer dialer in Dialers())
            {
                media |= dialer.Media;
            }

            return media;
        }
    }

    /// <inheritdoc />
    /// <exception cref="CallException">The route the request names does not carry every kind of media it asks for (<see cref="CallFailure.MediaNotSupported"/>).</exception>
    public ValueTask<Call> DialAsync(CallDialRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ICallDialer dialer = Select(request.Route);
        request.RequireMedia(dialer.Media);
        return dialer.DialAsync(request, cancellationToken);
    }

    /// <summary>The one dialer that serves <paramref name="route"/>, or the only route when it is null.</summary>
    /// <exception cref="ArgumentException">No dialer, or several, serve the route.</exception>
    internal ICallDialer Select(string? route)
    {
        var all = new List<(string Route, ICallDialer Dialer)>();
        foreach (ICallDialer dialer in Dialers())
        {
            foreach (string candidate in dialer.Routes)
            {
                all.Add((candidate, dialer));
            }
        }

        if (route is null)
        {
            return all.Count switch
            {
                1 => all[0].Dialer,
                0 => throw new ArgumentException("No route can place calls: add a SIP endpoint with an outbound trunk, a carrier that dials, or AddLiveKit with SIP dialing (Sip:TrunkId).", "request.Route"),
                _ => throw new ArgumentException(
                    $"Name the route to place the call on; several can dial: {string.Join(", ", all.Select(entry => entry.Route))}.", "request.Route")
            };
        }

        ICallDialer? selected = null;
        int matches = 0;
        foreach ((string candidate, ICallDialer dialer) in all)
        {
            if (string.Equals(candidate, route, StringComparison.OrdinalIgnoreCase))
            {
                selected = dialer;
                matches++;
            }
        }

        return matches switch
        {
            1 => selected!,
            0 => throw new ArgumentException(
                $"No route '{route}' can place calls; the routes are {(all.Count == 0 ? "none" : string.Join(", ", all.Select(entry => entry.Route)))}.", "request.Route"),
            _ => throw new ArgumentException(
                $"The route '{route}' is served by {matches} endpoints, so it is ambiguous; place the call on the endpoint itself (SipEndpoint.PlaceCallAsync).", "request.Route")
        };
    }

    private IEnumerable<ICallDialer> Dialers()
    {
        foreach (ICallFrontEnd frontEnd in runtime.FrontEnds)
        {
            foreach (ICallDialer dialer in frontEnd.Dialers)
            {
                yield return dialer;
            }
        }
    }
}
