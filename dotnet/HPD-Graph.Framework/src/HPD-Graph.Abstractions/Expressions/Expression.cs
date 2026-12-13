using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Graph.Abstractions.Expressions;

/// <summary>
/// A value computed from literals, the graph's data and operators. A condition is an expression that returns a
/// boolean. Written as JSON: a literal is a number, string, boolean or null (a literal object or list is
/// <c>{"literal": ...}</c>), a reference is a string that is exactly <c>"${path}"</c> (<c>"${item.field}"</c> for the
/// current item of a list operator), a string with <c>${...}</c> among other text builds text, an array is a list of
/// expressions (the same as <c>{"list": [...]}</c>), and an operator is a one-key object whose value is its argument
/// list: <c>{"in": ["${status}", ["open", "new"]]}</c>. The operator's own array is always its argument list, so one
/// list argument is written <c>{"length": [[1, 2, 3]]}</c>; any other value is its one argument. When the operator
/// declares options, the last element is its options object exactly when every key is a declared option:
/// <c>{"equals": ["${a}", "x", {"ignoreCase": true}]}</c>. Option names are never operator names. A JSON date string
/// is text; <c>dateTime</c> and <c>date</c> read it as a date.
/// </summary>
[JsonConverter(typeof(ExpressionJsonConverter))]
public abstract record Expression
{
    private protected Expression()
    {
    }

    /// <summary>A literal value.</summary>
    public static LiteralExpression Literal(JsonElement value) => new(value);

    /// <summary>
    /// A literal of a .NET value: null, a boolean, a number (written exactly), text (also a char, enum name, Guid or
    /// Uri), a list of such values, a string-keyed dictionary of them, or a <see cref="JsonElement"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The value has another type. Dates, date-times and durations are written
    /// with their operators instead.</exception>
    public static LiteralExpression Constant(object? value)
    {
        if (value is JsonElement json)
            return new LiteralExpression(json);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteConstant(writer, value);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return new LiteralExpression(document.RootElement);
    }

    private static void WriteConstant(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case JsonElement json:
                json.WriteTo(writer);
                return;
            case bool flag:
                writer.WriteBooleanValue(flag);
                return;
            case string or char or Enum or Guid or Uri:
                writer.WriteStringValue(value.ToString());
                return;
            case byte or sbyte or short or ushort or int or uint or long or ulong or decimal or BigInteger or Int128 or UInt128:
                writer.WriteRawValue(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture), skipInputValidation: true);
                return;
            case double or float:
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (!double.IsFinite(number))
                    throw new ArgumentException($"{number} is not a finite number.", nameof(value));
                writer.WriteRawValue(((IFormattable)value).ToString("R", CultureInfo.InvariantCulture), skipInputValidation: true);
                return;
            case IDictionary map:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in map)
                {
                    writer.WritePropertyName(entry.Key as string
                        ?? throw new ArgumentException("A literal object has text keys.", nameof(value)));
                    WriteConstant(writer, entry.Value);
                }
                writer.WriteEndObject();
                return;
            case IReadOnlyDictionary<string, object?> map:
                writer.WriteStartObject();
                foreach (var (key, item) in map)
                {
                    writer.WritePropertyName(key);
                    WriteConstant(writer, item);
                }
                writer.WriteEndObject();
                return;
            case IEnumerable items:
                writer.WriteStartArray();
                foreach (var item in items)
                    WriteConstant(writer, item);
                writer.WriteEndArray();
                return;
            default:
                throw new ArgumentException(
                    $"A {value.GetType().Name} is not a literal; give a number, text, boolean, null, list or object.",
                    nameof(value));
        }
    }

    /// <summary>A path into the graph's data.</summary>
    public static PathExpression Path(string path) => new(path);

    /// <summary>The current item of a list operator, or a field of it.</summary>
    public static ItemExpression Item(string? path = null) => new(path);

    /// <summary>An operator applied to arguments.</summary>
    public static OperatorExpression Operator(string name, params Expression[] arguments) => new(name, arguments);

    /// <summary>An operator applied to arguments, with options such as <c>{"ignoreCase": true}</c>.</summary>
    public static OperatorExpression Operator(string name, JsonElement options, params Expression[] arguments) =>
        new(name, arguments, options);

    /// <summary>A readable form of the expression, for logs, events and diagrams.</summary>
    public string GetDescription()
    {
        var builder = new StringBuilder();
        ExpressionDescription.Write(builder, this, nested: false);
        return builder.ToString();
    }

    /// <summary>The expression's JSON form.</summary>
    public sealed override string ToString() => ExpressionJsonConverter.ToJson(this);
}

/// <summary>A literal value. Numbers keep their exact JSON text.</summary>
public sealed record LiteralExpression : Expression
{
    public LiteralExpression(JsonElement value)
    {
        Value = value.ValueKind == JsonValueKind.Undefined
            ? throw new ArgumentException("A literal needs a value.", nameof(value))
            : value.Clone();
    }

    public JsonElement Value { get; }

    public bool Equals(LiteralExpression? other) =>
        other is not null && JsonElement.DeepEquals(Value, other.Value) &&
        (Value.ValueKind != JsonValueKind.Number || Value.GetRawText() == other.Value.GetRawText());

    // Consistent with deep equality, which ignores formatting inside lists and objects.
    public override int GetHashCode() => Value.ValueKind switch
    {
        JsonValueKind.Number => HashCode.Combine(Value.ValueKind, Value.GetRawText()),
        JsonValueKind.String => HashCode.Combine(Value.ValueKind, Value.GetString()),
        JsonValueKind.Array => HashCode.Combine(Value.ValueKind, Value.GetArrayLength()),
        _ => Value.ValueKind.GetHashCode()
    };

}

