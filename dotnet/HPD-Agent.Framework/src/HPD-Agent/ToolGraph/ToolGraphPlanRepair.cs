using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>One mechanical change made to a plan, and where.</summary>
/// <param name="Path">The place in the plan as the plan was sent, JSON-path style.</param>
/// <param name="Description">What was changed, written for the model.</param>
internal sealed record ToolGraphRepair(string Path, string Description);

/// <summary>
/// A repair the plan checker can offer because it knows the tools and the shapes: what to write instead of the value at
/// <paramref name="Path"/> (a JSON path of the plan: <c>steps[1].filter.gt[0]</c>).
/// </summary>
internal abstract record ToolGraphFix(string Path)
{
    /// <summary>What was changed, written for the model.</summary>
    public abstract string Description { get; }

    /// <summary>The value to write instead; null when the value is not the one the fix was made for.</summary>
    public abstract JsonNode? Apply(JsonNode? current);
}

/// <summary>A bare field name that should read the item.</summary>
internal sealed record ToolGraphFieldFix(string Path, string From, string To) : ToolGraphFix(Path)
{
    public override string Description => $"rewrote the field name \"{From}\" as \"{To}\" (inside this item context a bare name is text, not the item's field)";

    public override JsonNode? Apply(JsonNode? current) =>
        current is JsonValue value && value.TryGetValue<string>(out var text) && text == From ? JsonValue.Create(To) : null;
}

/// <summary>The fields of a tool's one object argument written directly in <c>args</c>: they belong under its name.</summary>
internal sealed record ToolGraphWrapFix(string Path, string Name) : ToolGraphFix(Path)
{
    public override string Description => $"put the arguments under \"{Name}\", the tool's one argument";

    public override JsonNode? Apply(JsonNode? current) =>
        current is JsonObject fields && !fields.ContainsKey(Name) ? new JsonObject { [Name] = fields.DeepClone() } : null;
}

/// <summary>A plan after repair and the repairs that produced it.</summary>
/// <param name="Plan">The repaired plan; the input itself when nothing was repaired.</param>
/// <param name="Applied">The repairs, in the order they were made; empty when the plan was left alone.</param>
internal sealed record ToolGraphRepairResult(JsonElement Plan, IReadOnlyList<ToolGraphRepair> Applied);

/// <summary>
/// Repairs common mistakes of a raw ToolGraph plan before binding (048 section 8.3): key synonyms, other spellings of a
/// reference, bare paths, the path-keyed condition shorthand, operator case and whitespace, <c>"show":false</c>, and step
/// ids or <c>as</c> names that clash with a reserved name. Deterministic and idempotent. A repair only ever rewrites a
/// form the schema does not accept; the validator additionally repairs only plans that failed checking, so a valid plan
/// is never touched. Operator names are HPD Graph's (the built-in operators and the registered functions). The repair that needs
/// the shape of the item (a bare field name used where the item's field is meant, 048 8.3) is decided by the plan checker, which
/// knows the operand types and item shapes, and applied with <see cref="ApplyFixes"/>.
/// </summary>
internal sealed class ToolGraphPlanRepair
{
    private static readonly string[] DataOperandFields = ["filter", "pick", "sort", "distinct", "flatten", "group", "sum", "avg", "min", "max"];

    private readonly List<ToolGraphRepair> _applied = [];
    private readonly HashSet<string> _known = new(StringComparer.Ordinal) { "item" };
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _idMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _asMap = new(StringComparer.Ordinal);

    // Operator names by lower case (the first spelling wins), the comparison operators the path-key shorthand may use, and
    // the ones that take only the reference ("p": {"exists": true}).
    private readonly Dictionary<string, string> _operators = new(StringComparer.OrdinalIgnoreCase) { ["upstream"] = "upstream" };
    private readonly HashSet<string> _comparison = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unary = new(StringComparer.Ordinal);

