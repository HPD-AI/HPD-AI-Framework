#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Sip;
using HPD.Media.Sip;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds the audio call health checks.</summary>
public static class AudioCallsHealthChecksBuilderExtensions
{
    /// <summary>The name of the host's health check.</summary>
    public const string HostCheckName = "audio-calls-host";

    /// <summary>The prefix of each SIP endpoint's health check name, followed by the endpoint's name.</summary>
    public const string SipCheckPrefix = "sip-";

    /// <summary>The name of the health check of the LiveKit route named <c>livekit</c> (the default route name).</summary>
    public const string LiveKitCheck = "livekit";

    /// <summary>
    /// Gets the name of a LiveKit route's health check: <see cref="LiveKitCheck"/> for the route named <c>livekit</c>, and
    /// <c>livekit-{route}</c> for any other route.
    /// </summary>
    /// <param name="routeName">The route name (<c>LiveKitOptions.RouteName</c>).</param>
    /// <returns>The check name.</returns>
    public static string LiveKitCheckName(string routeName)
    {
        ArgumentException.ThrowIfNullOrEmpty(routeName);
        return string.Equals(routeName, LiveKitCheck, StringComparison.OrdinalIgnoreCase) ? LiveKitCheck : LiveKitCheck + "-" + routeName;
    }

    /// <summary>
    /// Adds <c>audio-calls-host</c> (Degraded at 90% or more of <see cref="AudioCallHostOptions.MaxCalls"/>, Unhealthy once the
    /// host is stopped), <c>sip-{name}</c> for every SIP endpoint (Unhealthy before it starts and after it stops; Degraded
    /// while a registration trunk is not registered or a pinged trunk does not answer), and <c>livekit</c> for every LiveKit
    /// route (<see cref="LiveKitCheckName"/>: Healthy when every configured room is joined; Degraded while one is joining,
    /// recovering or retrying; Unhealthy before start, after stop, when a room failed for longer than its reconnect timeout,
    /// or when another client took its identity over; rooms joined on demand do not count). The data of each check holds
    /// counts only, never addresses or numbers.
    /// </summary>
    /// <param name="builder">The health checks.</param>
    /// <param name="tags">Tags for every audio call check, such as <c>ready</c>.</param>
    /// <returns>The health checks.</returns>
    public static IHealthChecksBuilder AddAudioCalls(this IHealthChecksBuilder builder, params string[] tags)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(tags);
        builder.Services.AddSingleton<IConfigureOptions<HealthCheckServiceOptions>>(provider => new AudioCallHealthCheckRegistrations(provider, tags));
        return builder;
    }
}
