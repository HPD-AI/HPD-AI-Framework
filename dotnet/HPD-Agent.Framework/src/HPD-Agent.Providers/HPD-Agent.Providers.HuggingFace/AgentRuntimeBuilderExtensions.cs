using System;
using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.HuggingFace;

/// <summary>Runtime-wide Hugging Face authentication: what every agent of a runtime that selects it shares.</summary>
public static class AgentRuntimeBuilderExtensions
{
    /// <summary>
    /// Registers Hugging Face's documented public-client OAuth PKCE flow for every agent of the runtime. Agents select
    /// a model and an account with <see cref="AgentConfigExtensions.WithHuggingFaceOAuth"/>.
    /// </summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="clientId">The registered Hugging Face public OAuth client identifier.</param>
    /// <param name="httpClient">The host-owned HTTP client used for OAuth token operations.</param>
    /// <param name="timeProvider">The time authority used for token expiry.</param>
    /// <returns>The same builder.</returns>
    public static AgentRuntimeBuilder WithHuggingFaceOAuth(
        this AgentRuntimeBuilder builder,
        string clientId,
        HttpClient httpClient,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(httpClient);
        return builder.AddProviderAuthenticationStrategy(new HuggingFaceOAuthStrategy(clientId, httpClient, timeProvider));
    }
}
