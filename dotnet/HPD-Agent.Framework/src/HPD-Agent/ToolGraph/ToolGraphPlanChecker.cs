using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Checks a bound ToolGraph plan before anything runs (048 section 6): tools, ids, references and paths against declared
/// result shapes, literal arguments, cycles and ceilings. Pure: it reads the catalog and returns every error it finds.
/// </summary>
/// <remarks>
/// Conditions and expressions are read with HPD Graph's expression reader and checked with its registry (unknown
/// operators, arity, options, literal operand types), after the checker has taken out the one form that is not an
/// expression, <c>upstream</c>. Not checked yet: operand types against the shapes of the values they read (6.4c), arguments
/// that contain references (validated when they are bound), and the shapes of data and value steps (derived with
/// compilation, so only their whole values can be referenced).
/// </remarks>
internal sealed class ToolGraphPlanChecker
{
    /// <summary>The functions no plan may call (048 section 9.9); a host adds its own names.</summary>
    public static IReadOnlySet<string> DefaultExcluded { get; } = new HashSet<string>(StringComparer.Ordinal) { "execute_tool_graph", "Parent" };

    private readonly IToolGraphCatalog _catalog;
    private readonly ToolGraphConfig _config;
    private readonly IReadOnlySet<string> _excluded;
    private readonly ExpressionRegistry _registry;
    private readonly ToolGraphOperatorSet _operators;
    private readonly List<ToolGraphPlanError> _errors = [];
    private readonly List<Node> _nodes = [];
    private readonly Dictionary<string, Node> _ids = new(StringComparer.Ordinal);

    private ToolGraphPlanChecker(IToolGraphCatalog catalog, ToolGraphConfig config, IReadOnlySet<string> excluded, ExpressionRegistry registry, ToolGraphOperatorSet operators)
    {
        _catalog = catalog;
        _config = config;
        _excluded = excluded;
        _registry = registry;
        _operators = operators;
    }

    /// <summary>
    /// Binds a plan with the generated contract and checks it. Shape errors are reported as <c>invalid_plan</c>.
    /// <paramref name="registry"/> holds the host functions plans may call; null is the built-in operators alone.
    /// <paramref name="operators"/> is the built-in operators plans may use; one that exists in HPD Graph but is not in it is
    /// <c>unknown_operator</c>.
    /// </summary>
    public static IReadOnlyList<ToolGraphPlanError> Check(
        JsonElement plan, IToolGraphCatalog catalog, ToolGraphConfig config, IReadOnlySet<string> excluded, ExpressionRegistry? registry = null,
        ToolGraphOperatorSet operators = default)
    {
        var bound = ToolGraphPlan.AIContract.Bind(plan);
        if (bound.Errors.Count != 0 || bound.Value is not ToolGraphPlan model)
            return bound.Errors.Select(static error => BinderError(error, null, null)).ToList();
        return Check(model, catalog, config, excluded, registry, operators);
    }

    /// <summary>Checks a bound plan.</summary>
    public static IReadOnlyList<ToolGraphPlanError> Check(
        ToolGraphPlan plan, IToolGraphCatalog catalog, ToolGraphConfig config, IReadOnlySet<string> excluded, ExpressionRegistry? registry = null,
        ToolGraphOperatorSet operators = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(excluded);
        var checker = new ToolGraphPlanChecker(catalog, config, excluded, registry ?? ExpressionRegistry.BuiltIn, operators);
        checker.Run(plan);
        return checker._errors;
    }

    private void Run(ToolGraphPlan plan)
    {
        Collect(plan.Steps, "steps", null);
        CheckTools();
        CheckNames();
        foreach (var node in _nodes)
            CheckReferences(node);
        CheckCycles();
        foreach (var node in _nodes.Where(static node => node.Step is ToolStep))
            CheckLiteralArguments(node);
        CheckExcluded();
        CheckLimits(plan);
    }

    private void Add(string code, string path, string message, string? hint = null) =>
        _errors.Add(new ToolGraphPlanError(code, path, message, hint));

    // ---- collection: every step with its path, nested steps and fallbacks included ----

    private void Collect(IReadOnlyList<Step> steps, string path, Node? parent, bool contained = false)
    {
        for (var index = 0; index < steps.Count; index++)
        {
            var node = new Node(steps[index], $"{path}[{index}]", parent);
            _nodes.Add(node);
            if (contained)
                parent!.Children.Add(node);
            switch (node.Step)
            {
                case GroupStep group:
                    Collect(group.Steps, node.Path + ".steps", node, contained: true);
                    break;
                case ChooseStep choose:
                    for (var branch = 0; branch < choose.Choose.Count; branch++)
                        Collect(choose.Choose[branch].Steps, $"{node.Path}.choose[{branch}].steps", node, contained: true);
                    break;
            }
            if (node.Step is RunStep { OnError: { } onError })
                CollectFallback(node, onError);
        }
    }

