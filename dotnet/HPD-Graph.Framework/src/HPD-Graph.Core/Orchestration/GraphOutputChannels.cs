namespace HPD.Graph.Core.Orchestration;

/// <summary>The channel a node's outputs are written to.</summary>
internal static class GraphOutputChannels
{
    internal static string Name(string nodeId, int port = 0) => $"node_output:{nodeId}:port:{port}";
}
