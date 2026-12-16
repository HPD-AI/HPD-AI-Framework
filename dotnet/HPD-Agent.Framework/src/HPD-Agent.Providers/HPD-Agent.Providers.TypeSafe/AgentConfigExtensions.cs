using System;

namespace HPD.Agent.Providers.TypeSafe;

/// <summary>Methods that select TypeSafe's Jev as an agent's decision client.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>
    /// Sets the agent's decision client (<see cref="AgentClientsConfig.Decision"/>) to TypeSafe's Jev. The agent's
    /// chat client is unchanged.
    /// </summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="model">The Jev model, such as <c>jev-latest</c> or a pinned version.</param>
    /// <param name="authentication">The authentication; the <c>typesafe:ApiKey</c> secret when not set.</param>
    /// <param name="endpoint">The API address, when not <c>https://api.typesafe.ai</c>.</param>
    public static AgentConfig WithTypeSafe(
        this AgentConfig config,
        string model = TypeSafeProvider.DefaultDecisionModel,
        ProviderAuthentication? authentication = null,
        string? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model is required for the TypeSafe provider.", nameof(model));

        config = config.WithClientConfig(ProviderClientFamily.Decision, new DecisionClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "typesafe",
                Backend = "platform",
                Authentication = authentication ?? new ApiKeyProviderAuthentication { SecretKey = "typesafe:ApiKey" }
            },
            Endpoint = endpoint,
            ModelName = model
        });
        return config;
    }

    /// <summary>Sets the agent's decision client to TypeSafe's Jev with a literal runtime-only API key.</summary>
    public static AgentConfig WithTypeSafe(this AgentConfig config, string model, ReadOnlySpan<char> apiKey, string? endpoint = null) =>
        config.WithTypeSafe(model, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey), endpoint);
}
