using HPD.Serialization;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Storage;

namespace HPD.Graph.Abstractions.Serialization;

/// <summary>AOT-safe JSON/YAML serialization helpers for graph configuration documents.</summary>
public static class GraphConfigSerializer
{
    // A graph is read and written in its document form. Options add the node kinds a package registers.

    public static GraphConfig? ReadConfigFile(string path, GraphDocumentOptions? options = null)
        => GraphDocument.Parse(File.ReadAllText(path), GraphDocument.FormatOf(path), options ?? new());

    public static async ValueTask<GraphConfig?> ReadConfigFileAsync(
        string path,
        CancellationToken cancellationToken = default,
        GraphDocumentOptions? options = null)
        => GraphDocument.Parse(
            await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false),
            GraphDocument.FormatOf(path),
            options ?? new());

    public static void WriteConfigFile(string path, GraphConfig config, GraphDocumentOptions? options = null)
        => File.WriteAllText(path, SerializeConfig(config, GraphDocument.FormatOf(path), options));

    public static ValueTask WriteConfigFileAsync(
        string path,
        GraphConfig config,
        CancellationToken cancellationToken = default,
        GraphDocumentOptions? options = null)
        => new(File.WriteAllTextAsync(
            path, SerializeConfig(config, GraphDocument.FormatOf(path), options), cancellationToken));

    public static string SerializeConfig(
        GraphConfig config,
        HpdConfigFormat format = HpdConfigFormat.Json,
        GraphDocumentOptions? options = null)
        => GraphDocument.Print(config, format, options ?? new());

    public static GraphConfig? DeserializeConfig(
        string text,
        HpdConfigFormat format = HpdConfigFormat.Json,
        GraphDocumentOptions? options = null)
        => GraphDocument.Parse(text, format, options ?? new());

    public static StoredGraph? ReadStoredGraphFile(string path)
        => HpdConfigSerializer.ReadFile(path, GraphConfigJsonSerializerContext.Default.StoredGraph);

    public static ValueTask<StoredGraph?> ReadStoredGraphFileAsync(
        string path,
        CancellationToken cancellationToken = default)
        => HpdConfigSerializer.ReadFileAsync(
            path,
            GraphConfigJsonSerializerContext.Default.StoredGraph,
            cancellationToken);

    public static void WriteStoredGraphFile(string path, StoredGraph graph)
        => HpdConfigSerializer.WriteFile(path, graph, GraphConfigJsonSerializerContext.Default.StoredGraph);

    public static ValueTask WriteStoredGraphFileAsync(
        string path,
        StoredGraph graph,
        CancellationToken cancellationToken = default)
        => HpdConfigSerializer.WriteFileAsync(
            path,
            graph,
            GraphConfigJsonSerializerContext.Default.StoredGraph,
            cancellationToken);

    public static string SerializeStoredGraph(StoredGraph graph, HpdConfigFormat format = HpdConfigFormat.Json)
        => HpdConfigSerializer.Serialize(graph, GraphConfigJsonSerializerContext.Default.StoredGraph, format);

    public static StoredGraph? DeserializeStoredGraph(string text, HpdConfigFormat format = HpdConfigFormat.Json)
        => HpdConfigSerializer.Deserialize(text, GraphConfigJsonSerializerContext.Default.StoredGraph, format);
}
