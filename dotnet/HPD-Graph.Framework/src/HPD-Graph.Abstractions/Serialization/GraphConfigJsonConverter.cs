using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HPD.Graph.Abstractions.Config;

namespace HPD.Graph.Abstractions.Serialization;

/// <summary>Writes and reads a <see cref="GraphConfig"/> in its document form.</summary>
internal sealed class GraphConfigJsonConverter : JsonConverter<GraphConfig>
{
    public override GraphConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonNode.Parse(ref reader) is JsonObject document
            ? GraphDocument.Read(document, new GraphDocumentOptions())
            : throw new JsonException("A graph must be an object.");

    public override void Write(Utf8JsonWriter writer, GraphConfig value, JsonSerializerOptions options) =>
        GraphDocument.Write(value, new GraphDocumentOptions()).WriteTo(writer);
}
