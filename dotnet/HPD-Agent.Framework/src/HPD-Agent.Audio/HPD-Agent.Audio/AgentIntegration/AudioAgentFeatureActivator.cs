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

    private static void Activate(AgentInstanceBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.Middlewares.Any(middleware => middleware is AudioRuntimeAttachment))
            return;

        // The attachment is derived from the definition when the agent is built: its Audio configuration, its
        // text-to-speech client, and the Audio runtime parts it carries (for example a LiveKit transport).
        builder.InsertMiddlewareBefore<ContentLifecycleMiddleware>(
            new AudioRuntimeAttachment(AudioRuntimeParts.Compile(builder)));
    }
}
