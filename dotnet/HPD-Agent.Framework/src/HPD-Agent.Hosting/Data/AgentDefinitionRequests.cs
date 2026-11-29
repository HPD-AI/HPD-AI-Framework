using System.Text.Json.Serialization;

namespace HPD.Agent.Hosting.Data;

/// <summary>Request body for creating a stored agent definition.</summary>
/// <param name="AgentId">The id of the new stored agent. A code agent's id is refused.</param>
/// <param name="Config">The definition. It must be portable and name only what the runtime's composition has.</param>
/// <param name="Metadata">Metadata stored with the definition.</param>
public record CreateAgentRequest(
    string AgentId,
    AgentConfig Config,
    Dictionary<string, object>? Metadata = null);

/// <summary>Patch request for a stored agent definition.</summary>
/// <remarks>
/// Omitted sections remain unchanged. Supplying <c>clearMetadata: true</c> clears
/// metadata, while an empty object replaces metadata with an empty object.
/// </remarks>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class UpdateAgentRequest
{
    /// <summary>Creates an empty patch.</summary>
    [JsonConstructor]
    public UpdateAgentRequest()
    {
    }

    /// <summary>Creates a request that replaces every portable configuration field.</summary>
    public UpdateAgentRequest(AgentConfigUpdate config)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>The configuration fields to change.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentConfigUpdate Config { get; init; } = null!;

    /// <summary>The metadata to store in place of the current metadata.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, object> Metadata { get; init; } = null!;

    /// <summary>Clears metadata in the reset form used by typed C# callers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ClearMetadata { get; init; }
}
