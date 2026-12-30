using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.ToolGraph;

// The ToolGraph plan DSL (048 section 4) as source-generated input contracts: the generator emits the plan schema and
// the binder from these types. A step is told apart by which key it carries. Expressions and conditions (HPD Graph 010)
// are raw JSON: [AIJsonValue(SchemaKind = ...)] makes the generated schema hold a placeholder that ToolGraphSchema replaces
// with the operator vocabulary built from Graph's operator table, and the plan checker reads them with Graph's expression
// reader. Other operand-shaped values (show, onError, data-step field lists) are raw JSON the checker validates.
// Descriptions are the model-facing ones of the companion document (section 3).

/// <summary>Names a step id or <c>as</c> name may not take (048 section 4.2).</summary>
internal static class ToolGraphNames
{
    /// <summary>
    /// <c>item</c> (allowed as an <c>as</c> name), <c>upstream</c>, <c>value</c> and <c>literal</c>. Operator names are not
    /// reserved: ids never appear as object keys.
    /// </summary>
    public static bool IsReserved(string name) => name is "item" or "upstream" or "value" or "literal";
}

/// <summary>The plan the model sends: <c>{steps, maxConcurrency?, timeout?}</c> (048 section 3).</summary>
[AIInputContract]
internal sealed partial record ToolGraphPlan
{
    [Description("Ordered steps. Order is execution order for steps that change state; unlinked read-only steps run in parallel.")]
    public required IReadOnlyList<Step> Steps { get; init; }

    [Description("Maximum steps running at once. Can only lower the host limit.")]
    public int? MaxConcurrency { get; init; }

    [Description("Time limit for the whole plan, e.g. \"90s\". Can only lower the host limit.")]
    public string? Timeout { get; init; }
}

/// <summary>A step; its kind is the key it carries: <c>call</c>, <c>from</c>, <c>value</c>, <c>steps</c> or <c>choose</c>.</summary>
[AIKeyedUnion]
[AIRecursiveContract(MaxDepth = 8)]
[JsonDerivedType(typeof(ToolStep))]
[JsonDerivedType(typeof(DataStep))]
[JsonDerivedType(typeof(ValueStep))]
[JsonDerivedType(typeof(GroupStep))]
[JsonDerivedType(typeof(ChooseStep))]
internal abstract record Step
{
    [Description("Name for this step, used by later ${...} references, after and show output. Letters, digits, underscore; not item, upstream, value or literal. Required only when referenced.")]
    public string? Id { get; init; }

    [Description("Step ids that must finish before this one, without passing data.")]
    public IReadOnlyList<string>? After { get; init; }

    [AIJsonValue(SchemaKind = ToolGraphSchema.WhenKind), Description("Condition; the step is skipped unless true.")]
    public JsonElement? When { get; init; }

    [AIJsonValue, Description("Fields of this step's result to return, as paths, or true for the whole result. Omitted returns only the step's status.")]
    public JsonElement? Show { get; init; }
}

/// <summary>The fields tool steps and groups share.</summary>
internal abstract record RunStep : Step
{
    [AIJsonValue, Description("\"${path}\" to a list, or a list of values written here: [3, 17]. Run this step (or group) once per item.")]
    public JsonElement? Each { get; init; }

    [Description("Name for the current item inside each, used as the first segment of a path: \"${issue.id}\".")]
    public string? As { get; init; }

    [Description("For each and parallel groups: items or steps running at once.")]
    public int? MaxConcurrency { get; init; }

    [Description("Run this step again until a condition holds. Later references get the last run's result.")]
    public Repeat? Repeat { get; init; }

    [AIJsonValue, Description("skipDependents (default): steps that depend on this one are skipped. stop: stop the whole plan. continue: dependents run and see the failure. {\"fallback\":[steps]}: run these steps instead.")]
    public JsonElement? OnError { get; init; }

    [Description("Time limit for this step, e.g. \"30s\".")]
    public string? Timeout { get; init; }
}

/// <summary>Calls one tool.</summary>
internal sealed record ToolStep : RunStep
{
    [AIUnionKey, Description("Exact name of an available tool. Hidden or unknown tools fail plan checking.")]
    public required string Call { get; init; }

    [AIJsonValue, Description("Tool arguments as the tool's own schema defines them, an outer object such as {\"request\":{...}} included. A string that is exactly \"${path}\" passes that value with its type; \"${path}\" inside other text inserts it as text; $${ is a literal ${.")]
    public JsonElement? Args { get; init; }
}

