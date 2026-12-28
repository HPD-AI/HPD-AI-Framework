namespace HPD.ML.AspNetCore;

using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Runtime;

/// <summary>What clients are told of the models. It leaves out where a file is and what the training data looked like.</summary>
internal static class Describe
{
    public static void Model(Utf8JsonWriter json, ModelInfo info, LearningStatus? learning = null)
    {
        json.WriteStartObject();
        json.WriteString("name", info.Name);
        json.WriteString("version", info.Version);
        json.WriteNumber("bytes", info.Bytes);
        json.WriteBoolean("loaded", info.Loaded);
        json.WriteBoolean("pinned", info.Pinned);
        Versions(json, info);
        if (learning is not null)
        {
            json.WriteStartObject("learning");
            json.WriteNumber("newRows", learning.NewRows);
            json.WriteBoolean("updating", learning.Updating);
            json.WriteBoolean("lastUpdateFailed", learning.LastError is not null);
            if (learning.Last is { } last)
            {
                json.WritePropertyName("lastUpdate");
                Update(json, last);
            }

            json.WriteEndObject();
        }

        json.WriteStartArray("operations");
        foreach (var operation in info.Contract.Operations)
        {
            json.WriteStartObject();
            json.WriteString("name", operation.Name);
            json.WriteBoolean("stateful", operation.Stateful);
            json.WritePropertyName("inputs");
            Schema(json, operation.Inputs, operation.Details, rows: false);
            json.WritePropertyName("outputs");
            Schema(json, operation.Outputs, [], rows: false);
            json.WritePropertyName("settings");
            Settings(json, operation);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void Versions(Utf8JsonWriter json, ModelInfo info)
    {
        json.WriteStartArray("versions");
        foreach (var version in info.Versions)
        {
            json.WriteStartObject();
            json.WriteString("version", version.Version);
            json.WriteString("role", version.Role.ToString().ToLowerInvariant());
            if (version.Role == ModelRole.Share)
                json.WriteNumber("share", version.Share);
            json.WriteBoolean("loaded", version.Loaded);
            if (version.Comparison is { } compared)
            {
                json.WriteStartObject("comparison");
                json.WriteNumber("calls", compared.Calls);
                json.WriteNumber("rows", compared.Rows);
                json.WriteNumber("failed", compared.Failed);
                json.WriteNumber("dropped", compared.Dropped);
                json.WriteStartArray("columns");
                foreach (var column in compared.Columns)
                {
                    json.WriteStartObject();
                    json.WriteString("column", column.Column);
                    json.WriteNumber("rows", column.Rows);
                    json.WriteNumber("different", column.Different);
                    if (column.MeanDifference is { } mean)
                        json.WriteNumber("meanDifference", mean);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    /// <summary>Without the path of the file.</summary>
    public static void Update(Utf8JsonWriter json, ModelUpdate update)
    {
        json.WriteStartObject();
        json.WriteString("version", update.Version);
        json.WriteString("fromVersion", update.FromVersion);
        json.WriteNumber("learnedRows", update.LearnedRows);
        json.WriteNumber("judgedRows", update.JudgedRows);
        if (update.ServingError is { } old && double.IsFinite(old))
            json.WriteNumber("servingError", old);
        if (update.NewError is { } made && double.IsFinite(made))
            json.WriteNumber("newError", made);
        json.WriteBoolean("promoted", update.Promoted);
        json.WriteEndObject();
    }

    /// <summary>Distances and shares only: no value of the training data.</summary>
    public static void Drift(Utf8JsonWriter json, DriftReport report)
    {
        json.WriteStartObject();
        json.WriteString("version", report.Version);
        json.WriteBoolean("drifted", report.Drifted);
        json.WriteStartArray("columns");
        foreach (var column in report.Columns)
        {
            json.WriteStartObject();
            json.WriteString("column", column.Column);
            json.WriteString("side", column.Output ? "output" : "input");
            json.WriteString("state", column.State switch
            {
                DriftState.Drifted => "drifted",
                DriftState.Steady => "steady",
                _ => "too few rows"
            });
            json.WriteNumber("rows", column.Rows);
            json.WriteNumber("distance", column.Distance);
            json.WriteNumber("byChance", column.ByChance);
            json.WriteNumber("missing", column.Missing);
            json.WriteNumber("missingInTraining", column.ReferenceMissing);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    public static void OpenApi(Utf8JsonWriter json, string prefix, IReadOnlyList<ModelInfo> models)
    {
        json.WriteStartObject();
        json.WriteString("openapi", "3.1.0");
        json.WriteStartObject("info");
        json.WriteString("title", "Models");
        json.WriteString("version", "1");
        json.WriteEndObject();
        json.WriteStartObject("paths");
        foreach (var model in models)
            foreach (var operation in model.Contract.Operations)
            {
                string address = $"{prefix}/models/{Uri.EscapeDataString(model.Name)}/{Uri.EscapeDataString(operation.Name)}";
                Path(json, address, operation, session: false);
                if (!operation.Stateful)
                    continue;
                Sessions(json, address + "/sessions");
                Path(json, address + "/sessions/{id}", operation, session: true);
            }
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void Sessions(Utf8JsonWriter json, string path)
    {
        json.WriteStartObject(path);
        json.WriteStartObject("post");
        json.WriteString("summary", "Begins a session, or takes up the one of a key.");
        json.WriteStartObject("requestBody");
        json.WriteStartObject("content");
        json.WriteStartObject("application/json");
        json.WriteStartObject("schema");
        json.WriteString("type", "object");
        json.WriteStartObject("properties");
        Typed(json, "key", "string");
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteStartObject("responses");
        json.WriteStartObject("201");
        json.WriteString("description", "The session, with its id.");
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void Path(Utf8JsonWriter json, string path, ModelOperation operation, bool session)
    {
        bool files = operation.Details.Any(d => d.Kind == ValueKind.File);
        json.WriteStartObject(path);
        if (session)
        {
            json.WriteStartArray("parameters");
            json.WriteStartObject();
            json.WriteString("name", "id");
            json.WriteString("in", "path");
            json.WriteBoolean("required", true);
            Typed(json, "schema", "string");
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteStartObject("delete");
            json.WriteStartObject("responses");
            json.WriteStartObject("204");
            json.WriteString("description", "The session is forgotten.");
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }

        json.WriteStartObject("post");
        json.WriteStartObject("requestBody");
        json.WriteBoolean("required", true);
        json.WriteStartObject("content");
        json.WriteStartObject(files ? "multipart/form-data" : "application/json");
        json.WriteStartObject("schema");
        if (files)
        {
            json.WriteString("type", "object");
            json.WriteStartObject("properties");
            json.WritePropertyName("request");
            Request(json, operation);
            json.WriteEndObject();
            json.WriteStartObject("additionalProperties");
            json.WriteString("type", "string");
            json.WriteString("format", "binary");
            json.WriteEndObject();
        }
        else
        {
            RequestBody(json, operation);
        }

        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();

        json.WriteStartObject("responses");
        json.WriteStartObject("200");
        json.WriteString("description", "An answer for each row.");
        json.WriteStartObject("content");
        json.WriteStartObject("application/json");
        json.WriteStartObject("schema");
        json.WriteString("type", "object");
        json.WriteStartObject("properties");
        Typed(json, "version", "string");
        json.WritePropertyName("rows");
        Schema(json, operation.Outputs, [], rows: true);
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();

        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void Request(Utf8JsonWriter json, ModelOperation operation)
    {
        json.WriteStartObject();
        RequestBody(json, operation);
        json.WriteEndObject();
    }

    private static void RequestBody(Utf8JsonWriter json, ModelOperation operation)
    {
        json.WriteString("type", "object");
        json.WriteStartArray("required");
        json.WriteStringValue("rows");
        json.WriteEndArray();
        json.WriteStartObject("properties");
        json.WritePropertyName("rows");
        Schema(json, operation.Inputs, operation.Details, rows: true);
        json.WriteStartObject("settings");
        json.WriteString("type", "object");
        json.WritePropertyName("properties");
        Settings(json, operation);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void Settings(Utf8JsonWriter json, ModelOperation operation)
    {
        json.WriteStartObject();
        foreach (var setting in operation.Settings)
        {
            json.WriteStartObject(setting.Name);
            if (setting.Type == SettingType.YesNo)
            {
                json.WriteString("type", "boolean");
                json.WriteBoolean("default", setting.Default is true);
            }
            else
            {
                json.WriteString("type", "integer");
                json.WriteNumber("default", Convert.ToInt32(setting.Default, System.Globalization.CultureInfo.InvariantCulture));
                json.WriteNumber("minimum", Convert.ToInt32(setting.Min, System.Globalization.CultureInfo.InvariantCulture));
                json.WriteNumber("maximum", Convert.ToInt32(setting.Max, System.Globalization.CultureInfo.InvariantCulture));
            }

            json.WriteEndObject();
        }

        json.WriteEndObject();
    }

    /// <summary>A JSON Schema of one row, or of a list of rows.</summary>
    private static void Schema(Utf8JsonWriter json, ISchema columns, IReadOnlyList<InputDetail> details, bool rows)
    {
        json.WriteStartObject();
        if (rows)
        {
            json.WriteString("type", "array");
            json.WriteStartObject("items");
        }

        json.WriteString("type", "object");
        json.WriteStartObject("properties");
        foreach (var column in columns.Columns)
        {
            json.WriteStartObject(column.Name);
            Column(json, column.Type, details.FirstOrDefault(d => d.Column == column.Name));
            json.WriteEndObject();
        }

        json.WriteEndObject();
        if (rows)
            json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void Column(Utf8JsonWriter json, IFieldType type, InputDetail? detail)
    {
        if (detail?.Kind == ValueKind.File)
        {
            json.WriteString("type", "string");
            json.WriteString("description", "The name of a file part of the request.");
            return;
        }

        var declared = Nullable.GetUnderlyingType(type.ClrType) ?? type.ClrType;
        var element = declared.IsArray ? declared.GetElementType()! : declared;
        if (type.IsVector || declared.IsArray)
        {
            json.WriteString("type", "array");
            if (type.Dimensions is { Count: > 0 } dims && dims.All(d => d > 0))
            {
                int length = dims.Aggregate(1, (a, b) => a * b);
                json.WriteNumber("minItems", length);
                json.WriteNumber("maxItems", length);
            }

            json.WriteStartObject("items");
            json.WriteString("type", JsonType(element));
            json.WriteEndObject();
            return;
        }

        json.WriteString("type", JsonType(element));
        if (detail?.Values is { } values)
        {
            // Said as examples: a model may take a value that it does not know.
            json.WriteStartArray("examples");
            foreach (var value in values)
                json.WriteStringValue(value);
            json.WriteEndArray();
        }
    }

    private static string JsonType(Type type)
        => type == typeof(bool) ? "boolean"
            : type == typeof(float) || type == typeof(double) || type == typeof(decimal) ? "number"
            : type == typeof(string) || type == typeof(DateTime) || type == typeof(DateTimeOffset) ? "string"
            : type.IsPrimitive ? "integer"
            : "string";

    private static void Typed(Utf8JsonWriter json, string name, string type)
    {
        json.WriteStartObject(name);
        json.WriteString("type", type);
        json.WriteEndObject();
    }
}
