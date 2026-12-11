using System.Globalization;
using System.Text.Json.Serialization;
using HPD.Graph.Abstractions.Channels;

namespace HPD.Graph.Abstractions.Journal;

/// <summary>
/// What a node changed in its execution's state, applied in one step when it settles. Channel writes go through each
/// channel's update semantics, in the order the node made them.
/// </summary>
public sealed record GraphNodeCommit
{
    private const string OutputPrefix = "node_output:";
    private const string PortSeparator = ":port:";

    public static GraphNodeCommit Empty { get; } = new();

    public IReadOnlyList<GraphChannelWrite> Writes { get; init; } = [];

    /// <summary>Nodes marked complete.</summary>
    public IReadOnlyList<string> Completed { get; init; } = [];

    /// <summary>Nodes no longer complete.</summary>
    public IReadOnlyList<string> Uncompleted { get; init; } = [];

    /// <summary>Nodes that failed, with their errors.</summary>
    public IReadOnlyDictionary<string, string> Failures { get; init; } = new Dictionary<string, string>();

    /// <summary>Tags whose values changed, with all their values now.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Tags { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    public IReadOnlyList<string> RemovedTags { get; init; } = [];

    /// <summary>How many more times each node ran.</summary>
    public IReadOnlyDictionary<string, int> ExecutionCounts { get; init; } = new Dictionary<string, int>();

    public IReadOnlyDictionary<string, string> OutputHashes { get; init; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> Fingerprints { get; init; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, GraphJournalValue> SharedData { get; init; } = new Dictionary<string, GraphJournalValue>();

    public IReadOnlyList<string> RemovedSharedData { get; init; } = [];

    /// <summary>The node outputs the commit wrote, by node and port, read from its <c>node_output:</c> writes.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<(string NodeId, int Port), GraphJournalValue> Outputs
    {
        get
        {
            var outputs = new Dictionary<(string, int), GraphJournalValue>();
            foreach (var write in Writes)
            {
                if (write.Kind != GraphChannelWriteKind.Set || write.Value is null ||
                    !write.Channel.StartsWith(OutputPrefix, StringComparison.Ordinal))
                    continue;
                var separator = write.Channel.LastIndexOf(PortSeparator, StringComparison.Ordinal);
                if (separator > OutputPrefix.Length && int.TryParse(
                        write.Channel[(separator + PortSeparator.Length)..], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var port))
                    outputs[(write.Channel[OutputPrefix.Length..separator], port)] = write.Value;
            }

            return outputs;
        }
    }

    [JsonIgnore]
    public bool IsEmpty =>
        Writes.Count == 0 && Completed.Count == 0 && Uncompleted.Count == 0 && Failures.Count == 0 &&
        Tags.Count == 0 && RemovedTags.Count == 0 && ExecutionCounts.Count == 0 && OutputHashes.Count == 0 &&
        Fingerprints.Count == 0 && SharedData.Count == 0 && RemovedSharedData.Count == 0;
}

/// <summary>One change to a channel.</summary>
public sealed record GraphChannelWrite
{
    public required string Channel { get; init; }

    public required GraphChannelWriteKind Kind { get; init; }

    /// <summary>The value written by <see cref="GraphChannelWriteKind.Set"/>, or the values of <see cref="GraphChannelWriteKind.Update"/>.</summary>
    public GraphJournalValue? Value { get; init; }

    /// <summary>For <see cref="GraphChannelWriteKind.Create"/>: the semantics of the channel created.</summary>
    public ChannelUpdateSemantics? Semantics { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<GraphChannelWriteKind>))]
public enum GraphChannelWriteKind
{
    /// <summary><see cref="IGraphChannel.Set{T}"/>.</summary>
    Set,

    /// <summary><see cref="IGraphChannel.Update{T}"/> with a list of values.</summary>
    Update,

    /// <summary><see cref="IGraphChannel.Clear"/>.</summary>
    Clear,

    /// <summary>The channel was removed.</summary>
    Remove,

    /// <summary>A channel with declared semantics was added.</summary>
    Create
}
