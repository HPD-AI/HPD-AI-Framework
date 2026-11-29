using System.Runtime.CompilerServices;
using HPD.Agent.Audio.AgentIntegration.Middleware;
using HPD.Agent.Middleware;

namespace HPD.Agent.Audio.AgentIntegration;

internal static class AudioAgentFeatureActivator
{
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    public static void Register()
    {
        AgentFeatureActivatorRegistry.Register("HPD.Agent.Audio", Activate);
    }

    private static void Activate(AgentBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.Middlewares.Any(middleware => middleware is AudioRuntimeAttachment))
        {
            return;
        }

        // The attachment is derived from the definition's Audio configuration, with the runtime composition a
        // transport registered (for example LiveKit), when the agent is built.
        var options = AudioRuntimeOptionsCompiler.Compile(
            new AudioRuntimeAttachmentOptions(),
            builder.Config.Audio,
            textToSpeech: builder.Config.ResolveClientConfig(global::HPD.Agent.Providers.ProviderClientFamily.TextToSpeech)
                as TextToSpeechClientConfig);
        builder.InsertMiddlewareBefore<ContentLifecycleMiddleware>(
            new AudioRuntimeAttachment(AudioRuntimeCompositionRegistry.Apply(builder, options)));
    }
}
