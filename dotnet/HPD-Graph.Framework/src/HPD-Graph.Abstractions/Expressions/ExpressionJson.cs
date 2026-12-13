using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Graph.Abstractions.Expressions;

/// <summary>Reads and writes the JSON form of an <see cref="Expression"/>.</summary>
public static class ExpressionJson
{
    public const string LiteralKey = "literal";

    /// <summary>The name a reference starts with to read the current item of a list operator.</summary>
    public const string ItemName = "item";

    /// <summary>Whether a name is a key that is not an operator.</summary>
    public static bool IsReservedKey(string name) => name is LiteralKey;

    /// <summary>Reads an expression. A malformed one throws <see cref="JsonException"/>.</summary>
    public static Expression Read(JsonElement json) => Read(json, "$");

    /// <summary>Reads an expression from its JSON text.</summary>
    public static Expression Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Read(document.RootElement);
    }

    public static void Write(Utf8JsonWriter writer, Expression expression)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(expression);
        switch (expression)
        {
            case LiteralExpression { Value.ValueKind: JsonValueKind.Object or JsonValueKind.Array } literal:
                writer.WriteStartObject();
                writer.WritePropertyName(LiteralKey);
                literal.Value.WriteTo(writer);
                writer.WriteEndObject();
                break;
            case LiteralExpression { Value.ValueKind: JsonValueKind.String } text:
                writer.WriteStringValue(Escape(text.Value.GetString()!));
                break;
            case LiteralExpression literal:
                literal.Value.WriteTo(writer);
                break;
            case PathExpression or ItemExpression:
                writer.WriteStringValue(Reference(expression));
                break;
            case TextExpression text:
                writer.WriteStringValue(Template(text));
                break;
            case OperatorExpression op:
                var options = ExpressionSyntax.Options(op);
                writer.WriteStartObject();
                writer.WritePropertyName(op.Operator);
                writer.WriteStartArray();
                for (var index = 0; index < op.Arguments.Count; index++)
                {
                    if (options is not null && index == op.Arguments.Count - 1)
                        options.Value.WriteTo(writer);
                    else
                        Write(writer, op.Arguments[index]);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
                break;
            default:
                throw new ArgumentException($"Unknown expression {expression.GetType().Name}.", nameof(expression));
        }
    }

    /// <summary>The compact JSON text of an expression.</summary>
    public static string ToJson(Expression expression)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, expression);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The expression as a JSON element.</summary>
    public static JsonElement ToElement(Expression expression)
    {
        using var document = JsonDocument.Parse(ToJson(expression));
        return document.RootElement.Clone();
    }

    /// <summary>
    /// The written form of a reference: <c>${path}</c>, or <c>${item}</c> and <c>${item.field}</c> for the current item.
    /// </summary>
    public static string Reference(Expression reference) => reference switch
    {
        PathExpression path => "${" + path.Path + "}",
        ItemExpression { Path: null } => "${" + ItemName + "}",
        ItemExpression item => "${" + ItemName + (item.Path!.StartsWith('[') ? "" : ".") + item.Path + "}",
        _ => throw new ArgumentException("Not a reference.", nameof(reference))
    };

    /// <summary>Literal text as written: each <c>${</c> doubled to <c>$${</c>.</summary>
    private static string Escape(string text) => text.Replace("${", "$${", StringComparison.Ordinal);

    private static string Template(TextExpression text)
    {
        var builder = new StringBuilder();
        foreach (var part in text.Parts)
        {
            if (part is LiteralExpression literal)
            {
                builder.Append(Escape(literal.Value.GetString()!));
                continue;
            }
            // Literal text ending in '$' would join the reference after it into an escape.
            if (builder.Length > 0 && builder[^1] == '$')
                throw new ArgumentException("Text cannot have '$' just before a reference; it would read as an escape.");
            builder.Append(Reference(part));
        }
        return builder.ToString();
    }

    /// <summary>
    /// Reads a string: exactly one <c>${path}</c> is that reference, text with <c>${...}</c> among other text is a
    /// <see cref="TextExpression"/>, <c>$${</c> is a literal <c>${</c>, and any other string is literal text.
    /// </summary>
    private static Expression ReadString(string text, string at)
    {
        if (!text.Contains("${", StringComparison.Ordinal))
            return Text(text);

        var parts = new List<Expression>();
        var literal = new StringBuilder();
        for (var index = 0; index < text.Length;)
        {
            if (string.CompareOrdinal(text, index, "$${", 0, 3) == 0)
            {
                literal.Append("${");
                index += 3;
                continue;
            }
            if (string.CompareOrdinal(text, index, "${", 0, 2) == 0)
            {
                var end = ExpressionPath.FindReferenceEnd(text, index + 2);
                if (end < 0)
                    throw LoadError(ExpressionErrorCode.InvalidReference, at,
                        $"'${{' in \"{text}\" has no closing '}}'. Write '$${{' for a literal '${{'.");
                var inner = text[(index + 2)..end];
                if (inner.Trim().Length == 0)
                    throw LoadError(ExpressionErrorCode.InvalidReference, at, $"\"{text}\" has an empty reference '${{}}'.");
                if (!ExpressionPath.TryParse(inner, out var path, out var error))
                    throw LoadError(ExpressionErrorCode.InvalidPath, at, error!);
                if (literal.Length > 0)
                {
                    parts.Add(Text(literal.ToString()));
                    literal.Clear();
                }
                parts.Add(path!.Segments[0] is { Quoted: false, Name: ItemName }
                    ? new ItemExpression(path.Segments.Count == 1 ? null : ExpressionPath.Rest(inner, path))
                    : new PathExpression(inner));
                index = end + 1;
                continue;
            }
            literal.Append(text[index]);
            index++;
        }
        if (literal.Length > 0)
            parts.Add(Text(literal.ToString()));

        return parts switch
        {
            [LiteralExpression only] => only,
            [PathExpression or ItemExpression] => parts[0],
            _ => new TextExpression(parts)
        };
    }

    // A reader error carries its expression error code: the message starts with the code and the inner exception holds it.
    private static JsonException LoadError(ExpressionErrorCode code, string at, string message)
    {
        var inner = new ExpressionException(code, message);
        return new JsonException($"{at}: {inner.Message}", inner);
    }

    private static LiteralExpression Text(string text) => new(JsonSerializer.SerializeToElement(text, ExpressionJsonContext.Default.String));

    private static Expression Read(JsonElement json, string at)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.String:
                return ReadString(json.GetString()!, at);
            case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null:
                return new LiteralExpression(json);
            case JsonValueKind.Array:
                throw new JsonException(
                    $"{at}: a list is written {{\"literal\": [...]}}, or {{\"list\": [...]}} to build one from expressions.");
            case JsonValueKind.Object:
                break;
            default:
                throw new JsonException($"{at}: not an expression.");
        }

        var count = 0;
        JsonProperty only = default;
        foreach (var property in json.EnumerateObject())
        {
            only = property;
            count++;
        }
        if (count != 1)
        {
            throw new JsonException(
                $"{at}: an expression object has exactly one key (an operator or \"literal\"). " +
                "An object value is written {\"literal\": {...}}.");
        }

        var name = only.Name;
        var value = only.Value;
        switch (name)
        {
            case LiteralKey:
                return new LiteralExpression(value);
        }

        if (string.IsNullOrWhiteSpace(name))
            throw new JsonException($"{at}: an operator needs a name.");

        var elements = value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : new[] { value };
        var descriptor = ExpressionOperators.Descriptor(name);
        var arguments = new List<Expression>(elements.Length);
        for (var index = 0; index < elements.Length; index++)
        {
            var element = elements[index];
            arguments.Add(index == elements.Length - 1 && descriptor is { HasOptions: true } &&
                          ExpressionSyntax.IsOptionsObject(descriptor, element)
                ? new LiteralExpression(element)
                : Read(element, $"{at}.{name}[{index}]"));
        }
        return new OperatorExpression(name, arguments);
    }
}

