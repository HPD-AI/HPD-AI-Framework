using HPD.Agent;
using HPD.Agent.Secrets;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.MCP;

/// <summary>Adds MCP manifests to an agent definition as independently refreshed capability sources.</summary>
/// <remarks>
/// Each manifest becomes a process-local capability source of the definition (<see cref="AgentConfig.CapabilitySources"/>).
/// The source resolves its logger and secret resolver from the agent's services when the agent is built.
/// </remarks>
public static class AgentConfigMcpExtensions
{
    /// <summary>
    /// Configures final MCP policy for subsequently registered MCP sources of this definition and for the MCP
    /// servers it declares (<see cref="AgentConfig.Mcp"/>). The policy is a process-local part of the definition: it
    /// travels with the definition when the runtime copies it and keeps the definition from being stored.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">The policy mutation.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithMcpOptions(this AgentConfig config, Action<McpOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        configure(OptionsOf(config));
        return config;
    }

    /// <summary>Adds an MCP manifest file as a required capability source.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="manifestPath">The path to the final MCP manifest.</param>
    /// <param name="configure">Optional final runtime-policy configuration.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithMcp(
        this AgentConfig config,
        string manifestPath,
        Action<McpOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        var fullPath = Path.GetFullPath(manifestPath);
        var options = CreateOptions(config, configure);
        return config.AddCapabilitySource(CreateManifestRegistration(fullPath, options, null, null));
    }

    /// <summary>Adds final MCP manifest JSON as a required capability source.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="manifestContent">The final manifest JSON.</param>
    /// <param name="sourceName">A stable application-defined source name.</param>
    /// <param name="configure">Optional final runtime-policy configuration.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithMcpContent(
        this AgentConfig config,
        string manifestContent,
        string sourceName,
        Action<McpOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestContent);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        var options = CreateOptions(config, configure);
        return config.AddCapabilitySource(new AgentCapabilitySourceRegistration(
            new McpCapabilitySourceFactory(
                CapabilitySourceId.Create($"mcp.content:{sourceName}"),
                null,
                manifestContent,
                options,
                null,
                null),
            options.Catalog.LoadMode == McpCatalogLoadMode.Deferred
                ? CapabilitySourceInitialLoadPolicy.Deferred
                : CapabilitySourceInitialLoadPolicy.Required,
            CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood) { LoadTimeout = McpConfigurationActivation.LoadTimeout });
    }

    /// <summary>Adds final MCP manifest JSON using a deterministic content identity.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="manifestContent">The final manifest JSON.</param>
    /// <param name="configure">Optional final runtime-policy configuration.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithMcpContent(
        this AgentConfig config,
        string manifestContent,
        Action<McpOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestContent);
        var digest = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(manifestContent)))[..16];
        return config.WithMcpContent(manifestContent, digest, configure);
    }

    internal static McpOptions CreateOptions(AgentConfig config, Action<McpOptions>? configure)
    {
        var options = OptionsOf(config);
        configure?.Invoke(options);
        return options;
    }

    /// <summary>The definition's MCP policy (<see cref="AgentConfig.McpOptions"/>), created when it has none.</summary>
    private static McpOptions OptionsOf(AgentConfig config)
    {
        if (config.McpOptions is McpOptions existing)
            return existing;
        var options = new McpOptions();
        config.McpOptions = options;
        return options;
    }

    internal static AgentCapabilitySourceRegistration CreateManifestRegistration(
        string fullPath,
        McpOptions options,
        ILoggerFactory? loggerFactory,
        ISecretResolver? secretResolver)
        => new(
            new McpCapabilitySourceFactory(
                CapabilitySourceId.Create($"mcp.file:{fullPath}"),
                fullPath,
                null,
                options,
                loggerFactory,
                secretResolver),
            options.Catalog.LoadMode == McpCatalogLoadMode.Deferred
                ? CapabilitySourceInitialLoadPolicy.Deferred
                : CapabilitySourceInitialLoadPolicy.Required,
            CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood) { LoadTimeout = McpConfigurationActivation.LoadTimeout };
}