    private void CollectFallback(Node node, JsonElement onError)
    {
        var at = node.Path + ".onError";
        switch (onError.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.String when onError.GetString() is "skipDependents" or "stop" or "continue":
                return;
            case JsonValueKind.Object when onError.EnumerateObject().All(static property => property.Name == "fallback") && onError.TryGetProperty("fallback", out var fallback):
            {
                using var wrapped = JsonDocument.Parse("{\"steps\":" + fallback.GetRawText() + "}");
                var bound = ToolGraphPlan.AIContract.Bind(wrapped.RootElement);
                if (bound.Errors.Count != 0 || bound.Value is not ToolGraphPlan model)
                {
                    foreach (var error in bound.Errors)
                        _errors.Add(BinderError(error, at + ".fallback", null));
                    return;
                }
                Collect(model.Steps, at + ".fallback", node);
                return;
            }
            default:
                Add(ToolGraphPlanError.InvalidPlan, at,
                    "onError must be \"skipDependents\", \"stop\", \"continue\" or {\"fallback\":[steps]}.");
                return;
        }
    }

    // ---- tools (048 6.2) ----

    private void CheckTools()
    {
        foreach (var node in _nodes)
        {
            if (node.Step is not ToolStep tool || _excluded.Contains(tool.Call))
                continue;
            node.Tool = _catalog.Find(tool.Call);
            if (node.Tool is null)
                Add(ToolGraphPlanError.UnknownTool, node.Path + ".call", $"'{tool.Call}' is not an available tool.",
                    "Use the exact name of an available tool.");
        }
    }

    // ---- ids and names (048 4.2) ----

    private void CheckNames()
    {
        foreach (var node in _nodes)
        {
            if (node.Step.Id is not { } id)
                continue;
            if (!IsName(id))
                Add(ToolGraphPlanError.InvalidPlan, node.Path + ".id", $"'{id}' is not a valid id: use letters, digits and underscore.");
            else if (ToolGraphNames.IsReserved(id))
                Add(ToolGraphPlanError.InvalidPlan, node.Path + ".id", $"'{id}' is a reserved name and cannot be a step id.", $"Rename it, for example '{id}_1'.");
            else if (!_ids.TryAdd(id, node))
                Add(ToolGraphPlanError.InvalidPlan, node.Path + ".id", $"Step id '{id}' is used twice; the first is {_ids[id].Path}.", "Step ids must be unique across the whole plan.");
        }

        foreach (var node in _nodes)
        {
            if (node.Step is not RunStep run)
                continue;
            if (run.As is not { } name)
                continue;
            var at = node.Path + ".as";
            if (run.Each is null)
                Add(ToolGraphPlanError.InvalidPlan, at, "'as' names the current item of 'each'; this step has no 'each'.");
            else if (!IsName(name))
                Add(ToolGraphPlanError.InvalidPlan, at, $"'{name}' is not a valid name: use letters, digits and underscore.");
            else if (name != "item" && ToolGraphNames.IsReserved(name))
                Add(ToolGraphPlanError.InvalidPlan, at, $"'{name}' is a reserved name and cannot name the item.", $"Rename it, for example '{name}_1'.");
            else if (_ids.ContainsKey(name))
                Add(ToolGraphPlanError.InvalidPlan, at, $"'{name}' is also a step id; a path starting with it would be ambiguous.", "Use a different name for the item.");
        }
    }

