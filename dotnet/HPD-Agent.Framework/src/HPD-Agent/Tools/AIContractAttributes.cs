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
/// Marks the required string member that receives the single free key of the open-key case of an
/// <see cref="AIKeyedUnionAttribute"/> union.
/// </summary>
/// <remarks>
/// An open-key case is an object with exactly one key, which may be any string that is not the key of another
/// case of the union. Its value is either a JSON literal that is not an object (the shorthand for
/// <see cref="AIOpenKeyOperatorAttribute.LiteralOperator"/>) or an object with exactly one operator key.
/// The case declares exactly three members, one with each of <see cref="AIOpenKeyAttribute"/>,
/// <see cref="AIOpenKeyOperatorAttribute"/> and <see cref="AIOpenKeyValueAttribute"/>, and no
/// <see cref="AIUnionKeyAttribute"/>; a union has at most one open-key case.
/// <code>
/// public sealed record PathTest : Condition
/// {
///     [AIOpenKey] public required string Path { get; init; }
///     [AIOpenKeyOperator("equals")] public required Operator Operator { get; init; }
///     [AIOpenKeyValue] public required JsonElement Value { get; init; }
/// }
/// // {"build.status":"succeeded"}        Path = "build.status", Operator = equals, Value = "succeeded"
/// // {"build.status":{"in":["a","b"]}}   Path = "build.status", Operator = @in,    Value = ["a","b"]
/// </code>
/// </remarks>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AIOpenKeyAttribute : Attribute;

/// <summary>
/// Marks the required enum member of an open-key case that receives the operator: the one operator key of an
/// object value, or <see cref="LiteralOperator"/> when the value is a literal.
/// </summary>
/// <param name="literalOperator">The name of the enum member a literal value stands for.</param>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AIOpenKeyOperatorAttribute(string literalOperator) : Attribute
{
    /// <summary>Gets the name of the enum member a literal value stands for.</summary>
    public string LiteralOperator { get; } = literalOperator;
}

/// <summary>
/// Marks the required <see cref="System.Text.Json.JsonElement"/> member of an open-key case that receives the
/// value: the literal, or the value of the one operator key. The contract accepts any JSON value there and
/// binds a detached copy.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AIOpenKeyValueAttribute : Attribute;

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
public sealed class AIJsonValueAttribute : Attribute;
