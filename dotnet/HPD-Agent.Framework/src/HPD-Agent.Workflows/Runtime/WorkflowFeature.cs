using System.Collections.Concurrent;
using HPD.Graph.Abstractions.Execution;
using HPD.Agent.Middleware;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Expressions;
using HPD.Graph.Core.Context;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Agent.Workflows;

/// <summary>Registers and runs workflows on a runtime.</summary>
public static class WorkflowRuntimeExtensions
{
    extension(AgentRuntime runtime)
    {
        /// <summary>The runtime's workflows: list, get, validate, create, update, and delete.</summary>
        public WorkflowDefinitions Workflows => new(runtime);

        /// <summary>The runtime's unfinished workflow runs: list and abandon them.</summary>
        public WorkflowRuns WorkflowRuns => new(runtime);
    }

    /// <summary>
    /// Gives the runtime the store its saved workflows and the journals of its runs live in: a graph definition store
    /// that is also an <see cref="HPD.Graph.Abstractions.Journal.IGraphJournalStore"/>. Without one it takes the store
    /// registered with the application's services, or keeps them in memory.
    /// </summary>
    public static AgentRuntimeBuilder WithWorkflowStore(this AgentRuntimeBuilder builder, IGraphDefinitionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        Feature(builder).UseStore(store);
        return builder;
    }

    /// <summary>Registers a workflow built in code. It is checked when the runtime is built.</summary>
    public static AgentRuntimeBuilder AddWorkflow(this AgentRuntimeBuilder builder, string id, GraphBuilder workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return Feature(builder).Add(
            builder, id, workflow.Build(), AgentNodes.InlineAgents(workflow), runs: NodeRunConfigs.Of(workflow));
    }

    /// <summary>
    /// Registers a workflow from a graph definition, such as one <see cref="AgentWorkflow.FromFile"/> read.
    /// </summary>
    public static AgentRuntimeBuilder AddWorkflow(this AgentRuntimeBuilder builder, string id, GraphConfig workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return Feature(builder).Add(
            builder, id, WorkflowFeature.Compile(workflow), new Dictionary<string, AgentConfig>(),
            AgentWorkflow.DirectoriesOf(workflow));
    }

    /// <summary>
    /// Gives the runtime the queue its queued and scheduled runs wait in. Without one it takes the queue registered
    /// with the application's services, or keeps them in memory.
    /// </summary>
    public static AgentRuntimeBuilder WithWorkflowQueue(this AgentRuntimeBuilder builder, IWorkflowQueue queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        Feature(builder).UseQueue(queue);
        return builder;
    }