/// <summary>Writes and reads an <see cref="Expression"/> in its JSON form.</summary>
public sealed class ExpressionJsonConverter : JsonConverter<Expression>
{
    public override Expression Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return ExpressionJson.Read(document.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, Expression value, JsonSerializerOptions options) =>
        ExpressionJson.Write(writer, value);

    internal static string ToJson(Expression expression) => ExpressionJson.ToJson(expression);
}

/// <summary>How an operator's arguments divide into operands and an options object.</summary>
public static class ExpressionSyntax
{
    /// <summary>
    /// The options object of an operator expression, when it has one: the last argument of an operator that declares
    /// options, when it is a literal object of declared options that is not needed as an operand.
    /// </summary>
    public static JsonElement? Options(OperatorExpression expression) =>
        ExpressionOperators.Descriptor(expression.Operator) is { } descriptor ? Options(expression, descriptor) : null;

    /// <inheritdoc cref="Options(OperatorExpression)"/>
    public static JsonElement? Options(OperatorExpression expression, OperatorDescriptor descriptor)
    {
        if (!descriptor.HasOptions || expression.Arguments.Count == 0 ||
            expression.Arguments[^1] is not LiteralExpression literal || !IsOptionsObject(descriptor, literal.Value))
            return null;
        // The object is options when the arguments before it are enough operands, and it could not be an operand
        // itself: there is no room for one more, or the operand there cannot be an object.
        var operands = expression.Arguments.Count - 1;
        if (operands < descriptor.MinArity)
            return null;
        if (descriptor.MaxArity is { } max)
        {
            if (operands > max)
                return null;
            if (operands == max)
                return literal.Value;
        }
        return descriptor.OperandType(operands).HasFlag(ExpressionTypes.Object) ? null : literal.Value;
    }

