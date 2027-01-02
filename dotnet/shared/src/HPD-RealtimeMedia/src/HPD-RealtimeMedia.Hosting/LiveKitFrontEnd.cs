#nullable enable

using System.Diagnostics.Metrics;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.Media.LiveKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HPD.RealtimeMedia.Hosting;

/// <summary>
/// One <c>AddLiveKit</c>: builds its server API client (over <see cref="IHttpClientFactory"/>), rooms, dialer and front end
/// once, when first resolved.
/// </summary>
internal sealed class LiveKitRegistration(string? path, Func<IServiceProvider, LiveKitOptions> build)
{
    /// <summary>The name of the <see cref="HttpClient"/> the LiveKit server API clients use (<c>IHttpClientFactory</c>).</summary>
    public const string HttpClientName = "HPD.RealtimeMedia.LiveKit";

    private readonly object gate = new();
    private LiveKitFrontEnd? frontEnd;

    public LiveKitFrontEnd Get(IServiceProvider provider)
    {
        lock (gate)
        {
            if (frontEnd is not null)
            {
                return frontEnd;
            }

            CallHost host = provider.GetRequiredService<CallHost>();
            LiveKitOptions options = build(provider);
            options = options with
            {
                LoggerFactory = options.LoggerFactory ?? provider.GetService<ILoggerFactory>(),
                MeterFactory = options.MeterFactory ?? provider.GetService<IMeterFactory>(),
                TimeProvider = ReferenceEquals(options.TimeProvider, TimeProvider.System) ? provider.GetService<TimeProvider>() ?? TimeProvider.System : options.TimeProvider
            };

            LiveKitRooms rooms;
            LiveKitServerClient? server = null;
            try
            {
                options.Validate();
                if (!string.IsNullOrWhiteSpace(options.ApiKey) && !string.IsNullOrWhiteSpace(options.ApiSecret))
                {
                    IHttpClientFactory http = provider.GetRequiredService<IHttpClientFactory>();
                    server = new LiveKitServerClient(new LiveKitServerOptions
                    {
                        Url = options.Url,
                        ApiKey = options.ApiKey,
                        ApiSecret = options.ApiSecret,
                        HttpClient = () => http.CreateClient(HttpClientName),
                        TimeProvider = options.TimeProvider,
                        LoggerFactory = options.LoggerFactory,
                        MeterFactory = options.MeterFactory
                    });
                }

                rooms = new LiveKitRooms(host, options, server);
            }
            catch (ArgumentException exception) when (path is not null)
            {
                throw new ArgumentException($"{path}: {exception.Message}", exception);
            }

            frontEnd = new LiveKitFrontEnd(rooms, options.Sip is null ? null : new LiveKitDialer(rooms));
            return frontEnd;
        }
    }
}

/// <summary>Validates <see cref="LiveKitSettings"/> at start by mapping them, so errors name the configuration key.</summary>
internal sealed class LiveKitSettingsValidator(string optionsName, string path) : IValidateOptions<LiveKitSettings>
{
    public ValidateOptionsResult Validate(string? name, LiveKitSettings options)
    {
        if (!string.Equals(name, optionsName, StringComparison.Ordinal))
        {
            return ValidateOptionsResult.Skip;
        }

        try
        {
            LiveKitSettingsMapper.Map(options, path, RealtimeMediaDefaults.LiveKit).Validate();
            return ValidateOptionsResult.Success;
        }
        catch (ArgumentException exception)
        {
            return ValidateOptionsResult.Fail(exception.Message);
        }
    }
}

/// <summary>
/// Runs a route's <see cref="LiveKitRooms"/> as a front end: joins the configured rooms when the application starts (failures
/// are retried in the background), places calls through LiveKit SIP when the route dials (<see cref="LiveKitDialer"/>, on the
/// route's name), and leaves every room when it stops. The server API client is disposed with the application's services.
/// </summary>
internal sealed class LiveKitFrontEnd(LiveKitRooms rooms, LiveKitDialer? dialer) : ICallFrontEnd
{
    private readonly IReadOnlyList<ICallDialer> dialers = dialer is null ? [] : [dialer];

    public LiveKitRooms Rooms { get; } = rooms;

    /// <summary>Gets the route's dialer, or null when it does not dial (no <c>Sip:TrunkId</c>).</summary>
    public LiveKitDialer? Dialer { get; } = dialer;

    public string Name => Rooms.RouteName;

    /// <inheritdoc />
    public CallMediaKinds Media =>
        Rooms.Options.Calls.Video is null ? CallMediaKinds.Audio : CallMediaKinds.Audio | CallMediaKinds.Video;

    public IReadOnlyList<ICallDialer> Dialers => dialers;

    public ValueTask StartAsync(CancellationToken cancellationToken) => new(Rooms.StartAsync(cancellationToken));

    public ValueTask StopAsync(CancellationToken cancellationToken) => new(Rooms.StopAsync(cancellationToken));
}

/// <summary>
/// <c>livekit</c> (or <c>livekit-{route}</c>): Healthy when every configured room is joined; Degraded while one is joining,
/// recovering its session, or retrying; Unhealthy before the rooms start, after they stop, when a room failed for longer than
/// <see cref="LiveKitOptions.ReconnectTimeout"/>, or when another client took its identity over. Rooms joined on demand do
/// not affect it. Its data holds counts only.
/// </summary>
internal sealed class LiveKitHealthCheck(LiveKitRooms rooms) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LiveKitConfiguredRoom> configured = rooms.ConfiguredRooms;
        DateTimeOffset now = rooms.Options.TimeProvider.GetUtcNow();
        int joined = 0;
        int pending = 0;
        int failing = 0;
        int calls = 0;
        foreach (LiveKitRoom room in rooms.Rooms)
        {
            calls += room.Calls.Count;
        }

        foreach (LiveKitConfiguredRoom room in configured)
        {
            switch (room.Status)
            {
                case LiveKitConfiguredRoomStatus.Joined:
                    joined++;
                    break;
                case LiveKitConfiguredRoomStatus.Joining or LiveKitConfiguredRoomStatus.Reconnecting or LiveKitConfiguredRoomStatus.Retrying:
                    if (room.FailingSince is { } since && now - since >= rooms.Options.ReconnectTimeout)
                    {
                        failing++;
                    }
                    else
                    {
                        pending++;
                    }

                    break;
                case LiveKitConfiguredRoomStatus.TakenOver:
                    failing++;
                    break;
            }
        }

        var data = new Dictionary<string, object>
        {
            ["configuredRooms"] = configured.Count,
            ["joinedRooms"] = joined,
            ["pendingRooms"] = pending,
            ["failingRooms"] = failing,
            ["rooms"] = rooms.Rooms.Count,
            ["calls"] = calls
        };

        if (!rooms.IsRunning)
        {
            return Task.FromResult(new HealthCheckResult(context.Registration.FailureStatus, "The LiveKit rooms are not running.", data: data));
        }

        if (failing > 0)
        {
            return Task.FromResult(new HealthCheckResult(context.Registration.FailureStatus,
                $"{failing} of {configured.Count} configured LiveKit room(s) failed for {rooms.Options.ReconnectTimeout:c} or longer, or were taken over.", data: data));
        }

        if (pending > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded($"{pending} of {configured.Count} configured LiveKit room(s) are joining, recovering or retrying.", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy($"{joined} configured LiveKit room(s) joined; {calls} call(s).", data));
    }
}
