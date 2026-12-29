namespace HPD.ML.AspNetCore;

using System.Globalization;
using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

/// <summary>
/// Reads a request into rows of exactly the types that the model was trained on. The body is JSON, or
/// <c>multipart/form-data</c> with a part named <c>request</c> that holds the JSON and a part for each file, which the
/// JSON names. A file is never a path: a caller cannot make the server read its own files.
/// </summary>
internal static class RequestReader
{
    private const int MostErrors = 20;

    /// <summary>The JSON of a request, and the files that came with it.</summary>
    public static async Task<(JsonDocument Json, Dictionary<string, byte[]> Files)> ReadAsync(HttpContext context, long most)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        bool parts = false;
        string? boundary = null;
        if (MediaTypeHeaderValue.TryParse(request.ContentType, out var type))
        {
            parts = type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase);
            boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        }

        if (!parts && !request.HasJsonContentType())
            throw new Problem(415, "Send application/json, or multipart/form-data for files.");

        var size = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (size is { IsReadOnly: false })
            size.MaxRequestBodySize = most;
        var body = await BodyAsync(request, most, ct).ConfigureAwait(false);

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        ReadOnlyMemory<byte> json = body.GetBuffer().AsMemory(0, (int)body.Length);
        if (parts)
        {
            if (string.IsNullOrEmpty(boundary))
                throw new Problem(400, "The multipart request has no boundary.");
            byte[]? asked = null;
            try
            {
                var reader = new MultipartReader(boundary, body);
                while (await reader.ReadNextSectionAsync(ct).ConfigureAwait(false) is { } section)
                {
                    if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                        continue;
                    string name = HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? "";
                    using var content = new MemoryStream();
                    await section.Body.CopyToAsync(content, ct).ConfigureAwait(false);
                    if (name == "request")
                        asked = content.ToArray();
                    else if (!files.TryAdd(name, content.ToArray()))
                        throw new Problem(400, $"Two parts are named '{name}'.");
                }
            }
            catch (IOException)
            {
                throw new Problem(400, "The multipart request is incomplete.");
            }

            json = asked ?? throw new Problem(400, "A multipart request needs a part named 'request' with the JSON.");
        }

        try
        {
            return (JsonDocument.Parse(json), files);
        }
        catch (JsonException ex)
        {
            throw new Problem(400, $"The request is not JSON: line {ex.LineNumber + 1}, byte {ex.BytePositionInLine + 1}.");
        }
    }

    private static async Task<MemoryStream> BodyAsync(HttpRequest request, long most, CancellationToken ct)
    {
        var tooLarge = new Problem(413, $"A request may hold at most {most} bytes.");
        if (request.ContentLength > most)
            throw tooLarge;
        var body = new MemoryStream();
        var buffer = new byte[64 * 1024];
        try
        {
            for (int read; (read = await request.Body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
            {
                if (body.Length + read > most)
                    throw tooLarge;
                body.Write(buffer, 0, read);
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413)
        {
            throw tooLarge;
        }

        body.Position = 0;
        return body;
    }

    /// <summary>
    /// <c>{"id": "...", "rows": [{"Price": 5}], "which": [0]}</c>: the true answers to rows of an earlier call. A number
    /// becomes a <c>float</c>, as learners take it.
    /// </summary>
    public static (string Id, IDataHandle Labels, List<int>? Places) Feedback(JsonElement request, int mostRows)
    {
        const string Shape = "Feedback is an object with the 'id' of a call, 'rows' with one value each, and 'which' rows they are if not all.";
        if (request.ValueKind != JsonValueKind.Object
            || request.EnumerateObject().Any(p => p.Name is not ("id" or "rows" or "which"))
            || !request.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
            || !request.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new Problem(400, Shape);
        int count = rows.GetArrayLength();
        if (count > mostRows)
            throw new Problem(413, $"One call may give at most {mostRows} rows.");

        string? column = null;
        var values = new List<JsonElement>(count);
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 1)
                throw new Problem(400, Shape);
            var property = row.EnumerateObject().First();
            column ??= property.Name;
            if (property.Name != column)
                throw new Problem(400, "Every row of feedback names the same column.");
            values.Add(property.Value);
        }

        if (column is null)
            throw new Problem(400, "'rows' is empty.");

        (string, Array) labels = values[0].ValueKind switch
        {
            JsonValueKind.Number when values.All(v => v.ValueKind == JsonValueKind.Number)
                => (column, values.Select(v => (float)v.GetDouble()).ToArray()),
            JsonValueKind.True or JsonValueKind.False when values.All(v => v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                => (column, values.Select(v => v.GetBoolean()).ToArray()),
            JsonValueKind.String when values.All(v => v.ValueKind == JsonValueKind.String)
                => (column, values.Select(v => v.GetString()!).ToArray()),
            _ => throw new Problem(400, $"The values of '{column}' are all numbers, all true or false, or all text.")
        };

        List<int>? places = null;
        if (request.TryGetProperty("which", out var which))
        {
            if (which.ValueKind != JsonValueKind.Array
                || which.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out _)))
                throw new Problem(400, "'which' is a list of the places of rows, from 0.");
            places = [.. which.EnumerateArray().Select(p => p.GetInt32())];
        }

        return (id.GetString()!, InMemoryDataHandle.FromColumns(labels), places);
    }

    public static (IDataHandle Rows, Dictionary<string, object>? Settings, string? Key) Read(
        JsonElement request, ModelOperation operation, Dictionary<string, byte[]> files, int mostRows)
    {
        if (request.ValueKind != JsonValueKind.Object)
            throw new Problem(400, "The request is an object with 'rows', and 'settings' if any differ from their defaults.");
        foreach (var property in request.EnumerateObject())
            if (property.Name is not ("rows" or "settings" or "key"))
                throw new Problem(400, $"There is no '{property.Name}' in a request: it has 'rows', 'settings' and 'key'.");
        string? key = null;
        if (request.TryGetProperty("key", out var who))
            key = who.ValueKind == JsonValueKind.String ? who.GetString() : throw new Problem(400, "'key' is text.");
        if (!request.TryGetProperty("rows", out var given) || given.ValueKind != JsonValueKind.Array)
            throw new Problem(400, "'rows' is missing, or not a list.");

        int count = given.GetArrayLength();
        if (count > mostRows)
            throw new Problem(413, $"One call may give at most {mostRows} rows.");
        var rows = given.EnumerateArray().ToArray();

        var errors = new List<string>();
        for (int i = 0; i < rows.Length && errors.Count < MostErrors; i++)
            if (rows[i].ValueKind != JsonValueKind.Object)
                errors.Add($"row {i + 1} is not an object");
        if (errors.Count > 0)
            throw new Problem(400, "The rows cannot be read.", errors);

        var columns = new Dictionary<string, Array>(StringComparer.Ordinal);
        var schema = new List<Column>();
        foreach (var input in operation.Inputs.Columns)
        {
            bool file = operation.Details.Any(d => d.Column == input.Name && d.Kind == ValueKind.File);
            var (values, type) = file ? Files(rows, input.Name, files, errors) : Values(rows, input, errors);
            columns[input.Name] = values;
            schema.Add(new Column(input.Name, type));
        }

        if (errors.Count > 0)
            throw new Problem(400, "The rows cannot be read.", errors);

        return (Materializer.Create(new Schema(schema), columns, rows.Length), Settings(request), key);
    }

    private static Dictionary<string, object>? Settings(JsonElement request)
    {
        if (!request.TryGetProperty("settings", out var settings) || settings.ValueKind == JsonValueKind.Null)
            return null;
        if (settings.ValueKind != JsonValueKind.Object)
            throw new Problem(400, "'settings' is not an object.");

        // Whether each fits its setting is for the runtime to say.
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var setting in settings.EnumerateObject())
            values[setting.Name] = setting.Value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when setting.Value.TryGetInt32(out int number) => number,
                _ => setting.Value.ToString()
            };
        return values;
    }

    /// <summary>The value of a column in every row. <paramref name="parse"/> says null for a value it cannot take.</summary>
    private static T[] Each<T>(
        JsonElement[] rows, string name, string wanted, List<string> errors, Func<JsonElement, (bool Read, T Value)> parse)
    {
        var values = new T[rows.Length];
        for (int i = 0; i < rows.Length && errors.Count < MostErrors; i++)
        {
            if (!rows[i].TryGetProperty(name, out var value))
                errors.Add($"row {i + 1}: '{name}' is missing");
            else if (parse(value) is (true, var parsed))
                values[i] = parsed;
            else
                errors.Add($"row {i + 1}: '{name}' must be {wanted}");
        }

        return values;
    }

    private static (Array, IFieldType) Files(
        JsonElement[] rows, string name, Dictionary<string, byte[]> files, List<string> errors)
    {
        var values = Each(rows, name, "the name of a file part of a multipart request", errors, value =>
            value.ValueKind == JsonValueKind.String && files.TryGetValue(value.GetString()!, out var bytes)
                ? (true, bytes)
                : (false, default(byte[])!));
        return (values, FieldType.Scalar<byte[]>());
    }

    private static (Array, IFieldType) Values(JsonElement[] rows, IColumn input, List<string> errors)
    {
        var type = input.Type;
        var declared = Nullable.GetUnderlyingType(type.ClrType) ?? type.ClrType;
        if (!type.IsVector && !declared.IsArray)
            return (Scalars(rows, input.Name, declared, errors), new FieldType(declared));

        var element = declared.IsArray ? declared.GetElementType()! : declared;
        int? length = type.Dimensions is { Count: > 0 } dims && dims.All(d => d > 0)
            ? dims.Aggregate(1, (a, b) => a * b)
            : null;
        Array values =
            element == typeof(float) ? Lists(rows, input.Name, length, errors, Single)
            : element == typeof(double) ? Lists(rows, input.Name, length, errors, Double)
            : element == typeof(int) ? Lists(rows, input.Name, length, errors, Int32)
            : element == typeof(long) ? Lists(rows, input.Name, length, errors, Int64)
            : element == typeof(bool) ? Lists(rows, input.Name, length, errors, Boolean)
            : element == typeof(string) ? Lists(rows, input.Name, length, errors, Text)
            : throw Unsupported(input);
        return (values, new FieldType(element, IsVector: true, type.Dimensions));
    }

    private static Array Scalars(JsonElement[] rows, string name, Type type, List<string> errors)
        => type == typeof(float) ? Each(rows, name, "a number or null", errors, v => v.ValueKind == JsonValueKind.Null ? (true, float.NaN) : Single(v))
        : type == typeof(double) ? Each(rows, name, "a number or null", errors, v => v.ValueKind == JsonValueKind.Null ? (true, double.NaN) : Double(v))
        : type == typeof(string) ? Each(rows, name, "text or null", errors, v => v.ValueKind == JsonValueKind.Null ? (true, "") : Text(v))
        : type == typeof(bool) ? Each(rows, name, "true or false", errors, Boolean)
        : type == typeof(int) ? Each(rows, name, "a whole number", errors, Int32)
        : type == typeof(long) ? Each(rows, name, "a whole number", errors, Int64)
        : type == typeof(uint) ? Each(rows, name, "a whole number from 0", errors, v => v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out var n) ? (true, n) : (false, default(uint)))
        : type == typeof(ulong) ? Each(rows, name, "a whole number from 0", errors, v => v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out var n) ? (true, n) : (false, default(ulong)))
        : type == typeof(short) ? Each(rows, name, "a whole number", errors, v => v.ValueKind == JsonValueKind.Number && v.TryGetInt16(out var n) ? (true, n) : (false, default(short)))
        : type == typeof(ushort) ? Each(rows, name, "a whole number from 0", errors, v => v.ValueKind == JsonValueKind.Number && v.TryGetUInt16(out var n) ? (true, n) : (false, default(ushort)))
        : type == typeof(byte) ? Each(rows, name, "a whole number from 0 to 255", errors, v => v.ValueKind == JsonValueKind.Number && v.TryGetByte(out var n) ? (true, n) : (false, default(byte)))
        : type == typeof(sbyte) ? Each(rows, name, "a whole number", errors, v => v.ValueKind == JsonValueKind.Number && v.TryGetSByte(out var n) ? (true, n) : (false, default(sbyte)))
        : type == typeof(decimal) ? Each(rows, name, "a number", errors, v => v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n) ? (true, n) : (false, default(decimal)))
        : type == typeof(DateTime) ? Each(rows, name, "a time such as 2026-01-31T12:00:00Z", errors, v =>
            v.ValueKind == JsonValueKind.String && DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
                ? (true, t) : (false, default(DateTime)))
        : type == typeof(DateTimeOffset) ? Each(rows, name, "a time such as 2026-01-31T12:00:00Z", errors, v =>
            v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var t) ? (true, t) : (false, default(DateTimeOffset)))
        : throw new Problem(422, $"Column '{name}' holds {type.Name}, which cannot be sent over HTTP.");

    private static T[][] Lists<T>(
        JsonElement[] rows, string name, int? length, List<string> errors, Func<JsonElement, (bool Read, T Value)> parse)
        => Each(rows, name, length is { } exact ? $"a list of {exact} values" : "a list", errors, value =>
        {
            if (value.ValueKind != JsonValueKind.Array || length is { } wanted && value.GetArrayLength() != wanted)
                return (false, default(T[])!);
            var list = new T[value.GetArrayLength()];
            int i = 0;
            foreach (var item in value.EnumerateArray())
            {
                var (read, parsed) = parse(item);
                if (!read)
                    return (false, default(T[])!);
                list[i++] = parsed;
            }

            return (true, list);
        });

    private static Problem Unsupported(IColumn input)
        => new(422, $"Column '{input.Name}' holds a list of a type that cannot be sent over HTTP.");

    // A number too large for its type is refused rather than read as infinity.
    private static (bool, float) Single(JsonElement v)
        => v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out var n) && float.IsFinite(n) ? (true, n) : (false, 0);
    private static (bool, double) Double(JsonElement v)
        => v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? (true, n) : (false, 0);
    private static (bool, int) Int32(JsonElement v)
        => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? (true, n) : (false, 0);
    private static (bool, long) Int64(JsonElement v)
        => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? (true, n) : (false, 0);
    private static (bool, bool) Boolean(JsonElement v)
        => (v.ValueKind is JsonValueKind.True or JsonValueKind.False, v.ValueKind == JsonValueKind.True);
    private static (bool, string) Text(JsonElement v)
        => v.ValueKind == JsonValueKind.String ? (true, v.GetString()!) : (false, "");
}
