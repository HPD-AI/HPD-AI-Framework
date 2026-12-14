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

    /// <summary>
    /// Makes the run durable (a plan that runs as a background operation): the plan's record and ledger, the journal store its graphs
    /// journal in, and the token that stands for the process going away. Null: the run is in memory and ends with the process.
    /// </summary>
    public ToolGraphDurability? Durable { get; init; }
}

/// <summary>What makes a run durable and resumable (048 9.10, 6.7c).</summary>
internal sealed record ToolGraphDurability
{
    /// <summary>The store the plan's graphs journal in; the plan's ledger is in it too.</summary>
    public required IGraphJournalStore Store { get; init; }

    /// <summary>The plan's record and what it learned while it ran.</summary>
    public required ToolGraphPlanLedger Ledger { get; init; }

    /// <summary>What the graphs' executions belong to (a thread): deleting the owner deletes them.</summary>
    public string? OwnerKey { get; init; }

    /// <summary>
    /// The process is going away (a runtime stopping, or a crash a test simulates): the run stops at once and leaves its journals and
    /// ledger as they are, so a later start resumes it. Not a cancellation of the plan.
    /// </summary>
    public CancellationToken Abandon { get; init; }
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

    /// <summary>The run of the step in a loop (Graph's iteration), counted on from the run of the step this one is inside; one more for a run that replaces one a stop cut short.</summary>
    public int Attempt { get; init; }

    /// <summary>The loop pass of the node in the graph that holds it (Graph's iteration).</summary>
    public int Iteration { get; init; }

    /// <summary>The key of the call's marker in the plan's ledger (set for a durable run's tool step).</summary>
    public string? EffectKey { get; set; }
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
    private CancellationTokenSource? _interrupt;

    public ToolGraphRuntime(
        ToolGraphCompilation compilation, IToolGraphCatalog catalog, IPlanInvocationScope scope, ToolGraphRunOptions options, string planId,
        DateTimeOffset? startedAt = null)
    {
        Compilation = compilation;
        Catalog = catalog;
        Scope = scope;
        Options = options;
        PlanId = planId;
        State = new ToolGraphRunState(compilation.Steps);
        Registry = options.Compile.Registry ?? ExpressionRegistry.BuiltIn;
        Binder = new ToolGraphBinder(State, Registry, startedAt ?? DateTimeOffset.UtcNow);
        Store = options.Durable?.Store ?? new InMemoryGraphJournalStore();
    }

    /// <summary>The store the plan's graphs journal in: the durable store, or a private in-memory one.</summary>
    public IGraphJournalStore Store { get; }

    /// <summary>The compiled policy of each node (the graph Graph runs has none; the executor decides, 048 9.10) and the compiled nodes by id.</summary>
    public Dictionary<string, NodeReplayPolicy> Replays { get; set; } = [];
    public Dictionary<string, HPD.Graph.Abstractions.Config.NodeConfig> Nodes { get; set; } = [];

    /// <summary>The ledger of a durable run.</summary>
    public ToolGraphPlanLedger? Ledger => Options.Durable?.Ledger;

    /// <summary>Set when the run is a resume: the calls whose body started before the process stopped.</summary>
    public bool Resuming { get; set; }

    /// <summary>The journals of the graphs groups and fallbacks ran before the run was resumed, by execution id (the result reads their settles).</summary>
    public ConcurrentDictionary<string, IReadOnlyList<GraphJournalEntry>> RestoredJournals { get; } = new(StringComparer.Ordinal);