    /// <summary>
    /// Saves a run to happen later and returns at once. Watch it on its root thread; it runs on a runtime that is
    /// running when it is due.
    /// </summary>
    public static async Task<WorkflowTicket> QueueWorkflowAsync(
        this AgentRuntime runtime,
        string workflowId,
        string input,
        WorkflowQueueOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentNullException.ThrowIfNull(input);
        // Read before the first wait: the function that queues this run may not wait for it.
        var limits = RunLimits.Current;
        var feature = await runtime.GetOrAddFeatureAsync(() => new WorkflowFeature(), cancellationToken)
            .ConfigureAwait(false);
        return await feature.EnqueueAsync(workflowId, input, options ?? new(), limits, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Registers a code step that workflow nodes name by its handler name.</summary>
    public static AgentRuntimeBuilder AddWorkflowHandler(
        this AgentRuntimeBuilder builder,
        IGraphNodeHandler<GraphContext> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Feature(builder).AddHandler(handler);
        return builder;
    }

    /// <summary>
    /// Registers a function that workflow expressions call like an operator. A function that returns a boolean is a
    /// condition.
    /// </summary>
    public static AgentRuntimeBuilder AddWorkflowFunction(this AgentRuntimeBuilder builder, IGraphFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);
        Feature(builder).AddFunction(function);
        return builder;
    }

    /// <summary>
    /// Runs a workflow registered in code or saved in the workflow store. Without a session id a session is created. Watch the run with
    /// <see cref="AgentRuntime.Subscribe{TEvent}(Action{TEvent})"/>.
    /// </summary>
    /// <param name="runConfigs">Run settings for all nodes or for single nodes of this run.</param>
    public static WorkflowRun RunWorkflowAsync(
        this AgentRuntime runtime,
        string workflowId,
        string input,
        string? sessionId = null,
        IReadOnlyList<WorkflowRunConfig>? runConfigs = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentNullException.ThrowIfNull(input);
        var feature = runtime.GetOrAddFeatureAsync(() => new WorkflowFeature(), cancellationToken);
        return feature.IsCompletedSuccessfully
            ? feature.Result.Run(workflowId, input, sessionId, runConfigs, cancellationToken)
            : WorkflowRun.Deferred(async started =>
            {
                var run = (await feature.ConfigureAwait(false))
                    .Run(workflowId, input, sessionId, runConfigs, cancellationToken);
                return await run.ForwardAsync(started).ConfigureAwait(false);
            });
    }

    private static WorkflowFeature Feature(AgentRuntimeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.GetOrAddFeature(() => new WorkflowFeature());
    }
}

/// <summary>
/// The turn a workflow run belongs to and ends with: a workflow tool's call, or a channel input a workflow answers.
/// Such a run is not kept to resume.
/// </summary>
/// <param name="Parent">The thread the run root goes beneath.</param>
/// <param name="Depth">How many workflow tools deep the run is; 0 for a run that answers a channel.</param>
/// <param name="ByTool">Whether a tool call runs the workflow, rather than its name.</param>
/// <param name="ChannelLabels">The channel labels of the turn, which the run's events and node turns carry.</param>
internal sealed record TurnLineage(
    ThreadKey Parent,
    int Depth,
    bool ByTool,
    IReadOnlyDictionary<string, string>? ChannelLabels);

/// <summary>The workflows of one runtime and their running executions.</summary>
internal sealed partial class WorkflowFeature : IAgentRuntimeFeature
{
    private readonly Dictionary<string, (GraphDefinition Graph, Dictionary<string, AgentConfig> Inline, IReadOnlyDictionary<string, string>? Directories, Dictionary<string, NodeCode>? Runs)> _registered =
        new(StringComparer.Ordinal);
    private readonly List<IGraphNodeHandler<GraphContext>> _handlers = [];
    private readonly List<IGraphFunction> _functions = [];
    private readonly Dictionary<string, CompiledWorkflow> _workflows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly CancellationTokenSource _disposing = new();
    private readonly object _gate = new();
    private AgentRuntimeFeatureContext? _context;
    private bool _disposed;

    // The workflows of [Workflow] tools, each defined once, the first time it is called.
    private readonly ConcurrentDictionary<string, Task<CompiledWorkflow>> _tools = new(StringComparer.Ordinal);

    // The running workflow runs by run id: how many workflow tools deep each is, so that a workflow cannot call itself
    // forever, and its root thread. Node turns find their run by the workflow.run label they carry.
    private readonly ConcurrentDictionary<string, (int Depth, ThreadKey Root)> _runs = new(StringComparer.Ordinal);

    private const int MaxToolDepth = 4;

    public static GraphDefinition Compile(GraphConfig config) => new GraphConfigCompiler().Compile(config);

    public bool IsRegistered(string id) => _workflows.ContainsKey(id);

