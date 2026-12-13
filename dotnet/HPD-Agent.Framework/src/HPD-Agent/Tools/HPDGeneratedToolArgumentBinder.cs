using System.Text.Json;
using System.Globalization;

namespace HPD.Agent;

/// <summary>
/// Provides exact, reflection-free JSON primitives used by generated AI-function binders.
/// </summary>
public static class HPDGeneratedToolArgumentBinder
{
    /// <summary>Requires an object at the supplied contract path.</summary>
    public static void RequireObject(JsonElement value, string path)
    {
        if (value.ValueKind is not JsonValueKind.Object)
            Throw(path, "invalid_json_kind", "Expected an object.", value);
    }

    /// <summary>Requires an array at the supplied contract path.</summary>
    public static void RequireArray(JsonElement value, string path)
    {
        if (value.ValueKind is not JsonValueKind.Array)
            Throw(path, "invalid_json_kind", "Expected an array.", value);
    }

    /// <summary>Gets one required property using exact ordinal name matching.</summary>
    public static JsonElement GetRequiredProperty(JsonElement value, string name, string path)
    {
        RequireObject(value, path);
        var found = false;
        var result = default(JsonElement);
        foreach (var property in value.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.Ordinal))
                continue;
            if (found)
                Throw(Append(path, name), "duplicate_property", $"Property '{name}' occurs more than once.", property.Value);
            found = true;
            result = property.Value;
        }

        if (!found)
            Throw(Append(path, name), "missing_required_property", $"Required property '{name}' is missing.");
        return result;
    }

    /// <summary>Attempts to get one optional property using exact ordinal name matching.</summary>
    public static bool TryGetOptionalProperty(JsonElement value, string name, string path, out JsonElement result)
    {
        RequireObject(value, path);
        var found = false;
        result = default;
        foreach (var property in value.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.Ordinal))
                continue;
            if (found)
                Throw(Append(path, name), "duplicate_property", $"Property '{name}' occurs more than once.", property.Value);
            found = true;
            result = property.Value;
        }
        return found;
    }

    /// <summary>Rejects duplicate and unknown properties using exact ordinal names.</summary>
    public static void ValidateProperties(JsonElement value, string path, params string[] expectedNames)
    {
        RequireObject(value, path);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                Throw(Append(path, property.Name), "duplicate_property", $"Property '{property.Name}' occurs more than once.", property.Value);
            if (!expectedNames.Contains(property.Name, StringComparer.Ordinal))
                Throw(Append(path, property.Name), "unknown_property", $"Property '{property.Name}' is not allowed.", property.Value);
        }
    }

    /// <summary>Binds a JSON string.</summary>
    public static string BindString(JsonElement value, string path) =>
        value.ValueKind is JsonValueKind.String
            ? value.GetString()!
            : throw Error(path, "invalid_json_kind", "Expected a string.", value);

    /// <summary>Binds a single-character JSON string.</summary>
    public static char BindChar(JsonElement value, string path)
    {
        var text = BindString(value, path);
        if (text.Length != 1)
            Throw(path, "invalid_string_value", "Expected a string containing exactly one character.");
        return text[0];
    }

    /// <summary>Binds a JSON boolean.</summary>
    public static bool BindBoolean(JsonElement value, string path) =>
        value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw Error(path, "invalid_json_kind", "Expected a boolean.");

    /// <summary>Binds a signed byte.</summary>
    public static sbyte BindSByte(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetSByte());
    /// <summary>Binds an unsigned byte.</summary>
    public static byte BindByte(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetByte());
    /// <summary>Binds a 16-bit signed integer.</summary>
    public static short BindInt16(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetInt16());
    /// <summary>Binds a 16-bit unsigned integer.</summary>
    public static ushort BindUInt16(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetUInt16());
    /// <summary>Binds a 32-bit signed integer.</summary>
    public static int BindInt32(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetInt32());
    /// <summary>Binds a 32-bit unsigned integer.</summary>
    public static uint BindUInt32(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetUInt32());
    /// <summary>Binds a 64-bit signed integer.</summary>
    public static long BindInt64(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetInt64());
    /// <summary>Binds a 64-bit unsigned integer.</summary>
    public static ulong BindUInt64(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetUInt64());
    /// <summary>Binds a single-precision number.</summary>
    public static float BindSingle(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetSingle());
    /// <summary>Binds a double-precision number.</summary>
    public static double BindDouble(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetDouble());
    /// <summary>Binds a decimal number.</summary>
    public static decimal BindDecimal(JsonElement value, string path) => ReadNumber(value, path, static element => element.GetDecimal());

    /// <summary>Binds a GUID string.</summary>
    public static Guid BindGuid(JsonElement value, string path) =>
        Guid.TryParse(BindString(value, path), out var result)
            ? result
            : throw Error(path, "invalid_string_value", "Expected a UUID string.");

    /// <summary>Binds an RFC 3339 date-time string.</summary>
    public static DateTime BindDateTime(JsonElement value, string path)
    {
        if (value.ValueKind is JsonValueKind.String && value.TryGetDateTime(out var result)) return result;
        throw Error(path, "invalid_string_value", "Expected a date-time string.");
    }

    /// <summary>Binds an RFC 3339 date-time-offset string.</summary>
    public static DateTimeOffset BindDateTimeOffset(JsonElement value, string path)
    {
        if (value.ValueKind is JsonValueKind.String && value.TryGetDateTimeOffset(out var result)) return result;
        throw Error(path, "invalid_string_value", "Expected a date-time string.");
    }

    /// <summary>Binds an ISO calendar-date string.</summary>
    public static DateOnly BindDateOnly(JsonElement value, string path) =>
        DateOnly.TryParseExact(BindString(value, path), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var result)
            ? result
            : throw Error(path, "invalid_string_value", "Expected a date string in yyyy-MM-dd format.");

    /// <summary>Binds an invariant time-of-day string.</summary>
    public static TimeOnly BindTimeOnly(JsonElement value, string path) =>
        TimeOnly.TryParse(BindString(value, path), CultureInfo.InvariantCulture, DateTimeStyles.None, out var result)
            ? result
            : throw Error(path, "invalid_string_value", "Expected a time string.");

    /// <summary>Binds an invariant duration string.</summary>
    public static TimeSpan BindTimeSpan(JsonElement value, string path) =>
        TimeSpan.TryParse(BindString(value, path), CultureInfo.InvariantCulture, out var result)
            ? result
            : throw Error(path, "invalid_string_value", "Expected a duration string.");

    /// <summary>Binds an opaque JSON value as a detached copy.</summary>
    public static JsonElement BindJsonValue(JsonElement value, string path) =>
        value.ValueKind is JsonValueKind.Undefined
            ? throw Error(path, "missing_required_property", "A JSON value is required.")
            : value.Clone();

    /// <summary>
    /// Selects the case of a key-discriminated union: the object must carry exactly one of <paramref name="keys"/>.
    /// </summary>
    /// <param name="value">The union object.</param>
    /// <param name="path">The contract path of the union object.</param>
    /// <param name="keys">The case keys, in declaration order.</param>
    /// <returns>The one case key the object carries.</returns>
    public static string SelectUnionKey(JsonElement value, string path, params string[] keys)
    {
        RequireObject(value, path);
        var present = new List<string>(1);
        foreach (var property in value.EnumerateObject())
        {
            if (Array.IndexOf(keys, property.Name) < 0)
                continue;
            if (present.Contains(property.Name, StringComparer.Ordinal))
                Throw(Append(path, property.Name), "duplicate_property", $"Property '{property.Name}' occurs more than once.", property.Value);
            present.Add(property.Name);
        }

        if (present.Count == 1)
            return present[0];
        var expected = "Expected exactly one of the keys " + JoinQuoted(keys, "or") + "; ";
        if (present.Count == 0)
            throw Error(path, "missing_union_key", expected + "the object has none of them.", value, keys);
        present.Sort((left, right) => Array.IndexOf(keys, left).CompareTo(Array.IndexOf(keys, right)));
        throw Error(
            path,
            "ambiguous_union_key",
            expected + "the object has " + JoinQuoted(present, "and") + ". Keep only one of them.",
            value,
            keys);
    }

    /// <summary>
    /// Selects the case of a key-discriminated union that also has an open-key case: the object has either one
    /// of <paramref name="keys"/> (and at most that case's other members), or only keys that are none of them.
    /// </summary>
    /// <param name="value">The union object.</param>
    /// <param name="path">The contract path of the union object.</param>
    /// <param name="keys">The keys of the other cases, in declaration order.</param>
    /// <param name="companions">The other member names of those cases, which may accompany a case key.</param>
    /// <returns>The one case key the object carries, or <see langword="null"/> for the open-key case.</returns>
    public static string? SelectOpenUnionKey(JsonElement value, string path, string[] keys, string[] companions)
    {
        RequireObject(value, path);
        var present = new List<string>(2);
        var reserved = 0;
        var total = 0;
        foreach (var property in value.EnumerateObject())
        {
            total++;
            var isReserved = Array.IndexOf(keys, property.Name) >= 0;
            if (isReserved && present.Contains(property.Name, StringComparer.Ordinal))
                Throw(Append(path, property.Name), "duplicate_property", $"Property '{property.Name}' occurs more than once.", property.Value);
            if (isReserved)
                reserved++;
            if (isReserved || Array.IndexOf(companions, property.Name) < 0)
                present.Add(property.Name);
        }

        var expected = "Expected exactly one of the keys " + JoinQuoted(keys, "or") + ", or one other key; ";
        if (total == 0)
            throw Error(path, "missing_union_key", expected + "the object has no keys.", value, keys);
        if (reserved == 0)
            return null;
        if (reserved == 1 && present.Count == 1)
            return present[0];
        throw Error(
            path,
            "ambiguous_union_key",
            expected + "the object has " + JoinQuoted(present, "and") + ". Keep only one of them.",
            value,
            keys);
    }

    /// <summary>Reads the one key of an open-key case and the value under it.</summary>
    /// <param name="value">The case object.</param>
    /// <param name="path">The contract path of the case object.</param>
    /// <param name="entry">The value under the key.</param>
    /// <returns>The key.</returns>
    public static string ReadOpenKeyEntry(JsonElement value, string path, out JsonElement entry)
    {
        RequireObject(value, path);
        string? key = null;
        entry = default;
        var count = 0;
        foreach (var property in value.EnumerateObject())
        {
            count++;
            key = property.Name;
            entry = property.Value;
        }

        if (count != 1)
            throw Error(path, "open_key_requires_one_key", $"Expected an object with exactly one key; this one has {count}.", value);
        return key!;
    }

    /// <summary>
    /// Reads the operator and operand of an open-key value: a value that is not an object stands for
    /// <paramref name="literalOperator"/>; an object carries exactly one key from <paramref name="operators"/>.
    /// </summary>
    /// <param name="test">The value under the open key.</param>
    /// <param name="path">The contract path of that value.</param>
    /// <param name="literalOperator">The operator a literal stands for.</param>
    /// <param name="operand">The literal, or the value under the operator key.</param>
    /// <param name="operators">The operator keys, in declaration order.</param>
    /// <returns>The operator.</returns>
    public static string SelectOpenKeyOperator(JsonElement test, string path, string literalOperator, out JsonElement operand, params string[] operators)
    {
        if (test.ValueKind is not JsonValueKind.Object)
        {
            operand = test;
            return literalOperator;
        }

        string? name = null;
        operand = default;
        var count = 0;
        foreach (var property in test.EnumerateObject())
        {
            count++;
            name = property.Name;
            operand = property.Value;
        }

        if (count != 1)
            throw Error(path, "open_key_value_invalid", $"Expected a literal or an object with exactly one operator key; this object has {count} keys.", test, operators);
        if (Array.IndexOf(operators, name) < 0)
            throw Error(Append(path, name!), "open_key_unknown_operator", $"Unsupported operator '{name}'.", test, operators);
        return name!;
    }

    /// <summary>Enters one nesting level of a recursive contract, failing when its limit is exceeded.</summary>
    /// <param name="depths">The per-binding nesting counters.</param>
    /// <param name="index">The counter of the recursive contract.</param>
    /// <param name="maxDepth">The declared nesting limit.</param>
    /// <param name="path">The contract path of the nested value.</param>
    public static void EnterNesting(int[] depths, int index, int maxDepth, string path)
    {
        if (depths[index] >= maxDepth)
            Throw(path, "max_depth_exceeded", $"This value is nested too deeply: at most {maxDepth} levels are allowed here.");
        depths[index]++;
    }

    /// <summary>Leaves one nesting level entered with <see cref="EnterNesting"/>.</summary>
    public static void ExitNesting(int[] depths, int index) => depths[index]--;

    private static string JoinQuoted(IReadOnlyList<string> values, string conjunction)
    {
        if (values.Count == 1)
            return "'" + values[0] + "'";
        return string.Join(", ", values.Take(values.Count - 1).Select(static value => "'" + value + "'")) +
            " " + conjunction + " '" + values[^1] + "'";
    }

    /// <summary>Creates a stable child JSON path.</summary>
    public static string Append(string path, string property) =>
        string.IsNullOrEmpty(path) ? property : path + "." + property;

    /// <summary>Creates a stable indexed JSON path.</summary>
    public static string AppendIndex(string path, int index) => $"{path}[{index}]";

    /// <summary>Creates a generated binding exception.</summary>
    public static HPDToolArgumentException Error(
        string path,
        string errorCode,
        string message,
        JsonElement? attemptedValue = null,
        IReadOnlyList<string>? allowedValues = null) =>
        new(path, message, errorCode, attemptedValue: attemptedValue, allowedValues: allowedValues);

    private static T ReadNumber<T>(JsonElement value, string path, Func<JsonElement, T> reader)
    {
        if (value.ValueKind is not JsonValueKind.Number)
            throw Error(path, "invalid_json_kind", "Expected a number.", value);
        try
        {
            return reader(value);
        }
        catch (FormatException exception)
        {
            throw new HPDToolArgumentException(
                path,
                "The number is outside the supported range.",
                "invalid_number",
                exception,
                value);
        }
    }

    private static void Throw(
        string path,
        string errorCode,
        string message,
        JsonElement? attemptedValue = null,
        IReadOnlyList<string>? allowedValues = null) =>
        throw Error(path, errorCode, message, attemptedValue, allowedValues);
}
