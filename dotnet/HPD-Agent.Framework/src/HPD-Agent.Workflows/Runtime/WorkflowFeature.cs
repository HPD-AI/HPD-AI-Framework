using System.Collections.Concurrent;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Context;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Agent.Workflows;

/// <summary>Registers and runs workflows on a runtime.</summary>
public static class WorkflowRuntimeExtensions
{
    /// <summary>Registers a workflow built in code. It is checked when the runtime is built.</summary>
    public static AgentRuntimeBuilder AddWorkflow(this AgentRuntimeBuilder builder, string id, GraphBuilder workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var inline = AgentNodes.Inline.TryGetValue(workflow, out var definitions)
            ? new Dictionary<string, AgentConfig>(definitions, StringComparer.Ordinal)
            : [];
        return Feature(builder).Add(builder, id, workflow.Build(), inline);
    }

    /// <summary>Registers a workflow from a graph definition.</summary>
    public static AgentRuntimeBuilder AddWorkflow(this AgentRuntimeBuilder builder, string id, GraphConfig workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return Feature(builder).Add(
            builder, id, new GraphConfigCompiler().Compile(workflow), new Dictionary<string, AgentConfig>());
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
    /// Runs a registered workflow. Without a session id a session is created. Watch the run with
    /// <see cref="AgentRuntime.Subscribe{TEvent}(Action{TEvent})"/>.
    /// </summary>
    public static WorkflowRun RunWorkflowAsync(
        this AgentRuntime runtime,
        string workflowId,
        string input,
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentNullException.ThrowIfNull(input);
        return runtime.GetFeature<WorkflowFeature>().Run(workflowId, input, sessionId, cancellationToken);
    }

    private static WorkflowFeature Feature(AgentRuntimeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.GetOrAddFeature(() => new WorkflowFeature());
    }
}

/// <summary>The workflows of one runtime and their running executions.</summary>
internal sealed class WorkflowFeature : IAgentRuntimeFeature
{
    private readonly Dictionary<string, (GraphDefinition Graph, Dictionary<string, AgentConfig> Inline)> _registered =
        new(StringComparer.Ordinal);
    private readonly List<IGraphNodeHandler<GraphContext>> _handlers = [];
    private readonly List<IGraphCondition> _conditions = [];
    private readonly Dictionary<string, WorkflowDefinition> _workflows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly CancellationTokenSource _disposing = new();
    private readonly object _gate = new();
    private AgentRuntimeFeatureContext? _context;
    private bool _disposed;

    /// <summary>One turn at a time on each thread, across all runs.</summary>
    public ConcurrentDictionary<ThreadKey, SemaphoreSlim> ThreadTurns { get; } = new();

    public AgentRuntimeBuilder Add(
        AgentRuntimeBuilder builder,
        string id,
        GraphDefinition graph,
        Dictionary<string, AgentConfig> inline)
    {
        AgentNodes.RequireName(id, "Workflow id");
        if (!_registered.TryAdd(id, (graph, inline)))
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
        var handlers = _handlers.Select(handler => handler.HandlerName).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, (graph, inline)) in _registered)
        {
            _workflows[id] = await WorkflowDefinitions
                .CreateAsync(id, graph, inline, handlers, context, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public WorkflowRun Run(string workflowId, string input, string? sessionId, CancellationToken cancellationToken)
    {
        var context = _context ?? throw new InvalidOperationException("The runtime is not built.");
        var started = new TaskCompletionSource<WorkflowRunStart>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<WorkflowRunResult> completion;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, context.Runtime);
            if (!_workflows.TryGetValue(workflowId, out var workflow))
                throw new KeyNotFoundException($"There is no workflow '{workflowId}'.");
            var execution = new WorkflowExecution(this, context, workflow, _handlers, _conditions);
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposing.Token);
            completion = Task.Run(async () =>
            {
                using (linked)
                    return await execution.RunAsync(input, sessionId, started, linked.Token).ConfigureAwait(false);
            }, CancellationToken.None);
            _running[completion] = 0;
        }

        _ = completion.ContinueWith(
            task =>
            {
                _running.TryRemove(task, out _);
                // A run that failed before it started reports the same failure on both tasks.
                if (task.IsCanceled)
                    started.TrySetCanceled();
                else if (task.Exception is { } error)
                    started.TrySetException(error.InnerExceptions);
                _ = started.Task.Exception;
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return new WorkflowRun(started.Task, completion);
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