    public async Task<CompiledWorkflow> ForToolAsync(
        string id,
        Func<Task<(GraphDefinition Graph, Dictionary<string, AgentConfig> Inline, Dictionary<string, NodeCode>? Runs)>> define,
        CancellationToken cancellationToken)
    {
        var context = _context ?? throw new InvalidOperationException("The runtime is not built.");
        var created = new TaskCompletionSource<CompiledWorkflow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _tools.GetOrAdd(id, created.Task);
        if (pending == created.Task)
        {
            try
            {
                var (graph, inline, runs) = await define().ConfigureAwait(false);
                created.SetResult(await WorkflowCompiler
                    .CreateAsync(id, graph, inline, directories: null, HandlerNames(), context, CancellationToken.None, runs)
                    .ConfigureAwait(false));
            }
            catch (Exception exception)
            {
                _tools.TryRemove(id, out _);
                created.SetException(exception);
            }
        }

        return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // A tool call inside a node's turn, or inside a child agent of one, belongs to the run its labels name, whichever
    // run holds the node thread. What a run started from it needs is taken at once: how deep it is, the root to go
    // beneath, which keeps the whole chain visible to whoever started the first, and the channel the call answers.
    public TurnLineage LineageOf(ThreadKey caller, IReadOnlyDictionary<string, string>? labels)
    {
        var channel = WorkflowChannels.LabelsOf(labels);
        var lineage = labels?.TryGetValue("workflow.run", out var runId) == true &&
                      _runs.TryGetValue(runId, out var run)
            ? new TurnLineage(run.Root, run.Depth + 1, ByTool: true, channel)
            : new TurnLineage(caller, 1, ByTool: true, channel);
        return lineage.Depth <= MaxToolDepth
            ? lineage
            : throw new InvalidOperationException(
                $"Workflows called as tools cannot go more than {MaxToolDepth} deep.");
    }

    public void Enter(string runId, int depth, ThreadKey root) => _runs[runId] = (depth, root);

    public void Leave(string runId) => _runs.TryRemove(runId, out _);

    public AgentRuntimeBuilder Add(
        AgentRuntimeBuilder builder,
        string id,
        GraphDefinition graph,
        Dictionary<string, AgentConfig> inline,
        IReadOnlyDictionary<string, string>? directories = null,
        Dictionary<string, NodeCode>? runs = null)
    {
        AgentNodes.RequireName(id, "Workflow id");
        if (!_registered.TryAdd(id, (graph, inline, directories, runs)))
            throw new InvalidOperationException($"Workflow '{id}' is already registered.");
        return builder;
    }

    public void AddHandler(IGraphNodeHandler<GraphContext> handler)
    {
        if (handler.HandlerName == AgentNodes.HandlerName || _handlers.Any(h => h.HandlerName == handler.HandlerName))
            throw new InvalidOperationException($"A handler named '{handler.HandlerName}' is already registered.");
        _handlers.Add(handler);
    }

    public void AddFunction(IGraphFunction function)
    {
        // The registry refuses a name that is taken, by a built-in operator or another function.
        try
        {
            ExpressionRegistry.Create([.. _functions, function]);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }
        _functions.Add(function);
    }

    public async ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken)
    {
        _context = context;
        ChooseStore(context);
        ChooseQueue(context);
        var handlers = HandlerNames();
        foreach (var (id, (graph, inline, directories, runs)) in _registered)
        {
            _workflows[id] = await WorkflowCompiler
                .CreateAsync(id, graph, inline, directories, handlers, context, cancellationToken, runs)
                .ConfigureAwait(false);
        }

        // Channels can answer with a workflow, and ask for its approvals.
        context.AddInput(AgentInputRoutingClass.Work, new WorkflowReplyHandler(this));
        context.AddChannelBinding(new WorkflowBindingHandler());
        context.AddRequestPrompt(new WorkflowRequestPrompter());
    }

    private HashSet<string> HandlerNames() =>
        _handlers.Select(handler => handler.HandlerName).ToHashSet(StringComparer.Ordinal);

