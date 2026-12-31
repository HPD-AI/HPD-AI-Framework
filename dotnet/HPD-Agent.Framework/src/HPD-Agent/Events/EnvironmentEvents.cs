namespace HPD.Agent;

/// <summary>
/// The thread's agent works in a new part of the environment, because the one it had used before ended or was stopped. Files outside the
/// environment's folders and running processes are gone. The agent is told in the same turn. Which part a thread had
/// is kept in memory for a day after its last run began: a thread that comes back later, or after the runtime was started again, is not told.
/// </summary>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("ENVIRONMENT_PART_REPLACED")]
public sealed record EnvironmentPartReplacedEvent : AgentEnvironmentEvent
{
    /// <inheritdoc />
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
    /// <summary>Gets the id of the open environment.</summary>
    public required string EnvironmentId { get; init; }
    /// <summary>Gets the environment's name in the runtime.</summary>
    public required string EnvironmentName { get; init; }
    /// <summary>Gets what was replaced, such as <c>sandbox</c>.</summary>
    public required string PartKind { get; init; }
    /// <summary>Gets its name in the environment.</summary>
    public required string PartName { get; init; }
}
