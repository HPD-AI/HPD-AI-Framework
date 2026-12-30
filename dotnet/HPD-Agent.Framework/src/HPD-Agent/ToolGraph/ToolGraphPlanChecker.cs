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
/// expression, <c>upstream</c>. The checker then walks the expression itself with the operator descriptors: a reference
/// operand's type comes from the shape it reads (a JSON schema type mapped to <see cref="ExpressionTypes"/>) and is checked
/// against the operand type of its position, <c>item</c> is the element of the list operand at the positions evaluated per
/// item, and field positions take field names relative to that item. Data and value steps have derived result shapes
/// (<see cref="ToolGraphShapes"/>), so paths into them are checked too; what cannot be derived stays unknown (whole value
/// only). A nullable value is a value (048 4.7): it is not reported at an operand that does not take null. Not checked
/// yet: arguments that contain references against the tool's input types (validated when they are bound).
/// </remarks>
internal sealed class ToolGraphPlanChecker
{
    /// <summary>The functions no plan may call (048 section 9.9); a host adds its own names.</summary>
    public static IReadOnlySet<string> DefaultExcluded { get; } = new HashSet<string>(StringComparer.Ordinal) { "execute_tool_graph", "Parent" };

    private readonly IToolGraphCatalog _catalog;
    private readonly ToolGraphSettings _config;
    private readonly IReadOnlySet<string> _excluded;
    private readonly ExpressionRegistry _registry;
    private readonly ToolGraphOperatorSet _operators;
    private readonly List<ToolGraphPlanError> _errors = [];
    private readonly List<ToolGraphFix> _fixes = [];
    private readonly List<Node> _nodes = [];
    private int _quiet;
    private readonly Dictionary<string, Node> _ids = new(StringComparer.Ordinal);

