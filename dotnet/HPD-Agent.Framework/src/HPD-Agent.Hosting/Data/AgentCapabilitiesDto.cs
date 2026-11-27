using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.Hosting.Data;

/// <summary>
/// The capabilities one agent exposes to its model, grouped by the ToolHarness that owns them.
/// Functions and subagents registered directly on the agent appear under <see cref="Standalone"/>.
/// </summary>
/// <param name="AgentId">The inspected agent.</param>
/// <param name="Epoch">The capability graph epoch; it changes whenever the graph is republished.</param>
/// <param name="Harnesses">ToolHarnesses with at least one capability on this agent, ordered by name.</param>
/// <param name="Standalone">Capabilities registered on the agent without a ToolHarness.</param>
public sealed record AgentCapabilitiesDto(
    string AgentId,
    long Epoch,
    IReadOnlyList<ToolHarnessCapabilitiesDto> Harnesses,
    StandaloneCapabilitiesDto Standalone);

/// <summary>One ToolHarness as it is composed on an agent.</summary>
/// <param name="Id">The harness activation identity.</param>
/// <param name="Name">The harness display name.</param>
/// <param name="Description">The collapse description, or an empty string.</param>
/// <param name="Collapsed">True when the model sees the harness as one container until it expands it.</param>
/// <param name="Functions">The harness's model-facing functions on this agent, ordered by name.</param>
/// <param name="SubAgents">Subagents the harness declares.</param>
/// <param name="McpServers">MCP sources the harness declares.</param>
/// <param name="Skills">Skills the harness declares.</param>
public sealed record ToolHarnessCapabilitiesDto(
    string Id,
    string Name,
    string Description,
    bool Collapsed,
    IReadOnlyList<CapabilityFunctionDto> Functions,
    IReadOnlyList<string> SubAgents,
    IReadOnlyList<string> McpServers,
    IReadOnlyList<string> Skills);

/// <summary>Capabilities registered directly on an agent rather than through a ToolHarness.</summary>
/// <param name="Functions">Directly registered functions.</param>
/// <param name="SubAgents">Directly registered subagents.</param>
public sealed record StandaloneCapabilitiesDto(
    IReadOnlyList<CapabilityFunctionDto> Functions,
    IReadOnlyList<CapabilityFunctionDto> SubAgents);

/// <summary>One model-facing function.</summary>
/// <param name="Id">The stable capability id.</param>
/// <param name="Name">The name the model calls.</param>
/// <param name="Description">The model-facing description.</param>
/// <param name="Kind">What the function does when called.</param>
/// <param name="RequiresPermission">True when a call waits for a permission decision.</param>
/// <param name="Collapsed">True when the function stays hidden until a container reveals it.</param>
/// <param name="RevealedBy">Ids of the containers that reveal the function.</param>
/// <param name="InputSchema">The JSON schema of the call arguments.</param>
/// <param name="Actions">Statically declared action branches of a compound function.</param>
public sealed record CapabilityFunctionDto(
    string Id,
    string Name,
    string Description,
    CapabilityFunctionKind Kind,
    bool RequiresPermission,
    bool Collapsed,
    IReadOnlyList<string> RevealedBy,
    JsonElement InputSchema,
    IReadOnlyList<CapabilityActionDto> Actions);

/// <summary>One action branch of a compound function.</summary>
/// <param name="Name">The action discriminator value.</param>
/// <param name="Description">The action description.</param>
/// <param name="RequiresPermission">True when this action waits for a permission decision.</param>
/// <param name="InputSchema">The JSON schema of the action arguments.</param>
public sealed record CapabilityActionDto(
    string Name,
    string Description,
    bool RequiresPermission,
    JsonElement InputSchema);

/// <summary>What a model-facing function does when called.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CapabilityFunctionKind>))]
public enum CapabilityFunctionKind
{
    /// <summary>Runs code.</summary>
    Function,
    /// <summary>Reveals collapsed functions.</summary>
    Container,
    /// <summary>Activates a skill or reads one of its resources or scripts.</summary>
    Skill,
    /// <summary>Delegates to a subagent.</summary>
    SubAgent,
    /// <summary>Runs a multi-agent workflow.</summary>
    MultiAgent,
    /// <summary>Calls an MCP tool.</summary>
    Mcp,
    /// <summary>Calls an OpenAPI operation.</summary>
    OpenApi
}