    private static bool IsName(string name) =>
        name.Length != 0 && name.All(static c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_');

    // ---- references, paths, shapes (048 4.2, 4.4, 4.7) ----

    private void CheckReferences(Node node)
    {
        var step = node.Step;
        var context = new Context(node, false, null, false);
        foreach (var child in node.Children)
            node.Edges.Add(child);
        foreach (var after in step.After ?? [])
        {
            if (!_ids.TryGetValue(after, out var target))
                Add(ToolGraphPlanError.UnknownStep, node.Path + ".after", $"'after' names '{after}', which is not a step id.", AvailableIds());
            else
                node.Edges.Add(target);
        }
        if (Present(step.When) is { } when)
            CheckExpression(when, node.Path + ".when", context, condition: true, allowUpstream: true);

        switch (step)
        {
            case RunStep run:
                CheckRun(node, run);
                break;
            case DataStep data:
                CheckData(node, data);
                break;
            case ValueStep value:
                CheckExpression(value.Value, node.Path + ".value", context, condition: false, allowUpstream: false);
                break;
            case ChooseStep choose:
                CheckChoose(node, choose, context);
                break;
        }
        CheckShow(node);
    }

    private void CheckRun(Node node, RunStep run)
    {
        var context = new Context(node, false, null, false);
        if (run.Each is { } each)
        {
            var at = node.Path + ".each";
            var source = Source(each, at, context);
            node.Binding = source is null ? null : ItemOf(source.Value, at, each, listRequired: false);
            node.Binds = true;
        }
        var inside = context with { AllowSelf = true };
        if (run.Repeat is { } repeat)
        {
            CheckExpression(repeat.Until, node.Path + ".repeat.until", inside, condition: true, allowUpstream: false);
            if (repeat.Max < 1)
                Add(ToolGraphPlanError.InvalidPlan, node.Path + ".repeat.max", "repeat.max must be at least 1.");
        }
        if (run is ToolStep { Args: { } args })
            ScanJson(args, node.Path + ".args", context);
    }

    private void CheckChoose(Node node, ChooseStep choose, Context context)
    {
        var otherwise = 0;
        for (var index = 0; index < choose.Choose.Count; index++)
        {
            var branch = choose.Choose[index];
            var at = $"{node.Path}.choose[{index}]";
            if (branch.Otherwise is { } flag)
            {
                if (!flag || Present(branch.When) is not null)
                    Add(ToolGraphPlanError.InvalidPlan, at, "A branch has either 'when' or 'otherwise': true.");
                else if (++otherwise > 1)
                    Add(ToolGraphPlanError.InvalidPlan, at + ".otherwise", "At most one branch may be 'otherwise'.");
            }
            else if (Present(branch.When) is null)
                Add(ToolGraphPlanError.InvalidPlan, at, "A branch needs 'when' or 'otherwise': true.");
            if (Present(branch.When) is { } when)
                CheckExpression(when, at + ".when", context, condition: true, allowUpstream: true);
        }
    }

    private void CheckData(Node node, DataStep data)
    {
        var at = node.Path;
        var context = new Context(node, false, null, false);

        // from: a whole reference or a list of them.
        var sources = new List<ResultShape?>();
        if (data.From.ValueKind == JsonValueKind.String)
            sources.Add(Source(data.From.GetString()!, at + ".from", context));
        else if (data.From.ValueKind == JsonValueKind.Array && data.From.GetArrayLength() != 0)
        {
            var index = 0;
            foreach (var element in data.From.EnumerateArray())
                sources.Add(element.ValueKind == JsonValueKind.String
                    ? Source(element.GetString()!, $"{at}.from[{index++}]", context)
                    : InvalidFrom($"{at}.from[{index++}]"));
        }
        else
            Add(ToolGraphPlanError.InvalidPlan, at + ".from", "'from' is a reference such as \"${open.items}\" or a list of references.");

        ResultShape? item = null;
        for (var index = 0; index < sources.Count; index++)
        {
            var source = sources[index];
            if (source is null)
                continue;
            var where = data.From.ValueKind == JsonValueKind.Array ? $"{at}.from[{index}]" : at + ".from";
            var bound = ItemOf(source.Value, where, "from", listRequired: true);
            if (sources.Count == 1)
                item = bound;
        }
        var data1 = context with { HasItem = true, Item = item };

        if (Present(data.Filter) is { } filter)
            CheckExpression(filter, at + ".filter", data1, condition: true, allowUpstream: false);
        if (data.Distinct is { } distinct)
            CheckFlag(distinct, at + ".distinct", data1);
        if (data.Flatten is { } flatten)
            CheckFlag(flatten, at + ".flatten", data1);
        if (data.Sort is { } sort)
        {
            if (sort.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var field in sort.EnumerateArray())
                    CheckField(field, $"{at}.sort[{index++}]", data1, descending: true);
            }
            else
                CheckField(sort, at + ".sort", data1, descending: true);
        }
        if (data.Skip is < 0)
            Add(ToolGraphPlanError.InvalidPlan, at + ".skip", "skip cannot be negative.");
        if (data.Take is < 0)
            Add(ToolGraphPlanError.InvalidPlan, at + ".take", "take cannot be negative.");
        if (data.Pick is { } pick)
            CheckPick(pick, at + ".pick", data1);
        if (data.Group is { } group)
            CheckFieldName(group, at + ".group", data1, descending: false);

        var aggregates = new List<string>();
        if (data.Group is not null)
            aggregates.Add("group");
        foreach (var (name, value) in new[] { ("count", data.Count), ("sum", data.Sum), ("avg", data.Avg), ("min", data.Min), ("max", data.Max) })
        {
            if (value is not { } aggregate)
                continue;
            aggregates.Add(name);
            if (name == "count")
            {
                if (aggregate.ValueKind != JsonValueKind.True)
                    Add(ToolGraphPlanError.InvalidPlan, at + ".count", "count must be true.");
            }
            else
                CheckFieldOrExpression(aggregate, $"{at}.{name}", data1);
        }
        if (aggregates.Count > 1)
            Add(ToolGraphPlanError.InvalidPlan, at + "." + aggregates[1], $"A data step takes at most one of group, count, sum, avg, min, max; this one has {string.Join(", ", aggregates)}.");
    }

    private ResultShape? InvalidFrom(string at)
    {
        Add(ToolGraphPlanError.InvalidPlan, at, "'from' lists references such as \"${open.items}\".");
        return null;
    }

