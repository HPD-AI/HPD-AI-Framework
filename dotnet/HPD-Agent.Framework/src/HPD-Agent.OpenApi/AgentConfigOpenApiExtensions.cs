namespace HPD.Agent.OpenApi;

/// <summary>
/// Adds OpenAPI specifications to an agent definition as capability sources. Each operation becomes an
/// <c>AIFunction</c> when the agent is built, with the same collapsing and permission rules as native functions.
/// </summary>
/// <remarks>
/// Each specification is a process-local capability source of the definition (<see cref="AgentConfig.CapabilitySources"/>).
/// </remarks>
public static class AgentConfigOpenApiExtensions
{
    /// <summary>Adds OpenAPI functions from a local JSON spec file.</summary>
    /// <param name="agentConfig">The definition.</param>
    /// <param name="name">Display name and function name prefix (e.g., "stripe" → "stripe_listCustomers").</param>
    /// <param name="specPath">Path to the JSON OpenAPI spec file.</param>
    /// <param name="configure">Optional callback to configure authentication, filtering, etc.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithOpenApi(
        this AgentConfig agentConfig,
        string name,
        string specPath,
        Action<OpenApiConfig>? configure = null)
    {
        var config = new OpenApiConfig { SpecPath = specPath };
        configure?.Invoke(config);
        return agentConfig.WithOpenApi(name, config);
    }

    /// <summary>Adds OpenAPI functions by fetching a spec from a URI.</summary>
    /// <param name="agentConfig">The definition.</param>
    /// <param name="name">Display name and function name prefix.</param>
    /// <param name="specUri">URI of the OpenAPI spec.</param>
    /// <param name="configure">Optional callback to configure authentication, filtering, etc.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithOpenApi(
        this AgentConfig agentConfig,
        string name,
        Uri specUri,
        Action<OpenApiConfig>? configure = null)
    {
        var config = new OpenApiConfig { SpecUri = specUri };
        configure?.Invoke(config);
        return agentConfig.WithOpenApi(name, config);
    }

    /// <summary>Adds OpenAPI functions using a complete <see cref="OpenApiConfig"/>.</summary>
    /// <param name="agentConfig">The definition.</param>
    /// <param name="name">Display name and function name prefix.</param>
    /// <param name="config">Complete OpenAPI configuration including spec source.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithOpenApi(
        this AgentConfig agentConfig,
        string name,
        OpenApiConfig config)
    {
        ArgumentNullException.ThrowIfNull(agentConfig);
        return agentConfig.AddOpenApiCapabilitySource(new OpenApiSourceRegistration(
            Name: name,
            ParentContainer: null,
            CollapseWithinToolHarness: false,
            Config: config));
    }
}
