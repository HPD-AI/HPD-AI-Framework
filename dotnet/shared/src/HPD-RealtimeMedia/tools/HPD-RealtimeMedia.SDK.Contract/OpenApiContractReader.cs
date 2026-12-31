using System.Security.Cryptography;
using System.Text.Json;

namespace HPD.RealtimeMedia.Sdk.Contract;

/// <summary>Reads the signaling OpenAPI 3.1 document into <see cref="RealtimeMediaSdkIr"/>.</summary>
public static class OpenApiContractReader
{
    private static readonly string[] HttpMethods = ["get", "post", "put", "patch", "delete"];

    /// <summary>Reads and validates the document at <paramref name="path"/>.</summary>
    public static async Task<RealtimeMediaSdkIr> ReadAsync(string path, string generatorVersion, CancellationToken cancellationToken = default)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return Read(bytes, generatorVersion);
    }

    /// <summary>Reads and validates an OpenAPI document.</summary>
    public static RealtimeMediaSdkIr Read(ReadOnlySpan<byte> document, string generatorVersion)
    {
        string sha = "sha256:" + Convert.ToHexString(SHA256.HashData(document)).ToLowerInvariant();
        using JsonDocument json = JsonDocument.Parse(document.ToArray());
        JsonElement root = json.RootElement;
        string openApi = RequiredString(root, "openapi", "$");
        if (!openApi.StartsWith("3.1", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"OpenAPI 3.1 is required, found '{openApi}'.");
        }

        JsonElement info = Required(root, "info", "$");
        var api = new RealtimeMediaApiIr(RequiredString(info, "title", "$.info"), RequiredString(info, "version", "$.info"), openApi);

        JsonElement schemas = Required(Required(root, "components", "$"), "schemas", "$.components");
        var types = new List<RealtimeMediaTypeDefinitionIr>();
        foreach (JsonProperty schema in schemas.EnumerateObject())
        {
            types.Add(new RealtimeMediaTypeDefinitionIr(schema.Name, ReadType(schema.Value, $"$.components.schemas.{schema.Name}")));
        }

        var operations = new List<RealtimeMediaOperationIr>();
        string? problemMediaType = null;
        string? problemComponent = null;
        foreach (JsonProperty pathItem in Required(root, "paths", "$").EnumerateObject())
        {
            foreach (JsonProperty method in pathItem.Value.EnumerateObject())
            {
                if (!HttpMethods.Contains(method.Name, StringComparer.Ordinal))
                {
                    continue;
                }

                string at = $"$.paths['{pathItem.Name}'].{method.Name}";
                JsonElement operation = method.Value;
                JsonElement body = Required(operation, "requestBody", at);
                (string requestMediaType, RealtimeMediaTypeIr requestType) = SingleContent(Required(body, "content", at + ".requestBody"), at + ".requestBody");

                int? successStatus = null;
                RealtimeMediaTypeIr? successType = null;
                var problems = new List<int>();
                foreach (JsonProperty response in Required(operation, "responses", at).EnumerateObject())
                {
                    if (!int.TryParse(response.Name, out int status))
                    {
                        throw new InvalidDataException($"{at}.responses: '{response.Name}' is not a status code.");
                    }

                    string responseAt = $"{at}.responses.{status}";
                    if (status is >= 200 and < 300)
                    {
                        if (successStatus is not null)
                        {
                            throw new InvalidDataException($"{at}: more than one success response.");
                        }

                        successStatus = status;
                        if (response.Value.TryGetProperty("content", out JsonElement content))
                        {
                            successType = SingleContent(content, responseAt).Type;
                        }

                        continue;
                    }

                    (string mediaType, RealtimeMediaTypeIr type) = SingleContent(Required(response.Value, "content", responseAt), responseAt);
                    if (type.Kind != "reference")
                    {
                        throw new InvalidDataException($"{responseAt}: a refusal must reference the problem schema.");
                    }

                    if ((problemComponent ?? type.Reference) != type.Reference || (problemMediaType ?? mediaType) != mediaType)
                    {
                        throw new InvalidDataException($"{responseAt}: every refusal must use the same problem schema and media type.");
                    }

                    problemComponent = type.Reference;
                    problemMediaType = mediaType;
                    problems.Add(status);
                }

                operations.Add(new RealtimeMediaOperationIr(
                    RequiredString(operation, "operationId", at),
                    method.Name.ToUpperInvariant(),
                    pathItem.Name,
                    operation.TryGetProperty("summary", out JsonElement summary) ? summary.GetString() ?? string.Empty : string.Empty,
                    requestMediaType,
                    requestType,
                    successStatus ?? throw new InvalidDataException($"{at}: no success response."),
                    successType,
                    problems));
            }
        }

        if (problemComponent is null || problemMediaType is null)
        {
            throw new InvalidDataException("The contract documents no refusal responses.");
        }

        RealtimeMediaTypeIr problem = types.FirstOrDefault(type => type.ComponentId == problemComponent)?.Schema
            ?? throw new InvalidDataException($"The problem schema '{problemComponent}' is missing.");
        RealtimeMediaPropertyIr reason = problem.Properties?.FirstOrDefault(property => property.Name == "reason")
            ?? throw new InvalidDataException($"The problem schema '{problemComponent}' has no 'reason'.");
        if (!reason.Required || reason.Type.Kind != "reference")
        {
            throw new InvalidDataException("The problem 'reason' must be required and reference an enum.");
        }

        RealtimeMediaTypeIr reasons = types.FirstOrDefault(type => type.ComponentId == reason.Type.Reference)?.Schema
            ?? throw new InvalidDataException($"The reason schema '{reason.Type.Reference}' is missing.");
        if (reasons.Kind != "enum" || reasons.EnumValues is not { Count: > 0 })
        {
            throw new InvalidDataException("The problem 'reason' must reference a non-empty string enum.");
        }

        var ir = new RealtimeMediaSdkIr(
            RealtimeMediaSdkIrVersions.V1,
            generatorVersion,
            sha,
            api,
            types,
            operations,
            new RealtimeMediaProblemIr(problemMediaType, problemComponent, reason.Type.Reference!, reasons.EnumValues));
        RealtimeMediaSdkIrValidator.Validate(ir);
        return ir;
    }

    private static (string MediaType, RealtimeMediaTypeIr Type) SingleContent(JsonElement content, string at)
    {
        JsonProperty[] entries = [.. content.EnumerateObject()];
        if (entries.Length != 1)
        {
            throw new InvalidDataException($"{at}: exactly one media type is required, found {entries.Length}.");
        }

        return (entries[0].Name, ReadType(Required(entries[0].Value, "schema", $"{at}.content"), $"{at}.content.schema"));
    }

    private static RealtimeMediaTypeIr ReadType(JsonElement schema, string at)
    {
        string? description = schema.TryGetProperty("description", out JsonElement d) ? d.GetString() : null;
        if (schema.TryGetProperty("$ref", out JsonElement reference))
        {
            const string prefix = "#/components/schemas/";
            string value = reference.GetString() ?? string.Empty;
            if (!value.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"{at}: only component references are supported, found '{value}'.");
            }

            return new RealtimeMediaTypeIr("reference", Reference: value[prefix.Length..], Description: description);
        }

        if (schema.TryGetProperty("enum", out JsonElement values))
        {
            string[] enumValues = [.. values.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
                ? value.GetString()!
                : throw new InvalidDataException($"{at}: only string enums are supported."))];
            return new RealtimeMediaTypeIr("enum", Primitive: "string", EnumValues: enumValues, Description: description);
        }

        if (!schema.TryGetProperty("type", out JsonElement typeElement))
        {
            throw new InvalidDataException($"{at}: a schema needs 'type', 'enum', or '$ref'.");
        }

        string[] declared = typeElement.ValueKind == JsonValueKind.Array
            ? [.. typeElement.EnumerateArray().Select(value => value.GetString()!)]
            : [typeElement.GetString()!];
        bool nullable = declared.Contains("null", StringComparer.Ordinal);
        string[] concrete = [.. declared.Where(value => value != "null")];
        if (concrete.Length != 1)
        {
            throw new InvalidDataException($"{at}: exactly one non-null type is supported, found [{string.Join(", ", declared)}].");
        }

        string? format = schema.TryGetProperty("format", out JsonElement f) ? f.GetString() : null;
        switch (concrete[0])
        {
            case "object":
                HashSet<string> required = schema.TryGetProperty("required", out JsonElement r)
                    ? [.. r.EnumerateArray().Select(value => value.GetString()!)]
                    : [];
                // An object with a schema for further properties, and none of its own, is a map from a string to it.
                if (schema.TryGetProperty("additionalProperties", out JsonElement further) && further.ValueKind == JsonValueKind.Object &&
                    !schema.TryGetProperty("properties", out _))
                {
                    return new RealtimeMediaTypeIr("map", Nullable: nullable, ItemType: ReadType(further, at + ".additionalProperties"), Description: description);
                }

                var properties = new List<RealtimeMediaPropertyIr>();
                if (schema.TryGetProperty("properties", out JsonElement props))
                {
                    foreach (JsonProperty property in props.EnumerateObject())
                    {
                        properties.Add(new RealtimeMediaPropertyIr(property.Name, required.Contains(property.Name), ReadType(property.Value, $"{at}.properties.{property.Name}")));
                    }
                }

                return new RealtimeMediaTypeIr("object", Nullable: nullable, Properties: properties, Description: description);
            case "array":
                return new RealtimeMediaTypeIr("array", Nullable: nullable, ItemType: ReadType(Required(schema, "items", at), at + ".items"), Description: description);
            case "string" or "integer" or "number" or "boolean":
                return new RealtimeMediaTypeIr("primitive", Primitive: concrete[0], Format: format, Nullable: nullable, Description: description);
            default:
                throw new InvalidDataException($"{at}: unsupported type '{concrete[0]}'.");
        }
    }

    private static JsonElement Required(JsonElement element, string name, string at) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            ? value
            : throw new InvalidDataException($"{at}: '{name}' is required.");

    private static string RequiredString(JsonElement element, string name, string at) =>
        Required(element, name, at).GetString() ?? throw new InvalidDataException($"{at}.{name} must be a string.");
}