    // A whole reference ("${path}") resolved to its shape; other text is invalid_plan with a hint to write the reference.
    private ResultShape? Source(string text, string at, Context context)
    {
        if (!ToolGraphString.TryParse(text, out var parsed, out var issue))
        {
            Add(issue!.Code, at, issue.Message);
            return null;
        }
        if (parsed is not ToolGraphString.WholeReference whole)
        {
            Add(ToolGraphPlanError.InvalidPlan, at, $"'{text}' must be exactly one reference to a list.", $"Write \"${{{text}}}\" if '{text}' is a step path.");
            return null;
        }
        return Resolve(whole.Path, at, context, template: false);
    }

    // The item shape of a referenced list; null = unchecked (nothing known to check item paths against).
    private ResultShape? ItemOf(ResultShape list, string at, string what, bool listRequired)
    {
        if (list.Cursor is not { } cursor)
            return null;
        if (list.PerItem)
            return new ResultShape(cursor, false);
        if (cursor.IsUnknown)
        {
            if (listRequired)
                Add(ToolGraphPlanError.UnknownShape, at, $"'{what}' needs a list whose shape is declared; this value's shape is unknown.",
                    "Show that step and write the rest of the plan next turn.");
            return new ResultShape(SchemaCursor.Unknown, false);
        }
        if (!cursor.IsArray)
        {
            Add(ToolGraphPlanError.TypeMismatch, at, $"'{what}' needs a list; this value is {ToolGraphLiteralChecker.Describe(cursor)}.");
            return null;
        }
        return new ResultShape(cursor.Items() ?? SchemaCursor.Unknown, false);
    }

    private void CheckFlag(JsonElement value, string at, Context context)
    {
        if (value.ValueKind == JsonValueKind.True)
            return;
        CheckField(value, at, context, descending: false);
    }

    private void CheckFieldOrExpression(JsonElement value, string at, Context context)
    {
        if (value.ValueKind == JsonValueKind.Object)
            CheckExpression(value, at, context, condition: false, allowUpstream: false);
        else
            CheckField(value, at, context, descending: false);
    }

    private void CheckPick(JsonElement pick, string at, Context context)
    {
        switch (pick.ValueKind)
        {
            case JsonValueKind.Array:
                var index = 0;
                foreach (var field in pick.EnumerateArray())
                    CheckField(field, $"{at}[{index++}]", context, descending: false);
                break;
            case JsonValueKind.Object:
                foreach (var property in pick.EnumerateObject())
                    CheckFieldOrExpression(property.Value, at + "." + property.Name, context);
                break;
            default:
                CheckField(pick, at, context, descending: false);
                break;
        }
    }

