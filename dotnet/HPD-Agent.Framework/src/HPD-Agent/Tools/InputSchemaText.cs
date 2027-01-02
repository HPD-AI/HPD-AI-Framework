using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HPD.Agent;

/// <summary>
/// An input schema as short text (065), and the small schema a <see cref="InputSchemaMode.Compact"/> or
/// <see cref="InputSchemaMode.Hidden"/> tool is sent with.
/// </summary>
/// <remarks>
/// The notation is the one of <see cref="ResultShapeText"/> (<c>{ a: T, b?: U }</c>, <c>T[]</c>, <c>"a" | "b"</c>, <c>{ [key]: T }</c>,
/// <c>unknown</c>), with what an input needs besides:
/// <list type="bullet">
/// <item><c>/* … */</c> after a field, an item or a case: its limits, its default and its description, in that order. The same comment on a
/// field of the same name is written once, where it first occurs.</item>
/// <item><c>Name = { … }</c> after the main shape: an object used more than once, named after the field that first holds it, or a shape the
/// schema itself defines (<c>$defs</c>). Recursive shapes therefore end.</item>
/// <item>Cases of a union that differ only in one literal field are one case: <c>{ step: "press" | "check", … }</c>. What a case
/// is for is a comment on its literal.</item>
/// </list>
/// Nothing is cut: a contract with an end missing cannot be followed. Rendering walks the <see cref="JsonElement"/> only, so it is
/// deterministic and trimming/AOT safe.
/// </remarks>
internal static class InputSchemaText
{
    private const int MaxExpectedChars = 1200;

    /// <summary>What <see cref="DescribedOnce"/> has to save, in bytes, to be worth another schema than the tool's own.</summary>
    private const int WorthSaving = 2000;

