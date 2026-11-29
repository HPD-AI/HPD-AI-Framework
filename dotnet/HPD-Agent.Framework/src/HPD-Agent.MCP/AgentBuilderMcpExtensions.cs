using HPD.Agent;
using HPD.Agent.Secrets;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;

namespace HPD.Agent.MCP;

/// <summary>Registers MCP as an independently refreshed agent capability source.</summary>
public static class AgentBuilderMcpExtensions
{
    /// <summary>Configures final MCP policy for subsequently registered MCP sources.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="configure">The policy mutation.</param>
    /// <returns>The same builder.</returns>
    public static AgentBuilder WithMcpOptions(this AgentBuilder builder, Action<McpOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithMcpOptions(configure);
        return builder;
    }

    /// <summary>Registers an MCP manifest file as a required capability source.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="manifestPath">The path to the final MCP manifest.</param>
    /// <param name="configure">Optional final runtime-policy configuration.</param>
    /// <returns>The same builder.</returns>
    public static AgentBuilder WithMcp(
        this AgentBuilder builder,
        string manifestPath,
        Action<McpOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithMcp(manifestPath, configure);
        return builder;
    }

    /// <summary>Registers final MCP manifest JSON as a required capability source.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="manifestContent">The final manifest JSON.</param>
    /// <param name="sourceName">A stable application-defined source name.</param>
    /// <param name="configure">Optional final runtime-policy configuration.</param>
    /// <returns>The same builder.</returns>
    public static AgentBuilder WithMcpContent(
        this AgentBuilder builder,
        string manifestContent,
        string sourceName,
        Action<McpOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithMcpContent(manifestContent, sourceName, configure);
        return builder;
    }

    /// <summary>Registers final MCP manifest JSON using a deterministic content identity.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="manifestContent">The final manifest JSON.</param>
    /// <param name="configure">Optional final runtime-policy configuration.</param>
    /// <returns>The same builder.</returns>
    public static AgentBuilder WithMcpContent(
        this AgentBuilder builder,
        string manifestContent,
        Action<McpOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.WithMcpContent(manifestContent, configure);
        return builder;
    }
}

/// <summary>Adds MCP manifests to an agent definition as independently refreshed capability sources.</summary>
/// <remarks>
/// Each manifest becomes a process-local capability source of the definition (<see cref="AgentConfig.CapabilitySources"/>).
/// The source resolves its logger and secret resolver from the agent's services when the agent is built.
/// </remarks>
public static class AgentConfigMcpExtensions
{
    private static readonly ConditionalWeakTable<AgentConfig, McpOptions> DefinitionOptions = new();

    /// <summary>
    /// Configures final MCP policy for subsequently registered MCP sources of this definition and for the MCP
    /// servers it declares (<see cref="AgentConfig.Mcp"/>).
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">The policy mutation.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithMcpOptions(this AgentConfig config, Action<McpOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        configure(DefinitionOptions.GetValue(config, static _ => new McpOptions()));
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
            CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood));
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
        var options = DefinitionOptions.GetValue(config, static _ => new McpOptions());
        configure?.Invoke(options);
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
            CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood);
}
