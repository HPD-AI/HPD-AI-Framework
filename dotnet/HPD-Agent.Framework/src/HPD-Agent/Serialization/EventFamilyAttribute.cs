namespace HPD.Agent.Serialization;

/// <summary>
/// Names an event family. Put it on an abstract class that derives directly from <see cref="AgentEvent"/>; the events
/// that derive directly from that class are its members. The name identifies the family outside .NET, so keep it
/// stable when the class is renamed.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class EventFamilyAttribute(string id) : Attribute
{
    /// <summary>Gets the family name: lowercase letters, digits, hyphens and dots.</summary>
    public string Id { get; } = id;
}
