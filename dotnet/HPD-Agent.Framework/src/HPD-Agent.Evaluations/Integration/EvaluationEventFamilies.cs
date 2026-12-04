namespace HPD.Agent.Evaluations.Integration;

/// <summary>Family of evaluation events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("evaluation")]
public abstract record AgentEvaluationEvent : AgentEvent;
