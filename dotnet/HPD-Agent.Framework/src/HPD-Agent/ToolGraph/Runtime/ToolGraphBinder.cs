using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>A step failed with a stable code: a bad reference, an argument the tool rejects, a call that did not succeed.</summary>
internal sealed class ToolGraphStepException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The items an <c>each</c> binds around a step, by the name the step reads them with (<c>as</c>, default <c>item</c>).</summary>
internal sealed class ToolGraphItems
{
    public static ToolGraphItems None { get; } = new([]);

    public ToolGraphItems(IReadOnlyList<(string Name, JsonElement Value, int Index, string Node)> items) => Bound = items;

    /// <summary>The eaches around a step, outermost first: the name the item is bound to, the item, its index and the id of the each's node.</summary>
    public IReadOnlyList<(string Name, JsonElement Value, int Index, string Node)> Bound { get; }

    /// <summary>The index of the innermost item, or null outside an each.</summary>
    public int? Index => Bound.Count == 0 ? null : Bound[^1].Index;

    /// <summary>The indexes of the items around a step, <c>1.3</c> for item 3 of an each inside item 1 of another; empty outside an each.</summary>
    public string Key => string.Join('.', Bound.Select(static item => item.Index));

    /// <summary>This chain followed by the items of an each nested in it (a group's steps, a fallback's steps).</summary>
    public ToolGraphItems Then(ToolGraphItems inner) => inner.Bound.Count == 0 ? this : Bound.Count == 0 ? inner : new ToolGraphItems([.. Bound, .. inner.Bound]);

    /// <summary>The index of the item of the each with this node id, or null when the step is not inside it.</summary>
    public int? IndexOf(string node)
    {
        for (var index = Bound.Count - 1; index >= 0; index--)
            if (Bound[index].Node == node)
                return Bound[index].Index;
        return null;
    }

    /// <summary>
    /// The name an item is bound under. Graph reads a path starting at <c>item</c> as the current item of a list operator, so an
    /// each that keeps the default name binds it as <c>$item</c> (no step id has a <c>$</c>).
    /// </summary>
    public static string BoundName(string name) => name == ExpressionJson.ItemName ? "$item" : name;

    /// <summary>The name of the innermost item: what <c>${item...}</c> reads in the step's own expressions.</summary>
    public string Name => Bound.Count == 0 ? BoundName(ExpressionJson.ItemName) : Bound[^1].Name;
}

/// <summary>
/// Resolves references of a plan against the results of a run (048 sections 4.2 and 5): the arguments of a tool step, the
/// expression of a value step, the operations of a data step. A reference is a plain path of Graph's expression grammar read from
/// the step results; Graph's evaluator does the reading, the type rules and the text insertion.
/// </summary>
internal sealed class ToolGraphBinder(ToolGraphRunState state, ExpressionRegistry registry, DateTimeOffset now)
{
    // Graph counts every operator a list operator evaluates for an item against one expression's node limit (256), and gives an
    // expression 100 ms: a filter over a few thousand items needs more than that. A plan is bounded by its steps, not by these.
    private static readonly ExpressionLimits Limits = new() { Nodes = 5_000_000, EvaluationTime = TimeSpan.FromSeconds(10) };

    /// <summary>What a path starting at a step id or an <c>as</c> name reads.</summary>
    private sealed class StepValues(ToolGraphRunState state, ToolGraphItems items) : IReadOnlyDictionary<string, object>
    {
        public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out object value)
        {
            for (var index = items.Bound.Count - 1; index >= 0; index--)
            {
                if (items.Bound[index].Name == key)
                {
                    value = items.Bound[index].Value;
                    return true;
                }
            }
            if (state.TryGetResult(key, items, out var result))
            {
                value = result;
                return true;
            }
            value = null!;
            return false;
        }

        public object this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
        public bool ContainsKey(string key) => TryGetValue(key, out _);
        public IEnumerable<string> Keys => items.Bound.Select(static item => item.Name);
        public IEnumerable<object> Values => items.Bound.Select(static item => (object)item.Value);
        public int Count => items.Bound.Count;
        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() =>
            items.Bound.Select(static item => KeyValuePair.Create(item.Name, (object)item.Value)).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Evaluates an expression written as plan JSON: a reference string, text with references, an operator object, a literal.</summary>
    public JsonElement Evaluate(JsonNode expression, ToolGraphItems items)
    {
        try
        {
            var parsed = Rewrite(ExpressionJson.Read(expression), items.Name, 0);
            var value = ExpressionEvaluator.Evaluate(parsed, new ExpressionScope
            {
                Outputs = new StepValues(state, items),
                Registry = registry,
                Limits = Limits,
                Now = now
            });
            return ToolGraphJson.ToElement(value);
        }
        catch (ExpressionException error)
        {
            throw new ToolGraphStepException(ExpressionErrors.Code(error.Code), error.Detail);
        }
        catch (JsonException error) when (error.InnerException is ExpressionException inner)
        {
            throw new ToolGraphStepException(ExpressionErrors.Code(inner.Code), inner.Detail);
        }
    }

    /// <summary>Whether a condition holds for the results of the run (an <c>until</c> or a deferred check).</summary>
    public bool Test(JsonNode condition, ToolGraphItems items) => Evaluate(condition, items).ValueKind == JsonValueKind.True;

    /// <summary>
    /// Binds the arguments of a tool step: every string is read for references (a whole-value reference keeps the value's type,
    /// a reference inside text is inserted as text), and a one-key object whose key is an operator is that operator.
    /// </summary>
    public JsonElement Bind(JsonNode? args, ToolGraphItems items)
    {
        var bound = BindNode(args, items);
        return bound is null ? ToolGraphJson.Null : ToolGraphJson.ToElement(bound);
    }

    private JsonNode? BindNode(JsonNode? node, ToolGraphItems items)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonValue value when value.TryGetValue<string>(out _):
                return JsonNode.Parse(Evaluate(node, items).GetRawText());
            case JsonValue:
                return node.DeepClone();
            case JsonArray list:
                return new JsonArray([.. list.Select(item => BindNode(item, items))]);
            case JsonObject { Count: 1 } single when single.First() is var (key, _) && (key == ExpressionJson.LiteralKey || registry.Find(key) is not null):
                return JsonNode.Parse(Evaluate(node, items).GetRawText());
            case JsonObject obj:
                var result = new JsonObject();
                foreach (var (name, child) in obj)
                    result[name] = BindNode(child, items);
                return result;
            default:
                return node.DeepClone();
        }
    }

    // Inside a per-item operand `item` is the operator's own item; elsewhere it is the item of the each around the step, which
    // the scope holds under the each's name.
    private Expression Rewrite(Expression expression, string itemName, int perItem)
    {
        switch (expression)
        {
            case ItemExpression item when perItem == 0:
                return new PathExpression(itemName + (item.Path is null ? "" : (item.Path.StartsWith('[') ? "" : ".") + item.Path));
            case TextExpression text:
                return new TextExpression([.. text.Parts.Select(part => part is LiteralExpression ? part : Rewrite(part, itemName, perItem))]);
            case OperatorExpression op:
                var descriptor = registry.Find(op.Operator);
                var arguments = new List<Expression>(op.Arguments.Count);
                for (var index = 0; index < op.Arguments.Count; index++)
                    arguments.Add(Rewrite(op.Arguments[index], itemName, descriptor?.IsPerItem(index) == true ? perItem + 1 : perItem));
                return new OperatorExpression(op.Operator, arguments, op.Options);
            default:
                return expression;
        }
    }
}