    /// <summary>
    /// The whole schema with each field described once: a field of the same name and the same schema as one before it keeps its schema and
    /// loses its descriptions, which stand where it first occurs. A schema written from a type repeats a shared shape wherever it is used.
    /// Null when that saves little, so an ordinary tool is sent exactly as it is declared.
    /// </summary>
    internal static JsonElement? DescribedOnce(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) return null; // a tool declared without a schema
        var size = Encoding.UTF8.GetByteCount(schema.GetRawText());
        if (size < WorthSaving) return null;
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteSchema(writer, schema, [], bare: false);
        if (size - buffer.WrittenCount < WorthSaving) return null;
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void WriteSchema(Utf8JsonWriter writer, JsonElement schema, HashSet<(string Name, string Schema)> seen, bool bare)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            schema.WriteTo(writer);
            return;
        }
        writer.WriteStartObject();
        foreach (var member in schema.EnumerateObject())
        {
            switch (member.Name)
            {
                case "description" when bare:
                    break;
                case "properties" when member.Value.ValueKind == JsonValueKind.Object:
                    writer.WriteStartObject(member.Name);
                    foreach (var property in member.Value.EnumerateObject())
                    {
                        writer.WritePropertyName(property.Name);
                        WriteSchema(writer, property.Value, seen, bare || !seen.Add((property.Name, property.Value.GetRawText())));
                    }
                    writer.WriteEndObject();
                    break;
                case "$defs" or "definitions" when member.Value.ValueKind == JsonValueKind.Object:
                    writer.WriteStartObject(member.Name);
                    foreach (var shape in member.Value.EnumerateObject())
                    {
                        writer.WritePropertyName(shape.Name);
                        WriteSchema(writer, shape.Value, seen, bare);
                    }
                    writer.WriteEndObject();
                    break;
                case "items" or "additionalProperties" or "not":
                    writer.WritePropertyName(member.Name);
                    WriteSchema(writer, member.Value, seen, bare);
                    break;
                case "oneOf" or "anyOf" or "allOf" or "prefixItems" when member.Value.ValueKind == JsonValueKind.Array:
                    writer.WriteStartArray(member.Name);
                    foreach (var branch in member.Value.EnumerateArray())
                        WriteSchema(writer, branch, seen, bare);
                    writer.WriteEndArray();
                    break;
                default: // values (default, enum, const, examples) are never schemas
                    member.WriteTo(writer);
                    break;
            }
        }
        writer.WriteEndObject();
    }

    /// <summary>
    /// The schema to send for a tool, or null when the tool's own schema is sent: in <see cref="InputSchemaMode.Full"/>, when nothing below
    /// the top level can be left out, or when the compact form is not shorter.
    /// </summary>
    internal static JsonElement? Shown(JsonElement schema, InputSchemaMode mode)
    {
        if (mode == InputSchemaMode.Full || schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object ||
            schema.TryGetProperty("$ref", out _) || HasShapedBranches(schema))
            return null;
        if (!properties.EnumerateObject().Any(static property => IsNested(property.Value)))
            return null;

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach (var member in schema.EnumerateObject())
            {
                if (member.Name is "$defs" or "definitions")
                    continue;
                if (member.Name != "properties")
                {
                    member.WriteTo(writer);
                    continue;
                }
                writer.WriteStartObject("properties");
                foreach (var property in properties.EnumerateObject())
                {
                    if (IsNested(property.Value))
                    {
                        writer.WritePropertyName(property.Name);
                        WriteOutline(writer, schema, property, mode);
                    }
                    else
                    {
                        property.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        if (mode == InputSchemaMode.Compact && buffer.WrittenCount >= Encoding.UTF8.GetByteCount(schema.GetRawText()))
            return null;
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    /// <summary>A schema as text: the main shape, then one line per named shape.</summary>
    internal static string Render(JsonElement schema) => new Renderer(schema).Render(schema, "Input");

    /// <summary>
    /// The shape of the object that holds the field at <paramref name="path"/> (<c>request.steps[0].text</c>), in the union case the
    /// arguments themselves chose; without its comments when it would be long. Null when the path leads out of the schema, the case is not
    /// decided, or the shape is too long to help even so.
    /// </summary>
    /// <param name="schema">The function's schema.</param>
    /// <param name="arguments">The arguments that were refused.</param>
    /// <param name="path">The refused field, from the arguments.</param>
    /// <param name="enveloped">Whether the schema holds the arguments in the <c>arguments</c> field of an invocation envelope.</param>
    internal static string? Expected(JsonElement schema, JsonElement arguments, string path, bool enveloped = false)
    {
        if (string.IsNullOrEmpty(path) || schema.ValueKind != JsonValueKind.Object)
            return null;
        var renderer = new Renderer(schema);
        var holder = schema;
        if (enveloped && !(schema.TryGetProperty("properties", out var envelope) && envelope.TryGetProperty("arguments", out holder)))
            return null;
        JsonElement? value = arguments;
        var segments = path.Replace("[", ".[", StringComparison.Ordinal).Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (renderer.Choose(holder, value) is not { } at)
                return null;
            var segment = segments[index];
            if (segment[0] == '[')
            {
                if (segment.Length < 3 || !at.TryGetProperty("items", out holder) || !int.TryParse(segment.AsSpan(1, segment.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var item))
                    return null;
                value = value is { ValueKind: JsonValueKind.Array } list && item < list.GetArrayLength() ? list[item] : null;
            }
            else
            {
                if (at.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(segment, out var next))
                    holder = next;
                else if (!at.TryGetProperty("additionalProperties", out holder))
                    return null;
                value = value is { ValueKind: JsonValueKind.Object } record && record.TryGetProperty(segment, out var child) ? child : null;
            }
        }
        if (renderer.Choose(holder, value) is not { } chosen)
            return renderer.Kinds(holder, value);
        var text = renderer.Render(chosen, "Input", describe: false, value: true);
        if (text.Length > MaxExpectedChars)
            text = renderer.Render(chosen, "Input", describe: false, value: true, comments: false);
        return text.Length <= MaxExpectedChars ? text : null;
    }

    private static void WriteOutline(Utf8JsonWriter writer, JsonElement root, JsonProperty property, InputSchemaMode mode)
    {
        var renderer = new Renderer(root);
        var schema = property.Value;
        writer.WriteStartObject();
        var kinds = new List<string>();
        var nullable = renderer.Kinds(schema, kinds, []);
        if (kinds.Count == 1)
        {
            writer.WritePropertyName("type");
            if (nullable)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(kinds[0]);
                writer.WriteStringValue("null");
                writer.WriteEndArray();
            }
            else
            {
                writer.WriteStringValue(kinds[0]);
            }
            if (kinds[0] == "array")
            {
                // Some providers refuse an array without items.
                var items = new List<string>();
                if (renderer.Items(schema) is { } item)
                    renderer.Kinds(item, items, []);
                writer.WriteStartObject("items");
                if (items.Count == 1)
                    writer.WriteString("type", items[0]);
                writer.WriteEndObject();
            }
        }
        var note = Text(schema, "description");
        var description = mode == InputSchemaMode.Hidden
            ? note
            : (note is null ? string.Empty : note + "\n") + renderer.Render(schema, property.Name, describe: false);
        if (description is not null)
            writer.WriteString("description", description);
        writer.WriteEndObject();
    }

    /// <summary>Whether a field holds more than a scalar or a list of scalars.</summary>
    private static bool IsNested(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return false;
        if (schema.TryGetProperty("properties", out _) || schema.TryGetProperty("$ref", out _) || schema.TryGetProperty("prefixItems", out _) ||
            schema.TryGetProperty("additionalProperties", out var free) && IsNested(free) ||
            schema.TryGetProperty("items", out var items) && IsNested(items))
            return true;
        foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array && branches.EnumerateArray().Any(IsNested))
                return true;
        }
        return false;
    }

    /// <summary>Whether the arguments themselves are a union of shapes, which a list of top-level fields cannot say.</summary>
    private static bool HasShapedBranches(JsonElement schema)
    {
        foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array &&
                branches.EnumerateArray().Any(static branch => branch.ValueKind == JsonValueKind.Object &&
                    (branch.TryGetProperty("properties", out _) || branch.TryGetProperty("$ref", out _))))
                return true;
        }
        return false;
    }

    private static string? Text(JsonElement schema, string keyword) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty(keyword, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    // ── The shape of a schema ────────────────────────────────────────────────

    /// <summary>A shape. <see cref="Limits"/> is what its values are held to beyond their type.</summary>
    private abstract record Shape
    {
        public string? Limits { get; init; }
    }

    private sealed record Word(string Value) : Shape;
    private sealed record Literals(List<(string Value, string? Note)> Values) : Shape;
    private sealed record Sequence(Shape Item, string? ItemNote) : Shape;
    private sealed record Fields(List<Field> Items, Shape? Free) : Shape;
    private sealed record Choice(List<(Shape Shape, string? Note)> Cases, bool Nullable) : Shape;
    private sealed record Reference(string Name) : Shape;
    private sealed record Field(string Name, bool Optional, Shape Shape, string? Note);

    private sealed class Renderer(JsonElement root)
    {
        private readonly Dictionary<string, string> _references = new(StringComparer.Ordinal);   // $ref -> name
        private readonly List<(string Name, Shape? Shape, string? Note)> _defined = [];           // in the order they were first referenced
        private readonly HashSet<string> _merging = new(StringComparer.Ordinal);                 // allOf lists being merged
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        private Dictionary<string, int> _uses = new(StringComparer.Ordinal);                     // object text -> occurrences
        private readonly Dictionary<string, string> _shared = new(StringComparer.Ordinal);       // object text -> name
        private readonly List<(string Name, Fields Shape)> _sharedOrder = [];
        private bool _comments = true;
        private HashSet<(string Field, string Comment)>? _said;                                  // null: write every comment (the identity of a shape)

        /// <param name="schema">What to render.</param>
        /// <param name="name">The field that holds it.</param>
        /// <param name="describe">Whether the schema's own description is written.</param>
        /// <param name="comments">Whether limits, defaults and descriptions are written.</param>
        /// <param name="value">Whether a value that is there is described, so null is left out.</param>
        public string Render(JsonElement schema, string name, bool describe = true, bool value = false, bool comments = true)
        {
            _references.Clear(); _defined.Clear(); _names.Clear(); _shared.Clear(); _sharedOrder.Clear();
            _uses = new(StringComparer.Ordinal);
            var main = Read(schema);
            if (value && main is Choice { Cases: [var only] })
                main = only.Shape;
            _said = null;
            _comments = true;
            Count(main);
            // A definition is read when it is first referenced and may reference more.
            for (var index = 0; index < _defined.Count; index++)
                Count(_defined[index].Shape!);

            _said = [];
            _comments = comments;
            var text = new StringBuilder();
            Write(text, main, name, top: true);
            Comment(text, name, main.Limits, describe ? InputSchemaText.Text(schema, "description") : null);
            int defined = 0, shared = 0;
            while (defined < _defined.Count || shared < _sharedOrder.Count)
            {
                if (shared < _sharedOrder.Count)
                {
                    var (alias, shape) = _sharedOrder[shared++];
                    text.Append('\n').Append(alias).Append(" = ");
                    Write(text, shape, alias, top: true);
                    continue;
                }
                var (definition, body, note) = _defined[defined++];
                text.Append('\n').Append(definition).Append(" = ");
                Write(text, body!, definition, top: true);
                Comment(text, definition, body!.Limits, note);
            }
            return text.ToString();
        }

        // ── Reading ──────────────────────────────────────────────────────────

        private Shape Read(JsonElement schema)
        {
            if (schema.ValueKind != JsonValueKind.Object)
                return new Word(ResultShapeText.Unknown);
            var shape = ReadCore(schema);
            if (schema.TryGetProperty("nullable", out var nullable) && nullable.ValueKind == JsonValueKind.True)
                shape = Join([(shape, null)], nullable: true);
            return LimitsOf(schema) is { } limits ? shape with { Limits = shape.Limits is null ? limits : limits + "; " + shape.Limits } : shape;
        }

        private Shape ReadCore(JsonElement schema)
        {
            if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
                return ReadReference(reference.GetString()!);
            if (schema.TryGetProperty("const", out var constant))
                return constant.ValueKind == JsonValueKind.Null ? new Word("null") : new Literals([(ResultShapeText.Literal(constant), null)]);
            if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
            {
                var literals = values.EnumerateArray().Where(static value => value.ValueKind != JsonValueKind.Null).Select(ResultShapeText.Literal).Distinct(StringComparer.Ordinal).Select(static value => (value, (string?)null)).ToList();
                var hasNull = values.EnumerateArray().Any(static value => value.ValueKind == JsonValueKind.Null);
                return literals.Count == 0 ? new Word(hasNull ? "null" : ResultShapeText.Unknown)
                    : hasNull ? Join([(new Literals(literals), null)], nullable: true) : new Literals(literals);
            }
            foreach (var keyword in new[] { "anyOf", "oneOf" })
            {
                if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array && branches.EnumerateArray().Any(HasShape))
                {
                    // Fields beside the union belong to every case.
                    var own = schema.TryGetProperty("properties", out _) ? ReadFields([schema]) : null;
                    return Join(branches.EnumerateArray().Where(HasShape).Select(branch =>
                    {
                        var shape = Read(branch);
                        return (own is not null && shape is Fields fields ? Merge(own, fields) : shape, InputSchemaText.Text(branch, "description"));
                    }).ToList(), nullable: false);
                }
            }
            if (schema.TryGetProperty("allOf", out var all) && all.ValueKind == JsonValueKind.Array && all.EnumerateArray().Any(HasShape))
            {
                var declared = all.EnumerateArray().Where(HasShape).ToList();
                if (!schema.TryGetProperty("properties", out _) && declared.Count == 1)
                    return Read(declared[0]);
                // Merging opens references, so a shape that holds itself this way has to end where it repeats.
                var merge = all.GetRawText();
                if (!_merging.Add(merge))
                    return declared.FirstOrDefault(static part => part.TryGetProperty("$ref", out _)) is { ValueKind: JsonValueKind.Object } again
                        ? Read(again) : new Word(ResultShapeText.Unknown);
                try
                {
                    var parts = all.EnumerateArray().Select(Resolve).ToList();
                    var shaped = parts.Where(HasShape).ToList();
                    if (shaped.Any(static part => !part.TryGetProperty("properties", out _) && !part.TryGetProperty("additionalProperties", out _)))
                        return new Word(ResultShapeText.Unknown);
                    return ReadFields([schema, .. parts]);
                }
                finally
                {
                    _merging.Remove(merge);
                }
            }
            if (schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Array)
            {
                var kinds = type.EnumerateArray().Where(static kind => kind.ValueKind == JsonValueKind.String).Select(static kind => kind.GetString()!).ToList();
                return Join(kinds.Where(static kind => kind != "null").Select(kind => (ReadKind(schema, kind), (string?)null)).ToList(), kinds.Contains("null"));
            }
            return ReadKind(schema, KindOf(schema));
        }

        private Shape ReadKind(JsonElement schema, string? kind)
        {
            switch (kind)
            {
                case "string":
                    return new Word(InputSchemaText.Text(schema, "format") is { } format ? format == "date-time" ? "datetime" : format : "string");
                case "array":
                    if (schema.TryGetProperty("prefixItems", out var prefix) && prefix.ValueKind == JsonValueKind.Array)
                        return new Sequence(Join(prefix.EnumerateArray().Select(item => (Read(item), InputSchemaText.Text(item, "description"))).ToList(), false), null);
                    return schema.TryGetProperty("items", out var items)
                        ? new Sequence(Read(items), InputSchemaText.Text(items, "description"))
                        : new Sequence(new Word(ResultShapeText.Unknown), null);
                case "object":
                    return ReadFields([schema]);
                case null:
                    return new Word(ResultShapeText.Unknown);
                default:
                    return new Word(kind);
            }
        }

        private Fields ReadFields(IReadOnlyList<JsonElement> parts)
        {
            var required = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in parts)
            {
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array)
                    required.UnionWith(names.EnumerateArray().Where(static name => name.ValueKind == JsonValueKind.String).Select(static name => name.GetString()!));
            }
            var fields = new List<Field>();
            Shape? free = null;
            foreach (var part in parts)
            {
                if (part.ValueKind != JsonValueKind.Object)
                    continue;
                if (part.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in properties.EnumerateObject())
                    {
                        if (fields.All(field => field.Name != property.Name))
                            fields.Add(new(property.Name, !required.Contains(property.Name), Read(property.Value), InputSchemaText.Text(property.Value, "description")));
                    }
                }
                if (free is null && part.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object)
                    free = Read(additional);
            }
            return new(fields, free);
        }

        private static Fields Merge(Fields own, Fields of) =>
            new([.. own.Items.Where(field => of.Items.All(other => other.Name != field.Name)), .. of.Items], of.Free ?? own.Free) { Limits = of.Limits };

        private Reference ReadReference(string reference)
        {
            if (_references.TryGetValue(reference, out var known))
                return new(known);
            var name = Unique(ResultShapeText.Unescape(reference[(reference.LastIndexOf('/') + 1)..]).TrimStart('#') is { Length: > 0 } last ? last : "Input");
            _references.Add(reference, name);
            // The place is taken before the body is read, which may reference this definition again.
            var index = _defined.Count;
            _defined.Add((name, null, null));
            _defined[index] = TryResolve(reference, out var target)
                ? (name, Read(target), InputSchemaText.Text(target, "description"))
                : (name, new Word(ResultShapeText.Unknown), null);
            return new(name);
        }

        /// <summary>One shape for a union: nested unions flattened, null last, cases that differ in one literal field merged.</summary>
        private Shape Join(List<(Shape Shape, string? Note)> cases, bool nullable)
        {
            var flat = new List<(Shape Shape, string? Note)>();
            foreach (var (shape, note) in cases)
            {
                if (shape is Word { Value: "null" })
                    nullable = true;
                else if (shape is Choice inner)
                {
                    nullable |= inner.Nullable;
                    flat.AddRange(inner.Cases);
                }
                else
                    flat.Add((shape, note));
            }
            var merged = new List<(Shape Shape, string? Note)>();
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (read, said) in flat)
            {
                var (shape, note) = (read, said);
                var literal = shape is Fields { Items: var items } ? items.FindIndex(static field => field.Shape is Literals { Values.Count: 1 }) : -1;
                if (literal >= 0 && note is not null)
                {
                    // What a case is for is said at the literal that chooses it, so cases with the same fields can still be one.
                    var fields = new List<Field>(((Fields)shape).Items);
                    fields[literal] = fields[literal] with { Shape = new Literals([(((Literals)fields[literal].Shape).Values[0].Value, note)]) };
                    (shape, note) = ((Fields)shape with { Items = fields }, null);
                }
                var key = literal < 0
                    ? Identity(shape) + "\n" + note
                    : ((Fields)shape).Items[literal].Name + "\n" + Identity(Without((Fields)shape, literal)) + "\n" + note;
                if (!seen.TryGetValue(key, out var at))
                {
                    seen.Add(key, merged.Count);
                    merged.Add((shape, note));
                }
                else if (literal >= 0)
                {
                    var into = (Fields)merged[at].Shape;
                    var position = into.Items.FindIndex(field => field.Name == ((Fields)shape).Items[literal].Name);
                    var values = ((Literals)into.Items[position].Shape).Values.Union(((Literals)((Fields)shape).Items[literal].Shape).Values).ToList();
                    var fields = new List<Field>(into.Items) { [position] = into.Items[position] with { Shape = new Literals(values) } };
                    merged[at] = (into with { Items = fields }, merged[at].Note);
                }
            }
            return merged.Count switch
            {
                0 => new Word(nullable ? "null" : ResultShapeText.Unknown),
                1 when !nullable && merged[0].Note is null => merged[0].Shape,
                // The limits of the one case are the limits of the field.
                1 => new Choice([(merged[0].Shape with { Limits = null }, merged[0].Note)], nullable) { Limits = merged[0].Shape.Limits },
                _ => new Choice(merged, nullable)
            };
        }

        private static Fields Without(Fields fields, int index)
        {
            var rest = new List<Field>(fields.Items);
            rest.RemoveAt(index);
            return fields with { Items = rest };
        }

        // ── Writing ──────────────────────────────────────────────────────────

        /// <summary>The whole text of a shape, with nothing named or left out: equal for equal shapes.</summary>
        private string Identity(Shape shape)
        {
            var (said, comments) = (_said, _comments);
            (_said, _comments) = (null, true);
            var text = new StringBuilder();
            Write(text, shape, string.Empty, top: true);
            (_said, _comments) = (said, comments);
            return text.ToString();
        }

        /// <summary>Counts the objects a reader would meet. The inside of a repeated one is counted once: it will be written once.</summary>
        private void Count(Shape shape)
        {
            switch (shape)
            {
                case Sequence sequence:
                    Count(sequence.Item);
                    break;
                case Choice choice:
                    foreach (var (one, _) in choice.Cases)
                        Count(one);
                    break;
                case Fields fields:
                    var key = Identity(fields);
                    _uses[key] = _uses.GetValueOrDefault(key) + 1;
                    if (_uses[key] > 1)
                        break;
                    foreach (var field in fields.Items)
                        Count(field.Shape);
                    if (fields.Free is not null)
                        Count(fields.Free);
                    break;
            }
        }

        private void Write(StringBuilder text, Shape shape, string holder, bool top = false)
        {
            switch (shape)
            {
                case Word word:
                    text.Append(word.Value);
                    break;
                case Reference reference:
                    text.Append(reference.Name);
                    break;
                case Literals literals:
                    for (var index = 0; index < literals.Values.Count; index++)
                    {
                        if (index > 0) text.Append(" | ");
                        text.Append(literals.Values[index].Value);
                        Comment(text, holder, null, literals.Values[index].Note);
                    }
                    break;
                case Sequence sequence:
                    var group = sequence.Item is Choice or Literals { Values.Count: > 1 } || sequence.ItemNote is not null || sequence.Item.Limits is not null;
                    if (group) text.Append('(');
                    Write(text, sequence.Item, holder);
                    Comment(text, holder + "[]", sequence.Item.Limits, sequence.ItemNote);
                    text.Append(group ? ")[]" : "[]");
                    break;
                case Choice choice:
                    // Cases with fields are read one per line.
                    var separator = choice.Cases.Count(static one => one.Shape is Fields) > 2 ? "\n| " : " | ";
                    for (var index = 0; index < choice.Cases.Count; index++)
                    {
                        if (index > 0) text.Append(separator);
                        var (one, note) = choice.Cases[index];
                        Write(text, one, holder);
                        Comment(text, holder + "|", one.Limits, note);
                    }
                    if (choice.Nullable) text.Append(separator).Append("null");
                    break;
                case Fields fields:
                    if (!top && _said is not null && Shared(fields, holder) is { } alias)
                        text.Append(alias);
                    else
                        WriteFields(text, fields);
                    break;
            }
        }

        private void WriteFields(StringBuilder text, Fields fields)
        {
            if (fields.Items.Count == 0 && fields.Free is null)
            {
                text.Append("{}");
                return;
            }
            text.Append("{ ");
            var first = true;
            foreach (var field in fields.Items)
            {
                if (!first) text.Append(", ");
                first = false;
                text.Append(ResultShapeText.PropertyName(field.Name)).Append(field.Optional ? "?: " : ": ");
                Write(text, field.Shape, field.Name);
                Comment(text, field.Name, field.Shape.Limits, field.Note);
            }
            if (fields.Free is { } free)
            {
                if (!first) text.Append(", ");
                text.Append("[key]: ");
                Write(text, free, "Value");
                Comment(text, "[key]", free.Limits, null);
            }
            text.Append(" }");
        }

        private string? Shared(Fields fields, string holder)
        {
            var key = Identity(fields);
            if (_shared.TryGetValue(key, out var name))
                return name;
            // A name costs its own line: a short object is written again instead.
            if (_uses.GetValueOrDefault(key) < 2 || key.Length < 24)
                return null;
            name = Unique(holder.Length == 0 ? "Shape" : char.ToUpperInvariant(holder[0]) + holder[1..]);
            _shared.Add(key, name);
            _sharedOrder.Add((name, fields));
            return name;
        }

        private void Comment(StringBuilder text, string field, string? limits, string? note)
        {
            if (!_comments || limits is null && note is null)
                return;
            var comment = limits is null ? note! : note is null ? limits : limits + "; " + note;
            comment = string.Join(' ', comment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("*/", "* /", StringComparison.Ordinal);
            if (_said is null || _said.Add((field, comment)))
                text.Append(" /* ").Append(comment).Append(" */");
        }

        private string Unique(string name)
        {
            name = new string([.. name.Select(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' ? character : '_')]);
            var unique = name;
            for (var suffix = 2; !_names.Add(unique); suffix++)
                unique = name + suffix.ToString(CultureInfo.InvariantCulture);
            return unique;
        }

        // ── Limits ───────────────────────────────────────────────────────────

        private static string? LimitsOf(JsonElement schema)
        {
            var limits = new List<string>();
            string? Number(string keyword) => schema.TryGetProperty(keyword, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;
            void Range(string least, string most, string unit)
            {
                var (low, high) = (Number(least), Number(most));
                if (low is not null && high is not null) limits.Add(low == high ? low + unit : $"{low} to {high}{unit}");
                else if (low is not null && !(low == "0" && unit.Length > 0)) limits.Add($"at least {low}{unit}");
                else if (high is not null) limits.Add($"at most {high}{unit}");
            }
            Range("minimum", "maximum", string.Empty);
            if (Number("exclusiveMinimum") is { } above) limits.Add("more than " + above);
            if (Number("exclusiveMaximum") is { } below) limits.Add("less than " + below);
            if (Number("multipleOf") is { } step) limits.Add("a multiple of " + step);
            Range("minLength", "maxLength", " characters");
            Range("minItems", "maxItems", " items");
            Range("minProperties", "maxProperties", " fields");
            if (schema.TryGetProperty("uniqueItems", out var distinct) && distinct.ValueKind == JsonValueKind.True) limits.Add("no duplicates");
            if (InputSchemaText.Text(schema, "pattern") is { } pattern) limits.Add("matches " + pattern);
            if (schema.TryGetProperty("default", out var initial) && initial.ValueKind != JsonValueKind.Null) limits.Add("default " + ResultShapeText.Literal(initial));
            return limits.Count == 0 ? null : string.Join("; ", limits);
        }

        // ── Walking the schema ───────────────────────────────────────────────

        /// <summary>The JSON kinds a value of the schema may have, without null; returns whether null is one.</summary>
        public bool Kinds(JsonElement schema, List<string> kinds, HashSet<string> visited)
        {
            void Add(string kind) { if (!kinds.Contains(kind)) kinds.Add(kind); }
            if (schema.ValueKind != JsonValueKind.Object)
                return false;
            var nullable = schema.TryGetProperty("nullable", out var flag) && flag.ValueKind == JsonValueKind.True;
            if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
                return visited.Add(reference.GetString()!) && TryResolve(reference.GetString()!, out var target) && Kinds(target, kinds, visited) || nullable;
            if (schema.TryGetProperty("type", out var type))
            {
                foreach (var kind in type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().ToArray() : [type])
                {
                    if (kind.ValueKind != JsonValueKind.String) continue;
                    if (kind.ValueEquals("null")) nullable = true;
                    else Add(kind.GetString()!);
                }
                return nullable;
            }
            foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
            {
                if (!schema.TryGetProperty(keyword, out var branches) || branches.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var branch in branches.EnumerateArray())
                    nullable |= Kinds(branch, kinds, visited);
            }
            if (kinds.Count == 0 && KindOf(schema) is { } implied)
                Add(implied);
            return nullable;
        }

        /// <summary>The item schema of a list, through references and the one list case of a union.</summary>
        public JsonElement? Items(JsonElement schema)
        {
            schema = Resolve(schema);
            if (schema.ValueKind != JsonValueKind.Object)
                return null;
            if (schema.TryGetProperty("items", out var items))
                return items;
            foreach (var keyword in new[] { "anyOf", "oneOf" })
            {
                if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array)
                    return branches.EnumerateArray().Select(Resolve).Where(static branch => branch.ValueKind == JsonValueKind.Object && branch.TryGetProperty("items", out _))
                        .Select(static branch => (JsonElement?)branch.GetProperty("items")).FirstOrDefault();
            }
            return null;
        }

        /// <summary>The one object or list case of a schema the value belongs to; null when it is not decided.</summary>
        /// <summary>For a value of which nobody can tell the kind: the member that says it, with the kinds there are. Null when none does, or when it is there: one that is wrong is answered with the right ones already.</summary>
        public string? Kinds(JsonElement schema, JsonElement? value)
        {
            schema = Resolve(schema);
            if (schema.ValueKind != JsonValueKind.Object || !(schema.TryGetProperty("oneOf", out var branches) || schema.TryGetProperty("anyOf", out branches)) || branches.ValueKind != JsonValueKind.Array)
                return null;
            string? member = null;
            var names = new List<string>();
            foreach (var branch in branches.EnumerateArray().Select(Resolve))
            {
                if (!branch.TryGetProperty("properties", out var properties)) return null;
                var said = properties.EnumerateObject().FirstOrDefault(static p => p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("const", out _));
                if (said.Value.ValueKind == JsonValueKind.Undefined || (member ??= said.Name) != said.Name) return null;
                names.Add(said.Value.GetProperty("const").GetRawText());
            }
            if (member is null || value is { ValueKind: JsonValueKind.Object } given && given.TryGetProperty(member, out _)) return null;
            var text = $"{{ {member}: {string.Join(" | ", names)}, ... }}";
            return text.Length <= MaxExpectedChars ? text : null;
        }

        public JsonElement? Choose(JsonElement schema, JsonElement? value, int depth = 0)
        {
            if (depth > 16)
                return null;
            schema = Resolve(schema);
            if (schema.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var keyword in new[] { "anyOf", "oneOf" })
            {
                if (!schema.TryGetProperty(keyword, out var branches) || branches.ValueKind != JsonValueKind.Array || !branches.EnumerateArray().Any(HasShape))
                    continue;
                var cases = branches.EnumerateArray().Select(branch => Choose(branch, value, depth + 1)).OfType<JsonElement>()
                    .Where(branch => Admits(branch, value)).ToList();
                // A case known by which member it has: the one of whose members most were given.
                if (cases.Count > 1 && value is { ValueKind: JsonValueKind.Object } given)
                {
                    var most = cases.Max(Given);
                    if (most > 0) cases = [.. cases.Where(c => Given(c) == most)];
                    int Given(JsonElement branch) => branch.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
                        ? required.EnumerateArray().Count(name => given.TryGetProperty(name.GetString()!, out _)) : 0;
                }
                return cases.Count == 1 ? cases[0] : null;
            }
            return KindOf(schema) is "object" or "array" || schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Array ? schema : null;
        }

        /// <summary>Whether a case's literal fields are the value's. A case with none admits any value of its kind.</summary>
        private static bool Admits(JsonElement branch, JsonElement? value)
        {
            if (value is not { } given)
                return true;
            if (KindOf(branch) is { } kind && kind != (given.ValueKind switch { JsonValueKind.Object => "object", JsonValueKind.Array => "array", _ => kind }))
                return false;
            return given.ValueKind != JsonValueKind.Object || !branch.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object ||
                properties.EnumerateObject().All(property => property.Value.ValueKind != JsonValueKind.Object ||
                    !property.Value.TryGetProperty("const", out var literal) ||
                    given.TryGetProperty(property.Name, out var chosen) && JsonElement.DeepEquals(literal, chosen));
        }

        private JsonElement Resolve(JsonElement schema)
        {
            for (var hops = 0; hops < 32 && schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("$ref", out var reference) &&
                reference.ValueKind == JsonValueKind.String && TryResolve(reference.GetString()!, out var target); hops++)
                schema = target;
            return schema;
        }

        private bool TryResolve(string reference, out JsonElement target)
        {
            target = root;
            if (reference == "#")
                return true;
            if (!reference.StartsWith("#/", StringComparison.Ordinal))
                return false;
            foreach (var encoded in reference[2..].Split('/'))
            {
                var segment = ResultShapeText.Unescape(encoded);
                if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty(segment, out var child))
                    target = child;
                else if (target.ValueKind == JsonValueKind.Array && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < target.GetArrayLength())
                    target = target[index];
                else
                    return false;
            }
            return true;
        }

        private static string? KindOf(JsonElement schema) =>
            schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString()
            : schema.TryGetProperty("properties", out _) || schema.TryGetProperty("additionalProperties", out _) ? "object"
            : schema.TryGetProperty("items", out _) || schema.TryGetProperty("prefixItems", out _) ? "array"
            : schema.TryGetProperty("format", out _) ? "string"
            : null;

        /// <summary>Whether a branch declares a shape, and does not only constrain one (such as <c>required</c>).</summary>
        private static bool HasShape(JsonElement branch) =>
            branch.ValueKind == JsonValueKind.Object && branch.EnumerateObject().Any(static keyword => keyword.Name is
                "type" or "properties" or "additionalProperties" or "items" or "prefixItems" or "$ref" or "enum" or
                "const" or "anyOf" or "oneOf" or "allOf" or "format" or "nullable");
    }
}
