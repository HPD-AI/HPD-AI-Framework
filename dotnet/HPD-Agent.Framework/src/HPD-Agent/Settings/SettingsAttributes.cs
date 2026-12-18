namespace HPD.Agent;

/// <summary>How a run layer's value for a member is combined with the value beneath it.</summary>
public enum Combine
{
    /// <summary>The higher layer's value replaces the lower one.</summary>
    Replace,
    /// <summary>The higher layer keeps every lower item and may only add (deny lists; non-nullable enums ordered loosest to strictest).</summary>
    Narrow,
    /// <summary>Every higher item must already be in the lower layer (allow lists).</summary>
    Subset,
}

/// <summary>
/// Marks a <c>sealed partial record</c> as one settings type used for the definition and for a run. The generator writes the
/// presence-tracking property bodies and the <see cref="ISettings{TSelf}.Members"/> table.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AgentConfigAttribute : Attribute
{
}

/// <summary>Marks a member of an <see cref="AgentConfigAttribute"/> record that a run may change. A member without it is definition-only.</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class RunConfigAttribute : Attribute
{
    /// <summary>Creates the attribute with the rule that combines a run's value with the value beneath it.</summary>
    public RunConfigAttribute(Combine combine = Combine.Replace) => Combine = combine;

    /// <summary>Gets the combine rule.</summary>
    public Combine Combine { get; }
}
