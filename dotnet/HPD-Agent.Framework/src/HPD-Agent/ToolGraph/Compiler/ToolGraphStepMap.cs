namespace HPD.Agent.ToolGraph;

/// <summary>The kind of a plan step as the step map reports it.</summary>
internal enum ToolGraphStepKind
{
    /// <summary>A <c>call</c> step.</summary>
    Tool,

    /// <summary>A <c>from</c> (data) step.</summary>
    Data,

    /// <summary>A <c>value</c> step.</summary>
    Value,

    /// <summary>A <c>steps</c> group.</summary>
    Group,

    /// <summary>A <c>choose</c> step.</summary>
    Choose
}

/// <summary>Where a step sits in the plan.</summary>
internal enum ToolGraphStepPlace
{
    /// <summary>In the plan's own step list.</summary>
    Plan,

    /// <summary>In the <c>steps</c> of a group.</summary>
    Group,

    /// <summary>In a branch of a <c>choose</c> step.</summary>
    Branch,

    /// <summary>In the <c>fallback</c> of an <c>onError</c>.</summary>
    Fallback
}

/// <summary>
/// One step of the plan and the compiled node that runs it (the flat result list of 048 section 7 is built from these).
/// </summary>
/// <param name="Path">The step's place in the plan: <c>steps[3]</c>, <c>steps[6].choose[0].steps[0]</c>,
/// <c>steps[2].steps[1]</c>, <c>steps[4].onError.fallback[0]</c>.</param>
/// <param name="Id">The step's <c>id</c>, or null.</param>
/// <param name="NodeId">The id of the compiled node: <see cref="Id"/> when there is one, else <see cref="Path"/>. User ids
/// are letters, digits and <c>_</c>, so a path (which has <c>[</c>) never equals one.</param>
/// <param name="Kind">The step kind.</param>
/// <param name="Place">Where the step sits.</param>
/// <param name="ParentPath">The path of the group, <c>choose</c> or step whose body this step is in; null at the top level.</param>
/// <param name="Branch">For a step in a branch, the branch's position from 0.</param>
/// <param name="Index">The position in the plan's step list for a top-level step (the way a step without id is reported there).</param>
/// <param name="GraphId">The <c>GraphId</c> of the compiled graph the node is in.</param>
internal sealed record ToolGraphStepEntry(
    string Path,
    string? Id,
    string NodeId,
    ToolGraphStepKind Kind,
    ToolGraphStepPlace Place,
    string? ParentPath,
    int? Branch,
    int? Index,
    string GraphId)
{
    /// <summary>The name a result reports the step by: its id, else its path.</summary>
    public string ReportId => Id ?? Path;

    /// <summary>For a tool step, the tool's name.</summary>
    public string? Tool { get; init; }

    /// <summary>Whether the step runs once per item (<c>each</c>).</summary>
    public bool Each { get; init; }

    /// <summary>Whether the step repeats (<c>repeat</c>).</summary>
    public bool Repeat { get; init; }

    /// <summary>For a repeated step, the most runs <c>repeat.max</c> allows.</summary>
    public int? RepeatMax { get; init; }

    /// <summary>
    /// The node whose output holds the step's result (what a reference to the step reads), and the output key it is under.
    /// Null for a <c>choose</c> step, which has no result of its own.
    /// </summary>
    public string? ResultNodeId { get; init; }

    /// <summary>The key of the result in the result node's outputs (<c>output</c>, or <c>results</c> for <c>each</c>).</summary>
    public string? ResultKey { get; init; }

    /// <summary>For a step with an <c>onError</c> fallback, the recovery-only node that runs the fallback steps.</summary>
    public string? FallbackNodeId { get; init; }

    /// <summary>For a <c>choose</c> step, the node of each branch, in order: the branch taken is the one that did not skip.</summary>
    public IReadOnlyList<string>? BranchNodeIds { get; init; }

    /// <summary>For a <c>choose</c> step, the node that settles when the step is over.</summary>
    public string? JoinNodeId { get; init; }
}

/// <summary>
/// The compiled plan's steps, in plan order (a step, then the steps inside it): node id, plan path, step id and kind, and
/// the lookups between them.
/// </summary>
internal sealed class ToolGraphStepMap
{
    private readonly Dictionary<string, ToolGraphStepEntry> _byNode = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolGraphStepEntry> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolGraphStepEntry> _byId = new(StringComparer.Ordinal);

    public ToolGraphStepMap(IEnumerable<ToolGraphStepEntry> entries)
    {
        Entries = [.. entries];
        foreach (var entry in Entries)
        {
            if (!_byNode.TryAdd(entry.NodeId, entry) || !_byPath.TryAdd(entry.Path, entry))
                throw new InvalidOperationException($"Step '{entry.Path}' is mapped twice.");
            if (entry.Id is { } id && !_byId.TryAdd(id, entry))
                throw new InvalidOperationException($"Step id '{id}' is used twice.");
        }
    }

    /// <summary>Every step, in plan order.</summary>
    public IReadOnlyList<ToolGraphStepEntry> Entries { get; }

    /// <summary>The step a compiled node id names, or null.</summary>
    public ToolGraphStepEntry? ByNodeId(string nodeId) => _byNode.GetValueOrDefault(nodeId);

    /// <summary>The step at a plan path, or null.</summary>
    public ToolGraphStepEntry? ByPath(string path) => _byPath.GetValueOrDefault(path);

    /// <summary>The step with this <c>id</c>, or null.</summary>
    public ToolGraphStepEntry? ById(string id) => _byId.GetValueOrDefault(id);
}
