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
    public static (string Id, Table Labels, List<int>? Places) Feedback(JsonElement request, int mostRows)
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

        return (id.GetString()!, Table.From(labels), places);
    }

    public static (Table Rows, Dictionary<string, object>? Settings, string? Key) Read(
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

        var inputs = operation.Inputs.Fields;
        var fields = new DataField[inputs.Count];
        var values = new object?[inputs.Count][];
        for (int c = 0; c < inputs.Count; c++)
        {
            var input = inputs[c];
            bool file = operation.Details.Any(d => d.Column == input.Name && d.Kind == ValueKind.File);
            var type = file ? DataType.Bytes
                : input.Type.Kind == DataKind.Large ? input.Type.Element! : input.Type;
            var (wanted, parse) = file ? File(files) : Parser(input.Name, type);
            fields[c] = new(input.Name, type);
            values[c] = Each(rows, input.Name, wanted, errors, parse);
        }

        if (errors.Count > 0)
            throw new Problem(400, "The rows cannot be read.", errors);
        var settings = Settings(request);

        var schema = new DataSchema(fields);
        var columns = new ColumnData[inputs.Count];
        for (int c = 0; c < columns.Length; c++)
            columns[c] = ColumnData.FromArray(values[c], fields[c].Type);
        return (Table.From(schema, [new ColumnBatch(schema, columns, rows.Length)]), settings, key);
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

    /// <summary>The value of a column in every row. <paramref name="parse"/> says no for a value it cannot take.</summary>
    private static object?[] Each(
        JsonElement[] rows, string name, string wanted, List<string> errors, Func<JsonElement, (bool Read, object? Value)> parse)
    {
        var values = new object?[rows.Length];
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

    private static (string, Func<JsonElement, (bool, object?)>) File(Dictionary<string, byte[]> files)
        => ("the name of a file part of a multipart request", value =>
            value.ValueKind == JsonValueKind.String && files.TryGetValue(value.GetString()!, out var bytes)
                ? (true, bytes)
                : (false, null));

    private static (string Wanted, Func<JsonElement, (bool, object?)> Parse) Parser(string name, DataType type)
    {
        if (type.Kind is DataKind.Vector or DataKind.List)
        {
            var (_, item) = Parser(name, type.Element!);
            int? length = type.Kind == DataKind.Vector ? type.Size : null;
            return (length is { } exact ? $"a list of {exact} values" : "a list", value =>
            {
                if (value.ValueKind != JsonValueKind.Array || length is { } wanted && value.GetArrayLength() != wanted)
                    return (false, null);
                var list = new object?[value.GetArrayLength()];
                int i = 0;
                foreach (var each in value.EnumerateArray())
                {
                    var (read, parsed) = item(each);
                    if (!read || parsed is null)
                        return (false, null);
                    list[i++] = parsed;
                }

                return (true, list);
            });
        }

        // Numbers and text may be null, which is a missing value.
        static Func<JsonElement, (bool, object?)> OrNull(Func<JsonElement, (bool, object?)> parse)
            => v => v.ValueKind == JsonValueKind.Null ? (true, null) : parse(v);

        static Func<JsonElement, (bool, object?)> Number<T>(Func<JsonElement, (bool, T)> parse)
            => v => parse(v) is (true, var number) ? (true, number) : (false, null);

        return type.Kind switch
        {
            DataKind.Float16 or DataKind.Float32 => ("a number or null", OrNull(Number(Single))),
            DataKind.Float64 => ("a number or null", OrNull(Number(Double))),
            DataKind.Text or DataKind.Categorical => ("text or null", OrNull(v => Text(v) is (true, var t)
                && (type.Categories is null || type.Categories.TryGetCode(t, out _)) ? (true, t) : (false, null))),
            DataKind.Bool => ("true or false", Number(Boolean)),
            DataKind.Int32 => ("a whole number", Number(Int32)),
            DataKind.Int64 => ("a whole number", Number(Int64)),
            DataKind.UInt32 => ("a whole number from 0", v => v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out var n) ? (true, n) : (false, null)),
            DataKind.UInt64 => ("a whole number from 0", v => v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out var n) ? (true, n) : (false, null)),
            DataKind.Int16 => ("a whole number", v => v.ValueKind == JsonValueKind.Number && v.TryGetInt16(out var n) ? (true, n) : (false, null)),
            DataKind.UInt16 => ("a whole number from 0", v => v.ValueKind == JsonValueKind.Number && v.TryGetUInt16(out var n) ? (true, n) : (false, null)),
            DataKind.UInt8 => ("a whole number from 0 to 255", v => v.ValueKind == JsonValueKind.Number && v.TryGetByte(out var n) ? (true, n) : (false, null)),
            DataKind.Int8 => ("a whole number", v => v.ValueKind == JsonValueKind.Number && v.TryGetSByte(out var n) ? (true, n) : (false, null)),
            DataKind.Decimal => ("a number", v => v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n) ? (true, n) : (false, null)),
            DataKind.Timestamp => ("a time such as 2026-01-31T12:00:00Z", v =>
                v.ValueKind == JsonValueKind.String && DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
                    ? (true, type.TimeZone is null ? t : t.ToUniversalTime()) : (false, null)),
            DataKind.Date => ("a date such as 2026-01-31", v =>
                v.ValueKind == JsonValueKind.String && DateOnly.TryParse(v.GetString(), CultureInfo.InvariantCulture, out var d)
                    ? (true, d) : (false, null)),
            _ => throw new Problem(422, $"Column '{name}' holds {type}, which cannot be sent over HTTP.")
        };
    }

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