    /// <summary>The operands of an operator expression: its arguments without the options object.</summary>
    public static IReadOnlyList<Expression> Operands(OperatorExpression expression, OperatorDescriptor? descriptor)
    {
        var options = descriptor is null ? null : Options(expression, descriptor);
        return options is null ? expression.Arguments : expression.Arguments.Take(expression.Arguments.Count - 1).ToList();
    }

    /// <summary>Whether a JSON value is an object every key of which is an option the operator declares.</summary>
    public static bool IsOptionsObject(OperatorDescriptor descriptor, JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var property in json.EnumerateObject())
        {
            if (descriptor.Option(property.Name) is null)
                return false;
        }
        return true;
    }
}

/// <summary>Writes the readable form of an expression.</summary>
internal static class ExpressionDescription
{
    internal static void Write(StringBuilder builder, Expression expression, bool nested)
    {
        switch (expression)
        {
            case LiteralExpression literal:
                builder.Append(literal.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                    ? ExpressionJson.ToJson(literal)
                    : literal.Value.GetRawText());
                return;
            case PathExpression path:
                builder.Append(path.Path);
                return;
            case ItemExpression item:
                builder.Append(item.Path is null ? "item" : $"item.{item.Path}");
                return;
            case TextExpression text:
                builder.Append('"');
                foreach (var part in text.Parts)
                    builder.Append(part is LiteralExpression literal ? literal.Value.GetString() : ExpressionJson.Reference(part));
                builder.Append('"');
                return;
            case OperatorExpression op:
                var descriptor = ExpressionOperators.Descriptor(op.Operator);
                var options = descriptor is null ? null : ExpressionSyntax.Options(op, descriptor);
                var operands = ExpressionSyntax.Operands(op, descriptor);
                if (descriptor?.Symbol is { } symbol && operands.Count >= 1)
                {
                    if (nested)
                        builder.Append('(');
                    if (operands.Count == 1)
                    {
                        builder.Append(symbol).Append(' ');
                        Write(builder, operands[0], nested: true);
                    }
                    else
                    {
                        for (var index = 0; index < operands.Count; index++)
                        {
                            if (index > 0)
                                builder.Append(' ').Append(symbol).Append(' ');
                            Write(builder, operands[index], nested: true);
                        }
                    }
                    AppendOptions(builder, options);
                    if (nested)
                        builder.Append(')');
                    return;
                }

                builder.Append(op.Operator).Append('(');
                for (var index = 0; index < operands.Count; index++)
                {
                    if (index > 0)
                        builder.Append(", ");
                    Write(builder, operands[index], nested: false);
                }
                AppendOptions(builder, options);
                builder.Append(')');
                return;
        }
    }

    private static void AppendOptions(StringBuilder builder, JsonElement? options)
    {
        if (options is not { } value)
            return;
        foreach (var option in value.EnumerateObject())
        {
            builder.Append(option.Value.ValueKind == JsonValueKind.True
                ? $" [{option.Name}]"
                : $" [{option.Name}: {option.Value.GetRawText()}]");
        }
    }
}

[JsonSerializable(typeof(string))]
internal sealed partial class ExpressionJsonContext : JsonSerializerContext;
