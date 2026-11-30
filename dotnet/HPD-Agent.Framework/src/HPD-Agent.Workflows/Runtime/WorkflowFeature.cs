using System.Collections.Concurrent;
using HPD.Graph.Abstractions.Execution;
using HPD.Agent.Middleware;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Config;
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
    }

    /// <summary>
    /// Gives the runtime the store its saved workflows live in. Without one it takes the store registered with the
    /// application's services, or keeps them in memory.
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
        return Feature(builder).Add(builder, id, workflow.Build(), AgentNodes.InlineAgents(workflow));
    }

    /// <summary>Registers a workflow from a graph definition.</summary>
    public static AgentRuntimeBuilder AddWorkflow(this AgentRuntimeBuilder builder, string id, GraphConfig workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return Feature(builder).Add(
            builder, id, WorkflowFeature.Compile(workflow), new Dictionary<string, AgentConfig>());
    }

    /// <summary>
    /// Registers a workflow from a YAML or JSON file. Its <c>agentFile</c> references are relative to the file.
    /// </summary>
    public static AgentRuntimeBuilder AddWorkflowFile(this AgentRuntimeBuilder builder, string id, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var config = GraphConfigSerializer.ReadConfigFile(
                full, new GraphDocumentOptions { NodeKinds = [new AgentNodeKind()] })
            ?? throw new InvalidOperationException($"The workflow file '{full}' is empty.");
        return Feature(builder).Add(
            builder, id, WorkflowFeature.Compile(config), new Dictionary<string, AgentConfig>(),
            Path.GetDirectoryName(full));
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

    /// <summary>Registers a condition that workflow edges name.</summary>
    public static AgentRuntimeBuilder AddWorkflowCondition(this AgentRuntimeBuilder builder, IGraphCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        Feature(builder).AddCondition(condition);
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

/// <summary>The thread a tool-run workflow goes beneath, and how many workflow tools deep it is.</summary>
internal sealed record ToolLineage(ThreadKey Parent, int Depth);

/// <summary>The workflows of one runtime and their running executions.</summary>
internal sealed partial class WorkflowFeature : IAgentRuntimeFeature
{
    private readonly Dictionary<string, (GraphDefinition Graph, Dictionary<string, AgentConfig> Inline, string? Directory)> _registered =
        new(StringComparer.Ordinal);
    private readonly List<IGraphNodeHandler<GraphContext>> _handlers = [];
    private readonly List<IGraphCondition> _conditions = [];
    private readonly Dictionary<string, CompiledWorkflow> _workflows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly CancellationTokenSource _disposing = new();
    private readonly object _gate = new();
    private AgentRuntimeFeatureContext? _context;
    private bool _disposed;

    // The workflows of [Workflow] tools, each defined once, the first time it is called.
    private readonly ConcurrentDictionary<string, Task<CompiledWorkflow>> _tools = new(StringComparer.Ordinal);

    // The running node threads: how many workflow tools deep each is, so that a workflow cannot call itself forever,
    // and the root thread of its run.
    private readonly ConcurrentDictionary<ThreadKey, (int Depth, ThreadKey Root)> _nodes = new();

    private const int MaxToolDepth = 4;

    public static GraphDefinition Compile(GraphConfig config) => new GraphConfigCompiler().Compile(config);

    public bool IsRegistered(string id) => _workflows.ContainsKey(id);

    public async Task<CompiledWorkflow> ForToolAsync(
        string id,
        Func<Task<(GraphDefinition Graph, Dictionary<string, AgentConfig> Inline)>> define,
        CancellationToken cancellationToken)
    {
        var context = _context ?? throw new InvalidOperationException("The runtime is not built.");
        var created = new TaskCompletionSource<CompiledWorkflow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _tools.GetOrAdd(id, created.Task);
        if (pending == created.Task)
        {
            try
            {
                var (graph, inline) = await define().ConfigureAwait(false);
                created.SetResult(await WorkflowCompiler
                    .CreateAsync(id, graph, inline, directory: null, HandlerNames(), context, CancellationToken.None)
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

    // A node thread belongs to its run only for as long as each turn, so what a run started from one needs is taken
    // at once: how deep it is, and the root to go beneath, which keeps the whole chain visible to whoever started the
    // first.
    public ToolLineage LineageOf(ThreadKey caller)
    {
        var lineage = _nodes.TryGetValue(caller, out var node)
            ? new ToolLineage(node.Root, node.Depth + 1)
            : new ToolLineage(caller, 1);
        return lineage.Depth <= MaxToolDepth
            ? lineage
            : throw new InvalidOperationException(
                $"Workflows called as tools cannot go more than {MaxToolDepth} deep.");
    }

    public void Enter(ThreadKey nodeThread, int depth, ThreadKey root) => _nodes[nodeThread] = (depth, root);

    public void Leave(ThreadKey nodeThread) => _nodes.TryRemove(nodeThread, out _);

    /// <summary>One turn at a time on each thread, across all runs.</summary>
    public ConcurrentDictionary<ThreadKey, SemaphoreSlim> ThreadTurns { get; } = new();

    public AgentRuntimeBuilder Add(
        AgentRuntimeBuilder builder,
        string id,
        GraphDefinition graph,
        Dictionary<string, AgentConfig> inline,
        string? directory = null)
    {
        AgentNodes.RequireName(id, "Workflow id");
        if (!_registered.TryAdd(id, (graph, inline, directory)))
            throw new InvalidOperationException($"Workflow '{id}' is already registered.");
        return builder;
    }

    public void AddHandler(IGraphNodeHandler<GraphContext> handler)
    {
        if (handler.HandlerName == AgentNodes.HandlerName || _handlers.Any(h => h.HandlerName == handler.HandlerName))
            throw new InvalidOperationException($"A handler named '{handler.HandlerName}' is already registered.");
        _handlers.Add(handler);
    }

    public void AddCondition(IGraphCondition condition)
    {
        if (_conditions.Any(c => c.Name == condition.Name))
            throw new InvalidOperationException($"A condition named '{condition.Name}' is already registered.");
        _conditions.Add(condition);
    }

    public async ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken)
    {
        _context = context;
        ChooseStore(context);
        var handlers = HandlerNames();
        foreach (var (id, (graph, inline, directory)) in _registered)
        {
            _workflows[id] = await WorkflowCompiler
                .CreateAsync(id, graph, inline, directory, handlers, context, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private HashSet<string> HandlerNames() =>
        _handlers.Select(handler => handler.HandlerName).ToHashSet(StringComparer.Ordinal);

    public WorkflowRun Run(
        string workflowId,
        string input,
        string? sessionId,
        IReadOnlyList<WorkflowRunConfig>? runConfigs,
        CancellationToken cancellationToken)
    {
        WorkflowSelector[] selectors = [WorkflowSelector.Registered(workflowId)];
        var registered = _workflows.Keys.Where(AgentNodes.IsName).ToHashSet(StringComparer.Ordinal);
        // A workflow registered in code, with settings that name only such workflows, starts at once.
        if (_workflows.TryGetValue(workflowId, out var workflow) &&
            (runConfigs ?? []).All(config => config.Workflow.Id is not { } id || registered.Contains(id)))
        {
            return Start(
                workflow, input, sessionId, runConfigs, selectors, registered, tool: null, caller: null,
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
                            lease.Workflow, input, sessionId, runConfigs, selectors, known, tool: null, caller: null,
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

    /// <param name="tool">Where a tool call runs the workflow from, when one does.</param>
    public WorkflowRun Start(
        CompiledWorkflow workflow,
        string input,
        string? sessionId,
        IReadOnlyList<IAgentFeatureRunConfig>? runConfigs,
        IReadOnlyCollection<WorkflowSelector> selectors,
        IReadOnlySet<string> known,
        ToolLineage? tool,
        FunctionExecutionContext? caller,
        CancellationToken cancellationToken)
    {
        var context = _context ?? throw new InvalidOperationException("The runtime is not built.");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, context.Runtime);
            var settings = WorkflowRunSettings.Capture(workflow, runConfigs, selectors, known, direct: tool is null);
            var execution = new WorkflowExecution(this, context, workflow, settings, _handlers, _conditions)
            {
                Parent = tool?.Parent,
                Caller = caller,
                Depth = tool?.Depth ?? 0
            };
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposing.Token);
            var run = WorkflowRun.Deferred(async started =>
            {
                using (linked)
                    return await execution.RunAsync(input, sessionId, started, linked.Token).ConfigureAwait(false);
            });
            Track(run.Completion);
            return run;
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        await _disposing.CancelAsync().ConfigureAwait(false);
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
