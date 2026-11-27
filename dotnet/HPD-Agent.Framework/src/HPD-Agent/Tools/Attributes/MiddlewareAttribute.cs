using System;

namespace HPD.Agent;

/// <summary>Declares the stable configuration identity of a middleware.</summary>
/// <remarks>
/// Declaring an identity does not activate middleware. Agent configuration activates it
/// globally; a harness declaration activates it within that harness. Renaming an identity
/// is a configuration-breaking change.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class MiddlewareAttribute(string name) : Attribute
{
    /// <summary>Gets the stable, case-sensitive configuration identity.</summary>
    public string Name { get; } = name;
}