    // A field name relative to the item of a data step.
    private void CheckField(JsonElement value, string at, Context context, bool descending)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            Add(ToolGraphPlanError.InvalidPlan, at, "A field name is a string, for example \"updated\".");
            return;
        }
        CheckFieldName(value.GetString()!, at, context, descending);
    }

    private void CheckFieldName(string text, string at, Context context, bool descending)
    {
        var field = descending && text.StartsWith('-') ? text[1..] : text;
        if (!ToolGraphPath.TryParseRelative(field, out var path, out var issue))
        {
            Add(issue!.Code, at, issue.Message);
            return;
        }
        if (context.Item is { } item)
            Walk(item, path!.Segments, field, string.Empty, at);
    }

    private void CheckShow(Node node)
    {
        if (node.Step.Show is not { } show || show.ValueKind is JsonValueKind.Null or JsonValueKind.True)
            return;
        var at = node.Path + ".show";
        if (show.ValueKind != JsonValueKind.Array)
        {
            Add(ToolGraphPlanError.InvalidPlan, at, "show is a list of paths of the result, or true for the whole result.");
            return;
        }
        var shape = ShapeOf(node);
        var index = 0;
        foreach (var element in show.EnumerateArray())
        {
            var where = $"{at}[{index++}]";
            if (element.ValueKind != JsonValueKind.String)
                Add(ToolGraphPlanError.InvalidPlan, where, "A show entry is a path of the result, for example \"status\".");
            else if (!ToolGraphPath.TryParseRelative(element.GetString()!, out var path, out var issue))
                Add(issue!.Code, where, issue.Message);
            else
                Walk(shape, path!.Segments, path.Text, string.Empty, where);
        }
    }

    private static JsonElement? Present(JsonElement? value) =>
        value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } present ? present : null;

    // ---- expressions and conditions (048 section 4.3, HPD Graph 010) ----

    private static readonly string[] UpstreamModes = ["oneSuccess", "allDone", "allDoneOneSuccess"];

    private static readonly JsonElement EmptyList = JsonDocument.Parse("[]").RootElement;

    /// <summary>
    /// Checks one expression position: <c>upstream</c> is taken out first (it is not an expression: alone or in a top-level
    /// <c>all</c> of a <c>when</c>, <c>invalid_plan</c> anywhere else), HPD Graph reads the rest and its registry checks
    /// operators, arity and options, a condition must return a boolean, and every reference is resolved.
    /// </summary>
    private void CheckExpression(JsonElement json, string at, Context context, bool condition, bool allowUpstream)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json.GetRawText());
        }
        catch (JsonException)
        {
            Add(ToolGraphPlanError.InvalidPlan, at, "Not a JSON value.");
            return;
        }
        node = StripUpstream(node, at, allowUpstream);
        using var document = JsonDocument.Parse(node?.ToJsonString() ?? "null");
        var element = document.RootElement;

        Expression expression;
        try
        {
            expression = ExpressionJson.Read(element);
        }
        catch (JsonException error)
        {
            AddReadError(error, at);
            return;
        }

        // Graph reads ${item...} only inside a list operator; in a plan, item is in scope by the step, and the resolver
        // below says whether it is. Checking the expression as the per-item operand of map keeps Graph's other checks.
        var wrapped = new OperatorExpression(ExpressionOperators.Map, [new LiteralExpression(EmptyList), expression]);
        const string Prefix = "$." + ExpressionOperators.Map + "[1]";
        var disabled = new List<(string Name, string At)>();
        FindDisabled(wrapped, "$", disabled);
        foreach (var (name, here) in disabled)
        {
            var where = here.StartsWith(Prefix, StringComparison.Ordinal) ? here[Prefix.Length..] : string.Empty;
            Add(ToolGraphPlanError.UnknownOperator, at + where, $"No operator or registered function is named '{name}'.",
                "That operator is not enabled for this agent; use the operators in the plan schema.");
        }
        foreach (var issue in _registry.Check(wrapped))
        {
            if (disabled.Exists(found => found.At == issue.At))
                continue;
            var where = issue.At.StartsWith(Prefix, StringComparison.Ordinal) ? issue.At[Prefix.Length..] : string.Empty;
            AddIssue(issue, at + where);
        }
        if (condition && (_registry.ResultType(expression) & ExpressionTypes.Boolean) == 0)
        {
            Add(ToolGraphPlanError.TypeMismatch, at,
                $"A condition returns true or false; this returns {DescribeTypes(_registry.ResultType(expression))}.",
                "Compare the value, for example {\"gt\":[\"${a.count}\", 5]}.");
        }
        ScanJson(element.Clone(), at, context);
    }

    // The operators of an expression that HPD Graph has but the agent's operator set does not enable, with Graph's issue paths.
    private void FindDisabled(Expression expression, string at, List<(string Name, string At)> found)
    {
        switch (expression)
        {
            case TextExpression text:
                for (var index = 0; index < text.Parts.Count; index++)
                    FindDisabled(text.Parts[index], $"{at}.text[{index}]", found);
                break;
            case OperatorExpression op:
                var here = $"{at}.{op.Operator}";
                if (_operators.IsDisabled(op.Operator))
                    found.Add((op.Operator, here));
                for (var index = 0; index < op.Arguments.Count; index++)
                    FindDisabled(op.Arguments[index], $"{here}[{index}]", found);
                break;
        }
    }

    // Replaces each upstream object with true, so Graph reads the rest; reports where upstream may not stand or is malformed.
    // Upstream may stand alone or in an all that is itself alone or inside such an all.
    private JsonNode? StripUpstream(JsonNode? node, string at, bool allowUpstream)
    {
        switch (node)
        {
            case JsonObject { Count: 1 } obj:
                var (key, value) = obj.First();
                if (key == "upstream")
                {
                    if (!allowUpstream)
                        Add(ToolGraphPlanError.InvalidPlan, at + ".upstream", "upstream can only be used in 'when', alone or inside a top-level all.");
                    else if (value is not JsonValue mode || !mode.TryGetValue<string>(out var name) || Array.IndexOf(UpstreamModes, name) < 0)
                        Add(ToolGraphPlanError.InvalidPlan, at + ".upstream", "upstream is oneSuccess, allDone or allDoneOneSuccess.");
                    return JsonValue.Create(true);
                }
                if (key == ExpressionJson.LiteralKey)
                    return node;
                if (value is JsonArray arguments)
                    StripEach(arguments, at + "." + key, allowUpstream && key == ExpressionOperators.All);
                else if (value is JsonObject)
                    obj[key] = StripUpstream(value, at + "." + key, allowUpstream: false);
                return node;
            case JsonArray list:
                StripEach(list, at, allowUpstream: false);
                return node;
            default:
                return node;
        }
    }

    private void StripEach(JsonArray list, string at, bool allowUpstream)
    {
        for (var index = 0; index < list.Count; index++)
        {
            var current = list[index];
            var replacement = StripUpstream(current, $"{at}[{index}]", allowUpstream);
            if (!ReferenceEquals(replacement, current))
                list[index] = replacement;
        }
    }

    // A reader error is a JsonException "$.path: detail", and its inner exception holds the Graph error code.
    private void AddReadError(JsonException error, string at)
    {
        var separator = error.Message.IndexOf(": ", StringComparison.Ordinal);
        var path = separator > 0 && error.Message[0] == '$' ? error.Message[1..separator] : string.Empty;
        var detail = error.InnerException is ExpressionException inner ? inner.Detail : separator > 0 ? error.Message[(separator + 2)..] : error.Message;
        var code = error.InnerException is ExpressionException { Code: ExpressionErrorCode.InvalidReference or ExpressionErrorCode.InvalidPath } coded
            ? coded.CodeName
            : ToolGraphPlanError.InvalidPlan;
        Add(code, at + path, detail);
    }

    private void AddIssue(ExpressionIssue issue, string at)
    {
        switch (issue.Code)
        {
            case ExpressionErrorCode.UnknownOperator:
                var name = issue.Message.Split('\'') is [_, var quoted, ..] ? quoted : issue.At;
                Add(ToolGraphPlanError.UnknownOperator, at, issue.Message, OperatorHint(name));
                break;
            case ExpressionErrorCode.Arity:
                Add(ToolGraphPlanError.Arity, at, issue.Message);
                break;
            case ExpressionErrorCode.TypeMismatch:
                Add(ToolGraphPlanError.TypeMismatch, at, issue.Message);
                break;
            case ExpressionErrorCode.LimitExceeded:
                Add(ToolGraphPlanError.LimitExceeded, at, issue.Message);
                break;
            case ExpressionErrorCode.InvalidPath:
                Add(ToolGraphPlanError.InvalidPath, at, issue.Message);
                break;
            default:
                Add(ToolGraphPlanError.InvalidPlan, at, issue.CodeName + ": " + issue.Message);
                break;
        }
    }

    // Close operator names, and for a key that is a path (an old shorthand) the form that compares it.
    private string? OperatorHint(string name)
    {
        var known = _operators.Descriptors().Select(static descriptor => descriptor.Name)
            .Concat(_registry.Functions.Select(static function => function.Descriptor.Name));
        var close = known.Where(candidate => EditDistance(name, candidate) <= (name.Length < 5 ? 1 : 2)).Take(3).ToList();
        var hints = new List<string>();
        if (close.Count != 0)
            hints.Add("Did you mean " + string.Join(", ", close.Select(static candidate => $"'{candidate}'")) + "?");
        if (ToolGraphPath.TryParse(name, out _, out _))
            hints.Add($"A path is read as \"${{{name}}}\" inside an operator: {{\"equals\":[\"${{{name}}}\", value]}}.");
        return hints.Count == 0 ? null : string.Join(" ", hints);
    }

    private static int EditDistance(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var column = 0; column <= right.Length; column++)
            previous[column] = column;
        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
            {
                var same = char.ToLowerInvariant(left[row - 1]) == char.ToLowerInvariant(right[column - 1]) ? 0 : 1;
                current[column] = Math.Min(Math.Min(current[column - 1] + 1, previous[column] + 1), previous[column - 1] + same);
            }
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }

    private static string DescribeTypes(ExpressionTypes types)
    {
        var names = Enum.GetValues<ExpressionTypes>()
            .Where(flag => flag is not (ExpressionTypes.None or ExpressionTypes.Any or ExpressionTypes.Value or ExpressionTypes.Ordered) && types.HasFlag(flag))
            .Select(static flag => flag == ExpressionTypes.DateTime ? "a date-time" : flag.ToString().ToLowerInvariant())
            .ToList();
        return names.Count == 0 ? "nothing" : string.Join(" or ", names);
    }

    // Literals, references and expressions inside raw JSON: every string is read for references.
    private void ScanJson(JsonElement value, string at, Context context)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                ScanString(value.GetString()!, at, context);
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var element in value.EnumerateArray())
                    ScanJson(element, $"{at}[{index++}]", context);
                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                    ScanJson(property.Value, at + "." + property.Name, context);
                break;
        }
    }

    private void ScanString(string text, string at, Context context)
    {
        if (!text.Contains("${", StringComparison.Ordinal))
            return;
        if (!ToolGraphString.TryParse(text, out var parsed, out var issue))
        {
            Add(issue!.Code, at, issue.Message);
            return;
        }
        var template = parsed is ToolGraphString.Template;
        foreach (var path in parsed!.Paths)
            Resolve(path, at, context, template);
    }

    // A reference: finds what its first name means, adds the dependency, and walks the rest against the shape.
    private ResultShape? Resolve(ToolGraphPath path, string at, Context context, bool template)
    {
        ResultShape? shape;
        var name = path.Scope;
        if (name == "item" && context.HasItem)
            shape = context.Item;
        else if (FindBinding(context.Node, name) is { } binding)
            shape = binding.Binding;
        else if (_ids.TryGetValue(name, out var target))
        {
            if (!(context.AllowSelf && target == context.Node))
                context.Node.Edges.Add(target);
            shape = ShapeOf(target);
        }
        else
        {
            Add(ToolGraphPlanError.UnknownStep, at, $"'{path.Text}' starts with '{name}', which is not a step id or an item name in scope here.",
                name == "item" ? "'item' is the current item inside each and inside data-step operands." : AvailableIds());
            return null;
        }
        if (shape is not { } known)
            return null;
        var walked = Walk(known, path.Segments, path.Text, path.Scope, at);
        if (template && walked is { Cursor: { } cursor } result && (result.PerItem || cursor.IsObject || cursor.IsArray))
            Add(ToolGraphPlanError.TypeMismatch, at, $"'{path.Text}' is an object or list and cannot be inserted into text.", "Pass it as a whole value instead.");
        return walked;
    }

    // The scope of an as name (or the default item) visible to a node: its ancestors and itself, never the each it binds.
    private static Node? FindBinding(Node node, string name)
    {
        for (var current = node; current is not null; current = current.Parent)
            if (current.Binds && current.AsName == name)
                return current;
        return null;
    }

    // Walks segments against a shape. The path "start" of a list of per-item results is an index. Null on error.
    private ResultShape? Walk(ResultShape shape, IReadOnlyList<ToolGraphPathSegment> segments, string text, string scope, string at)
    {
        if (segments.Count == 0)
            return shape;
        if (shape.Cursor is not { } cursor)
        {
            Add(ToolGraphPlanError.UnknownShape, at,
                $"'{text}' reads inside the result of a data or value step; only its whole value can be used here.");
            return null;
        }
        var prefix = scope;
        if (shape.PerItem)
        {
            if (segments[0].Index is not { } first || segments[0].Quoted)
            {
                Add(ToolGraphPlanError.InvalidPath, at, $"'{text}' is a list of results, one per item; select an item first, for example '{scope}[0]'.");
                return null;
            }
            prefix += "[" + first + "]";
            segments = segments.Skip(1).ToList();
        }
        var check = ToolGraphPathChecker.Check(cursor, segments, text, prefix);
        if (check.IsValid)
            return new ResultShape(check.Cursor, false);
        Add(check.Issue!.Code, at, check.Issue.Message);
        return null;
    }

    private string AvailableIds() => _ids.Count == 0
        ? "No step has an id; give the step an id to reference it."
        : "Available ids: " + string.Join(", ", _ids.Keys) + ".";

    // What a step's result looks like to a reference: a tool's declared return shape (a list of it for each); the last
    // step of a group; data, value and choose steps are not derived yet (null cursor).
    private ResultShape ShapeOf(Node node)
    {
        if (node.Shape is { } cached)
            return cached;
        var shape = node.Step switch
        {
            ToolStep when node.Tool is { } tool => new ResultShape(AIOutputContract.TryGet(tool, out var output) ? output.Cursor : SchemaCursor.Unknown, false),
            ToolStep => new ResultShape(SchemaCursor.Unknown, false),
            GroupStep when node.Children.Count != 0 => ShapeOf(node.Children[^1]),
            GroupStep => new ResultShape(SchemaCursor.Unknown, false),
            _ => new ResultShape(null, false)
        };
        if (node.Step is RunStep { Each: not null })
            shape = shape.PerItem ? new ResultShape(SchemaCursor.Unknown, false) : shape with { PerItem = shape.Cursor is not null };
        node.Shape = shape;
        return shape;
    }

    // ---- dependency cycles ----

    private void CheckCycles()
    {
        var state = new Dictionary<Node, int>();
        var stack = new List<Node>();
        var reported = new HashSet<string>(StringComparer.Ordinal);

        void Visit(Node node)
        {
            state[node] = 1;
            stack.Add(node);
            foreach (var target in node.Edges)
            {
                if (!state.TryGetValue(target, out var seen))
                    Visit(target);
                else if (seen == 1)
                {
                    var cycle = stack.Skip(stack.IndexOf(target)).ToList();
                    var names = cycle.Select(static member => member.Label).ToList();
                    if (reported.Add(string.Join("|", names.Order(StringComparer.Ordinal))))
                        Add(ToolGraphPlanError.DependencyCycle, cycle[0].Path,
                            "Steps depend on each other in a cycle: " + string.Join(" -> ", names.Append(names[0])) + ".",
                            "Remove one reference or 'after' so the steps can run in order.");
                }
            }
            stack.RemoveAt(stack.Count - 1);
            state[node] = 2;
        }

        foreach (var node in _nodes)
            if (!state.ContainsKey(node))
                Visit(node);
    }

    // ---- arguments written without references (048 section 6, check 4) ----

    private void CheckLiteralArguments(Node node)
    {
        var step = (ToolStep)node.Step;
        if (node.Tool is not { } tool)
            return;
        var args = step.Args is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } written ? written : EmptyObject;
        if (args.GetRawText().Contains("${", StringComparison.Ordinal))
            return;
        var at = node.Path + ".args";
        if (tool is HPDAIFunctionFactory.HPDAIFunction { CanonicalInputContract: { } contract, UsesInvocationEnvelope: false })
        {
            foreach (var error in contract.Bind(args).Errors)
                _errors.Add(BinderError(error, at, tool.Name));
        }
        else if (tool.JsonSchema.ValueKind == JsonValueKind.Object &&
                 !ToolGraphLiteralChecker.IsAssignable(args, SchemaCursor.Create(tool.JsonSchema), out var issue))
            Add(ToolGraphPlanError.TypeMismatch, at, issue!.Message);
    }

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;

    private static ToolGraphPlanError BinderError(ValidationError error, string? prefix, string? tool)
    {
        var property = error.Property ?? string.Empty;
        string path;
        if (prefix is null)
            path = property;
        else if (tool is null)
            path = property.StartsWith("steps", StringComparison.Ordinal) ? prefix + property["steps".Length..] : prefix;
        else
            path = property.Length == 0 ? prefix : property.StartsWith('[') ? prefix + property : prefix + "." + property;
        var code = tool is not null && error.ErrorCode is "invalid_json_kind" or "invalid_enum_value" or "invalid_const_value" or "invalid_number" or "invalid_string_value" or "null_not_allowed"
            ? ToolGraphPlanError.TypeMismatch
            : ToolGraphPlanError.InvalidPlan;
        var message = tool is null ? error.ErrorMessage : $"{tool}: {error.ErrorMessage}";
        var hint = error.AllowedValues is { Length: > 0 } allowed ? "Allowed: " + string.Join(", ", allowed) + "." : null;
        return new ToolGraphPlanError(code, path, message, hint);
    }

    // ---- excluded tools (048 9.9) and ceilings (048 section 6, check 7) ----

    private void CheckExcluded()
    {
        foreach (var node in _nodes)
            if (node.Step is ToolStep tool && _excluded.Contains(tool.Call))
                Add(ToolGraphPlanError.ExcludedTool, node.Path + ".call", $"'{tool.Call}' cannot be called inside a plan.",
                    "Call it on its own, outside the plan.");
    }

    private void CheckLimits(ToolGraphPlan plan)
    {
        if (_nodes.Count > _config.MaxSteps)
            Add(ToolGraphPlanError.LimitExceeded, "steps", $"The plan has {_nodes.Count} steps; at most {_config.MaxSteps} are allowed.", $"Use at most {_config.MaxSteps} steps.");
        CheckConcurrency(plan.MaxConcurrency, "maxConcurrency");
        CheckDuration(plan.Timeout, "timeout");
        foreach (var node in _nodes)
        {
            if (node.Step is not RunStep run)
                continue;
            CheckConcurrency(run.MaxConcurrency, node.Path + ".maxConcurrency");
            CheckDuration(run.Timeout, node.Path + ".timeout");
            CheckDuration(run.Repeat?.Delay, node.Path + ".repeat.delay", capped: false);
        }
    }

    private void CheckConcurrency(int? value, string at)
    {
        if (value is <= 0)
            Add(ToolGraphPlanError.InvalidPlan, at, "maxConcurrency must be at least 1.");
        else if (value > _config.MaxConcurrency)
            Add(ToolGraphPlanError.LimitExceeded, at, $"maxConcurrency {value} is above the limit of {_config.MaxConcurrency}.", $"Use at most {_config.MaxConcurrency}.");
    }

    private void CheckDuration(string? text, string at, bool capped = true)
    {
        if (text is null)
            return;
        if (!ToolGraphDuration.TryParse(text, out var value))
            Add(ToolGraphPlanError.InvalidPlan, at, $"'{text}' is not a duration.", "Write a number and a unit, for example \"500ms\", \"90s\", \"2m\" or \"1h\".");
        else if (capped && value > _config.Timeout)
            Add(ToolGraphPlanError.LimitExceeded, at, $"'{text}' is above the limit of {Format(_config.Timeout)}.", $"Use at most {Format(_config.Timeout)}.");
    }

    private static string Format(TimeSpan span) =>
        span.TotalSeconds % 60 == 0 && span.TotalSeconds >= 60 ? $"{span.TotalMinutes:0.##}m" : $"{span.TotalSeconds:0.###}s";

    // ---- types ----

    /// <summary>The shape of a value: a cursor into a declared schema (null for a derived shape not computed yet) and
    /// whether it is a list of per-item results of an <c>each</c> step.</summary>
    private readonly record struct ResultShape(SchemaCursor? Cursor, bool PerItem);

    /// <summary>Where a scan is: the step, whether data-step <c>item</c> is bound, and whether the step's own id may be read.</summary>
    private sealed record Context(Node Node, bool HasItem, ResultShape? Item, bool AllowSelf);

    private sealed class Node(Step step, string path, Node? parent)
    {
        public Step Step { get; } = step;
        public string Path { get; } = path;
        public Node? Parent { get; } = parent;
        public List<Node> Children { get; } = [];
        public HashSet<Node> Edges { get; } = [];
        public AIFunction? Tool { get; set; }
        public ResultShape? Shape { get; set; }

        /// <summary>Whether this step binds the current item of its <c>each</c> to <see cref="AsName"/>.</summary>
        public bool Binds { get; set; }

        /// <summary>The item shape, null when nothing is known to check item paths against.</summary>
        public ResultShape? Binding { get; set; }

        public string AsName => (Step as RunStep)?.As ?? "item";
        public string Label => Step.Id ?? Path;
    }
}
