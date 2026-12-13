using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.ToolGraph;

// Conditions (048 section 4.3): a closed keyed union with one case per operator, whose one key is the operator and whose
// value is the operand list, plus the combinators and the two forms that are not expressions (upstream, and otherwise
// in choose). Operands stay raw JSON until the expression registry (HPD Graph 010) exists; host operators are appended to
// this union as extra cases when the agent is built. ToolGraphOperators holds the interim operator names next to the cases.

/// <summary>The interim operator set of conditions: the names of the operator cases of <see cref="Condition"/>.</summary>
internal static class ToolGraphOperators
{
    /// <summary>The comparison operators; each has one case of <see cref="Condition"/> keyed by its name.</summary>
    public static readonly string[] Comparison =
    [
        "equals",
        "notEquals",
        "gt",
        "gte",
        "lt",
        "lte",
        "between",
        "exists",
        "notExists",
        "isNull",
        "isEmpty",
        "isNotEmpty",
        "isTrue",
        "isFalse",
        "in",
        "notIn",
        "contains",
        "containsAny",
        "containsAll",
        "startsWith",
        "endsWith",
        "matches",
    ];

    /// <summary>The combinators; their operands are conditions.</summary>
    public static readonly string[] Combinators = ["all", "any", "not"];

    /// <summary>
    /// Names a step id or <c>as</c> name may not take (048 section 4.2): <c>item</c> (allowed as an <c>as</c> name),
    /// <c>upstream</c>, <c>value</c> and <c>literal</c>. Operator names are not reserved.
    /// </summary>
    public static bool IsReservedName(string name) => name is "item" or "upstream" or "value" or "literal";
}

/// <summary>An operator case: its key is the operator name (the type name without <c>Condition</c>, camel-cased), its value the operands.</summary>
internal interface IOperandCondition
{
    /// <summary>The operand list as written.</summary>
    JsonElement Operands { get; }
}

/// <summary>How an <c>upstream</c> condition reads the steps this step depends on.</summary>
internal enum UpstreamMode
{
    /// <summary>At least one dependency succeeded.</summary>
    oneSuccess,

    /// <summary>Every dependency finished, in any state.</summary>
    allDone,

    /// <summary>Every dependency finished and at least one succeeded.</summary>
    allDoneOneSuccess
}

/// <summary>A condition: one key, an operator, whose value is its operands; or all, any, not, upstream.</summary>
[AIKeyedUnion]
[AIRecursiveContract(MaxDepth = 6)]
[JsonDerivedType(typeof(AllCondition))]
[JsonDerivedType(typeof(AnyCondition))]
[JsonDerivedType(typeof(NotCondition))]
[JsonDerivedType(typeof(UpstreamCondition))]
[JsonDerivedType(typeof(EqualsCondition))]
[JsonDerivedType(typeof(NotEqualsCondition))]
[JsonDerivedType(typeof(GtCondition))]
[JsonDerivedType(typeof(GteCondition))]
[JsonDerivedType(typeof(LtCondition))]
[JsonDerivedType(typeof(LteCondition))]
[JsonDerivedType(typeof(BetweenCondition))]
[JsonDerivedType(typeof(ExistsCondition))]
[JsonDerivedType(typeof(NotExistsCondition))]
[JsonDerivedType(typeof(IsNullCondition))]
[JsonDerivedType(typeof(IsEmptyCondition))]
[JsonDerivedType(typeof(IsNotEmptyCondition))]
[JsonDerivedType(typeof(IsTrueCondition))]
[JsonDerivedType(typeof(IsFalseCondition))]
[JsonDerivedType(typeof(InCondition))]
[JsonDerivedType(typeof(NotInCondition))]
[JsonDerivedType(typeof(ContainsCondition))]
[JsonDerivedType(typeof(ContainsAnyCondition))]
[JsonDerivedType(typeof(ContainsAllCondition))]
[JsonDerivedType(typeof(StartsWithCondition))]
[JsonDerivedType(typeof(EndsWithCondition))]
[JsonDerivedType(typeof(MatchesCondition))]
internal abstract record Condition;

internal sealed record AllCondition : Condition
{
    [AIUnionKey, Description("Every condition is true.")]
    public required IReadOnlyList<Condition> All { get; init; }
}

internal sealed record AnyCondition : Condition
{
    [AIUnionKey, Description("At least one condition is true.")]
    public required IReadOnlyList<Condition> Any { get; init; }
}

internal sealed record NotCondition : Condition
{
    [AIUnionKey, Description("The condition is false.")]
    public required Condition Not { get; init; }
}

internal sealed record UpstreamCondition : Condition
{
    [AIUnionKey, Description("oneSuccess: at least one step this step depends on succeeded. allDone: every dependency finished, in any state. allDoneOneSuccess: both. Alone or inside a top-level all.")]
    public required UpstreamMode Upstream { get; init; }
}

internal sealed record EqualsCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("equals"), Description("Equal. Lists and objects compare deeply. Optional {\"ignoreCase\":true}.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record NotEqualsCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("notEquals"), Description("Not equal. Optional {\"ignoreCase\":true}.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record GtCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("gt"), Description("Greater than: number, date, duration or text.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record GteCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("gte"), Description("Greater than or equal: number, date, duration or text.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record LtCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("lt"), Description("Less than: number, date, duration or text.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record LteCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("lte"), Description("Less than or equal: number, date, duration or text.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record BetweenCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("between"), Description("Inclusive range: [value, low, high].")]
    public required JsonElement Operands { get; init; }
}

internal sealed record ExistsCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("exists"), Description("Present and not null.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record NotExistsCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("notExists"), Description("Missing or null.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record IsNullCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("isNull"), Description("Present and null.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record IsEmptyCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("isEmpty"), Description("Null, empty or whitespace text, or empty list.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record IsNotEmptyCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("isNotEmpty"), Description("Has content.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record IsTrueCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("isTrue"), Description("Boolean true.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record IsFalseCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("isFalse"), Description("Boolean false.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record InCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("in"), Description("Equals one of the values.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record NotInCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("notIn"), Description("Equals none of the values.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record ContainsCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("contains"), Description("Text contains text, or list contains item.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record ContainsAnyCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("containsAny"), Description("List contains at least one of the values.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record ContainsAllCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("containsAll"), Description("List contains all of the values.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record StartsWithCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("startsWith"), Description("Text starts with text.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record EndsWithCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("endsWith"), Description("Text ends with text.")]
    public required JsonElement Operands { get; init; }
}

internal sealed record MatchesCondition : Condition, IOperandCondition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("matches"), Description("Regular expression; optional {\"options\":\"ignoreCase,multiline\"}.")]
    public required JsonElement Operands { get; init; }
}
