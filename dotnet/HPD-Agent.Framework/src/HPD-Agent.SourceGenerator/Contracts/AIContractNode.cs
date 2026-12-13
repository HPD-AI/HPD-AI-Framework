using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace HPD.Agent.SourceGenerator.Contracts;

/// <summary>
/// Compile-time semantic contract shared by schema, validation, and binding emitters.
/// This model deliberately contains Roslyn symbols and never crosses into generated runtime APIs.
/// </summary>
internal abstract record AIContractNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description);

/// <summary>
/// Represents the complete model-facing method contract before framework-owned fields are composed.
/// </summary>
internal sealed record AIFunctionMethodContract(
    ImmutableArray<AIFunctionContractParameter> Parameters);

/// <summary>
/// Represents one model-facing function parameter and its omission semantics.
/// </summary>
internal sealed record AIFunctionContractParameter(
    IParameterSymbol Symbol,
    string JsonName,
    AIContractNode Contract,
    bool IsRequired);

internal sealed record ScalarContractNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description,
    AIScalarKind Kind,
    string? Format = null,
    ImmutableArray<string> AllowedValues = default)
    : AIContractNode(Type, AllowsNull, Description);

internal sealed record ArrayContractNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description,
    AIContractNode Item)
    : AIContractNode(Type, AllowsNull, Description);

internal sealed record DictionaryContractNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description,
    AIContractNode Value)
    : AIContractNode(Type, AllowsNull, Description);

internal sealed record ObjectContractNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description,
    ImmutableArray<AIContractProperty> Properties,
    AIContractConstructionPlan Construction,
    ImmutableArray<string> AcceptedFrameworkProperties = default)
    : AIContractNode(Type, AllowsNull, Description);

internal sealed record UnionContractNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description,
    string DiscriminatorPropertyName,
    ImmutableArray<AIUnionCase> Cases)
    : AIContractNode(Type, AllowsNull, Description);

/// <summary>
/// A union whose cases are told apart by which case key the JSON object carries.
/// </summary>
internal sealed record KeyedUnionContractNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description,
    ImmutableArray<AIKeyedUnionCase> Cases,
    AIOpenKeyCase? OpenKey = null)
    : AIContractNode(Type, AllowsNull, Description);

/// <summary>
/// The outermost occurrence of a contract that contains itself. <see cref="Body"/> holds the
/// non-null definition; nested occurrences are <see cref="ContractReferenceNode"/>s to it.
/// </summary>
internal sealed record RecursiveContractNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description,
    string DefinitionId,
    int MaxDepth,
    AIContractNode Body)
    : AIContractNode(Type, AllowsNull, Description);

/// <summary>A nested occurrence of an enclosing <see cref="RecursiveContractNode"/>.</summary>
internal sealed record ContractReferenceNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description,
    string DefinitionId,
    int MaxDepth)
    : AIContractNode(Type, AllowsNull, Description);

/// <summary>An opaque JSON value with an unconstrained schema.</summary>
internal sealed record JsonValueContractNode(
    ITypeSymbol Type,
    bool AllowsNull,
    string? Description)
    : AIContractNode(Type, AllowsNull, Description);

internal sealed record AIKeyedUnionCase(
    string Key,
    INamedTypeSymbol ConcreteType,
    ObjectContractNode Contract);

/// <summary>
/// The case of a keyed union whose single key is any string that is not a key of the other cases.
/// </summary>
internal sealed record AIOpenKeyCase(
    INamedTypeSymbol ConcreteType,
    ObjectContractNode Contract,
    AIContractProperty Key,
    AIContractProperty Operator,
    AIContractProperty Value,
    string LiteralOperator);

internal sealed record AIContractProperty(
    ISymbol Symbol,
    string JsonName,
    AIContractNode Contract,
    bool IsRequired,
    string? Description);

internal sealed record AIUnionCase(
    string Discriminator,
    INamedTypeSymbol ConcreteType,
    ObjectContractNode Contract,
    string? InvocationModePolicy = null,
    string? InvocationModeHandling = null);

internal sealed record AIContractConstructionPlan(
    IMethodSymbol? Constructor,
    ImmutableArray<AIContractMemberBinding> Members);

internal sealed record AIContractMemberBinding(
    IPropertySymbol Property,
    IParameterSymbol? ConstructorParameter);

internal enum AIScalarKind
{
    String,
    Boolean,
    Integer,
    Number,
    Enum
}
