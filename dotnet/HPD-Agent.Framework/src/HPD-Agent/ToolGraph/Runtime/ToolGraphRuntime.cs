using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Middleware;
using System.Collections.Concurrent;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Expressions;
using HPD.Graph.Core.Journal;
using HPD.Graph.Core.Orchestration;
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

    /// <summary>
    /// Told <c>true</c> when the first approval wait of the plan's calls starts and <c>false</c> when none is open any more (a
    /// background plan shows it on its operation). Failures of a finished operation are ignored.
    /// </summary>
    public Func<bool, ValueTask>? ApprovalWaiting { get; init; }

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

    /// <summary>The run of the step in a loop (Graph's iteration), counted on from the run of the step this one is inside.</summary>
    public int Attempt { get; init; }
}

/// <summary>How long a layer's calls took once submitted: every call of a group is answered when the slowest is (6.6 evaluation data).</summary>
/// <param name="Kind">Plan layer or each items.</param>
/// <param name="Calls">The calls of the group.</param>
/// <param name="Elapsed">From submission until the group's results arrived: what its fastest call waited at most for the slowest.</param>
internal sealed record ToolGraphLayerTiming(InvocationGroupKind Kind, int Calls, TimeSpan Elapsed);

/// <summary>The state and services one run shares between its executor and its handlers.</summary>
internal sealed class ToolGraphRuntime
{
    private readonly AsyncLocal<ToolGraphNodeRun?> _current = new();

    private readonly CancellationTokenSource _stop = new();
    private int _subRuns;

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

    /// <summary>Why Graph skipped nodes, from its events.</summary>
    public ToolGraphSkips Skips { get; } = new();

    /// <summary>The handlers of every node kind a plan uses, shared by the plan's graph and by the graphs groups and fallbacks run.</summary>
    public IGraphNodeHandler<GraphContext>[] Handlers { get; set; } = [];

    /// <summary>The journals of the graphs groups and fallbacks ran (their steps are not in the plan's own journal).</summary>
    public ConcurrentQueue<IReadOnlyList<GraphJournalEntry>> SubJournals { get; } = new();

    /// <summary>How long each submitted group took, in submission order.</summary>
    public ConcurrentQueue<ToolGraphLayerTiming> LayerTimings { get; } = new();

    /// <summary>Cancelled when a step with <c>onError: stop</c> failed: the calls still running are cancelled.</summary>
    public CancellationToken StopToken => _stop.Token;

    public bool Stopped => _stop.IsCancellationRequested;

    public void Stop() => _stop.Cancel();

    public bool Ended => State.Terminated || Stopped || Options.IsTerminated?.Invoke() == true;

    /// <summary>
    /// Runs the steps of a group or a fallback as a graph of their own, with the inputs of the node that holds them, inside the run's
    /// executor. Returns the context, whose channels hold the results of its nodes. Its journal is kept for the result.
    /// </summary>
    public async Task<GraphContext> RunInnerAsync(
        HPD.Graph.Abstractions.Graph.Graph inner, GraphContext outer, HandlerInputs inputs, ToolGraphNodeRun holder, CancellationToken cancellationToken)
    {
        var executor = new ToolGraphReadySetExecutor(this, holder.Items, holder.Attempt);
        var services = new RunServices(Handlers, Registry.Functions);
        var store = new InMemoryGraphJournalStore();
        var id = $"{PlanId}:{Interlocked.Increment(ref _subRuns)}";
        var context = new GraphContext(id, inner, services) { EventCoordinator = Skips.Coordinator };
        foreach (var name in outer.Channels.ChannelNames.Where(static name => name.StartsWith("input:", StringComparison.Ordinal)).ToList())
        {
            if (outer.Channels[name].Get<object>() is { } value)
                context.Channels[name].Set(value);
        }
        foreach (var input in inputs.GetAll())
            context.Channels[$"input:{input.Key}"].Set(input.Value);
        try
        {
            await new GraphOrchestrator<GraphContext>(services, journalStore: store, readySetExecutor: executor)
                .ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SubJournals.Enqueue(await store.ReadAsync(id, 0, CancellationToken.None).ConfigureAwait(false));
        }
        return context;
    }

    /// <summary>
    /// The items of the eaches around a node: those of the graph it is in (<paramref name="outer"/>: a group's or fallback's step
    /// inside an item), then those its journal path says (<c>many/3/many</c>: item 3 of the map <c>many</c>).
    /// </summary>
    public ToolGraphItems ItemsOf(string path, ToolGraphItems outer)
    {
        var segments = path.Split('/');
        var bound = new List<(string, JsonElement, int, string)>();
        for (var index = 0; index < segments.Length - 1; index++)
        {
            var prefix = string.Join('/', segments.Take(index + 1));
            if (State.Eaches.TryGetValue(EachKey(outer, prefix), out var each) && int.TryParse(segments[index + 1], out var item) && item < each.List.GetArrayLength())
                bound.Add((ToolGraphItems.BoundName(each.As), each.List[item], item, segments[index]));
        }
        return outer.Then(bound.Count == 0 ? ToolGraphItems.None : new ToolGraphItems(bound));
    }

    /// <summary>Where the list of an each is kept: by the items around it and its journal path (a graph of a group runs again in every item).</summary>
    public static string EachKey(ToolGraphItems outer, string path) => outer.Key + "|" + path;
}

/// <summary>What the orchestrators of a run find their handlers through (nested graphs keep the executor of the graph around them).</summary>
internal sealed class RunServices(IGraphNodeHandler<GraphContext>[] handlers, IEnumerable<IGraphFunction> functions) : IServiceProvider
{
    public object? GetService(Type serviceType) =>
        serviceType == typeof(IEnumerable<IGraphNodeHandler<GraphContext>>) ? handlers
        : serviceType == typeof(IEnumerable<IGraphFunction>) ? functions
        : null;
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