    /// <param name="turn">The turn the run answers and ends with, when one does.</param>
    public WorkflowRun Run(
        string workflowId,
        string input,
        string? sessionId,
        IReadOnlyList<WorkflowRunConfig>? runConfigs,
        CancellationToken cancellationToken,
        TurnLineage? turn = null)
    {
        WorkflowSelector[] selectors = [WorkflowSelector.Registered(workflowId)];
        var registered = _workflows.Keys.Where(AgentNodes.IsName).ToHashSet(StringComparer.Ordinal);
        // A workflow registered in code, with settings that name only such workflows, starts at once.
        if (_workflows.TryGetValue(workflowId, out var workflow) &&
            (runConfigs ?? []).All(config => config.Workflow.Id is not { } id || registered.Contains(id)))
        {
            return Start(
                workflow, input, sessionId, runConfigs, selectors, registered, turn, caller: null,
                cancellationToken);
        }

        // Anything else is read from the store first.
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, _context!.Runtime);
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposing.Token);
            var run = WorkflowRun.Deferred(async started =>
            {
                using (linked)
                {
                    await using var lease = await AcquireAsync(workflowId, linked.Token).ConfigureAwait(false);
                    var known = await KnownIdsAsync(workflowId, runConfigs, linked.Token).ConfigureAwait(false);
                    linked.Token.ThrowIfCancellationRequested();
                    return await Start(
                            lease.Workflow, input, sessionId, runConfigs, selectors, known, turn, caller: null,
                            linked.Token)
                        .ForwardAsync(started)
                        .ConfigureAwait(false);
                }
            });
            Track(run.Completion);
            return run;
        }
    }

    private void Track(Task completion)
    {
        _running[completion] = 0;
        _ = completion.ContinueWith(
            task => _running.TryRemove(task, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <param name="turn">The tool call or channel input the run answers and ends with, when one does.</param>
    public WorkflowRun Start(
        CompiledWorkflow workflow,
        string input,
        string? sessionId,
        IReadOnlyList<IAgentFeatureRunConfig>? runConfigs,
        IReadOnlyCollection<WorkflowSelector> selectors,
        IReadOnlySet<string> known,
        TurnLineage? turn,
        FunctionExecutionContext? caller,
        CancellationToken cancellationToken,
        RunRecord? record = null)
    {
        var context = _context ?? throw new InvalidOperationException("The runtime is not built.");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, context.Runtime);
            var settings = WorkflowRunSettings.Capture(
                workflow, runConfigs, selectors, known, direct: turn is not { ByTool: true });
            // A run that answers a turn ends with that turn, so only a workflow run on its own is kept to resume.
            if (record is null && turn is null)
                record = new RunRecord(Guid.NewGuid().ToString("N"), Journal, new GraphJournalOptions());
            var execution = new WorkflowExecution(this, context, workflow, settings, _handlers, _functions)
            {
                Record = record,
                Parent = turn?.Parent,
                Caller = caller,
                Depth = turn?.Depth ?? 0,
                ChannelLabels = turn?.ChannelLabels
            };
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposing.Token);
            if (record is not null)
                _cancellable[record.RunId] = linked;
            var run = WorkflowRun.Deferred(async started =>
            {
                using (linked)
                {
                    try
                    {
                        return await execution.RunAsync(input, sessionId, started, linked.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (record is not null)
                            _cancellable.TryRemove(KeyValuePair.Create(record.RunId, linked));
                    }
                }
            });
            Track(run.Completion);
            return run;
        }
    }

    // The runs this runtime is running that are kept in the store, which can be cancelled by id.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellable = new(StringComparer.Ordinal);

    public bool IsRunningHere(string runId) => _cancellable.ContainsKey(runId);

    public bool CancelHere(string runId)
    {
        if (!_cancellable.TryGetValue(runId, out var running))
            return false;
        try
        {
            running.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // It ended meanwhile.
            return false;
        }
    }

    public bool IsStopping => _disposed;

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        await _disposing.CancelAsync().ConfigureAwait(false);
        if (_worker is not null)
            await _worker.DisposeAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_running.Keys).ConfigureAwait(false);
        }
        catch
        {
            // Each run reports its own ending to its caller.
        }

        _disposing.Dispose();
    }
}
