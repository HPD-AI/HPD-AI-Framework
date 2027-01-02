namespace HPD.Agent.Evaluations.Integration;

/// <summary>Family of evaluation events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("evaluation")]
public abstract record AgentEvaluationEvent : AgentEvent
{
    /// <summary>The agent that was judged.</summary>
    public string? AgentId { get; init; }
    public string? AgentName { get; init; }

    /// <summary>The turn that was judged.</summary>
    public string? MessageTurnId { get; init; }
}