/// <summary>Reshapes earlier results without calling a tool.</summary>
internal sealed record DataStep : Step
{
    [AIUnionKey, AIJsonValue, Description("\"${path}\" or a list of them. Input list. A list of references concatenates them (merge).")]
    public required JsonElement From { get; init; }

    [AIJsonValue(SchemaKind = ToolGraphSchema.ExpressionKind), Description("Keep items where the condition is true; the item is \"${item...}\".")]
    public JsonElement? Filter { get; init; }

    [AIJsonValue, Description("true or path. Remove duplicates, whole item or by field.")]
    public JsonElement? Distinct { get; init; }

    [AIJsonValue, Description("Path or list. Sort by fields; prefix \"-\" for descending: \"-updated\".")]
    public JsonElement? Sort { get; init; }

    [Description("Drop the first N items.")]
    public int? Skip { get; init; }

    [Description("Keep the first N items.")]
    public int? Take { get; init; }

    [AIJsonValue, Description("List of paths, one path, or object. [\"a\",\"b\"] keeps only these fields of each item. \"a\" returns the list of a's values. {\"x\":\"a\"} keeps a under the name x; {\"total\":{\"mul\":[\"${item.price}\",\"${item.qty}\"]}} computes a field. Field names here are relative to the item.")]
    public JsonElement? Pick { get; init; }

    [AIJsonValue, Description("true or path. Flatten nested lists, or the list at a field.")]
    public JsonElement? Flatten { get; init; }

    [Description("Group by field; result is [{\"key\", \"items\", \"count\"}].")]
    public string? Group { get; init; }

    [AIJsonValue, Description("true. Number of items.")]
    public JsonElement? Count { get; init; }

    [AIJsonValue(SchemaKind = ToolGraphSchema.ExpressionKind), Description("Field name or expression. Aggregate a numeric or date field, or a value computed per item from \"${item...}\".")]
    public JsonElement? Sum { get; init; }

    [AIJsonValue(SchemaKind = ToolGraphSchema.ExpressionKind), Description("Field name or expression. Aggregate a numeric or date field, or a value computed per item from \"${item...}\".")]
    public JsonElement? Avg { get; init; }

    [AIJsonValue(SchemaKind = ToolGraphSchema.ExpressionKind), Description("Field name or expression. Aggregate a numeric or date field, or a value computed per item from \"${item...}\".")]
    public JsonElement? Min { get; init; }

    [AIJsonValue(SchemaKind = ToolGraphSchema.ExpressionKind), Description("Field name or expression. Aggregate a numeric or date field, or a value computed per item from \"${item...}\".")]
    public JsonElement? Max { get; init; }
}

/// <summary>Computes one value.</summary>
internal sealed record ValueStep : Step
{
    [AIUnionKey, AIJsonValue(SchemaKind = ToolGraphSchema.ExpressionKind), Description("The computed value: a literal, a \"${path}\" reference or an expression {\"<operator>\":[...]}.")]
    public required JsonElement Value { get; init; }
}

/// <summary>Treats several steps as one unit.</summary>
internal sealed record GroupStep : RunStep
{
    [AIUnionKey, Description("A group of steps treated as one unit; usable with id, when, each, repeat, onError and after.")]
    public required IReadOnlyList<Step> Steps { get; init; }

    [Description("true runs the group's steps at the same time, including steps that change state.")]
    public bool? Parallel { get; init; }
}

/// <summary>Runs the first branch whose condition holds.</summary>
internal sealed record ChooseStep : Step
{
    [AIUnionKey, Description("Branches checked in order; the first whose when is true runs.")]
    public required IReadOnlyList<Branch> Choose { get; init; }
}

/// <summary>One branch of a choose step: a <c>when</c> or <c>otherwise</c> and its steps.</summary>
internal sealed record Branch
{
    [AIJsonValue(SchemaKind = ToolGraphSchema.WhenKind), Description("Condition for this branch.")]
    public JsonElement? When { get; init; }

    [Description("true marks the branch that runs when no other matches. At most one.")]
    public bool? Otherwise { get; init; }

    [Description("Steps for this branch. May be empty.")]
    public required IReadOnlyList<Step> Steps { get; init; }
}

/// <summary>Repeats a step until a condition holds.</summary>
internal sealed record Repeat
{
    [AIJsonValue(SchemaKind = ToolGraphSchema.ExpressionKind), Description("Condition checked after each run; the step's own id refers to its latest result.")]
    public required JsonElement Until { get; init; }

    [Description("Maximum runs. Required.")]
    public required int Max { get; init; }

    [Description("Wait between runs, e.g. \"5s\".")]
    public string? Delay { get; init; }
}
