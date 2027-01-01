namespace HPD.Agent;

/// <summary>
/// Says which parts of the runtime's environment a tool harness uses, by id (<see cref="HPD.Environment.Contracts.EnvironmentFeatureIds"/>).
/// An agent without such a harness never opens the environment. An agent with one gets what is required, a desktop or a service too, unless its
/// definition says otherwise. It is refused, when the runtime is built or the definition is saved, when the environment does not have it, or has
/// several and the definition does not name one.
/// </summary>
/// <param name="required">The features the harness cannot work without.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class UsesEnvironmentAttribute(params string[] required) : Attribute
{
    /// <summary>The features the harness cannot work without.</summary>
    public IReadOnlyList<string> Required { get; } = required;

    /// <summary>The features only some of its tools need. A desktop or a service among them has to be named in the agent's definition.</summary>
    public string[] Optional { get; init; } = [];
}
