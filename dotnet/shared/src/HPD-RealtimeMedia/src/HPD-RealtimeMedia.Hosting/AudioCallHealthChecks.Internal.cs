#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Sip;
using HPD.Media.Sip;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.RealtimeMedia.Hosting;

/// <summary>
/// Registers the checks when the health check options are first built, so SIP endpoints and LiveKit routes added in any
/// order (and named in code) each get theirs.
/// </summary>
internal sealed class AudioCallHealthCheckRegistrations(IServiceProvider provider, string[] tags) : IConfigureOptions<HealthCheckServiceOptions>
{
    public void Configure(HealthCheckServiceOptions options)
    {
        options.Registrations.Add(new HealthCheckRegistration(
            AudioCallsHealthChecksBuilderExtensions.HostCheckName,
            services => new AudioCallHostHealthCheck(services.GetRequiredService<AudioCallHost>()),
            failureStatus: null,
            tags));
        foreach (SipEndpointRegistration registration in provider.GetServices<SipEndpointRegistration>())
        {
            SipFrontEnd frontEnd = registration.Get(provider);
            options.Registrations.Add(new HealthCheckRegistration(
                AudioCallsHealthChecksBuilderExtensions.SipCheckPrefix + frontEnd.Endpoint.Name,
                _ => new SipEndpointHealthCheck(frontEnd),
                failureStatus: null,
                tags));
        }

        foreach (LiveKitRegistration registration in provider.GetServices<LiveKitRegistration>())
        {
            HPD.Audio.LiveKit.LiveKitRooms rooms = registration.Get(provider).Rooms;
            options.Registrations.Add(new HealthCheckRegistration(
                AudioCallsHealthChecksBuilderExtensions.LiveKitCheckName(rooms.RouteName),
                _ => new LiveKitHealthCheck(rooms),
                failureStatus: null,
                tags));
        }
    }
}

/// <summary><c>audio-calls-host</c>: the host's load against its limit.</summary>
internal sealed class AudioCallHostHealthCheck(AudioCallHost host) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        int active = host.ActiveCalls;
        var data = new Dictionary<string, object> { ["activeCalls"] = active };
        if (host.MaxCalls is { } max)
        {
            data["maxCalls"] = max;
        }

        if (host.IsDisposed)
        {
            return Task.FromResult(new HealthCheckResult(context.Registration.FailureStatus, "The audio call host is stopped.", data: data));
        }

        if (host.MaxCalls is { } limit && active * 10 >= limit * 9)
        {
            return Task.FromResult(HealthCheckResult.Degraded($"The host runs {active} of at most {limit} calls.", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy($"The host runs {active} call(s).", data));
    }
}

/// <summary><c>sip-{name}</c>: whether the endpoint runs, its registrations, and its pinged trunks.</summary>
internal sealed class SipEndpointHealthCheck(SipFrontEnd frontEnd) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<SipTrunkStatus> trunks = frontEnd.Endpoint.Trunks;
        int registering = 0;
        int registered = 0;
        int activeCalls = 0;
        foreach (SipTrunkStatus trunk in trunks)
        {
            activeCalls += trunk.ActiveCalls;
            if (trunk.RegistrationState is { } state)
            {
                registering++;
                if (state == SipRegistrationState.Registered)
                {
                    registered++;
                }
            }
        }

        IReadOnlyList<(string Trunk, SipPeerHealth Health)> peers = frontEnd.PeerHealth;
        int down = peers.Count(peer => peer.Health == SipPeerHealth.Down);
        var data = new Dictionary<string, object>
        {
            ["trunks"] = trunks.Count,
            ["registrationTrunks"] = registering,
            ["registeredTrunks"] = registered,
            ["pingedTrunks"] = peers.Count,
            ["unreachableTrunks"] = down,
            ["trunkCalls"] = activeCalls
        };

        if (!frontEnd.IsRunning)
        {
            return Task.FromResult(new HealthCheckResult(context.Registration.FailureStatus, "The SIP endpoint is not running.", data: data));
        }

        if (registered < registering || down > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"{registering - registered} of {registering} registration trunk(s) not registered; {down} of {peers.Count} pinged trunk(s) not answering.",
                data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy("The SIP endpoint is running.", data));
    }
}
