using System.Text.Json;
using HPD.Graph.Abstractions.Checkpointing;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Context;

namespace HPD.Graph.Core.Orchestration;

/// <summary>Takes and restores the state a checkpoint carries.</summary>
internal static class RunStateSnapshot
{
    private const string ResultPrefix = "node_result:";
    private const string TraversalPrefix = "edge_traversals:";

    internal static GraphRunState Capture(GraphContext context)
    {
        var state = new GraphRunState
        {
            Loop = context.Loop,
            ExecutionCounts = context.ExecutionCounts.ToDictionary(pair => pair.Key, pair => pair.Value),
            Tags = context.Tags.ToDictionary(pair => pair.Key, pair => pair.Value),
            OutputHashes = context.InternalOutputHashes.ToDictionary(pair => pair.Key, pair => pair.Value),
            Failures = context.InternalFailedNodes.ToDictionary(pair => pair.Key, pair => pair.Value.Message)
        };

        foreach (var name in context.Channels.ChannelNames.ToList())
        {
            if (name.StartsWith(ResultPrefix, StringComparison.Ordinal))
            {
                var ending = context.Channels[name].Get<NodeExecutionResult>() switch
                {
                    NodeExecutionResult.Success => new NodeEnding("success"),
                    NodeExecutionResult.Skipped skipped =>
                        new NodeEnding("skipped", skipped.Message, skipped.Reason.ToString()),
                    NodeExecutionResult.Failure failure => new NodeEnding("failure", failure.Exception.Message),
                    _ => null
                };
                if (ending is not null)
                    state.Endings[name[ResultPrefix.Length..]] = ending;
                continue;
            }

            if (context.Channels[name].Get<object>() is { } value)
                state.Channels[name] = GraphJsonValue.ToJsonElement(value, name);
        }

        foreach (var (nodeId, ports) in context.AwaitingApproval)
        {
            state.AwaitingApproval[nodeId] = ports.ToDictionary(
                port => port.Key,
                port => port.Value.ToDictionary(
                    output => output.Key, output => GraphJsonValue.ToJsonElement(output.Value, output.Key)));
        }

        return state;
    }

    internal static void Restore(GraphContext context, GraphRunState state)
    {
        foreach (var (name, element) in state.Channels)
        {
            var value = GraphJsonValue.ToObject(element);
            if (value is null)
                continue;
            context.Channels[name].Set(
                name.StartsWith(TraversalPrefix, StringComparison.Ordinal) && value is List<object> taken
                    ? taken.Select(item => Convert.ToInt32(item, System.Globalization.CultureInfo.InvariantCulture))
                        .ToList()
                    : value);
        }

        foreach (var (nodeId, ending) in state.Endings)
        {
            NodeExecutionResult result = ending.Kind switch
            {
                "skipped" => new NodeExecutionResult.Skipped(
                    Enum.TryParse<SkipReason>(ending.SkipReason, out var reason) ? reason : default, ending.Message),
                "failure" => new NodeExecutionResult.Failure(
                    new InvalidOperationException(ending.Message), ErrorSeverity.Fatal, false, TimeSpan.Zero),
                _ => new NodeExecutionResult.Success(Ports(context, state, nodeId), TimeSpan.Zero, new NodeExecutionMetadata())
            };
            context.Channels[ResultPrefix + nodeId].Set(result);
        }

        foreach (var (nodeId, count) in state.ExecutionCounts)
            context.ExecutionCounts[nodeId] = count;
        foreach (var (key, values) in state.Tags)
        {
            foreach (var value in values)
                context.AddTag(key, value);
        }

        foreach (var (nodeId, hash) in state.OutputHashes)
            context.InternalOutputHashes[nodeId] = hash;
        foreach (var (nodeId, message) in state.Failures)
            context.InternalFailedNodes[nodeId] = new InvalidOperationException(message);

        context.Loop = state.Loop;
        if (state.Loop is { } loop)
            context.SetCurrentIteration(loop.Iteration);

        foreach (var (nodeId, ports) in state.AwaitingApproval)
        {
            context.AwaitingApproval[nodeId] = ports.ToDictionary(
                port => port.Key,
                port => port.Value.ToDictionary(
                    output => output.Key, output => GraphJsonValue.ToObject(output.Value)!));
        }
    }

    private static Dictionary<int, Dictionary<string, object>> Ports(
        GraphContext context,
        GraphRunState state,
        string nodeId)
    {
        var prefix = $"node_output:{nodeId}:port:";
        var ports = new Dictionary<int, Dictionary<string, object>>();
        foreach (var name in state.Channels.Keys.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            if (int.TryParse(name[prefix.Length..], out var port) &&
                context.Channels[name].Get<Dictionary<string, object>>() is { } outputs)
                ports[port] = outputs;
        }

        return ports;
    }
}
