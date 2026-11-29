namespace HPD.Agent;

/// <summary>
/// Marks an <see cref="AgentConfig"/> member that holds a live instance or delegate only code can supply.
/// </summary>
/// <remarks>
/// A process-local member is never serialized. <see cref="AgentConfig.Clone"/> keeps it by reference,
/// so an agent the runtime builds from a code definition gets it; <see cref="AgentConfig.ToPortable"/>
/// and the configuration serializer refuse a definition with any process-local member set.
/// </remarks>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class ProcessLocalAttribute : Attribute;
