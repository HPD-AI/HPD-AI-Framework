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

    /// <summary>
    /// Adds <c>audio-calls-host</c> (Degraded at 90% or more of <see cref="AudioCallHostOptions.MaxCalls"/>, Unhealthy once the
    /// host is stopped) and <c>sip-{name}</c> for every SIP endpoint (Unhealthy before it starts and after it stops; Degraded
    /// while a registration trunk is not registered or a pinged trunk does not answer). The data of each check holds counts
    /// only, never addresses or numbers.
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