    /// <summary>The prepared calls of this run by call id (the body-start signal finds the node a call belongs to).</summary>
    public ConcurrentDictionary<string, ToolGraphNodeRun> Calls { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The calls of this run that wait for an approval, or were cut by the end of the plan while they waited (a wait the plan's end
    /// cancelled stays listed): the step of such a call says the plan ended while it waited.
    /// </summary>
    public ConcurrentDictionary<string, bool> ApprovalWaiting { get; } = new(StringComparer.Ordinal);

    /// <summary>Records that a call waits for an approval (<paramref name="waiting"/>), or that its wait is over and was not cut by the plan's end.</summary>
    public void OnCallWaiting(string callId, bool waiting)
    {
        if (waiting) ApprovalWaiting[callId] = true;
        else ApprovalWaiting.TryRemove(callId, out _);
    }

    /// <summary>The message of a step the plan's end cut: the plan ended while its call waited for an approval, or the given general one.</summary>
    public string CutMessage(ToolGraphNodeRun run, string general) =>
        run.Content is { } content && ApprovalWaiting.ContainsKey(content.CallId) ? "plan ended while waiting for approval" : general;

    /// <summary>The plan's deadline, whose active time the checkpoints record.</summary>
    public ToolGraphDeadline? Clock { get; set; }

    /// <summary>Records the active running time in the plan's ledger (best effort: the plan goes on when a checkpoint cannot be written).</summary>
    public async ValueTask CheckpointAsync()
    {
        if (Ledger is not { } ledger || Clock is not { } clock)
            return;
        try
        {
            await ledger.CheckpointAsync(clock.Active).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The next checkpoint records the time.
        }
    }

    /// <summary>The body of a call of the plan is about to run: its effect may exist from here on, so the marker is on disk first. A marker that cannot be written fails the call.</summary>
    public async ValueTask OnBodyStartingAsync(string callId)
    {
        if (Ledger is { } ledger && Calls.TryGetValue(callId, out var run) && run.EffectKey is { } key)
            await ledger.EffectStartedAsync(key).ConfigureAwait(false);
    }

    /// <summary>A call interrupted the plan. A durable plan stops where it is (its journals stay unfinished, so it can be resumed); an in-memory one stops admitting steps.</summary>
    public void Interrupt()
    {
        State.Terminate();
        try { _interrupt?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal void UseInterrupt(CancellationTokenSource interrupt) => _interrupt = interrupt;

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
        HPD.Graph.Abstractions.Graph.Graph inner, GraphContext outer, HandlerInputs inputs, ToolGraphNodeRun holder, string kind, CancellationToken cancellationToken)
    {
        var executor = new ToolGraphReadySetExecutor(this, holder.Items, holder.Attempt);
        var services = new RunServices(Handlers, Registry.Functions);
        // The id is the same every time the holder runs at this place, so a resumed run finds the journal the first one wrote.
        var (id, existing) = await OpenInnerAsync($"{outer.ExecutionId}>{holder.Path}@{holder.Iteration}:{kind}", cancellationToken).ConfigureAwait(false);
        if (Ledger is { } ledger)
            await ledger.InnerAsync(id, holder.Items.Key).ConfigureAwait(false);
        var context = new GraphContext(id, inner, services) { EventCoordinator = Skips.Coordinator, OwnerKey = Options.Durable?.OwnerKey };
        foreach (var name in outer.Channels.ChannelNames.Where(static name => name.StartsWith("input:", StringComparison.Ordinal)).ToList())
        {
            if (outer.Channels[name].Get<object>() is { } value)
                context.Channels[name].Set(value);
        }
        foreach (var input in inputs.GetAll())
            context.Channels[$"input:{input.Key}"].Set(input.Value);
        RestoredJournals.TryRemove(id, out _);
        try
        {
            var orchestrator = new GraphOrchestrator<GraphContext>(services, journalStore: Store, readySetExecutor: executor);
            if (existing)
                await ToolGraphRun.WithClaimAsync(() => orchestrator.ResumeAsync(context, cancellationToken), cancellationToken).ConfigureAwait(false);
            else
                await orchestrator.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SubJournals.Enqueue(await Store.ReadAsync(id, 0, CancellationToken.None).ConfigureAwait(false));
        }
        return context;
    }

    // The first journal of this id that is not over: a graph that ended before the holder settled (a stop between the two) runs again
    // from the start under the next id; only holders whose steps are all idempotent can reach that, so nothing runs twice that must not.
    private async Task<(string Id, bool Existing)> OpenInnerAsync(string baseId, CancellationToken cancellationToken)
    {
        for (var generation = 0; ; generation++)
        {
            var id = generation == 0 ? baseId : $"{baseId}#{generation}";
            var entries = await Store.ReadAsync(id, 0, cancellationToken).ConfigureAwait(false);
            if (entries.Count == 0)
                return (id, false);
            if (entries[^1] is not ExecutionEndedEntry)
                return (id, true);
        }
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

    /// <summary>
    /// Why a step may not call this tool this way, or null. A plan runs in the plan's own call: its steps are never background
    /// operations (a background plan is one operation as a whole), so a tool that only runs in the background cannot be a step,
    /// and a step cannot ask for the background mode.
    /// </summary>
    public static string? BackgroundProblem(AIFunction tool, JsonElement args)
    {
        if (tool is not HPDAIFunctionFactory.HPDAIFunction function)
            return null;
        if (function.InvocationModePolicy == AgentInvocationModePolicy.BackgroundOnly)
            return $"'{tool.Name}' runs only in the background, and the steps of a plan never run in the background.";
        if (function.UsesInvocationEnvelope &&
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty("invocation", out var invocation) &&
            invocation.ValueKind == JsonValueKind.Object && invocation.TryGetProperty("mode", out var mode) &&
            mode.ValueKind == JsonValueKind.String && string.Equals(mode.GetString(), "background", StringComparison.OrdinalIgnoreCase))
            return $"'{tool.Name}' cannot be run in the background from a plan: the steps of a plan never run in the background. Leave out invocation.mode, or use \"synchronous\". To run the whole plan in the background, set the mode on the plan's own call.";
        return null;
    }

    /// <summary>The messages of the tool's input contract for these arguments; empty when the tool takes them.</summary>
    public static IReadOnlyList<string> Check(AIFunction tool, JsonElement args)
    {
        if (BackgroundProblem(tool, args) is { } background)
            return [background];
        if (args.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            args = EmptyObject;
        if (tool is HPDAIFunctionFactory.HPDAIFunction { CanonicalInputContract: { } contract, UsesInvocationEnvelope: false })
            return [.. contract.Bind(args).Errors.Select(static error => (error.Property is { Length: > 0 } property ? property + ": " : "") + error.ErrorMessage)];
        if (tool.JsonSchema.ValueKind == JsonValueKind.Object && !ToolGraphLiteralChecker.IsAssignable(args, SchemaCursor.Create(tool.JsonSchema), out var issue))
            return [issue!.Message];
        return [];
    }
}