    private ToolGraphPlanRepair(ExpressionRegistry registry, ToolGraphOperatorSet operators)
    {
        foreach (var descriptor in operators.Descriptors().Concat(registry.Functions.Select(static function => function.Descriptor)))
        {
            _operators.TryAdd(descriptor.Name, descriptor.Name);
            if (descriptor.Category == OperatorCategory.Comparison)
            {
                _comparison.Add(descriptor.Name);
                if (descriptor.MaxArity == 1)
                    _unary.Add(descriptor.Name);
            }
        }
    }

    /// <summary>
    /// Repairs a plan. A plan that is not an object, or needs nothing, is returned as it is. <paramref name="registry"/> holds
    /// the host functions whose names are operators too; null is the built-in operators alone. A name is never rewritten into a built-in operator that is not in <paramref name="operators"/>.
    /// </summary>
    public static ToolGraphRepairResult Repair(JsonElement plan, ExpressionRegistry? registry = null, ToolGraphOperatorSet operators = default)
    {
        if (plan.ValueKind != JsonValueKind.Object)
            return new(plan, []);
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(plan.GetRawText()) as JsonObject;
        }
        catch (ArgumentException)
        {
            return new(plan, []);
        }
        if (root is null)
            return new(plan, []);

        var repair = new ToolGraphPlanRepair(registry ?? ExpressionRegistry.BuiltIn, operators);
        repair.Run(root);
        if (repair._applied.Count == 0)
            return new(plan, []);
        using var document = JsonDocument.Parse(root.ToJsonString());
        return new(document.RootElement.Clone(), repair._applied);
    }

    /// <summary>
    /// Applies the fixes the checker offered: each rewrites the value at its path when that is still what the fix was made for.
    /// A fix whose path does not lead there is skipped.
    /// </summary>
    public static ToolGraphRepairResult ApplyFixes(JsonElement plan, IReadOnlyList<ToolGraphFix> fixes)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(plan.GetRawText());
        }
        catch (ArgumentException)
        {
            return new(plan, []);
        }
        var applied = new List<ToolGraphRepair>();
        foreach (var fix in fixes)
        {
            if (root is not null && TryReplace(root, fix))
                applied.Add(new ToolGraphRepair(fix.Path, fix.Description));
        }
        if (applied.Count == 0)
            return new(plan, []);
        using var document = JsonDocument.Parse(root!.ToJsonString());
        return new(document.RootElement.Clone(), applied);
    }

    // Follows steps[0].filter.lt[1] through objects and arrays and replaces the value found there.
    private static bool TryReplace(JsonNode root, ToolGraphFix fix)
    {
        JsonNode? current = root;
        JsonNode? parent = null;
        string? key = null;
        var position = -1;
        foreach (var part in fix.Path.Split('.'))
        {
            var bracket = part.IndexOf('[', StringComparison.Ordinal);
            var name = bracket < 0 ? part : part[..bracket];
            if (name.Length != 0)
            {
                if (current is not JsonObject obj || !obj.TryGetPropertyValue(name, out var child))
                    return false;
                (parent, key, position, current) = (obj, name, -1, child);
            }
            for (var at = bracket; at >= 0 && at < part.Length;)
            {
                var close = part.IndexOf(']', at);
                if (close < 0 || !int.TryParse(part[(at + 1)..close], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) ||
                    current is not JsonArray array || index >= array.Count)
                    return false;
                (parent, key, position, current) = (array, null, index, array[index]);
                at = close + 1;
            }
        }
        if (fix.Apply(current) is not { } replacement)
            return false;
        if (parent is JsonObject owner && key is not null)
            owner[key] = replacement;
        else if (parent is JsonArray list && position >= 0)
            list[position] = replacement;
        else
            return false;
        return true;
    }

    private void Run(JsonObject root)
    {
        var entries = new List<Entry>();
        Collect(root["steps"], "steps", entries);
        foreach (var entry in entries.Where(static entry => !entry.Branch))
        {
            if (Text(entry.Node["id"]) is { } id)
                _known.Add(id);
            if (Text(entry.Node["as"]) is { } name)
                _known.Add(name);
        }
        foreach (var entry in entries)
        {
            if (entry.Branch)
                RepairBranch(entry);
            else
                RepairStep(entry);
        }
        RenameReserved(root, entries);
    }

    // ---- walking ----

    private sealed record Entry(JsonObject Node, string Path, bool Branch);

    private static void Collect(JsonNode? list, string path, List<Entry> entries)
    {
        if (list is not JsonArray steps)
            return;
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not JsonObject step)
                continue;
            var at = $"{path}[{index}]";
            entries.Add(new(step, at, false));
            Collect(step["steps"], at + ".steps", entries);
            if (step["choose"] is JsonArray choose)
            {
                for (var branch = 0; branch < choose.Count; branch++)
                {
                    if (choose[branch] is not JsonObject branchNode)
                        continue;
                    var branchAt = $"{at}.choose[{branch}]";
                    entries.Add(new(branchNode, branchAt, true));
                    Collect(branchNode["steps"], branchAt + ".steps", entries);
                }
            }
            if (step["onError"] is JsonObject onError)
                Collect(onError["fallback"], at + ".onError.fallback", entries);
        }
    }

    /// <summary>The steps of a plan that call a tool: the step object, its path and the name it calls.</summary>
    internal static IReadOnlyList<(string Path, string Call)> ToolCalls(JsonNode plan)
    {
        var entries = new List<Entry>();
        Collect(plan["steps"], "steps", entries);
        return entries.Where(static entry => !entry.Branch && Text(entry.Node["call"]) is not null)
            .Select(static entry => (entry.Path, Text(entry.Node["call"])!)).ToList();
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // ---- steps and branches ----

    private void RepairStep(Entry entry)
    {
        var step = entry.Node;
        var path = entry.Path;
        RenameKey(step, "depends_on", "after", path);
        RenameKey(step, "if", "when", path);
        RenameKey(step, "tool", "call", path);
        RenameKey(step, "arguments", "args", path);

        if (step["show"] is JsonValue show && show.TryGetValue<bool>(out var flag) && !flag)
        {
            step.Remove("show");
            Applied(path + ".show", "removed \"show\": false (omit show to return only the status)");
        }

        Replace(step, "when", Condition, path + ".when");
        if (step["repeat"] is JsonObject repeat)
            Replace(repeat, "until", Condition, path + ".repeat.until");
        if (step.ContainsKey("from"))
        {
            Replace(step, "filter", Condition, path + ".filter");
            Replace(step, "from", BareReferences, path + ".from");
        }
        // A list written in each is data: a text in it that looks like a path stays text.
        if (step["each"] is not JsonArray)
            Replace(step, "each", BareReferences, path + ".each");
        Replace(step, "args", ArgumentValues, path + ".args");
        Replace(step, "value", Operand, path + ".value");
    }

    private void RepairBranch(Entry entry)
    {
        var branch = entry.Node;
        RenameKey(branch, "if", "when", entry.Path);
        RenameKey(branch, "else", "otherwise", entry.Path);
        Replace(branch, "when", Condition, entry.Path + ".when");
    }

    private void Replace(JsonObject owner, string key, Func<JsonNode?, string, JsonNode?> repair, string path)
    {
        if (!owner.TryGetPropertyValue(key, out var current) || current is null)
            return;
        var replacement = repair(current, path);
        if (!ReferenceEquals(replacement, current))
            owner[key] = replacement;
    }

    private void RenameKey(JsonObject owner, string from, string to, string path)
    {
        if (!owner.ContainsKey(from) || owner.ContainsKey(to))
            return;
        var pairs = owner.ToList();
        owner.Clear();
        foreach (var (key, value) in pairs)
            owner.Add(key == from ? to : key, value);
        Applied(path, $"renamed '{from}' to '{to}'");
    }

    private void Applied(string path, string description) => _applied.Add(new ToolGraphRepair(path, description));

    // ---- conditions (048 section 4.3) ----

    private string? Canonical(string key)
    {
        var text = key.Trim();
        if (string.Equals(text, "eq", StringComparison.OrdinalIgnoreCase))
            return ExpressionOperators.Equals;
        if (_operators.TryGetValue(text, out var name) && !ExpressionJson.IsReservedKey(name))
            return name;
        return null;
    }

    private string? CanonicalComparison(string key) =>
        Canonical(key) is { } name && _comparison.Contains(name) ? name : null;

    private JsonNode? Condition(JsonNode? node, string path)
    {
        if (node is not JsonObject obj || obj.Count == 0)
            return node;
        var keys = obj.Select(static pair => pair.Key).ToList();

        // The old shape {"ref":"p","equals":v}.
        var refKey = keys.FirstOrDefault(static key => key is "ref" or "$ref");
        if (refKey is not null && Text(obj[refKey]) is { } refPath && keys.Count > 1 &&
            keys.Where(key => key != refKey).All(key => CanonicalComparison(key) is not null) &&
            ToolGraphPath.TryParse(Unwrap(refPath), out _, out _))
        {
            var operators = obj.Where(pair => pair.Key != refKey).ToList();
            if (Shorthand(Unwrap(refPath), new JsonObject(operators.Select(static pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone()))), path) is { } rewritten)
            {
                Applied(path, $"rewrote {{\"{refKey}\":\"{refPath}\", ...}} as an operator condition");
                return rewritten;
            }
            return node;
        }

        if (keys.All(key => Canonical(key) is not null))
            return NormalizeOperatorCondition(obj, keys, path);

        if (keys.All(IsPathKey))
        {
            var conditions = new List<JsonNode>();
            foreach (var key in keys)
            {
                if (Shorthand(Unwrap(key), obj[key]?.DeepClone(), path) is not { } condition)
                    return node;
                conditions.Add(condition);
            }
            Applied(path, conditions.Count == 1
                ? $"rewrote the path-key condition {{\"{keys[0]}\": ...}} as {{\"{FirstKey(conditions[0])}\": [...]}}"
                : "rewrote a path-key condition with several keys as {\"all\": [...]}");
            return conditions.Count == 1 ? conditions[0] : new JsonObject { ["all"] = new JsonArray(conditions.ToArray()) };
        }
        return node;
    }

    private static string FirstKey(JsonNode node) => node is JsonObject obj && obj.FirstOrDefault().Key is { } key ? key : "";

    // A regular condition: fix the operator spelling, then look inside combinators and operand values.
    private JsonNode NormalizeOperatorCondition(JsonObject obj, List<string> keys, string path)
    {
        if (keys.Count != 1)
            return obj;
        var key = keys[0];
        var name = Canonical(key)!;
        var value = obj[key];
        switch (name)
        {
            case "all" or "any" when value is JsonArray list:
                for (var index = 0; index < list.Count; index++)
                    ReplaceAt(list, index, Condition, $"{path}.{name}[{index}]");
                break;
            case "not":
                var inner = Condition(value, path + ".not");
                if (!ReferenceEquals(inner, value))
                    obj[key] = inner;
                break;
            case "upstream":
                break;
            default:
                if (value is JsonArray operandList)
                {
                    // Operands may be expressions of their own: fix their operator spelling too.
                    for (var index = 0; index < operandList.Count; index++)
                        ReplaceAt(operandList, index, Operand, $"{path}.{name}[{index}]");
                }
                else if (value is not null)
                {
                    var operands = Operand(value, $"{path}.{name}");
                    if (!ReferenceEquals(operands, value))
                        obj[key] = operands;
                }
                break;
        }
        if (key != name)
        {
            RenameKey(obj, key, name, path);
            _applied[^1] = new ToolGraphRepair(path, $"renamed operator '{key}' to '{name}'");
        }
        return obj;
    }

    // An operand: a one-key object whose key is an operator is an expression (fix its spelling); anything else is a value.
    private JsonNode? Operand(JsonNode? node, string path)
    {
        if (node is JsonArray list)
        {
            for (var index = 0; index < list.Count; index++)
                ReplaceAt(list, index, Operand, $"{path}[{index}]");
            return node;
        }
        if (node is JsonObject { Count: 1 } obj && Canonical(obj.First().Key) is not null && !IsRefKey(obj.First().Key))
            return NormalizeOperatorCondition(obj, [obj.First().Key], path);
        return Value(node, path);
    }

    private static bool IsRefKey(string key) => key is "ref" or "$ref";

    private void ReplaceAt(JsonArray list, int index, Func<JsonNode?, string, JsonNode?> repair, string path)
    {
        var current = list[index];
        var replacement = repair(current, path);
        if (!ReferenceEquals(replacement, current))
            list[index] = replacement;
    }

    private bool IsPathKey(string key)
    {
        if (Canonical(key) is not null)
            return false;
        var text = key.Trim();
        var wrapped = text.StartsWith("${", StringComparison.Ordinal) && text.EndsWith('}');
        if (!ToolGraphPath.TryParse(Unwrap(text), out var path, out _))
            return false;
        return wrapped || _known.Contains(path!.Scope);
    }

    private static string Unwrap(string text)
    {
        var trimmed = text.Trim();
        return trimmed.StartsWith("${", StringComparison.Ordinal) && trimmed.EndsWith('}') ? trimmed[2..^1].Trim() : trimmed;
    }

    // {"p": v} and {"p": {"op": v}} as operator conditions; null when a form cannot be rewritten.
    private JsonNode? Shorthand(string path, JsonNode? value, string at)
    {
        var reference = "${" + path + "}";
        if (value is JsonObject ops && ops.Count != 0 && ops.All(pair => CanonicalComparison(pair.Key) is not null))
        {
            var conditions = new List<JsonNode>();
            foreach (var (key, operand) in ops.ToList())
            {
                if (Operator(CanonicalComparison(key)!, reference, operand?.DeepClone(), at) is not { } condition)
                    return null;
                conditions.Add(condition);
            }
            return conditions.Count == 1 ? conditions[0] : new JsonObject { ["all"] = new JsonArray(conditions.ToArray()) };
        }
        return Operator("equals", reference, value, at);
    }

    private JsonNode? Operator(string name, string reference, JsonNode? value, string path)
    {
        var operands = new JsonArray(JsonValue.Create(reference));
        if (_unary.Contains(name))
        {
            if (value is not JsonValue flag || !flag.TryGetValue<bool>(out var yes) || !yes)
                return null;
        }
        else if (name == "between" && value is JsonArray range)
        {
            foreach (var bound in range.ToList())
                operands.Add(Detach(Value(bound, path), bound));
        }
        else
            operands.Add(value is null ? null : Detach(Value(value, path), value));
        return new JsonObject { [name] = operands };
    }

    // A converted node that is still part of its old parent cannot be added to a new one.
    private static JsonNode? Detach(JsonNode? converted, JsonNode? original) =>
        converted is not null && ReferenceEquals(converted, original) && original?.Parent is not null ? original.DeepClone() : converted;

    // ---- values: other spellings of a reference (048 section 8.3) ----

    // The arguments object is the tool's own: its keys are parameter names, so only the values are read.
    private JsonNode? ArgumentValues(JsonNode? node, string path)
    {
        if (node is not JsonObject args)
            return Value(node, path);
        foreach (var (key, child) in args.ToList())
        {
            var replacement = Value(child, path + "." + key);
            if (!ReferenceEquals(replacement, child))
                args[key] = replacement;
        }
        return node;
    }

    private JsonNode? Value(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject obj when obj.Count == 1 && (obj.ContainsKey("ref") || obj.ContainsKey("$ref")):
                var written = Text(obj.First().Value);
                if (written is not null && ToolGraphPath.TryParse(Unwrap(written), out _, out _))
                {
                    Applied(path, $"rewrote {{\"{obj.First().Key}\":\"{written}\"}} as \"${{{Unwrap(written)}}}\"");
                    return JsonValue.Create("${" + Unwrap(written) + "}");
                }
                return node;
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    var replacement = Value(child, path + "." + key);
                    if (!ReferenceEquals(replacement, child))
                        obj[key] = replacement;
                }
                return node;
            case JsonArray list:
                for (var index = 0; index < list.Count; index++)
                    ReplaceAt(list, index, Value, $"{path}[{index}]");
                return node;
            default:
                if (Text(node) is { } text && OtherSpelling(text) is { } reference)
                {
                    Applied(path, $"rewrote \"{text}\" as \"{reference}\"");
                    return JsonValue.Create(reference);
                }
                return node;
        }
    }

    // "{{p}}" and "$p" as a whole string, only when p starts at a name of the plan.
    private string? OtherSpelling(string text)
    {
        var trimmed = text.Trim();
        string inner;
        if (trimmed.StartsWith("{{", StringComparison.Ordinal) && trimmed.EndsWith("}}", StringComparison.Ordinal) && trimmed.Length > 4)
            inner = trimmed[2..^2].Trim();
        else if (trimmed.Length > 1 && trimmed[0] == '$' && trimmed[1] is not ('{' or '$') && !trimmed.Any(char.IsWhiteSpace))
            inner = trimmed[1..];
        else
            return null;
        return ToolGraphPath.TryParse(inner, out var path, out _) && _known.Contains(path!.Scope) ? "${" + inner + "}" : null;
    }

    // from and each: a bare path "open.items" where a reference is required (for from, also a list of them).
    private JsonNode? BareReferences(JsonNode? node, string path)
    {
        if (node is JsonArray list)
        {
            for (var index = 0; index < list.Count; index++)
                ReplaceAt(list, index, BareReferences, $"{path}[{index}]");
            return node;
        }
        var converted = Value(node, path);
        if (Text(converted) is { } text && !text.Contains("${", StringComparison.Ordinal) &&
            ToolGraphPath.TryParse(text, out var parsed, out _) && _known.Contains(parsed!.Scope))
        {
            Applied(path, $"rewrote the path \"{text}\" as the reference \"${{{text}}}\"");
            return JsonValue.Create("${" + text + "}");
        }
        return converted;
    }

    // ---- reserved names (048 section 4.2): rename and rewrite every reference ----

    private static bool ReservedId(string name) => ToolGraphNames.IsReserved(name);

    private static bool ReservedAs(string name) => name != "item" && ToolGraphNames.IsReserved(name);

    private sealed record Scope(string Name, string NewName, Scope? Parent);

    private void RenameReserved(JsonObject root, List<Entry> entries)
    {
        foreach (var entry in entries.Where(static entry => !entry.Branch))
        {
            if (Text(entry.Node["id"]) is { } id)
                _used.Add(id);
            if (Text(entry.Node["as"]) is { } name)
                _used.Add(name);
        }
        _used.UnionWith(_known);
        foreach (var entry in entries.Where(static entry => !entry.Branch))
        {
            if (Text(entry.Node["id"]) is { } id && ReservedId(id) && !_idMap.ContainsKey(id))
                _idMap[id] = Free(id);
            if (Text(entry.Node["as"]) is { } name && ReservedAs(name) && !_asMap.ContainsKey(name))
                _asMap[name] = Free(name);
        }
        if (_idMap.Count == 0 && _asMap.Count == 0)
            return;
        RenameSteps(root["steps"], "steps", null);
    }

    private string Free(string name)
    {
        for (var suffix = 1; ; suffix++)
        {
            var candidate = $"{name}_{suffix}";
            if (_used.Add(candidate))
                return candidate;
        }
    }

    private void RenameSteps(JsonNode? list, string path, Scope? scope)
    {
        if (list is not JsonArray steps)
            return;
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not JsonObject step)
                continue;
            var at = $"{path}[{index}]";

            if (Text(step["id"]) is { } id && _idMap.TryGetValue(id, out var newId))
            {
                step["id"] = JsonValue.Create(newId);
                Applied(at + ".id", $"renamed the reserved step id '{id}' to '{newId}' and every reference to it");
            }
            if (step["after"] is JsonArray after)
            {
                for (var entry = 0; entry < after.Count; entry++)
                    if (Text(after[entry]) is { } target && _idMap.TryGetValue(target, out var renamed))
                        after[entry] = JsonValue.Create(renamed);
            }

            // each and when see the scope the step is in; the rest of the step sees the item it binds.
            Rewrite(step, "each", scope);
            Rewrite(step, "when", scope);
            var inner = scope;
            if (step.ContainsKey("each"))
            {
                var bound = Text(step["as"]) ?? "item";
                var renamedAs = _asMap.GetValueOrDefault(bound, bound);
                inner = new Scope(bound, renamedAs, scope);
            }
            if (Text(step["as"]) is { } asName && _asMap.TryGetValue(asName, out var newAs))
            {
                step["as"] = JsonValue.Create(newAs);
                Applied(at + ".as", $"renamed the reserved name '{asName}' to '{newAs}' and every reference to it");
            }

            Rewrite(step, "from", scope);
            Rewrite(step, "value", scope);
            Rewrite(step, "args", inner);
            if (step["repeat"] is JsonObject repeat)
                Rewrite(repeat, "until", inner);
            if (step.ContainsKey("from"))
            {
                var itemScope = new Scope("item", "item", scope);
                foreach (var field in DataOperandFields)
                    Rewrite(step, field, itemScope);
            }
            RenameSteps(step["steps"], at + ".steps", inner);
            if (step["onError"] is JsonObject onError)
                RenameSteps(onError["fallback"], at + ".onError.fallback", inner);
            if (step["choose"] is JsonArray choose)
            {
                for (var branch = 0; branch < choose.Count; branch++)
                {
                    if (choose[branch] is not JsonObject branchNode)
                        continue;
                    Rewrite(branchNode, "when", inner);
                    RenameSteps(branchNode["steps"], $"{at}.choose[{branch}].steps", inner);
                }
            }
        }
    }

    private void Rewrite(JsonObject owner, string key, Scope? scope)
    {
        if (!owner.TryGetPropertyValue(key, out var current) || current is null)
            return;
        var replacement = RewriteReferences(current, scope);
        if (!ReferenceEquals(replacement, current))
            owner[key] = replacement;
    }

    private JsonNode RewriteReferences(JsonNode node, Scope? scope)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    if (child is not null && RewriteReferences(child, scope) is { } replacement && !ReferenceEquals(replacement, child))
                        obj[key] = replacement;
                }
                return node;
            case JsonArray list:
                for (var index = 0; index < list.Count; index++)
                    if (list[index] is { } child && RewriteReferences(child, scope) is { } replacement && !ReferenceEquals(replacement, child))
                        list[index] = replacement;
                return node;
            default:
                return Text(node) is { } text && text.Contains("${", StringComparison.Ordinal) && RewriteText(text, scope) is { } rewritten
                    ? JsonValue.Create(rewritten)
                    : node;
        }
    }

    // The text with every reference's first name renamed; null when nothing changed or the text is not parseable.
    private string? RewriteText(string text, Scope? scope)
    {
        if (!ToolGraphString.TryParse(text, out var parsed, out _) || parsed is ToolGraphString.Literal)
            return null;
        var parts = parsed is ToolGraphString.Template template
            ? template.Parts
            : [new ToolGraphTemplatePart(null, ((ToolGraphString.WholeReference)parsed!).Path)];
        var changed = false;
        var builder = new System.Text.StringBuilder();
        foreach (var part in parts)
        {
            if (part.Reference is not { } reference)
            {
                builder.Append(part.Text!.Replace("${", "$${", StringComparison.Ordinal));
                continue;
            }
            var name = Resolve(reference.Scope, scope);
            var pathText = reference.Text.Trim();
            if (name != reference.Scope && pathText.StartsWith(reference.Scope, StringComparison.Ordinal))
            {
                pathText = name + pathText[reference.Scope.Length..];
                changed = true;
            }
            builder.Append("${").Append(pathText).Append('}');
        }
        return changed ? builder.ToString() : null;
    }

    private string Resolve(string name, Scope? scope)
    {
        for (var current = scope; current is not null; current = current.Parent)
            if (current.Name == name)
                return current.NewName;
        return _idMap.GetValueOrDefault(name, name);
    }
}
