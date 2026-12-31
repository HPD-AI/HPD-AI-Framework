namespace HPD.RealtimeMedia.Sdk.Contract;

/// <summary>
/// Versioned, language-neutral form of the HPD realtime media signaling contract. Every client
/// generator consumes this, never the OpenAPI document itself.
/// </summary>
public sealed record RealtimeMediaSdkIr(
    string IrVersion,
    string GeneratorVersion,
    string SourceOpenApiSha256,
    RealtimeMediaApiIr Api,
    IReadOnlyList<RealtimeMediaTypeDefinitionIr> Types,
    IReadOnlyList<RealtimeMediaOperationIr> Operations,
    RealtimeMediaProblemIr Problem);

/// <summary>API identity from the source document.</summary>
public sealed record RealtimeMediaApiIr(string Title, string ApiVersion, string OpenApiVersion);

/// <summary>A named schema.</summary>
public sealed record RealtimeMediaTypeDefinitionIr(string ComponentId, RealtimeMediaTypeIr Schema);

/// <summary>
/// A structural type. <see cref="Kind"/> is <c>object</c>, <c>enum</c>, <c>array</c>,
/// <c>primitive</c>, <c>reference</c>, or <c>map</c> (from a string to <see cref="ItemType"/>); members that do not apply are null.
/// </summary>
public sealed record RealtimeMediaTypeIr(
    string Kind,
    string? Primitive = null,
    string? Format = null,
    bool Nullable = false,
    string? Reference = null,
    IReadOnlyList<string>? EnumValues = null,
    IReadOnlyList<RealtimeMediaPropertyIr>? Properties = null,
    RealtimeMediaTypeIr? ItemType = null,
    string? Description = null);

/// <summary>An object property, by its wire name.</summary>
public sealed record RealtimeMediaPropertyIr(string Name, bool Required, RealtimeMediaTypeIr Type);

/// <summary>A signaling operation.</summary>
public sealed record RealtimeMediaOperationIr(
    string OperationId,
    string Method,
    string Path,
    string Summary,
    string RequestMediaType,
    RealtimeMediaTypeIr RequestType,
    int SuccessStatus,
    RealtimeMediaTypeIr? SuccessType,
    IReadOnlyList<int> ProblemStatuses);

/// <summary>The refusal body shared by every operation, and the reasons clients branch on.</summary>
public sealed record RealtimeMediaProblemIr(
    string MediaType,
    string ComponentId,
    string ReasonComponentId,
    IReadOnlyList<string> Reasons);

/// <summary>IR schema versions.</summary>
public static class RealtimeMediaSdkIrVersions
{
    /// <summary>The current IR version.</summary>
    public const string V1 = "1.0";
}
