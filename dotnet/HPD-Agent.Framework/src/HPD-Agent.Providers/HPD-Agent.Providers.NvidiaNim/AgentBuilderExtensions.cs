using HPD.Agent.Providers;
using HPD.Agent.Providers.NvidiaNim;
using System;

namespace HPD.Agent;

public static class NvidiaNimAgentBuilderExtensions
{
    public static AgentBuilder WithNvidiaNim(
        this AgentBuilder builder,
        string model = NvidiaNimProvider.DefaultChatModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithNvidiaNim(model, authentication, endpoint);
        builder.ProviderRegistry.Register(new NvidiaNimProvider());
        return builder;
    }
    /// <summary>Configures NVIDIA NIM with a literal runtime-only API key.</summary>
    public static AgentBuilder WithNvidiaNim(this AgentBuilder builder, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) => builder.WithNvidiaNim(model, builder.RegisterExplicitApiKey(apiKey), endpoint);
}
