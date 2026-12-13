namespace HPD.Agent;

/// <summary>
/// Marks an abstract base type as a key-discriminated AI contract union: each case is selected by
/// which of the case keys the JSON object carries, not by a discriminator property value.
/// </summary>
/// <remarks>
/// List the cases with <see cref="System.Text.Json.Serialization.JsonDerivedTypeAttribute"/> without a
/// type discriminator, and mark exactly one required member of each case with
/// <see cref="AIUnionKeyAttribute"/>. Listing the cases this way also makes System.Text.Json write each
/// case in the same shape when the type is a tool result.
/// <code>
/// [AIKeyedUnion]
/// [JsonDerivedType(typeof(ToolStep))]
/// [JsonDerivedType(typeof(GroupStep))]
/// public abstract record Step { public string? Id { get; init; } }
/// public sealed record ToolStep : Step { [AIUnionKey] public required string Call { get; init; } }
/// public sealed record GroupStep : Step { [AIUnionKey] public required IReadOnlyList&lt;Step&gt; Steps { get; init; } }
/// </code>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface, Inherited = false)]
public sealed class AIKeyedUnionAttribute : Attribute;

/// <summary>
/// Marks the required member whose JSON key selects this case of an <see cref="AIKeyedUnionAttribute"/> union.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AIUnionKeyAttribute : Attribute;

/// <summary>
/// Allows an AI contract to contain itself, directly or through other types, with a nesting limit
/// enforced when arguments are bound.
/// </summary>
/// <remarks>
/// Put the attribute on the type a cycle re-enters, usually the union base type. Without it,
/// a recursive contract is a build error.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface, Inherited = false)]
public sealed class AIRecursiveContractAttribute : Attribute
{
    /// <summary>The nesting limit used when <see cref="MaxDepth"/> is not set.</summary>
    public const int DefaultMaxDepth = 16;

    /// <summary>The largest nesting limit a contract can declare.</summary>
    public const int MaximumMaxDepth = 64;

    /// <summary>
    /// Gets or sets how many levels of this type may nest along one path, counting the outermost one.
    /// </summary>
    public int MaxDepth { get; set; } = DefaultMaxDepth;
}

/// <summary>
/// Marks a <see cref="System.Text.Json.JsonElement"/> member as an opaque JSON value: the contract accepts
/// any JSON value there, publishes an unconstrained schema for it, and binds a detached copy.
/// </summary>
/// <remarks>
/// Use it only where another contract validates the value, such as arguments forwarded to a tool
/// whose own binder checks them. Without the attribute, JSON DOM members are rejected.
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class AIJsonValueAttribute : Attribute
{
    /// <summary>
    /// Gets or sets the name of a schema the host composes at run time for this value. The generated schema then
    /// holds the placeholder <c>{"x-hpd-schema":"name"}</c> instead of an unconstrained value, for the host to replace;
    /// binding is unchanged (the value is copied). Leave it unset for an ordinary opaque value.
    /// </summary>
    public string? SchemaKind { get; set; }
}
