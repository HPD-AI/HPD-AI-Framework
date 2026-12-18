using HPD.Agent.Providers;

namespace HPD.Agent;

/// <summary>Methods that select a run's chat provider and model.</summary>
public static class AgentRunConfigProviderExtensions
{
    /// <summary>Configures a per-run chat provider and model using its conventional API-key secret reference.</summary>
    /// <param name="runConfig">The per-run configuration.</param>
    /// <param name="providerKey">The canonical provider key.</param>
    /// <param name="modelName">The model name for the run.</param>
    /// <returns>The run configuration for chaining.</returns>
    public static AgentRunConfig WithProvider(
        this AgentRunConfig runConfig,
        string providerKey,
        string modelName)
        => runConfig.WithProvider(
            providerKey,
            modelName,
            new ApiKeyProviderAuthentication { SecretKey = $"{providerKey}:ApiKey" });

    /// <summary>Configures a per-run chat provider and model with a portable authentication reference.</summary>
    /// <param name="runConfig">The per-run configuration.</param>
    /// <param name="providerKey">The canonical provider key.</param>
    /// <param name="modelName">The model name for the run.</param>
    /// <param name="authentication">The portable authentication selection to authorize for the run.</param>
    /// <returns>The run configuration for chaining.</returns>
    /// <remarks>
    /// Per-run selections cannot contain literal credentials. A literal credential belongs to a definition
    /// (<see cref="ExplicitApiKeyProviderAuthentication.FromLiteral"/>); select only portable secret, OAuth,
    /// external-identity, or anonymous references here.
    /// </remarks>
    public static AgentRunConfig WithProvider(
        this AgentRunConfig runConfig,
        string providerKey,
        string modelName,
        ProviderAuthentication authentication)
    {
        ArgumentNullException.ThrowIfNull(runConfig);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentNullException.ThrowIfNull(authentication);

        if (authentication is ExplicitApiKeyProviderAuthentication)
        {
            throw new ArgumentException(
                "Per-run provider selection requires portable authentication and cannot use a runtime literal registration.",
                nameof(authentication));
        }

        runConfig.Clients = (runConfig.Clients ?? new ClientsSettings()) with
        {
            Chat = new ChatClientSettings
            {
                Provider = new ProviderReference
                {
                    Key = providerKey,
                    Authentication = authentication
                },
                ModelName = modelName
            }
        };
        return runConfig;
    }
}
