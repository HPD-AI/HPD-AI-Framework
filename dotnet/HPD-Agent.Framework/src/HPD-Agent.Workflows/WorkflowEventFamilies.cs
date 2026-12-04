namespace HPD.Agent.Workflows;

/// <summary>Family of workflow events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("workflow")]
public abstract record AgentWorkflowEvent : AgentEvent;
