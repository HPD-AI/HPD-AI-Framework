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
    /// <c>each</c> is <c>${$input.item}</c>. A nested graph cannot see the nodes of the graph around it, so a step of an outer
    /// graph is read from the graph's inputs (the outputs of the edge into the nested graph's node, named
    /// <c>{node}.{key}</c>): <c>${$input["open.output"].total}</c>; a step inside a group is read from the group's outputs, which
    /// name the steps read from outside (see <see cref="OutputMembers"/>).
    /// </summary>
    private (Expression? When, UpstreamRule? Upstream) ReadWhen(JsonElement? when, Unit owner, Scope scope, Unit? self = null)
    {
        if (when is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } element)
            return (null, null);
        var node = JsonNode.Parse(element.GetRawText());
        UpstreamRule? rule = null;
        node = StripUpstream(node, ref rule);
        if (node is null)
            return (null, rule);
        return (Rewrite(ExpressionJson.Read(node), owner, scope, self, 0), rule);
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
        // The item of an each is the input `item` of its processor graph, and every graph nested in it is given the inputs of the
        // graph around it. A loop inside a map item reads its own item; another each's item is shadowed there.
        var inMapItem = self is not null && self.Run?.Each is not null;
        if (IsBoundName(owner, name))
        {
            if (inMapItem && BinderOf(owner, name) != owner)
                throw NotSupported(owner, $"'{path.Text}' reads the item of an enclosing each from the loop of an each (6.5c)");
            return new PathExpression("$input.item" + Tail(path.Segments, 0));
        }

        var own = self is not null && name == self.Id;
        var target = own ? self! : _byId.GetValueOrDefault(name)
            ?? throw new InvalidOperationException($"{owner.Path}: '{path.Text}' starts with '{name}', which is not a step id.");
        if (target.IsChoose)
            throw new InvalidOperationException($"{owner.Path}: '{path.Text}' reads a choose step, which has no result.");

        // Where the value comes from: a node of the graph the condition is in, or an input of it. The edge that carries the value
        // is the dependency's, from `source` (the step itself, or the group that finishes with it) in the graph that holds both.
        var source = target;
        var fromInput = false;
        if (!own && Lift(owner, target) is { } lifted)
        {
            source = lifted.From;
            fromInput = lifted.Common.Scope != scope;
            if (fromInput && inMapItem && lifted.Common.Scope == owner.Container.Scope)
                throw NotSupported(owner, $"'{path.Text}' reads '{name}' from the loop of an each, and Graph passes a map item only the item (6.5c)");
        }
        var location = source == target ? [] : Locate(source, target);

        if (own || target.Run?.Each is null)
            return new PathExpression(Build(source, fromInput, [.. location, .. ResultKeys(target)]) + Tail(path.Segments, 0));

        // The results of an each are a list of one outputs object per item: item i is results[i], and its result is under the
        // keys of the body.
        var body = BodyKeys(target);
        var list = Build(source, fromInput, [.. location, ToolGraphKinds.ResultsKey]);
        if (path.Segments.Count == 0)
        {
            var results = new PathExpression(list);
            return wrap ? new OperatorExpression("map", [results, new ItemExpression(RelativeKeys(body))]) : results;
        }
        if (path.Segments[0].Index is not { } position || path.Segments[0].Quoted)
            throw new InvalidOperationException($"{owner.Path}: '{path.Text}' reads the per-item results of '{name}' without an item index.");
        return new PathExpression($"{list}[{position}]{Keys(body)}" + Tail(path.Segments, 1));
    }

    private static NotSupportedException NotSupported(Unit owner, string text) => new($"{owner.Path}: {text}.");

    // $nodes.open.output, $nodes["steps[0]"].a.output, or from the inputs: $input["open.output"], $input["steps[0].a"].output
    private static string Build(Unit source, bool fromInput, IReadOnlyList<string> keys) => fromInput
        ? "$input" + Quoted(source.NodeId + "." + keys[0]) + Keys(keys.Skip(1))
        : "$nodes" + Key(source.NodeId) + Keys(keys);

    private static string Keys(IEnumerable<string> keys) => string.Concat(keys.Select(Key));

    // A key relative to an item: no leading dot.
    private static string RelativeKeys(IEnumerable<string> keys)
    {
        var text = Keys(keys);
        return text.StartsWith('.') ? text[1..] : text;
    }

    // Step ids and outputs keys are written as names; a path like steps[0] (the id of a step without one) is written quoted.
    private static string Key(string key) =>
        key.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_') ? "." + key : Quoted(key);

    private static string Quoted(string key) =>
        "[\"" + key.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"]";

    // ---- what a group's outputs hold ----

    private IEnumerable<Unit> ScopeUnits(Scope scope) => _units.Where(unit => unit.Container.Scope == scope);

    // Whether a condition outside the group's graph reads the step, or a step inside it.
    private bool Exports(Unit unit) => unit.Exported || unit.Body is { } body && ScopeUnits(body.Scope).Any(Exports);

    /// <summary>
    /// The steps whose outputs are the outputs of a group: its last step with a result, and every step a condition outside the
    /// group's graph reads (or the group in it that holds one), in plan order. Graph gives a graph's result as the outputs of its
    /// one output node, or, with several, an object of them by node id: that is the shape the keys below follow.
    /// </summary>
    private List<Unit> OutputMembers(Container group)
    {
        var last = LastResult(group);
        return [.. ScopeUnits(group.Scope).Where(unit => !unit.IsChoose && (unit == last || Exports(unit))).OrderBy(static unit => unit.Order)];
    }

    // Keys of a step's result inside its own node's outputs: a group's outputs are those of its result members.
    private IReadOnlyList<string> BodyKeys(Unit unit)
    {
        if (unit.Step is not GroupStep || LastResult(unit.Body!) is not { } last)
            return [ToolGraphKinds.OutputKey];
        var prefix = OutputMembers(unit.Body!).Count == 1 ? [] : new List<string> { last.NodeId };
        return [.. prefix, .. ResultKeys(last)];
    }

    private IReadOnlyList<string> ResultKeys(Unit unit) => unit.Run?.Each is not null ? [ToolGraphKinds.ResultsKey] : BodyKeys(unit);

    // Keys from a group's outputs to the outputs of a step inside it, directly or through groups in it.
    private List<string> Locate(Unit group, Unit target)
    {
        var members = OutputMembers(group.Body!);
        var member = members.First(candidate => candidate == target || Inside(candidate, target));
        var keys = members.Count == 1 ? [] : new List<string> { member.NodeId };
        if (member != target)
            keys.AddRange(Locate(member, target));
        return keys;
    }

    private static bool Inside(Unit group, Unit target)
    {
        for (var current = target.Container; current is not null; current = current.Parent)
            if (current.Owner == group)
                return true;
        return false;
    }

    // ---- what conditions read from outside their graph ----

    // The references of a unit that Graph evaluates: when, a branch's when, until and each.
    private static IEnumerable<ToolGraphPath> ConditionPaths(Unit unit)
    {
        var paths = new List<ToolGraphPath>();
        Collect(unit.Step.When, paths);
        if (unit.Step is ChooseStep choose)
            foreach (var branch in choose.Choose)
                Collect(branch.When, paths);
        if (unit.Run is { } run)
        {
            if (run.Each is { } each)
                CollectString(each, paths);
            if (run.Repeat is { } repeat)
                Collect(repeat.Until, paths);
        }
        return paths;
    }

    // A step inside a group that a condition outside the group reads has to be among the group's outputs.
    private void MarkExports()
    {
        foreach (var unit in _units)
        {
            foreach (var path in ConditionPaths(unit))
            {
                if (IsBoundName(unit, path.Scope) || path.Scope == unit.Id || _byId.GetValueOrDefault(path.Scope) is not { IsChoose: false } target)
                    continue;
                if (Lift(unit, target) is not { } lifted || lifted.From == target)
                    continue;
                for (var current = target.Container; current != lifted.Common; current = current.Parent!)
                    if (current.Kind == ContainerKind.Fallback)
                        throw NotSupported(unit, $"'{path.Text}' reads a step inside an onError fallback from outside it (6.5c)");
                target.Exported = true;
            }
        }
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
}