/// <summary>
/// A path into the graph's data, in the grammar of <see cref="ExpressionPath"/>: a field of the source node's outputs
/// (<c>ticket.items[0].id</c>, <c>meta["content-type"]</c>), <c>$nodes.{node}.{field}</c> for another node's outputs,
/// or <c>$input.{name}</c> for the graph's input.
/// </summary>
public sealed record PathExpression : Expression
{
    public PathExpression(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!ExpressionPath.TryParse(path, out var parsed, out var error))
            throw new ArgumentException(error, nameof(path));
        if (parsed!.Segments[0] is { Quoted: false, Name: ExpressionJson.ItemName })
            throw new ArgumentException("A path that starts with 'item' reads the current item; use an ItemExpression.", nameof(path));
        Path = path;
        Parsed = parsed;
    }

    public new string Path { get; }

    /// <summary>The segments of <see cref="Path"/>.</summary>
    public ExpressionPath Parsed { get; }

    public bool Equals(PathExpression? other) => other is not null && Path == other.Path;

    public override int GetHashCode() => Path.GetHashCode(StringComparison.Ordinal);
}

/// <summary>
/// The current item inside a list operator, or a part of it when <see cref="Path"/> is given: a path relative to the
/// item, such as <c>id</c>, <c>tags[0]</c> or <c>["content-type"]</c>.
/// </summary>
public sealed record ItemExpression : Expression
{
    public ItemExpression(string? path)
    {
        if (path is not null)
        {
            if (path.Length == 0)
                throw new ArgumentException("An item path cannot be empty; leave it out to read the item itself.", nameof(path));
            if (!ExpressionPath.TryParseRelative(path, out var parsed, out var error))
                throw new ArgumentException(error, nameof(path));
            Parsed = parsed;
        }
        Path = path;
    }

    public new string? Path { get; }

    /// <summary>The segments of <see cref="Path"/>, or null for the item itself.</summary>
    public ExpressionPath? Parsed { get; }

    public bool Equals(ItemExpression? other) => other is not null && Path == other.Path;

    public override int GetHashCode() => Path?.GetHashCode(StringComparison.Ordinal) ?? 0;
}

/// <summary>
/// Text built from literal text and references, written as a string with <c>${...}</c> among other text:
/// <c>"Ticket ${ticket.id} is ${ticket.status}"</c>. Each reference is inserted as text: strings as they are, numbers
/// without exponent noise, booleans as <c>true</c>/<c>false</c>, dates in ISO 8601 and null as empty text; a list or
/// object is <c>type_mismatch</c>.
/// </summary>
public sealed record TextExpression : Expression
{
    public TextExpression(IReadOnlyList<Expression> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Any(part => part is not (PathExpression or ItemExpression or
                LiteralExpression { Value.ValueKind: JsonValueKind.String })))
            throw new ArgumentException("A text's parts are literal text and references.", nameof(parts));
        if (!parts.Any(part => part is PathExpression or ItemExpression))
            throw new ArgumentException("A text without references is a literal.", nameof(parts));
        Parts = [.. parts];
    }

    public IReadOnlyList<Expression> Parts { get; }

    public bool Equals(TextExpression? other) => other is not null && Parts.SequenceEqual(other.Parts);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var part in Parts)
            hash.Add(part);
        return hash.ToHashCode();
    }
}

/// <summary>
/// An operator applied to its operands (<see cref="Arguments"/>), with its options object when it has one. In JSON the
/// options object is the last element of the argument list.
/// </summary>
public sealed record OperatorExpression : Expression
{
    public OperatorExpression(string @operator, IReadOnlyList<Expression> arguments, JsonElement? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(@operator);
        ArgumentNullException.ThrowIfNull(arguments);
        if (ExpressionJson.IsReservedKey(@operator))
            throw new ArgumentException($"'{@operator}' is not an operator.", nameof(@operator));
        if (arguments.Any(argument => argument is null))
            throw new ArgumentException("An argument cannot be null; use a null literal.", nameof(arguments));
        if (options is { ValueKind: not JsonValueKind.Object })
            throw new ArgumentException("Options are a JSON object.", nameof(options));
        Operator = @operator;
        Arguments = [.. arguments];
        Options = options?.Clone();
    }

    public new string Operator { get; }

    /// <summary>The operands, without the options object.</summary>
    public IReadOnlyList<Expression> Arguments { get; }

    /// <summary>The options object, such as <c>{"ignoreCase": true}</c>, or null.</summary>
    public JsonElement? Options { get; }

    /// <summary>
    /// A <c>list</c> read from a bare JSON array, <c>["a", "b"]</c>, rather than <c>{"list": ["a", "b"]}</c>. It is
    /// written back the same way and locations inside it follow the array; it is not part of equality.
    /// </summary>
    public bool WrittenAsArray { get; internal init; }

    public bool Equals(OperatorExpression? other) =>
        other is not null && Operator == other.Operator && Arguments.SequenceEqual(other.Arguments) &&
        (Options is { } options ? other.Options is { } others && JsonElement.DeepEquals(options, others) : other.Options is null);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Operator);
        foreach (var argument in Arguments)
            hash.Add(argument);
        if (Options is { } options)
            foreach (var property in options.EnumerateObject())
                hash.Add(property.Name);
        return hash.ToHashCode();
    }
}
