using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;

namespace HPD.Agent.ToolGraph;

// Conditions and references as Graph reads them (048 section 4.3, HPD Graph 010).
internal sealed partial class ToolGraphCompiler
{
    /// <summary>
    /// Reads a condition of a plan as Graph's edge condition and upstream rule. <c>upstream</c> is not an expression: alone or as
    /// a member of a top-level <c>all</c>, it is the rule, and the rest of the <c>all</c> is the condition. References are
    /// rewritten to where Graph finds the value: <c>${build.status}</c> is <c>${$nodes.build.output.status}</c>, and an item bound by
    /// <c>each</c> is <c>${$input.item}</c>.
    /// </summary>
    private (Expression? When, UpstreamRule? Upstream, bool Deferred) ReadWhen(JsonElement? when, Unit owner, Scope scope, Unit? self = null)
    {
        if (when is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } element)
            return (null, null, false);
        var node = JsonNode.Parse(element.GetRawText());
        UpstreamRule? rule = null;
        node = StripUpstream(node, ref rule);
        if (node is null)
            return (null, rule, false);
        _deferred = false;
        var rewritten = Rewrite(ExpressionJson.Read(node), owner, scope, self, 0);
        var deferred = _deferred;
        _deferred = false;
        // A condition that reads a graph Graph cannot reach from here is the runtime's to evaluate: it is not an edge condition.
        return (deferred ? null : rewritten, rule, deferred);
    }

    private static JsonNode? StripUpstream(JsonNode? node, ref UpstreamRule? rule)
    {
        if (node is not JsonObject { Count: 1 } single)
            return node;
        var (key, value) = single.First();
        if (key == "upstream")
        {
            rule = Rule(value);
            return null;
        }
        if (key != ExpressionOperators.All || value is not JsonArray members)
            return node;
        for (var index = members.Count - 1; index >= 0; index--)
        {
            if (members[index] is JsonObject { Count: 1 } member && member.First() is { Key: "upstream" } upstream)
            {
                rule = Rule(upstream.Value);
                members.RemoveAt(index);
            }
        }
        return members.Count switch
        {
            0 => null,
            1 => members[0] is { } only ? Detach(only) : null,
            _ => node
        };
    }

    private static JsonNode Detach(JsonNode node) => JsonNode.Parse(node.ToJsonString())!;

    private static UpstreamRule Rule(JsonNode? mode) => mode?.GetValue<string>() switch
    {
        "oneSuccess" => UpstreamRule.OneSuccess,
        "allDone" => UpstreamRule.AllDone,
        "allDoneOneSuccess" => UpstreamRule.AllDoneOneSuccess,
        var other => throw new InvalidOperationException($"upstream '{other}' is not a rule.")
    };

    private Expression Rewrite(Expression expression, Unit owner, Scope scope, Unit? self, int perItem)
    {
        switch (expression)
        {
            case PathExpression path:
                return Reference(ToolGraphPath.FromExpression(path.Parsed), owner, scope, self, wrap: true);
            case ItemExpression item:
                // Inside a per-item operand it is the operator's own item; elsewhere it is the item of the each around the step.
                return perItem > 0 ? item : Reference(ToolGraphPath.FromReference(ExpressionReference.Collect(item)[0]), owner, scope, self, wrap: true);
            case TextExpression text:
                return new TextExpression([.. text.Parts.Select(part => part is LiteralExpression ? part : Rewrite(part, owner, scope, self, perItem))]);
            case OperatorExpression op:
                var descriptor = _registry.Find(op.Operator);
                var arguments = new List<Expression>(op.Arguments.Count);
                for (var index = 0; index < op.Arguments.Count; index++)
                    arguments.Add(Rewrite(op.Arguments[index], owner, scope, self, descriptor?.IsPerItem(index) == true ? perItem + 1 : perItem));
                return new OperatorExpression(op.Operator, arguments, op.Options);
            default:
                return expression;
        }
    }

    /// <summary>Where Graph reads what a plan reference names (see <see cref="Rewrite"/>); <paramref name="self"/> is the step whose own id means its latest result.</summary>
    private Expression Reference(ToolGraphPath path, Unit owner, Scope scope, Unit? self, bool wrap)
    {
        var name = path.Scope;
        if (IsBoundName(owner, name))
        {
            var binder = BinderOf(owner, name);
            if (binder != owner)
            {
                _deferred = true;
                Notice(owner, $"reads the item of {binder?.Path ?? "an enclosing each"} ('{path.Text}'), which Graph does not pass into this graph; the runtime evaluates the condition");
            }
            return new PathExpression("$input.item" + Tail(path.Segments, 0));
        }

        var own = self is not null && name == self.Id;
        var target = own ? self! : _byId.GetValueOrDefault(name)
            ?? throw new InvalidOperationException($"{owner.Path}: '{path.Text}' starts with '{name}', which is not a step id.");
        if (target.IsChoose)
            throw new InvalidOperationException($"{owner.Path}: '{path.Text}' reads a choose step, which has no result.");
        if (!own && target.Container.Scope != scope)
        {
            _deferred = true;
            Notice(owner, $"reads '{name}', which is in another graph; Graph cannot read it from here, so the runtime evaluates it");
        }

        var head = $"$nodes.{target.NodeId}.";
        if (own || target.Run?.Each is null)
            return new PathExpression(head + (own ? BodyKeyOf(target) : ResultKeyOf(target)) + Tail(path.Segments, 0));

        // The results of an each are a list of one outputs object per item: item i is results[i], and its result is under the key
        // of the body.
        var key = BodyKeyOf(target);
        if (path.Segments.Count == 0)
        {
            var list = new PathExpression(head + ToolGraphKinds.ResultsKey);
            return wrap ? new OperatorExpression("map", [list, new ItemExpression(key)]) : list;
        }
        if (path.Segments[0].Index is not { } position || path.Segments[0].Quoted)
            throw new InvalidOperationException($"{owner.Path}: '{path.Text}' reads the per-item results of '{name}' without an item index.");
        return new PathExpression($"{head}{ToolGraphKinds.ResultsKey}[{position}].{key}" + Tail(path.Segments, 1));
    }

    private static string Tail(IReadOnlyList<ToolGraphPathSegment> segments, int skip)
    {
        var builder = new StringBuilder();
        foreach (var segment in segments.Skip(skip))
        {
            if (segment.Quoted)
                ToolGraphPath.Append(builder, segment);
            else if (segment.Name is not null)
                builder.Append('.').Append(segment.Name);
            else
                ToolGraphPath.Append(builder, segment);
        }
        return builder.ToString();
    }

    private void Notice(Unit owner, string text)
    {
        var notice = $"{owner.Path}: {text}.";
        if (!_notices.Contains(notice))
            _notices.Add(notice);
    }
}