    private ToolGraphPlanChecker(IToolGraphCatalog catalog, ToolGraphSettings config, IReadOnlySet<string> excluded, ExpressionRegistry registry, ToolGraphOperatorSet operators)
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
        JsonElement plan, IToolGraphCatalog catalog, ToolGraphSettings config, IReadOnlySet<string> excluded, ExpressionRegistry? registry = null,
        ToolGraphOperatorSet operators = default) =>
        Analyze(plan, catalog, config, excluded, registry, operators).Errors;

    /// <summary>Checks a plan and also returns the fixes the checker can offer (a bare field name that should read the item).</summary>
    public static (IReadOnlyList<ToolGraphPlanError> Errors, IReadOnlyList<ToolGraphFix> Fixes) Analyze(
        JsonElement plan, IToolGraphCatalog catalog, ToolGraphSettings config, IReadOnlySet<string> excluded, ExpressionRegistry? registry = null,
        ToolGraphOperatorSet operators = default)
    {
        var bound = ToolGraphPlan.AIContract.Bind(plan);
        if (bound.Errors.Count != 0 || bound.Value is not ToolGraphPlan model)
            return (bound.Errors.Select(static error => BinderError(error, null, null)).ToList(), []);
        return Analyze(model, catalog, config, excluded, registry, operators);
    }

    /// <summary>Checks a bound plan.</summary>
    public static IReadOnlyList<ToolGraphPlanError> Check(
        ToolGraphPlan plan, IToolGraphCatalog catalog, ToolGraphSettings config, IReadOnlySet<string> excluded, ExpressionRegistry? registry = null,
        ToolGraphOperatorSet operators = default) =>
        Analyze(plan, catalog, config, excluded, registry, operators).Errors;

    private static (IReadOnlyList<ToolGraphPlanError> Errors, IReadOnlyList<ToolGraphFix> Fixes) Analyze(
        ToolGraphPlan plan, IToolGraphCatalog catalog, ToolGraphSettings config, IReadOnlySet<string> excluded, ExpressionRegistry? registry,
        ToolGraphOperatorSet operators)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(excluded);
        var checker = new ToolGraphPlanChecker(catalog, config, excluded, registry ?? ExpressionRegistry.BuiltIn, operators);
        checker.Run(plan);
        return (checker._errors, checker._fixes);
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

    // A step's shape is derived with reporting off (_quiet): its own check reports the errors once.
    private void Add(string code, string path, string message, string? hint = null)
    {
        if (_quiet == 0)
            _errors.Add(new ToolGraphPlanError(code, path, message, hint));
    }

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
            node.Binding = EachItem(each, node.Path + ".each", context);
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
            ScanJson(args, node.Path + ".args", context, IsUnwrapped(node, args) ? null : ArgumentsOf(node));
    }

    // A tool that takes one object (its only argument) called with that object's fields directly in args: said once, with the fix.
    private bool IsUnwrapped(Node node, JsonElement args)
    {
        if (ArgumentsOf(node) is not { IsUnknown: false, PropertyNames: [var only] } arguments || arguments.Property(only) is not { IsUnknown: false, IsObject: true } inner)
            return false;
        if (args.ValueKind != JsonValueKind.Object || args.TryGetProperty(only, out _) || !args.EnumerateObject().Any(property => inner.Property(property.Name) is not null))
            return false;
        var at = node.Path + ".args";
        node.Unwrapped = true;
        Add(ToolGraphPlanError.InvalidPlan, at, $"{node.Tool!.Name} takes one argument, '{only}'; its fields are written directly in args.", $"Write \"args\": {{\"{only}\": {{...}}}}.");
        _fixes.Add(new ToolGraphWrapFix(at, only));
        return true;
    }

    // The shape of an item of each: of the list a reference reads, or of the values written there.
    private ResultShape? EachItem(JsonElement each, string at, Context context)
    {
        switch (each.ValueKind)
        {
            case JsonValueKind.String:
                var text = each.GetString()!;
                return Source(text, at, context) is { } source ? ItemOf(source, at, text, listRequired: false) : null;
            case JsonValueKind.Array when each.GetRawText().Contains("${", StringComparison.Ordinal):
                Add(ToolGraphPlanError.InvalidPlan, at, "A list written in 'each' holds plain values, not references.",
                    "Join lists of earlier steps in a data step (\"from\": [\"${a}\", \"${b}\"]), or build the list in a value step (\"value\": [\"${a.id}\", 3]), and use \"${that_step}\" here.");
                return null;
            case JsonValueKind.Array:
                return new ResultShape(ToolGraphShapes.Of(ToolGraphShapes.OfValues(each.EnumerateArray())), false);
            default:
                Add(ToolGraphPlanError.InvalidPlan, at, "'each' is a reference to a list, such as \"${open.items}\", or a list of values, such as [3, 17].");
                return null;
        }
    }

    // The input schema of a plan step's tool, where an argument's type is read from (null: not known, nothing is checked against it).
    private static SchemaCursor? ArgumentsOf(Node node) =>
        node.Tool is { } tool && tool is not HPDAIFunctionFactory.HPDAIFunction { UsesInvocationEnvelope: true } && tool.JsonSchema.ValueKind == JsonValueKind.Object
            ? SchemaCursor.Create(tool.JsonSchema)
            : null;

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

    private void CheckData(Node node, DataStep data) => AnalyzeData(node, data);

    // Checks a data step and derives its result shape (048 4.4, 4.7). The operations apply in a fixed order, and each one reads
    // the item shape the one before it left: pick changes the item, flatten changes it again, an aggregate ends the list.
    private ResultShape AnalyzeData(Node node, DataStep data)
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

        var bounds = new List<ResultShape?>();
        for (var index = 0; index < sources.Count; index++)
        {
            var where = data.From.ValueKind == JsonValueKind.Array ? $"{at}.from[{index}]" : at + ".from";
            bounds.Add(sources[index] is { } source ? ItemOf(source, where, "from", listRequired: true) : null);
        }

        // One source: its item. Several are concatenated: their items when they all agree, else unchecked.
        ResultShape? current = null;
        if (bounds.Count == 1)
            current = bounds[0];
        else if (bounds.Count > 1 && bounds.All(static bound => bound is { Cursor: { IsUnknown: false } }) &&
                 bounds.Skip(1).All(bound => ToolGraphShapes.Same(bounds[0]!.Value.Cursor!, bound!.Value.Cursor!)))
            current = bounds[0];

        var stage = context with { HasItem = true, Item = current };
        if (Present(data.Filter) is { } filter)
            CheckExpression(filter, at + ".filter", stage, condition: true, allowUpstream: false);
        if (data.Distinct is { } distinct)
            CheckFlag(distinct, at + ".distinct", stage);
        if (data.Sort is { } sort)
        {
            if (sort.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var key in sort.EnumerateArray())
                    CheckSortKey(key, $"{at}.sort[{index++}]", stage);
            }
            else
                CheckSortKey(sort, at + ".sort", stage);
        }
        if (data.Skip is < 0)
            Add(ToolGraphPlanError.InvalidPlan, at + ".skip", "skip cannot be negative.");
        if (data.Take is < 0)
            Add(ToolGraphPlanError.InvalidPlan, at + ".take", "take cannot be negative.");
        if (data.Pick is { } pick)
        {
            current = AnalyzePick(pick, at + ".pick", stage);
            stage = context with { HasItem = true, Item = current };
        }
        if (data.Flatten is { } flatten)
        {
            current = AnalyzeFlatten(flatten, at + ".flatten", stage);
            stage = context with { HasItem = true, Item = current };
        }

        var aggregates = new List<string>();
        ResultShape? result = null;
        if (data.Group is { } group)
        {
            aggregates.Add("group");
            var key = CheckFieldName(group, at + ".group", stage, descending: false);
            result = new ResultShape(ToolGraphShapes.ListOf(ToolGraphShapes.ObjectSchema(
            [
                KeyValuePair.Create("key", SchemaOf(key)),
                KeyValuePair.Create("items", SchemaOf(ListShape(current)))
            ])), false);
        }
        foreach (var (name, value) in new[] { ("count", data.Count), ("sum", data.Sum), ("avg", data.Avg), ("min", data.Min), ("max", data.Max) })
        {
            if (value is not { } aggregate)
                continue;
            aggregates.Add(name);
            if (name == "count")
            {
                if (aggregate.ValueKind != JsonValueKind.True)
                    Add(ToolGraphPlanError.InvalidPlan, at + ".count", "count must be true.");
                result = new ResultShape(ToolGraphShapes.Scalar("integer"), false);
            }
            else
            {
                var read = CheckFieldOrExpression(aggregate, $"{at}.{name}", stage);
                result = name is "min" or "max" ? read ?? new ResultShape(SchemaCursor.Unknown, false) : new ResultShape(ToolGraphShapes.Scalar("number"), false);
            }
        }
        if (aggregates.Count > 1)
            Add(ToolGraphPlanError.InvalidPlan, at + "." + aggregates[1], $"A data step takes at most one of group, count, sum, avg, min, max; this one has {string.Join(", ", aggregates)}.");
        return result ?? ListShape(current);
    }

    // A list of the item shape; the items are unknown when the item is not known.
    private static ResultShape ListShape(ResultShape? item) =>
        new(ToolGraphShapes.ListOf(item is { Cursor: { IsUnknown: false } cursor } ? cursor.ToSchema() : null), false);

    // The schema of a shape to embed in a derived one; {} (unknown) for a shape that is not known.
    private static JsonNode SchemaOf(ResultShape? shape) => shape switch
    {
        { Cursor: { } cursor, PerItem: true } => ToolGraphShapes.ListOf(cursor.IsUnknown ? null : cursor.ToSchema()).ToSchema(),
        { Cursor: { } cursor } => cursor.ToSchema(),
        _ => new JsonObject()
    };

    private ResultShape ShapeFromTyped(Typed typed) =>
        typed.Shape is { Cursor: not null } shape && !shape.Cursor!.IsUnknown
            ? shape
            : new ResultShape(ToolGraphShapes.Of(ToolGraphShapes.FromTypes(typed.Types)), false);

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

    // The item shape of a list operand, without reporting (the operand's own type check reports a non-list); null = unchecked.
    private static ResultShape? ElementOf(ResultShape? list)
    {
        if (list is not { Cursor: { } cursor } shape)
            return null;
        if (shape.PerItem)
            return new ResultShape(cursor, false);
        if (cursor.IsUnknown)
            return new ResultShape(SchemaCursor.Unknown, false);
        return cursor.IsArray ? new ResultShape(cursor.Items() ?? SchemaCursor.Unknown, false) : null;
    }

    private void CheckFlag(JsonElement value, string at, Context context)
    {
        if (value.ValueKind == JsonValueKind.True)
            return;
        CheckField(value, at, context, descending: false);
    }

    // A sort key: a field name ("-field" is descending), or an expression over item such as {"desc": "field"}.
    private void CheckSortKey(JsonElement key, string at, Context context)
    {
        if (key.ValueKind == JsonValueKind.Object)
            CheckExpression(key, at, context, condition: false, allowUpstream: false);
        else
            CheckField(key, at, context, descending: true);
    }

    private ResultShape? CheckFieldOrExpression(JsonElement value, string at, Context context) =>
        value.ValueKind == JsonValueKind.Object
            ? CheckExpression(value, at, context, condition: false, allowUpstream: false) is { } typed ? ShapeFromTyped(typed) : null
            : CheckField(value, at, context, descending: false);

    // pick: a list of paths keeps those fields (nested paths keep their nesting), one path returns that field's values, an object
    // renames or computes. Returns the item shape after the pick; null when it cannot be known.
    private ResultShape? AnalyzePick(JsonElement pick, string at, Context context)
    {
        switch (pick.ValueKind)
        {
            case JsonValueKind.Array:
                var properties = new JsonObject();
                var index = 0;
                foreach (var field in pick.EnumerateArray())
                {
                    var where = $"{at}[{index++}]";
                    var shape = CheckField(field, where, context, descending: false);
                    if (field.ValueKind == JsonValueKind.String)
                        AddPicked(properties, field.GetString()!, SchemaOf(shape));
                }
                return new ResultShape(ToolGraphShapes.Of(new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false }), false);
            case JsonValueKind.Object:
                var renamed = new List<KeyValuePair<string, JsonNode>>();
                foreach (var property in pick.EnumerateObject())
                    renamed.Add(KeyValuePair.Create(property.Name, SchemaOf(CheckFieldOrExpression(property.Value, at + "." + property.Name, context))));
                return new ResultShape(ToolGraphShapes.ObjectOf(renamed), false);
            default:
                return CheckField(pick, at, context, descending: false);
        }
    }

    // Adds a picked path to an object schema, keeping its nesting as pick (and show) do: "b.c" is { b: { c } }, and an index is a key
    // under its list: "items.0.id" is { items: { "0": { id } } }.
    private static void AddPicked(JsonObject properties, string text, JsonNode leaf)
    {
        if (!ToolGraphPath.TryParseRelative(text, out var path, out _) || path!.Segments.Count == 0)
        {
            properties[text] = leaf;
            return;
        }
        static string KeyOf(ToolGraphPathSegment segment) => segment.Name ?? segment.Index!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var current = properties;
        for (var index = 0; index < path.Segments.Count - 1; index++)
        {
            var name = KeyOf(path.Segments[index]);
            if (current[name] is not JsonObject { } child || child["properties"] is not JsonObject inner)
            {
                inner = [];
                current[name] = new JsonObject { ["type"] = "object", ["properties"] = inner, ["additionalProperties"] = false };
            }
            current = inner;
        }
        current[KeyOf(path.Segments[^1])] = leaf;
    }

    // flatten: true makes the item lists into their items; a field makes the items of the list at that field.
    private ResultShape? AnalyzeFlatten(JsonElement flatten, string at, Context context)
    {
        if (flatten.ValueKind == JsonValueKind.True)
        {
            if (context.Item is { Cursor: { IsUnknown: false } itemCursor } && !itemCursor.IsArray)
                Add(ToolGraphPlanError.TypeMismatch, at, $"flatten needs items that are lists; the items are {ToolGraphLiteralChecker.Describe(itemCursor)}.");
            return ElementOf(context.Item);
        }
        var field = CheckField(flatten, at, context, descending: false);
        if (field is { PerItem: false, Cursor: { IsUnknown: false } cursor } && !cursor.IsArray)
            Add(ToolGraphPlanError.TypeMismatch, at, $"flatten needs the list at '{flatten.GetString()}'; it is {ToolGraphLiteralChecker.Describe(cursor)}.");
        return ElementOf(field);
    }

    // A field name relative to the item of a data step; its shape.
    private ResultShape? CheckField(JsonElement value, string at, Context context, bool descending)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            Add(ToolGraphPlanError.InvalidPlan, at, "A field name is a string, for example \"updated\".");
            return null;
        }
        return CheckFieldName(value.GetString()!, at, context, descending);
    }

    private ResultShape? CheckFieldName(string text, string at, Context context, bool descending)
    {
        var field = descending && text.StartsWith('-') ? text[1..] : text;
        if (!ToolGraphPath.TryParseRelative(field, out var path, out var issue))
        {
            Add(issue!.Code, at, issue.Message);
            return null;
        }
        return context.Item is { } item ? Walk(item, path!.Segments, field, string.Empty, at) : null;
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
        // On a list (an each step's results, a list result) the paths select fields of each item, like pick.
        var shape = ShapeOf(node);
        if (ElementOf(shape) is { } item)
            shape = item;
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
    /// operators, arity and options, then the checker walks it: references are resolved, reference operands are typed against
    /// their position, and a condition must be able to return a boolean. Returns what the expression produces, null when it
    /// could not be read.
    /// </summary>
    private Typed? CheckExpression(JsonElement json, string at, Context context, bool condition, bool allowUpstream)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json.GetRawText());
        }
        catch (JsonException)
        {
            Add(ToolGraphPlanError.InvalidPlan, at, "Not a JSON value.");
            return null;
        }
        node = StripUpstream(node, at, allowUpstream);

        Expression expression;
        try
        {
            expression = ExpressionJson.Read(node);
        }
        catch (JsonException error)
        {
            AddReadError(error, at);
            return null;
        }

        // A plan scopes item by the step; the walk below says whether it is in scope.
        var disabled = new List<(string Name, string At)>();
        FindDisabled(expression, "$", disabled);
        foreach (var (name, here) in disabled)
        {
            Add(ToolGraphPlanError.UnknownOperator, at + here["$".Length..], $"No operator or registered function is named '{name}'.",
                "That operator is not enabled for this agent; use the operators in the plan schema.");
        }
        foreach (var issue in _registry.Check(expression, inItem: true))
        {
            if (disabled.Exists(found => found.At == issue.At))
                continue;
            AddIssue(issue, at + issue.At["$".Length..], node);
        }

        var typed = WalkExpression(expression, at, context);
        if (condition && (typed.Types & ExpressionTypes.Boolean) == 0)
        {
            Add(ToolGraphPlanError.TypeMismatch, at,
                $"A condition returns true or false; this returns {DescribeTypes(typed.Types)}.",
                "Compare the value, for example {\"gt\":[\"${a.count}\", 5]}.");
        }
        return typed;
    }

    // What an expression produces: the types it may have, and the shape when it is a reference.
    private readonly record struct Typed(ExpressionTypes Types, ResultShape? Shape);

    private static ExpressionTypes TypesOf(ResultShape? shape) => shape switch
    {
        { PerItem: true } => ExpressionTypes.List,
        { Cursor: { } cursor } => cursor.Types,
        _ => ExpressionTypes.Any
    };

    // Walks an expression with the operator descriptors (HPD Graph has no hook for the types of paths): references are
    // resolved against their shape, a reference operand is checked against the type of its position, item is the element of the
    // list operand at the positions evaluated per item, and field positions take field names relative to that item.
    private Typed WalkExpression(Expression expression, string at, Context context)
    {
        switch (expression)
        {
            case LiteralExpression literal:
                return new(_registry.ResultType(literal), null);
            case TextExpression text:
                foreach (var part in text.Parts.Where(static part => part is PathExpression or ItemExpression))
                    ResolveReference(part, at, context, template: true);
                return new(ExpressionTypes.Text, null);
            case PathExpression or ItemExpression:
                var shape = ResolveReference(expression, at, context, template: false);
                return new(TypesOf(shape), shape);
            case OperatorExpression op:
                return WalkOperator(op, at, context);
            default:
                return new(ExpressionTypes.Any, null);
        }
    }

    private ResultShape? ResolveReference(Expression reference, string at, Context context, bool template) =>
        Resolve(ToolGraphPath.FromReference(ExpressionReference.Collect(reference)[0]), at, context, template);

    private Typed WalkOperator(OperatorExpression op, string at, Context context)
    {
        var descriptor = _registry.Find(op.Operator);
        // A list written as a bare array is located by the array's own indexes, as Graph's issue paths are: $.in[1][0].
        var here = op.WrittenAsArray ? at : $"{at}.{op.Operator}";
        var typedArguments = new List<Typed>();
        var contexts = new List<Context>();
        for (var index = 0; index < op.Arguments.Count; index++)
        {
            var argument = op.Arguments[index];
            var where = $"{here}[{index}]";
            var inner = context;
            ResultShape? itemShape = null;
            if (descriptor?.IsPerItem(index) == true)
            {
                // The list the position reads items of is the first operand; the first operand itself is per item inside an operator
                // that already has an item (desc inside a sort key).
                itemShape = index == 0 ? (context.HasItem ? context.Item : null) : ElementOf(typedArguments[0].Shape);
                inner = context with { HasItem = true, Item = itemShape };
            }
            contexts.Add(inner);

            var field = descriptor?.FieldShape(index) ?? FieldShapes.None;
            if (field != FieldShapes.None && CheckFieldOperand(argument, field, descriptor!.IsPerItem(index) ? itemShape : typedArguments.Count != 0 ? typedArguments[0].Shape : null, where))
            {
                typedArguments.Add(new(ExpressionTypes.Any, null));
                continue;
            }

            var typed = WalkExpression(argument, where, inner);
            typedArguments.Add(typed);
            if (descriptor is not null && argument is PathExpression or ItemExpression)
            {
                var expected = descriptor.OperandType(index);
                if ((typed.Types & expected) == 0)
                {
                    var written = ExpressionJson.Reference(argument);
                    Add(ToolGraphPlanError.TypeMismatch, where,
                        $"'{descriptor.Name}' takes {DescribeTypes(expected)} there; '{written[2..^1]}' is {DescribeTypes(typed.Types)}.",
                        "Use a value of the type the operator takes, or another operator.");
                }
            }
        }
        if (descriptor is not null)
        {
            CheckComparedKinds(op, descriptor, here, typedArguments);
            if (op.Operator != ExpressionOperators.List)
                SuggestItemFields(op, descriptor, here, typedArguments, contexts);
        }
        return new(descriptor?.Result ?? ExpressionTypes.Any, null);
    }

    // Comparisons take operands of one type (Graph checks literals against each other; here the types of references join in).
    private void CheckComparedKinds(OperatorExpression op, OperatorDescriptor descriptor, string here, List<Typed> typed)
    {
        if (descriptor.Category != OperatorCategory.Comparison || descriptor.Operands.Count != 1 ||
            descriptor.Operands[0] is not (ExpressionTypes.Value or ExpressionTypes.Ordered))
            return;
        var kinds = new List<ExpressionTypes>();
        var involvesReference = false;
        for (var index = 0; index < typed.Count; index++)
        {
            var known = typed[index].Types & ~ExpressionTypes.Null;
            if (known == ExpressionTypes.None || (known & (known - 1)) != 0 || op.Arguments[index] is OperatorExpression)
                continue;
            kinds.Add(known);
            involvesReference |= op.Arguments[index] is PathExpression or ItemExpression;
        }
        if (involvesReference && kinds.Distinct().Count() > 1)
        {
            Add(ToolGraphPlanError.TypeMismatch, here,
                $"'{descriptor.Name}' compares {string.Join(" with ", kinds.Distinct().Select(DescribeTypes))}.",
                "Compare values of one type.");
        }
    }

    // A field position takes a field name (or a list of them, or an object of new names to them) relative to the item shape; true
    // when the operand was read that way (it is then not an expression to resolve).
    private bool CheckFieldOperand(Expression argument, FieldShapes shapes, ResultShape? relativeTo, string at)
    {
        var paths = new List<string>();
        switch (argument)
        {
            case LiteralExpression { Value.ValueKind: JsonValueKind.String } text:
                paths.Add(text.Value.GetString()!);
                break;
            case LiteralExpression { Value.ValueKind: JsonValueKind.Array } list when shapes.HasFlag(FieldShapes.PathList):
                paths.AddRange(list.Value.EnumerateArray().Where(static element => element.ValueKind == JsonValueKind.String).Select(static element => element.GetString()!));
                break;
            case OperatorExpression { Operator: ExpressionOperators.List } list when shapes.HasFlag(FieldShapes.PathList):
                paths.AddRange(list.Arguments.OfType<LiteralExpression>().Where(static literal => literal.Value.ValueKind == JsonValueKind.String).Select(static literal => literal.Value.GetString()!));
                break;
            case LiteralExpression { Value.ValueKind: JsonValueKind.Object } renames when shapes.HasFlag(FieldShapes.Renames):
                paths.AddRange(renames.Value.EnumerateObject().Where(static pair => pair.Value.ValueKind == JsonValueKind.String).Select(static pair => pair.Value.GetString()!));
                break;
            case OperatorExpression { Operator: ExpressionOperators.Object } renames when shapes.HasFlag(FieldShapes.Renames):
                paths.AddRange(renames.Arguments.Where((_, index) => index % 2 == 1).OfType<LiteralExpression>()
                    .Where(static literal => literal.Value.ValueKind == JsonValueKind.String).Select(static literal => literal.Value.GetString()!));
                break;
            default:
                return false;
        }
        foreach (var text in paths)
        {
            // A path that does not parse is reported by Graph's check.
            if (relativeTo is { } shape && ToolGraphPath.TryParseRelative(text, out var path, out _))
                Walk(shape, path!.Segments, text, string.Empty, at);
        }
        return true;
    }

    // 048 8.3: a bare field name used as an operand inside an item context, where text is not what the operator takes, is the item's
    // field: offer "${item.name}". Only offered for names that are fields of the item; the validator applies it only when the
    // corrected plan checks clean.
    private void SuggestItemFields(OperatorExpression op, OperatorDescriptor descriptor, string here, List<Typed> typed, List<Context> contexts)
    {
        if (_quiet != 0)
            return;
        for (var index = 0; index < op.Arguments.Count; index++)
        {
            if (op.Arguments[index] is not LiteralExpression { Value.ValueKind: JsonValueKind.String } literal || descriptor.IsField(index) ||
                contexts[index] is not { HasItem: true, Item.Cursor: { IsUnknown: false } item })
                continue;
            var text = literal.Value.GetString()!;
            if (text.Length == 0 || text.Any(static c => !(char.IsLetterOrDigit(c) || c is '_' or '.' or '-')) || !char.IsLetter(text[0]) && text[0] != '_' ||
                !ToolGraphPath.TryParseRelative(text, out var path, out _) ||
                !ToolGraphPathChecker.Walk(item, path!.Segments, text, string.Empty).IsValid)
                continue;
            var takesText = (descriptor.OperandType(index) & ExpressionTypes.Text) != 0;
            var others = typed.Where((_, other) => other != index).Select(static argument => argument.Types).ToList();
            var disagrees = descriptor.Category == OperatorCategory.Comparison &&
                others.Any(static types => types != ExpressionTypes.Any && (types & ExpressionTypes.Text) == 0);
            if (!takesText || disagrees)
                _fixes.Add(new ToolGraphFieldFix($"{here}[{index}]", text, "${item." + text + "}"));
        }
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
                var here = op.WrittenAsArray ? at : $"{at}.{op.Operator}";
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

    private void AddIssue(ExpressionIssue issue, string at, JsonNode? written)
    {
        switch (issue.Code)
        {
            case ExpressionErrorCode.UnknownOperator:
                Add(ToolGraphPlanError.UnknownOperator, at, issue.Message, OperatorHint(issue.Operator ?? issue.At, written));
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
    private string? OperatorHint(string name, JsonNode? written)
    {
        var known = _operators.Descriptors().Select(static descriptor => descriptor.Name)
            .Concat(_registry.Functions.Select(static function => function.Descriptor.Name));
        var close = known.Where(candidate => EditDistance(name, candidate) <= (name.Length < 5 ? 1 : 2)).Take(3).ToList();
        var hints = new List<string>();
        if (close.Count != 0)
            hints.Add("Did you mean " + string.Join(", ", close.Select(static candidate => $"'{candidate}'")) + "?");
        if (ToolGraphPath.TryParse(name, out _, out _))
            hints.Add($"A path is read as \"${{{name}}}\" inside an operator: {{\"equals\":[\"${{{name}}}\", value]}}.");
        // {"status": "failed"} written as data: an object whose only key is not an operator and whose value is not a list of arguments.
        if (FindObjectWrittenAsData(written, name) is { } data)
        {
            var text = data.ToJsonString();
            hints.Add($"If this object is data, not an operator call, write it as a literal: {{\"literal\": {(text.Length > 60 ? "{...}" : text)}}}.");
        }
        return hints.Count == 0 ? null : string.Join(" ", hints);
    }

    // The first object in the written expression that has only the key `name`, with a value that is not an array.
    private static JsonObject? FindObjectWrittenAsData(JsonNode? node, string name)
    {
        switch (node)
        {
            case JsonObject { Count: 1 } single when single.TryGetPropertyValue(name, out var value) && value is not JsonArray:
                return single;
            case JsonObject other:
                foreach (var property in other)
                    if (FindObjectWrittenAsData(property.Value, name) is { } found)
                        return found;
                return null;
            case JsonArray array:
                foreach (var item in array)
                    if (FindObjectWrittenAsData(item, name) is { } found)
                        return found;
                return null;
            default:
                return null;
        }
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

    // Literals, references and expressions inside raw JSON: every string is read for references. In a tool's arguments, `expected` is
    // the schema position the value is written at, which a reference is checked against (048 section 6, check 4).
    private void ScanJson(JsonElement value, string at, Context context, SchemaCursor? expected = null)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                ScanString(value.GetString()!, at, context, expected);
                break;
            case JsonValueKind.Array:
                var index = 0;
                var items = expected?.Items();
                foreach (var element in value.EnumerateArray())
                    ScanJson(element, $"{at}[{index++}]", context, items);
                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                    ScanJson(property.Value, at + "." + property.Name, context, expected?.Property(property.Name));
                break;
        }
    }

    private void ScanString(string text, string at, Context context, SchemaCursor? expected)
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
        {
            var shape = Resolve(path, at, context, template);
            if (expected is not null && !template)
                CheckReferenceFits(path, shape, expected, at);
        }
        if (expected is not null && template)
            CheckTextFits(text, expected, at);
    }

    // A whole-value reference must fit the argument's type: both types must be known and share no kind (048 section 6, check 4).
    // Conservative: integer and number are one kind (a number may be whole), null is ignored (the value may not be null), a value of
    // unknown shape or an argument of unknown type fits, and lists and objects are compared by kind only.
    private void CheckReferenceFits(ToolGraphPath path, ResultShape? shape, SchemaCursor expected, string at)
    {
        if (shape is not { } known)
            return;
        ExpressionTypes found;
        string describe;
        if (known.PerItem)
        {
            found = ExpressionTypes.List;
            describe = "a list of results, one per item";
        }
        else if (known.Cursor is { IsUnknown: false } cursor)
        {
            found = cursor.Types;
            describe = ToolGraphLiteralChecker.Describe(cursor);
        }
        else
            return;
        if (!Mismatches(found, expected))
            return;
        var type = ToolGraphLiteralChecker.Describe(expected);
        Add(ToolGraphPlanError.TypeMismatch, at, $"'${{{path.Text}}}' is {describe}, but {type} is expected here.", $"Expected: {type}.");
    }

    // Text with references is a string.
    private void CheckTextFits(string text, SchemaCursor expected, string at)
    {
        if (!Mismatches(ExpressionTypes.Text, expected))
            return;
        var type = ToolGraphLiteralChecker.Describe(expected);
        Add(ToolGraphPlanError.TypeMismatch, at, $"The text '{text}' is a string, but {type} is expected here.", $"Expected: {type}.");
    }

    private static bool Mismatches(ExpressionTypes found, SchemaCursor expected)
    {
        if (expected.IsUnknown)
            return false;
        var accepts = expected.Types & ~ExpressionTypes.Null;
        found &= ~ExpressionTypes.Null;
        if (accepts == ExpressionTypes.None || found == ExpressionTypes.None)
            return false;
        // Several kinds at either end (a union, or "any") fit when one of them does.
        return (accepts & found) == ExpressionTypes.None;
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

    // What a step's result looks like to a reference: a tool's declared return shape (a list of it for each); the last step of a
    // group; a data or value step's derived shape (048 4.7); a choose step has no result of its own (unknown: whole value only).
    // The steps inside a branch have their own shapes, read by their own ids.
    private ResultShape ShapeOf(Node node)
    {
        if (node.Shape is { } cached)
            return cached;
        var unknown = new ResultShape(SchemaCursor.Unknown, false);
        if (node.Computing)
            return unknown;
        node.Computing = true;
        try
        {
            var shape = node.Step switch
            {
                ToolStep when node.Tool is { } tool => new ResultShape(AIOutputContract.TryGet(tool, out var output) ? output.Cursor : SchemaCursor.Unknown, false),
                GroupStep when node.Children.Count != 0 => ShapeOf(node.Children[^1]),
                DataStep data => Quietly(() => AnalyzeData(node, data)),
                ValueStep value => Quietly(() => AnalyzeValue(node, value)),
                _ => unknown
            };
            // A step that failed with onError continue is read as {"error": {"code", "message"}} (048 4.5): either shape.
            if (node.Step is ToolStep { OnError: { ValueKind: JsonValueKind.String } mode } && mode.GetString() == "continue" &&
                shape.Cursor is { IsUnknown: false } known)
            {
                var error = ToolGraphShapes.ObjectSchema(
                [
                    KeyValuePair.Create("error", (JsonNode)ToolGraphShapes.ObjectSchema(
                    [
                        KeyValuePair.Create("code", (JsonNode)new JsonObject { ["type"] = "string" }),
                        KeyValuePair.Create("message", (JsonNode)new JsonObject { ["type"] = "string" })
                    ]))
                ]);
                shape = new ResultShape(ToolGraphShapes.Of(new JsonObject { ["anyOf"] = new JsonArray(known.ToSchema(), error) }), false);
            }
            if (node.Step is RunStep { Each: not null })
                shape = shape.PerItem ? unknown : shape with { PerItem = shape.Cursor is not null };
            node.Shape = shape;
            return shape;
        }
        finally
        {
            node.Computing = false;
        }
    }

    private ResultShape Quietly(Func<ResultShape> derive)
    {
        _quiet++;
        try
        {
            return derive();
        }
        finally
        {
            _quiet--;
        }
    }

    // A value step's shape: the shape it reads when it is a reference, else the coarse type of its expression.
    private ResultShape AnalyzeValue(Node node, ValueStep value) =>
        CheckExpression(value.Value, node.Path + ".value", new Context(node, false, null, false), condition: false, allowUpstream: false) is { } typed
            ? ShapeFromTyped(typed)
            : new ResultShape(SchemaCursor.Unknown, false);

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
        if (node.Tool is not { } tool || node.Unwrapped)
            return;
        var args = step.Args is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } written ? written : EmptyObject;
        if (args.GetRawText().Contains("${", StringComparison.Ordinal))
            return;
        var at = node.Path + ".args";
        if (tool is HPDAIFunctionFactory.HPDAIFunction { CanonicalInputContract: { } contract, UsesInvocationEnvelope: false })
        {
            foreach (var error in contract.Bind(args).Errors)
                _errors.Add(WithArguments(BinderError(error, at, tool.Name), error, tool));
        }
        else if (tool.JsonSchema.ValueKind == JsonValueKind.Object &&
                 !ToolGraphLiteralChecker.IsAssignable(args, SchemaCursor.Create(tool.JsonSchema), out var issue))
            Add(ToolGraphPlanError.TypeMismatch, at, issue!.Message);
    }

    // An argument the tool does not have: say which it has.
    private static ToolGraphPlanError WithArguments(ToolGraphPlanError error, ValidationError cause, AIFunction tool) =>
        cause.ErrorCode == "unknown_property" && cause.Property is { Length: > 0 } property && !property.Contains('.') && !property.Contains('[') &&
        SchemaCursor.Create(tool.JsonSchema).PropertyNames is { Count: > 0 } names
            ? error with { Hint = $"The arguments of {tool.Name}: {string.Join(", ", names)}." }
            : error;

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

    /// <summary>The shape of a value: a cursor into a declared or derived schema (null when there is nothing to check against) and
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

        /// <summary>Set while the shape is being derived, so steps that read each other get an unknown shape instead of recursing.</summary>
        public bool Computing { get; set; }

        /// <summary>The fields of the tool's one object argument were written directly in args.</summary>
        public bool Unwrapped { get; set; }

        /// <summary>Whether this step binds the current item of its <c>each</c> to <see cref="AsName"/>.</summary>
        public bool Binds { get; set; }

        /// <summary>The item shape, null when nothing is known to check item paths against.</summary>
        public ResultShape? Binding { get; set; }

        public string AsName => (Step as RunStep)?.As ?? "item";
        public string Label => Step.Id ?? Path;
    }
}
