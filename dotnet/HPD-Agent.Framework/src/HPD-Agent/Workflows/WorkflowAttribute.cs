namespace HPD.Agent;

/// <summary>
/// Marks a tool harness method that gives the agent a workflow as a tool. The method takes no arguments and returns
/// the workflow: an HPD-Graph <c>GraphBuilder</c> or <c>GraphConfig</c>, or a <c>WorkflowRef</c> naming one registered
/// with the runtime. Needs the <c>HPD-Agent.Workflows</c> package.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public class WorkflowAttribute : Attribute
{
    public WorkflowAttribute() { }

    public WorkflowAttribute(string description) => Description = description;

    /// <summary>What the tool does, which the model reads.</summary>
    public string? Description { get; set; }

    /// <summary>The tool's name. The method's name when not set.</summary>
    public string? Name { get; set; }

    /// <summary>How long one call may take, in seconds. Zero, the default, sets no limit.</summary>
    public int TimeoutSeconds { get; set; }

    /// <summary>Whether a call waits for the workflow or runs it in the background.</summary>
    public AgentInvocationModePolicy InvocationModePolicy { get; set; } = AgentInvocationModePolicy.SynchronousOnly;
}

/// <inheritdoc cref="WorkflowAttribute"/>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class WorkflowAttribute<TMetadata> : Attribute where TMetadata : IToolMetadata
{
    public WorkflowAttribute() { }

    public WorkflowAttribute(string description) => Description = description;

    public Type ContextType => typeof(TMetadata);

    public string? Description { get; set; }

    public string? Name { get; set; }

    public int TimeoutSeconds { get; set; }

    /// <summary>Whether a call waits for the workflow or runs it in the background.</summary>
    public AgentInvocationModePolicy InvocationModePolicy { get; set; } = AgentInvocationModePolicy.SynchronousOnly;
}
