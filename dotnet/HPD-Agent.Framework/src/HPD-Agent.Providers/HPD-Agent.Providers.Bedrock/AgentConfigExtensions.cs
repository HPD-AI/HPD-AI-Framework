using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Bedrock;

/// <summary>Methods that select AWS Bedrock for an agent definition.</summary>
/// <remarks>Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged.</remarks>
public static class AgentConfigExtensions
{
    /// <summary>Selects Bedrock chat with a named AWS credential identity.</summary>
    /// <param name="config">The agent definition.</param>
    /// <param name="model">The Bedrock model identifier.</param>
    /// <param name="region">The AWS region. Defaults to <c>AWS_REGION</c> or <c>AWS_DEFAULT_REGION</c>.</param>
    /// <param name="credentialName">
    /// The external-identity registration name. The runtime resolves it through its provider external identity
    /// registrations (<c>AddProviderExternalIdentity</c>); the builder's <c>WithBedrock</c> registers the AWS default
    /// credential chain as <c>aws-default</c>.
    /// </param>
    /// <param name="configure">An optional AWS SDK configuration callback.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithBedrock(
        this AgentConfig config,
        string model,
        string? region = null,
        string credentialName = "aws-default",
        Action<BedrockProviderConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model ID is required for AWS Bedrock.", nameof(model));
        if (string.IsNullOrWhiteSpace(credentialName))
            throw new ArgumentException("Credential registration name is required.", nameof(credentialName));

        var providerConfig = new BedrockProviderConfig
        {
            Region = region ?? System.Environment.GetEnvironmentVariable("AWS_REGION")
                ?? System.Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION")
        };
        configure?.Invoke(providerConfig);
        if (string.IsNullOrWhiteSpace(providerConfig.Region))
            throw new ArgumentException("AWS region is required.", nameof(region));

        config = config.WithChatClientConfig(new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "bedrock",
                Backend = "aws",
                Authentication = new ExternalIdentityProviderAuthentication
                {
                    CredentialName = credentialName
                }
            },
            ModelName = model,
            ProviderConfig = providerConfig
        });
        return config;
    }


}
