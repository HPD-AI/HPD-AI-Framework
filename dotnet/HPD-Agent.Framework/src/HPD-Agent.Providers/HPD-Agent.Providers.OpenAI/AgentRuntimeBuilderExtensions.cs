using HPD.Agent;
using HPD.Agent.Providers;

namespace HPD.Agent.Providers.OpenAI;

/// <summary>Runtime-wide OpenAI authentication: what every agent of a runtime that selects the backend shares.</summary>
public static class AgentRuntimeBuilderExtensions
{
    private static readonly HttpClient ExperimentalCodexOAuthHttpClient = new();

    /// <summary>
    /// Enables HPD's experimental OpenCode-compatible ChatGPT/Codex OAuth profile for every agent of the runtime.
    /// Agents select the backend and an account with <see cref="AgentConfigExtensions.WithOpenAICodex"/>.
    /// </summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="httpClient">The host-owned client used for OAuth protocol operations.</param>
    /// <param name="experimentalOptions">Optional overrides for the informally discovered protocol profile.</param>
    /// <param name="timeProvider">The token and transaction time authority.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// This integration is not based on an official OpenAI developer contract. It may stop working without notice.
    /// HPD still owns transaction protection, durable sessions, refresh coordination, account isolation, and
    /// request-time credential signing.
    /// </remarks>
    public static AgentRuntimeBuilder WithOpenAICodexExperimentalOAuth(
        this AgentRuntimeBuilder builder,
        HttpClient httpClient,
        OpenAICodexExperimentalOptions? experimentalOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(httpClient);
        builder.AddProviderAuthenticationStrategy(
            new OpenAICodexExperimentalOAuthStrategy(httpClient, experimentalOptions, timeProvider));
        var options = experimentalOptions ?? new OpenAICodexExperimentalOptions();
        builder.ProviderRegistry.Register(new OpenAICodexProvider(options.ResponsesEndpoint, options.ModelsEndpoint));
        return builder;
    }

    /// <summary>Enables the experimental Codex OAuth profile with HPD's shared protocol client.</summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="experimentalOptions">The explicit experimental protocol opt-in and optional overrides.</param>
    /// <param name="timeProvider">The token and transaction time authority.</param>
    /// <returns>The same builder.</returns>
    public static AgentRuntimeBuilder WithOpenAICodexExperimentalOAuth(
        this AgentRuntimeBuilder builder,
        OpenAICodexExperimentalOptions experimentalOptions,
        TimeProvider? timeProvider = null) =>
        builder.WithOpenAICodexExperimentalOAuth(
            ExperimentalCodexOAuthHttpClient,
            experimentalOptions ?? throw new ArgumentNullException(nameof(experimentalOptions)),
            timeProvider);
}
