using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.RealtimeMedia.Sdk.Contract;

/// <summary>Writes the IR as deterministic JSON (<c>sdk-ir.json</c>).</summary>
public static class RealtimeMediaSdkIrWriter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Returns the IR as indented JSON with a trailing newline.</summary>
    public static string Write(RealtimeMediaSdkIr ir) => JsonSerializer.Serialize(ir, Options) + "\n";
}
