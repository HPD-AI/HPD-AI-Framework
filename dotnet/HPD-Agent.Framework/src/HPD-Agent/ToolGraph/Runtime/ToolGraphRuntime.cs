using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Middleware;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Core.Expressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolGraph;

/// <summary>What a run of a plan needs besides Graph.</summary>
internal sealed record ToolGraphRunOptions
{
    /// <summary>Host limits and the expression registry the plan was checked with.</summary>
    public ToolGraphCompileOptions Compile { get; init; } = new();

    /// <summary>The id the plan's calls are linked to (<see cref="PlanLink.PlanId"/>); a new one by default.</summary>
    public string? PlanId { get; init; }

    /// <summary>
    /// Whether the execution has ended (error tracking, a permission rejection): checked before each ready set is admitted. A step
    /// not yet started when it is true is <c>not_run</c> (048 9.10).
    /// </summary>
    public Func<bool>? IsTerminated { get; init; }

    /// <summary>The run configuration of the calls; the scope's own when omitted.</summary>
    public AgentRunConfig? RunConfig { get; init; }
}

/// <summary>
/// The node a body or the ready-set executor is working on: the executor prepares it, then runs it with this as the ambient value,
/// because a Graph handler is only told its node id (the same in every item of an <c>each</c>) and its context.
/// </summary>
internal sealed class ToolGraphNodeRun(string path, Node node, ToolGraphStepEntry step, ToolGraphItems items)
{
    public string Path { get; } = path;
    public Node Node { get; } = node;
    public ToolGraphStepEntry Step { get; } = step;
    public ToolGraphItems Items { get; } = items;

    /// <summary>For a tool step: why it cannot be called, found before the call was submitted.</summary>
    public ToolGraphStepException? Failure { get; set; }

    /// <summary>For a tool step: the batch of its ready set, which submits the call once the body runs.</summary>
    public ToolGraphBatch? Batch { get; set; }

    public FunctionCallContent? Content { get; set; }
    public PlanLink? Link { get; set; }
}

/// <summary>The state and services one run shares between its executor and its handlers.</summary>
internal sealed class ToolGraphRuntime
{
    private readonly AsyncLocal<ToolGraphNodeRun?> _current = new();

    public ToolGraphRuntime(
        ToolGraphCompilation compilation, IToolGraphCatalog catalog, IPlanInvocationScope scope, ToolGraphRunOptions options, string planId)
    {
        Compilation = compilation;
        Catalog = catalog;
        Scope = scope;
        Options = options;
        PlanId = planId;
        State = new ToolGraphRunState(compilation.Steps);
        Registry = options.Compile.Registry ?? ExpressionRegistry.BuiltIn;
        Binder = new ToolGraphBinder(State, Registry, DateTimeOffset.UtcNow);
    }

    public ToolGraphCompilation Compilation { get; }
    public IToolGraphCatalog Catalog { get; }
    public IPlanInvocationScope Scope { get; }
    public ToolGraphRunOptions Options { get; }
    public string PlanId { get; }
    public ToolGraphRunState State { get; }
    public ExpressionRegistry Registry { get; }
    public ToolGraphBinder Binder { get; }

    /// <summary>The ambient node of the running body.</summary>
    public ToolGraphNodeRun? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }

    public bool Ended => State.Terminated || Options.IsTerminated?.Invoke() == true;

    /// <summary>The items of the eaches around a node, read from its journal path (<c>many/3/many</c>: item 3 of the map <c>many</c>).</summary>
    public ToolGraphItems ItemsOf(string path)
    {
        var segments = path.Split('/');
        var bound = new List<(string, JsonElement, int)>();
        for (var index = 0; index < segments.Length - 1; index++)
        {
            var prefix = string.Join('/', segments.Take(index + 1));
            if (State.Eaches.TryGetValue(prefix, out var each) && int.TryParse(segments[index + 1], out var item) && item < each.List.GetArrayLength())
                bound.Add((ToolGraphItems.BoundName(each.As), each.List[item], item));
        }
        return bound.Count == 0 ? ToolGraphItems.None : new ToolGraphItems(bound);
    }
}

/// <summary>Checks bound arguments against the tool's own contract (048 section 6, check 4).</summary>
internal static class ToolGraphArguments
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    /// <summary>The messages of the tool's input contract for these arguments; empty when the tool takes them.</summary>
    public static IReadOnlyList<string> Check(AIFunction tool, JsonElement args)
    {
        if (args.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            args = EmptyObject;
        if (tool is HPDAIFunctionFactory.HPDAIFunction { CanonicalInputContract: { } contract, UsesInvocationEnvelope: false })
            return [.. contract.Bind(args).Errors.Select(static error => (error.Property is { Length: > 0 } property ? property + ": " : "") + error.ErrorMessage)];
        if (tool.JsonSchema.ValueKind == JsonValueKind.Object && !ToolGraphLiteralChecker.IsAssignable(args, SchemaCursor.Create(tool.JsonSchema), out var issue))
            return [issue!.Message];
        return [];
    }
}
