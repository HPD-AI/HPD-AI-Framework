using HPD.Agent.Hosting.Lifecycle;
using HPD.Audio.Calls;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Voice.AspNetCore;

/// <summary>Hosts calls to an agent runtime in an ASP.NET application.</summary>
public static class VoiceCallsServiceCollectionExtensions
{
    /// <summary>
    /// Adds the application's call host, whose calls the hosted agent runtime answers (<c>AddHPDAgentRuntime</c>; add
    /// <c>AddVoice</c> to its recipe to set the voice options). Voice owns the application's single
    /// <c>AddAudioCalls</c> registration: add routes to the builder this returns, such as <c>AddWebRtc</c>,
    /// <c>AddTwilio</c> or <c>AddSip</c>, and map them with <see cref="VoiceCallsEndpointRouteBuilderExtensions.MapVoiceCalls"/>.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="runtimeName">The name the runtime was registered with; null for the unnamed (first) runtime.</param>
    /// <param name="configure">Receives the call host options and returns those to use; null for the defaults.</param>
    /// <returns>The builder routes are added to.</returns>
    /// <exception cref="InvalidOperationException">Audio calls were already added.</exception>
    public static IAudioCallsBuilder AddVoiceCalls(
        this IServiceCollection services,
        string? runtimeName = null,
        Func<AudioCallHostOptions, AudioCallHostOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var voiceRuntime = new VoiceCallsRuntime(runtimeName);
        // Resolved for each call, so a call answers on the runtime that is running when it arrives.
        var calls = services.AddAudioCalls(
            provider =>
            {
                var runtime = voiceRuntime.Resolve(provider);
                return (call, cancellationToken) => runtime.AnswerCallAsync(call, cancellationToken);
            },
            configure);
        services.AddSingleton(voiceRuntime);
        return calls;
    }
}

/// <summary>The hosted runtime <c>AddVoiceCalls</c> answers with, for the routes <c>MapVoiceCalls</c> maps.</summary>
internal sealed class VoiceCallsRuntime(string? runtimeName)
{
    /// <summary>The runtime running now.</summary>
    public AgentRuntime Resolve(IServiceProvider provider) =>
        (runtimeName is null
            ? provider.GetRequiredService<HPDAgentHost>()
            : provider.GetRequiredKeyedService<HPDAgentHost>(runtimeName)).Runtime;
}
