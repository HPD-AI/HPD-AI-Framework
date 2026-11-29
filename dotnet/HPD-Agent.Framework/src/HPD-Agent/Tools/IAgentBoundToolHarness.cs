namespace HPD.Agent;

/// <summary>
/// A process-local harness instance (<see cref="ToolHarnessReference.Instance"/>) that completes itself for each agent
/// built from its definition, from that agent's services: for example a connector that resolves its credential from
/// the runtime's secrets instead of carrying it in the definition.
/// </summary>
public interface IAgentBoundToolHarness
{
    /// <summary>Returns the harness instance and metadata object one agent uses.</summary>
    /// <param name="services">The runtime's services for the agent being built, including its secret resolver.</param>
    /// <returns>The instance the agent activates, and its metadata object when the harness declares one.</returns>
    (object Instance, IToolMetadata? Context) BindToAgent(IServiceProvider services);
}
