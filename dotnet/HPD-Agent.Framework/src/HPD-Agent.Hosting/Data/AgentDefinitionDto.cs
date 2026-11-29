namespace HPD.Agent.Hosting.Data;

/// <summary>
/// One agent definition the runtime can run, as <see cref="AgentDefinitions"/> reads it: a code agent registered on
/// the runtime builder or declared by a harness, or a stored agent from the agent store.
/// </summary>
/// <param name="Id">The agent id that inputs name to run it.</param>
/// <param name="Source">Where the definition comes from: <c>Code</c> (read-only) or <c>Stored</c> (editable).</param>
/// <param name="Config">The definition's portable part, which always serializes.</param>
/// <param name="ProcessLocal">
/// What the portable part leaves out: one entry per live instance or delegate a code agent carries. Empty for a
/// stored agent.
/// </param>
/// <param name="IsDefault">Whether this is the runtime's default agent, which runs inputs that name no agent.</param>
/// <param name="IsEditable">Whether the definition can be updated or deleted: true for a stored agent.</param>
public sealed record AgentDefinitionDto(
    string Id,
    AgentDefinitionSource Source,
    AgentConfig Config,
    IReadOnlyList<ProcessLocalPartDto> ProcessLocal,
    bool IsDefault,
    bool IsEditable)
{
    /// <summary>When a stored agent was created; null for a code agent.</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>When a stored agent was last saved; null for a code agent.</summary>
    public DateTime? UpdatedAt { get; init; }

    /// <summary>
    /// What declares a code agent: <c>runtime</c> for an agent registered on the runtime builder, or the harness
    /// capability that declares a subagent. Null for a stored agent.
    /// </summary>
    public string? Owner { get; init; }

    /// <summary>A stored agent's metadata; null for a code agent.</summary>
    public Dictionary<string, object>? Metadata { get; init; }
}

/// <summary>One process-local part of a code agent: a live instance or delegate that cannot leave the process.</summary>
/// <param name="Path">The part's configuration path, for example <c>clients.Chat.override</c> or <c>functions[0]</c>.</param>
/// <param name="Kind">What the part holds; one of the <see cref="ProcessLocalPartKinds"/> values.</param>
/// <param name="Description">A one-line description for people.</param>
/// <param name="Details">What the part is, as named values such as <c>type</c>, <c>provider</c>, or <c>method</c>. Never a secret.</param>
public sealed record ProcessLocalPartDto(
    string Path,
    string Kind,
    string Description,
    IReadOnlyDictionary<string, string> Details);
