namespace HPD.Agent.OpenApi;

/// <summary>
/// Extension methods on <see cref="AgentBuilder"/> for loading OpenAPI specifications
/// as agent tools at build time.
///
/// Functions generated from OpenAPI specs participate in the full collapsing and permission
/// infrastructure — they can be flat members of a toolharness, nested inside a toolharness's collapse
/// container, or standalone top-level tools — with the same visibility rules as native
/// <c>[AIFunction]</c> methods.
/// </summary>
public static class AgentBuilderOpenApiExtensions
{
    /// <summary>
    /// Adds OpenAPI functions from a local JSON spec file.
    /// Each operation in the spec becomes a top-level <c>AIFunction</c> at build time.
    /// </summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="name">Display name and function name prefix (e.g., "stripe" → "stripe_listCustomers").</param>
    /// <param name="specPath">Path to the JSON OpenAPI spec file.</param>
    /// <param name="configure">Optional callback to configure authentication, filtering, etc.</param>
    public static AgentBuilder WithOpenApi(
        this AgentBuilder builder,
        string name,
        string specPath,
        Action<OpenApiConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOpenApi(name, specPath, configure);
        return builder;
    }

    /// <summary>
    /// Adds OpenAPI functions by fetching a spec from a URI.
    /// Each operation in the spec becomes a top-level <c>AIFunction</c> at build time.
    /// </summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="name">Display name and function name prefix.</param>
    /// <param name="specUri">URI of the OpenAPI spec.</param>
    /// <param name="configure">Optional callback to configure authentication, filtering, etc.</param>
    public static AgentBuilder WithOpenApi(
        this AgentBuilder builder,
        string name,
        Uri specUri,
        Action<OpenApiConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOpenApi(name, specUri, configure);
        return builder;
    }

    /// <summary>
    /// Adds OpenAPI functions using a pre-built <see cref="OpenApiConfig"/>.
    /// Use this overload when you need full control over every configuration option.
    /// </summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="name">Display name and function name prefix.</param>
    /// <param name="config">Complete OpenAPI configuration including spec source.</param>
    public static AgentBuilder WithOpenApi(
        this AgentBuilder builder,
        string name,
        OpenApiConfig config)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithOpenApi(name, config);
        return builder;
    }
}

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
    /// <returns>The same definition.</returns>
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
    /// <returns>The same definition.</returns>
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
    /// <returns>The same definition.</returns>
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
