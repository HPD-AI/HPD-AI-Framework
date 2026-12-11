using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent.TUI.Threads;

/// <summary>The shape of one tool-call argument value.</summary>
public enum ToolArgumentKind
{
    /// <summary>The value is absent or of an unknown kind.</summary>
    Missing,
    /// <summary>A JSON null.</summary>
    Null,
    /// <summary>A JSON object.</summary>
    Object,
    /// <summary>A JSON array.</summary>
    Array,
    /// <summary>A JSON string.</summary>
    String,
    /// <summary>A JSON number.</summary>
    Number,
    /// <summary>A JSON boolean.</summary>
    Boolean
}

/// <summary>
/// Read-only, non-throwing access to a tool call's arguments, for display. It does not validate them; the function
/// binder does that.
/// </summary>
public sealed class ToolCallArguments
{
    private ToolCallArguments(string rawJson, ToolArgumentValue root, bool isValidJson, string? diagnostic)
    {
        RawJson = rawJson;
        Root = root;
        IsValidJson = isValidJson;
        Diagnostic = diagnostic;
    }

    /// <summary>Arguments not yet known.</summary>
    public static ToolCallArguments Empty { get; } = new(string.Empty, default, isValidJson: false, "Tool arguments are empty.");

    /// <summary>The arguments as received.</summary>
    public string RawJson { get; }

    /// <summary>Whether <see cref="RawJson"/> parsed as JSON.</summary>
    public bool IsValidJson { get; }

    /// <summary>Whether the arguments are a JSON object.</summary>
    public bool IsObject => IsValidJson && Root.IsObject;

    /// <summary>The root value.</summary>
    public ToolArgumentValue Root { get; }

    /// <summary>Why the arguments could not be read, when <see cref="IsValidJson"/> is false.</summary>
    public string? Diagnostic { get; }

    /// <summary>Parses arguments; invalid or empty JSON gives an instance with <see cref="IsValidJson"/> false.</summary>
    /// <param name="rawJson">The arguments JSON.</param>
    public static ToolCallArguments Parse(string? rawJson)
    {
        var raw = rawJson ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return new ToolCallArguments(raw, default, isValidJson: false, "Tool arguments are empty.");

        try
        {
            return new ToolCallArguments(raw, new ToolArgumentValue(JsonNode.Parse(raw)), isValidJson: true, diagnostic: null);
        }
        catch (JsonException)
        {
            return new ToolCallArguments(raw, default, isValidJson: false, "Tool arguments are not valid JSON.");
        }
    }
}

/// <summary>A read-only view of one value in a tool call's arguments.</summary>
public readonly struct ToolArgumentValue
{
    private readonly JsonNode? _node;

    internal ToolArgumentValue(JsonNode? node) => _node = node;

    /// <summary>The value's kind.</summary>
    public ToolArgumentKind Kind => _node switch
    {
        null => ToolArgumentKind.Null,
        JsonObject => ToolArgumentKind.Object,
        JsonArray => ToolArgumentKind.Array,
        JsonValue value when value.TryGetValue<string>(out _) => ToolArgumentKind.String,
        JsonValue value when value.TryGetValue<bool>(out _) => ToolArgumentKind.Boolean,
        JsonValue value when value.TryGetValue<JsonElement>(out var element) &&
                            element.ValueKind == JsonValueKind.Number => ToolArgumentKind.Number,
        JsonValue value when value.GetValueKind() == JsonValueKind.Number => ToolArgumentKind.Number,
        _ => ToolArgumentKind.Missing
    };

    /// <summary>Whether the value is an object.</summary>
    public bool IsObject => _node is JsonObject;

    /// <summary>Whether the value is an array.</summary>
    public bool IsArray => _node is JsonArray;

    /// <summary>Gets a property of an object value.</summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The property's value.</param>
    public bool TryGetProperty(string name, out ToolArgumentValue value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (_node is JsonObject obj && obj.TryGetPropertyValue(name, out var node))
        {
            value = new ToolArgumentValue(node);
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Gets a property that is an object.</summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The property's value.</param>
    public bool TryGetObject(string name, out ToolArgumentValue value)
        => TryGetProperty(name, out value) && value.IsObject;

    /// <summary>Gets a property that is an array.</summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The property's value.</param>
    public bool TryGetArray(string name, out ToolArgumentValue value)
        => TryGetProperty(name, out value) && value.IsArray;

    /// <summary>Gets a string property.</summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The string.</param>
    public bool TryGetString(string name, out string? value)
    {
        value = null;
        return TryGetProperty(name, out var property) && property.TryGetString(out value);
    }

    /// <summary>Gets a 32-bit integer property.</summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The integer.</param>
    public bool TryGetInt32(string name, out int value)
    {
        value = default;
        return TryGetProperty(name, out var property) && property.TryGetInt32(out value);
    }

    /// <summary>Gets a boolean property.</summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The boolean.</param>
    public bool TryGetBoolean(string name, out bool value)
    {
        value = default;
        return TryGetProperty(name, out var property) && property.TryGetBoolean(out value);
    }

    /// <summary>Gets the value as a string.</summary>
    /// <param name="value">The string.</param>
    public bool TryGetString(out string? value)
    {
        value = null;
        if (_node is JsonValue node && node.TryGetValue<string>(out var text))
        {
            value = text;
            return true;
        }

        return false;
    }

    /// <summary>Gets the value as a 32-bit integer.</summary>
    /// <param name="value">The integer.</param>
    public bool TryGetInt32(out int value)
    {
        value = default;
        if (_node is not JsonValue node)
            return false;
        if (node.TryGetValue(out value))
            return true;
        return node.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.Number &&
               element.TryGetInt32(out value);
    }

    /// <summary>Gets the value as a boolean.</summary>
    /// <param name="value">The boolean.</param>
    public bool TryGetBoolean(out bool value)
    {
        value = default;
        return _node is JsonValue node && node.TryGetValue(out value);
    }

    /// <summary>The items of an array value; empty for any other value.</summary>
    public IReadOnlyList<ToolArgumentValue> EnumerateArray()
        => _node is JsonArray array ? array.Select(static node => new ToolArgumentValue(node)).ToArray() : [];

    /// <summary>The value as compact JSON; empty when missing.</summary>
    public override string ToString() => _node?.ToJsonString() ?? "null";
}
