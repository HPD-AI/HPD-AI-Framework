using System.Text.Json;
using HPD.Graph.Abstractions.Serialization;

namespace HPD.Graph.Abstractions.Execution;

/// <summary>
/// Builder for multi-port outputs.
/// Provides fluent API for constructing port-based routing.
/// </summary>
public sealed class PortOutputs
{
    private readonly Dictionary<int, Dictionary<string, object>> _ports = new();

    /// <summary>
    /// Add output to a specific port.
    /// </summary>
    /// <param name="portNumber">Port number (0-indexed)</param>
    /// <param name="output">Output dictionary</param>
    /// <returns>This builder for chaining</returns>
    public PortOutputs Add(int portNumber, Dictionary<string, object> output)
    {
        if (portNumber < 0)
            throw new ArgumentException("Port number must be non-negative", nameof(portNumber));

        _ports[portNumber] = output;
        return this;
    }

    /// <summary>
    /// Add output to a specific port, from any dictionary with string keys or a JSON object.
    /// </summary>
    /// <param name="portNumber">Port number (0-indexed)</param>
    /// <param name="output">The dictionary; it is copied</param>
    /// <returns>This builder for chaining</returns>
    public PortOutputs Add(int portNumber, object output)
    {
        var dict = ObjectToDictionary(output);
        return Add(portNumber, dict);
    }

    /// <summary>
    /// Builds the immutable port outputs dictionary.
    /// </summary>
    internal IReadOnlyDictionary<int, Dictionary<string, object>> Build()
        => _ports;

    private static Dictionary<string, object> ObjectToDictionary(object obj)
    {
        if (obj is JsonElement { ValueKind: JsonValueKind.Object } element)
            obj = GraphJsonValue.ToObject(element)!;
        if (GraphJsonValue.TryGetPairs(obj, out var pairs))
            return pairs.ToDictionary(pair => pair.Key, pair => TypedValue.Copy(pair.Value, $"port output.{pair.Key}")!, StringComparer.Ordinal);

        // Not a dictionary: a type that is no graph value is refused with that reason.
        TypedValue.Copy(obj, "port output");
        throw new InvalidOperationException("Port output must be a graph JSON object.");
    }
}
