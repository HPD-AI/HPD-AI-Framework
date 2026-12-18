namespace HPD.Agent;

/// <summary>
/// Marks a configuration member that holds a live instance or delegate only code can supply (a client, a wrapper, a callback),
/// or a provider payload the configuration serializer binds out of band.
/// </summary>
/// <remarks>
/// <para>
/// On an <see cref="AgentConfig"/> member: a process-local member is never serialized. <see cref="AgentConfig.Clone"/> keeps it by
/// reference, so an agent the runtime builds from a code definition gets it; <see cref="AgentConfig.ToPortable"/> and the
/// configuration serializer refuse a definition with any process-local member set.
/// </para>
/// <para>
/// On a member of an <see cref="AgentConfigAttribute"/> settings record: the settings runtime tracks and layers the member but never
/// reads it from or writes it to JSON. It has presence like any other, is combined by replacement when it carries
/// <see cref="RunConfigAttribute"/>, and is refused in a run when it does not. It is absent from the schema, the strict reader
/// (a document that names it fails as an unknown member), reset pointers and the TypeScript client. Its type is not restricted.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class ProcessLocalAttribute : Attribute
{
    /// <summary>
    /// Gets or sets whether the member has no place in the JSON document but still travels with a portable definition: a typed provider payload the
    /// configuration serializer binds out of band, or a marker the framework sets on a provider reference. An out-of-band member is kept by a portable
    /// copy and is not described or refused as process-local; every other process-local member is.
    /// </summary>
    public bool OutOfBand { get; set; }
}
