namespace HPD.Agent;

/// <summary>
/// Says which parts of the runtime's environment a tool harness uses, by id (<see cref="HPD.Environment.Contracts.EnvironmentFeatureIds"/>).
/// An agent without such a harness never opens the environment. A definition whose environment does not give it a required feature is refused
/// when the runtime is built or the definition is saved.
/// </summary>
/// <param name="required">The features the harness cannot work without.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class UsesEnvironmentAttribute(params string[] required) : Attribute
{
    /// <summary>The features the harness cannot work without.</summary>
    public IReadOnlyList<string> Required { get; } = required;

    /// <summary>The features only some of its tools need.</summary>
    public string[] Optional { get; init; } = [];
}
