using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Routing;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.AI;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Agent.Workflows;

/// <summary>A node as it runs: its path in the workflow, and the map items it is running for.</summary>
internal sealed record NodeScope(string Path, string Items)
{
    public string Instance => Items.Length == 0 ? Path : $"{Path}#{Items}";
}

/// <summary>One run of a workflow. Nothing in it is shared with another run.</summary>
internal sealed class WorkflowExecution(
    WorkflowFeature feature,
    AgentRuntimeFeatureContext context,
    CompiledWorkflow workflow,
    WorkflowRunSettings runSettings,
    IReadOnlyList<IGraphNodeHandler<GraphContext>> handlers,
    IReadOnlyList<IGraphFunction> functions)
{
    private const string Answer = "answer";

    /// <summary>The thread of the tool call or channel input that runs this workflow, when one does.</summary>
    public ThreadKey? Parent { get; init; }

    /// <summary>
    /// The labels of the channel whose turn runs this workflow (<c>channel.kind</c> and <c>channel.key</c>), which the
    /// run's events and its node turns carry; null when no channel's turn runs it.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ChannelLabels { get; init; }

    /// <summary>The tool call that runs this workflow, whose agent the nodes can borrow clients from.</summary>
    public FunctionExecutionContext? Caller { get; init; }

    public int Depth { get; init; }

    /// <summary>Where the run is saved so that it can be resumed; null for one that cannot be.</summary>
    public RunRecord? Record { get; init; }

    // The run that started or queued this one is not evaluated. A resumed run is no longer executing within it.
    private bool EvaluationOff => _startedWithoutEvaluation || Record?.Resumed?.Saved.EvaluationOff == true;
    private readonly bool _startedWithoutEvaluation = RunLimits.Current?.EvaluationOff == true;

    private string _runId = string.Empty;
    private readonly ConcurrentDictionary<string, string> _threads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _creating = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WorkflowNodeThread> _used = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Consumer, string Source), NodeExecutionResult> _delivered = new();
    private readonly ConcurrentQueue<string> _rejections = new();
    private volatile bool _runtimeStopping;
    private string _request = string.Empty;
    private ThreadKey _root;

    public async Task<WorkflowRunResult> RunAsync(
        string input,
        string? sessionId,
        TaskCompletionSource<WorkflowRunStart> started,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        GraphJournalClaim? claim = null;
        _request = input;
        _runId = Record?.RunId ?? Guid.NewGuid().ToString("N");
        var resumed = Record?.Resumed;
        // An agent a node names can have been deleted since the workflow was checked.
        var missing = new List<string>();
        foreach (var (nodeId, agentId) in workflow.Referenced)
        {
            if (await context.Runtime.Agents.GetAsync(agentId, cancellationToken).ConfigureAwait(false) is null)
                missing.Add($"Node '{nodeId}': there is no agent '{agentId}'.");
        }

        if (missing.Count > 0)
            throw new WorkflowInvalidException(workflow.Id, missing);

        if (sessionId is null)
        {
            sessionId = (await context.Runtime.CreateSessionAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false)).SessionId;
        }
        else if (await context.SessionStore.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new KeyNotFoundException($"Session '{sessionId}' not found.");
        }

        // The run root sits beneath the thread that started the run; a resumed root keeps the parent it was stored with.
        var rootId = resumed?.Saved.RootThreadId ?? (await context.Runtime.CreateThreadAsync(
                sessionId, $"wfrun.{workflow.Id}.{_runId}", $"{workflow.Id} run", parent: Parent,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false)).ThreadId;
        _root = new ThreadKey(sessionId, rootId);
        if (resumed is not null)
        {
            await FindTemporaryThreadsAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (Record is not null)
        {
            // The run is journaled before it is reported started, so it is listed and can be resumed from here on.
            await feature.CreateRunAsync(workflow, _runId, sessionId, Saved(rootId, input), cancellationToken)
                .ConfigureAwait(false);
            claim = await Record.Journal.ClaimAsync(_runId, Record.Options.Owner, Record.Options.Lease, cancellationToken)
                .ConfigureAwait(false);
        }

        started.TrySetResult(new WorkflowRunStart(_runId, sessionId, rootId));

        var outcome = WorkflowOutcome.Failed;
        var claimedElsewhere = false;
        string? error = null;
        string? output = null;
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        GraphContext? graphContext = null;
        // Tool calls in the run's node turns find the run, and how deep it is, by the run label.
        feature.Enter(_runId, Depth, _root);
        try
        {
            await PublishAsync(new WorkflowStartedEvent
            {
                WorkflowName = workflow.Id,
                NodeCount = workflow.Graph.Nodes.Count(node => node.Id != workflow.Graph.EntryNodeId &&
                                                              node.Id != workflow.Graph.ExitNodeId)
            }, cancellationToken).ConfigureAwait(false);

            var services = new RunServices(
                [new AgentNodeHandlerOfRun(this), .. handlers], [.. functions], new ApproverOfRun(this),
                context.Services);
            // Every event the engine emitted is published before the run reports its ending.
            await using (var progress = new GraphProgress(PublishProgressAsync))
            {
                graphContext = new GraphContext(_runId, workflow.Graph, services)
                {
                    EventCoordinator = progress.Coordinator,
                    OwnerKey = sessionId
                };
                graphContext.Channels["input:request"].Set(input);
                // A kept run was journaled when it started, and runs from its journal; any other run is not kept.
                var orchestrator = new GraphOrchestrator<GraphContext>(
                    services, journalStore: Record?.Journal, journalOptions: Record?.Options);
                await (Record is null
                        ? orchestrator.ExecuteAsync(graphContext, cancellationToken)
                        : orchestrator.ResumeAsync(graphContext, cancellationToken))
                    .ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();

            outputs = ReadOutputs(graphContext);
            output = Result(outputs);
            if (graphContext.InternalFailedNodes.Count > 0)
                error = Describe(graphContext);
            else if (output is null)
                error = _rejections.IsEmpty
                    ? $"No output node ran ({string.Join(", ", workflow.OutputNodes)})."
                    : string.Join("; ", _rejections);
            else
                outcome = WorkflowOutcome.Succeeded;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested || _runtimeStopping)
        {
            outcome = WorkflowOutcome.Cancelled;
            throw new OperationCanceledException(cancellationToken);
        }
        catch (GraphExecutionClaimedException)
        {
            // Another process is running it: its journal is theirs.
            claimedElsewhere = true;
            throw new WorkflowRunClaimedException(_runId);
        }
        catch (Exception exception)
        {
            error = exception.Message;
            if (graphContext is not null)
                outputs = ReadOutputs(graphContext);
        }
        finally
        {
            feature.Leave(_runId);
            // A run the runtime stopped is left as it is, to be resumed. Any other ending is final.
            var kept = Record is not null && (claimedElsewhere || outcome == WorkflowOutcome.Cancelled &&
                       (_runtimeStopping || feature.IsStopping));
            if (!kept)
            {
                await DeleteTemporaryThreadsAsync().ConfigureAwait(false);
                await ForgetAsync().ConfigureAwait(false);
            }

            if (claim is not null)
                await Record!.Journal.ReleaseAsync(claim, CancellationToken.None).ConfigureAwait(false);
            // Every ending publishes one final event, so a reader knows when to stop.
            await PublishAsync(new WorkflowCompletedEvent
            {
                WorkflowName = workflow.Id,
                Duration = stopwatch.Elapsed,
                Outcome = outcome,
                ErrorMessage = error,
                Output = outcome == WorkflowOutcome.Succeeded ? output : null,
                SuccessfulNodes = outputs.Count,
                FailedNodes = graphContext?.InternalFailedNodes.Count ?? 0
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return new WorkflowRunResult
        {
            RunId = _runId,
            Outcome = outcome,
            Output = outcome == WorkflowOutcome.Succeeded ? output : null,
            Error = error,
            SessionId = sessionId,
            RootThreadId = rootId,
            NodeOutputs = outputs,
            Threads = _used.Values
                .Where(thread => thread.Retention != ThreadRetention.DeleteAfterRun)
                .OrderBy(thread => thread.NodeId, StringComparer.Ordinal)
                .ToList(),
            Duration = stopwatch.Elapsed
        };
    }

    private async Task<NodeExecutionResult> RunAgentAsync(
        GraphContext graph,
        HandlerInputs inputs,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var scope = ScopeOf(graph, graph.CurrentNodeId!);
        var plan = workflow.Agents[scope.Path];
        var attempt = _attempts.AddOrUpdate(scope.Instance, 1, (_, count) => count + 1);
        var labels = Labels(scope, attempt);
        var success = false;
        string? errorMessage = null;
        try
        {
            // A template says what the node receives, every time; otherwise it is put together here.
            var message = plan.Input is { } template
                ? NodeTemplate.Render(graph, template, Text)
                : Message(graph.Graph, graph.CurrentNodeId!, plan, scope, inputs, attempt);
            if (message.Length == 0)
                message = "Continue.";
            var threadId = await ThreadAsync(plan, scope, cancellationToken).ConfigureAwait(false);
            await PublishAsync(
                new WorkflowAgentStartedEvent
                {
                    WorkflowName = workflow.Id,
                    AgentId = plan.NodeId,
                    AgentName = plan.AgentId,
                    Labels = labels
                },
                cancellationToken).ConfigureAwait(false);

            var shape = AnswerShape.For(plan.Output);
            // A node thread another run is using makes this turn wait for it.
            var result = await context.Runtime.RunAsync(
                new UserMessagesInputEvent
                {
                    SessionId = _root.SessionId,
                    ThreadId = threadId,
                    AgentId = plan.AgentId,
                    Messages = [new ChatMessage(ChatRole.User, message)],
                    RunConfig = await RunConfigAsync(plan, shape, cancellationToken).ConfigureAwait(false),
                    // The most specific list wins: what the run was given, then the node's, then the workflow's.
                    SubAgentRunConfigs = runSettings.Nodes[plan.NodeId].SubAgents ??
                                         plan.SubAgentRuns ?? workflow.SubAgentRuns
                },
                new AgentRunOptions { WhenBusy = AgentBusyBehavior.Queue, Labels = labels, ResponseFormat = shape.ResponseFormat },
                cancellationToken).ConfigureAwait(false);

            if (result is not AgentInputResult.Completed completed)
            {
                throw new InvalidOperationException(
                    $"The thread of node '{plan.NodeId}' was busy, so the node did not get a turn of its own.");
            }

            var outputs = shape.Read(scope.Path, completed.TurnResult);
            success = true;
            return NodeExecutionResult.Success.Single(
                outputs,
                stopwatch.Elapsed,
                new NodeExecutionMetadata());
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            errorMessage = exception.Message;
            var transient = exception is TimeoutException or HttpRequestException;
            return new NodeExecutionResult.Failure(
                exception,
                transient ? ErrorSeverity.Transient : ErrorSeverity.Fatal,
                transient,
                stopwatch.Elapsed);
        }
        finally
        {
            await PublishAsync(
                new WorkflowAgentCompletedEvent
                {
                    WorkflowName = workflow.Id,
                    AgentId = plan.NodeId,
                    AgentName = plan.AgentId,
                    Success = success,
                    Duration = stopwatch.Elapsed,
                    ErrorMessage = errorMessage,
                    Labels = labels
                },
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    // What the node's answer needs comes last, so that nothing can take its output tools away.
    private async Task<AgentRunConfig> RunConfigAsync(
        WorkflowNodePlan plan,
        AnswerShape shape,
        CancellationToken cancellationToken)
    {
        var settings = runSettings.Nodes[plan.NodeId];
        var answer = shape.RunConfig();
        var handoff = answer?.SystemInstructions?.Append;
        if (answer is not null) answer.SystemInstructions = null;   // Append is a replaced setting: the handoff text joins the caller's below.
        var config = AgentRunConfig.Layer(
            settings.Config,
            new AgentRunConfig { FeatureRunConfigs = runSettings.Inherited },
            answer);
        if (!string.IsNullOrEmpty(handoff))
        {
            var instructions = config.SystemInstructions ?? new SystemInstructionsSettings();
            config.SystemInstructions = instructions with
            {
                Append = string.IsNullOrEmpty(instructions.Append) ? handoff : instructions.Append + "\n\n" + handoff
            };
        }
        // Workflow settings reach every node; a node whose agent does not use ToolGraph has no limits to override.
        if (config.ToolGraph is not null &&
            (await context.Runtime.Agents.GetAsync(plan.AgentId, cancellationToken).ConfigureAwait(false))?.Config.ToolGraph is null)
            config.ToolGraph = null;
        if (Caller is not null)
        {
            config.Clients = await Caller
                .ResolveChildClientsAsync(plan.AgentId, config.Clients, settings.ClientInheritance, cancellationToken)
                .ConfigureAwait(false);
        }

        config.EvaluationOff |= EvaluationOff;
        return config;
    }

    // An approval is a request of the runtime on the run's root thread, answered like any other.
    private async Task<NodeApprovalDecision> ApproveAsync(
        NodeApprovalRequest request,
        CancellationToken cancellationToken)
    {
        var scope = ScopeOf(request.Graph, request.Node.Id);
        var node = scope.Path;
        var source = $"workflow:{workflow.Id}";
        var labels = Labels(scope, _attempts.GetValueOrDefault(scope.Instance, 1));
        try
        {
            var response = await context.RequestAsync<WorkflowApprovalRequestedEvent, WorkflowApprovalResponseEvent>(
                _root,
                new WorkflowApprovalRequestedEvent
                {
                    WorkflowName = workflow.Id,
                    RequestId = request.RequestId,
                    SourceName = source,
                    AgentId = node,
                    Message = request.Approval.Message,
                    Description = request.Approval.Description,
                    Output = Text(request.Outputs),
                    Labels = labels
                },
                request.Approval.Timeout,
                cancellationToken).ConfigureAwait(false);
            if (!response.Approved)
            {
                _rejections.Enqueue(string.IsNullOrWhiteSpace(response.Reason)
                    ? $"The output of '{node}' was rejected."
                    : $"The output of '{node}' was rejected: {response.Reason}");
            }

            return new NodeApprovalDecision(response.Approved, response.Reason);
        }
        catch (TimeoutException)
        {
            await PublishAsync(
                new WorkflowApprovalTimedOutEvent
                {
                    WorkflowName = workflow.Id,
                    RequestId = request.RequestId,
                    SourceName = source,
                    AgentId = node,
                    WaitedFor = request.Approval.Timeout!.Value,
                    Labels = labels
                },
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The runtime withdraws its pending requests as it is disposed.
            _runtimeStopping = true;
            throw;
        }
    }

    private Dictionary<string, string> Labels(NodeScope scope, int attempt)
    {
        var labels = new Dictionary<string, string>
        {
            ["workflow.id"] = workflow.Id,
            ["workflow.run"] = _runId,
            ["workflow.node"] = scope.Path,
            ["workflow.attempt"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        if (scope.Items.Length > 0)
            labels["workflow.item"] = scope.Items;
        AddChannelLabels(labels);
        return labels;
    }

    // Which node of the workflow is running. The engine names the context of an inner graph after the node that runs
    // it, with the item's index for a map: "{run}:review[2]".
    private static NodeScope ScopeOf(HPD.Graph.Abstractions.Context.IGraphContext graph, string nodeId) =>
        ScopeOf(graph.ExecutionId, nodeId);

    private static NodeScope ScopeOf(string executionId, string nodeId)
    {
        var path = new StringBuilder();
        var items = new List<string>();
        foreach (var segment in executionId.Split(':').Skip(1))
        {
            var index = segment.IndexOf('[');
            path.Append(index < 0 ? segment : segment[..index]).Append('/');
            if (index >= 0)
                items.Add(segment[(index + 1)..^1]);
        }

        return new NodeScope(path.Append(nodeId).ToString(), string.Join('.', items));
    }

    // The first turn gets the request and the answers just before the node. Later turns of a loop get only what is
    // new, because the thread already holds the rest.
    private string Message(
        GraphDefinition graph,
        string nodeId,
        WorkflowNodePlan plan,
        NodeScope scope,
        HandlerInputs inputs,
        int attempt)
    {
        var text = new StringBuilder();
        if (attempt == 1 && plan.IncludeRequest)
            text.Append(_request);

        // The first nodes of an inner graph receive what was passed into it: a map's item, or the outputs that led to
        // a sub-graph.
        if (attempt == 1 && scope.Path.Contains('/') &&
            graph.GetIncomingEdges(nodeId).Any(edge => edge.From == graph.EntryNodeId))
        {
            var passed = inputs.GetAll();
            if (passed.TryGetValue("item", out var item))
            {
                Append(text, "item", item is string said ? said : Json(item));
            }
            else
            {
                foreach (var source in passed.Keys
                             .Where(key => key.Contains('.') && !key.StartsWith("shared.", StringComparison.Ordinal))
                             .Select(key => key[..key.IndexOf('.')])
                             .Distinct(StringComparer.Ordinal))
                {
                    var values = inputs.GetNamespace<object>(source);
                    if (Text(values) is { Length: > 0 } content)
                        Append(text, source, content);
                }
            }
        }
        foreach (var source in graph.GetIncomingEdges(nodeId).Select(edge => edge.From).Distinct(StringComparer.Ordinal))
        {
            var values = inputs.GetNamespace<object>(source);
            if (values.Count == 0 || Text(values).Length == 0)
                continue;
            if (inputs.SourceResults.TryGetValue(source, out var result))
            {
                if (_delivered.TryGetValue((scope.Instance, source), out var seen) && ReferenceEquals(seen, result))
                    continue;
                _delivered[(scope.Instance, source)] = result;
            }

            Append(text, source, Text(values));
        }

        return text.Length > 0 ? text.ToString() : "Continue.";
    }

    private static void Append(StringBuilder text, string source, string content)
    {
        if (text.Length > 0)
            text.Append("\n\n");
        text.Append('[').Append(source).Append("]\n").Append(content);
    }

    private async Task<string> ThreadAsync(
        WorkflowNodePlan plan,
        NodeScope scope,
        CancellationToken cancellationToken)
    {
        // Nodes running at the same time may share a thread, so it is created once.
        // Each item of a map has threads of its own. A thread sits beneath the run root that created it, so a reused
        // thread stays beneath the first run's root.
        var threadName = scope.Items.Length == 0 ? plan.ThreadName : $"{plan.ThreadName}.{scope.Items}";
        var threadId = await _creating.GetOrAdd(threadName, name => new Lazy<Task<string>>(async () =>
        {
            var id = plan.Retention == ThreadRetention.Reuse
                ? $"wf.{workflow.Id}.{name}"
                : $"wf.{workflow.Id}.{name}.{_runId}";
            if (await context.SessionStore.GetThreadAsync(new ThreadKey(_root.SessionId, id), cancellationToken)
                    .ConfigureAwait(false) is null)
            {
                try
                {
                    await context.Runtime.CreateThreadAsync(
                            _root.SessionId, id, $"{workflow.Id}: {name}", parent: _root,
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // Another run may have just created a thread that is reused.
                    if (await context.SessionStore.GetThreadAsync(new ThreadKey(_root.SessionId, id), cancellationToken)
                            .ConfigureAwait(false) is null)
                        throw;
                }
            }

            if (plan.Retention != ThreadRetention.Reuse)
                _threads[name] = id;
            return id;
        })).Value.ConfigureAwait(false);

        _used[scope.Instance] = new WorkflowNodeThread(plan.NodeId, plan.AgentId, threadId, plan.Retention);
        return threadId;
    }

    private SavedRun Saved(string rootId, string input)
    {
        var entries = runSettings.Inherited?.OfType<WorkflowRunConfig>().ToList() ?? [];
        var data = entries.Count == 0 ? null : RunConfigData.TryWrite(entries, context.Providers);
        return new SavedRun(rootId, input, workflow.Stored?.Revision, workflow.Stored?.Config)
        {
            WorkflowId = workflow.Id,
            RunConfigs = data,
            RunConfigsInCode = entries.Count > 0 && data is null,
            EvaluationOff = EvaluationOff
        };
    }

    private async Task ForgetAsync()
    {
        if (Record is null)
            return;
        try
        {
            await Record.Journal.DeleteAsync(_runId).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            context.LoggerFactory?.CreateLogger("HPD.Agent.Workflows").Log(
                Microsoft.Extensions.Logging.LogLevel.Warning,
                default,
                exception.Message,
                exception,
                (_, e) => $"Could not remove the record of finished workflow run '{_runId}': {e?.Message}");
        }
    }

    // The threads an earlier process made for this run only, which are deleted when it ends.
    private async Task FindTemporaryThreadsAsync(CancellationToken cancellationToken)
    {
        var (prefix, suffix) = ($"wf.{workflow.Id}.", $".{_runId}");
        await foreach (var thread in context.SessionStore
                           .ListThreadsAsync(Record!.Resumed!.Value.SessionId, new ThreadListRequest(), cancellationToken)
                           .ConfigureAwait(false))
        {
            var id = thread.Key.ThreadId;
            if (id.StartsWith(prefix, StringComparison.Ordinal) && id.EndsWith(suffix, StringComparison.Ordinal))
                _threads[id[prefix.Length..^suffix.Length]] = id;
        }
    }

    private async Task DeleteTemporaryThreadsAsync()
    {
        foreach (var (name, threadId) in _threads)
        {
            if (!workflow.Agents.Values.Any(plan =>
                    plan.Retention == ThreadRetention.DeleteAfterRun &&
                    (plan.ThreadName == name || name.StartsWith(plan.ThreadName + ".", StringComparison.Ordinal))))
                continue;
            try
            {
                await context.Runtime.DeleteThreadAsync(_root.SessionId, threadId, recursive: true)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                context.LoggerFactory?.CreateLogger("HPD.Agent.Workflows").Log(
                    Microsoft.Extensions.Logging.LogLevel.Warning,
                    default,
                    exception.Message,
                    exception,
                    (_, e) => $"Could not delete thread '{threadId}' after a workflow run: {e?.Message}");
            }
        }
    }

    // What the engine reports, as workflow events. Agent nodes report their own start and end, and approvals are
    // requests of the runtime.
    private async ValueTask PublishProgressAsync(GraphEvent evt)
    {
        var executionId = evt.GraphContext?.ExecutionId ?? _runId;
        var inner = executionId != _runId;
        NodeScope Of(string nodeId) => ScopeOf(executionId, nodeId);
        bool IsAgent(string nodeId) => workflow.Agents.ContainsKey(Of(nodeId).Path);
        bool IsEndpoint(string nodeId) => nodeId == workflow.Graph.EntryNodeId || nodeId == workflow.Graph.ExitNodeId;
        Dictionary<string, string> LabelsOf(string nodeId) => Labels(Of(nodeId), 1);

        AgentEvent? progress = evt switch
        {
            NodeExecutionStartedEvent started when !IsEndpoint(started.NodeId) && !IsAgent(started.NodeId) =>
                new WorkflowAgentStartedEvent
                {
                    WorkflowName = workflow.Id,
                    AgentId = Of(started.NodeId).Path,
                    Labels = LabelsOf(started.NodeId)
                },
            NodeExecutionCompletedEvent { Result: NodeExecutionResult.Skipped skipped } ended
                when !IsEndpoint(ended.NodeId) => new WorkflowAgentSkippedEvent
            {
                WorkflowName = workflow.Id,
                AgentId = Of(ended.NodeId).Path,
                Reason = skipped.Message ?? skipped.Reason.ToString(),
                Labels = LabelsOf(ended.NodeId)
            },
            NodeExecutionCompletedEvent ended when !IsEndpoint(ended.NodeId) && !IsAgent(ended.NodeId) =>
                new WorkflowAgentCompletedEvent
                {
                    WorkflowName = workflow.Id,
                    AgentId = Of(ended.NodeId).Path,
                    Success = ended.Result is NodeExecutionResult.Success,
                    ErrorMessage = (ended.Result as NodeExecutionResult.Failure)?.Exception.Message,
                    Duration = ended.Duration,
                    Labels = LabelsOf(ended.NodeId)
                },
            NodeAutoApprovedEvent approved => new WorkflowApprovalAutoApprovedEvent
            {
                WorkflowName = workflow.Id,
                AgentId = Of(approved.NodeId).Path,
                Message = approved.Message,
                Description = approved.Description,
                Labels = LabelsOf(approved.NodeId)
            },
            EdgeTraversedEvent edge when !IsEndpoint(edge.FromNodeId) && !IsEndpoint(edge.ToNodeId) =>
                new WorkflowEdgeTraversedEvent
                {
                    WorkflowName = workflow.Id,
                    FromNodeId = Of(edge.FromNodeId).Path,
                    ToNodeId = Of(edge.ToNodeId).Path,
                    HasCondition = edge.HasCondition,
                    ConditionDescription = edge.ConditionDescription,
                    Labels = LabelsOf(edge.ToNodeId)
                },
            // The engine's own tracing stays in its logs.
            GraphDiagnosticEvent diagnostic when (int)diagnostic.Level >= (int)LogLevel.Warning =>
                new WorkflowDiagnosticEvent
                {
                    WorkflowName = workflow.Id,
                    Level = (LogLevel)(int)diagnostic.Level,
                    Source = diagnostic.Source,
                    Message = diagnostic.Message,
                    NodeId = diagnostic.NodeId
                },
            NodeRecoveryEvent recovery => new WorkflowRecoveryEvent
            {
                WorkflowName = workflow.Id,
                ExecutionId = recovery.ExecutionId,
                PrimaryAgentId = Of(recovery.PrimaryNodeId).Path,
                RecoveryAgentId = Of(recovery.RecoveryNodeId).Path,
                State = recovery.State,
                Attempt = recovery.Attempt
            },
            NodeAttemptCompletedEvent attempt when !IsEndpoint(attempt.NodeId) => new WorkflowAttemptCompletedEvent
            {
                WorkflowName = workflow.Id,
                ExecutionId = attempt.ExecutionId,
                LogicalAgentId = Of(attempt.LogicalNodeId).Path,
                AgentId = Of(attempt.NodeId).Path,
                Attempt = attempt.Attempt,
                IsRecovery = attempt.IsRecovery,
                Outcome = attempt.Outcome,
                IsTransient = attempt.IsTransient
            },
            _ => null
        };

        if (progress is not null)
            await PublishAsync(progress, CancellationToken.None).ConfigureAwait(false);
    }

    // Every event says which run it belongs to; those of a node have already said which node, too.
    private async ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken) =>
        await context.PublishAsync(_root, evt.Labels is null ? evt with { Labels = RunLabels() } : evt, cancellationToken)
            .ConfigureAwait(false);

    private Dictionary<string, string> RunLabels()
    {
        var labels = new Dictionary<string, string>
        {
            ["workflow.id"] = workflow.Id,
            ["workflow.run"] = _runId
        };
        AddChannelLabels(labels);
        return labels;
    }

    // A run that answers a channel's turn says so on its events and node turns, as that turn's own events do.
    private void AddChannelLabels(Dictionary<string, string> labels)
    {
        foreach (var (key, value) in ChannelLabels ?? new Dictionary<string, string>())
            labels[key] = value;
    }

    private Dictionary<string, string> ReadOutputs(GraphContext graph)
    {
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in workflow.Graph.Nodes)
        {
            var channel = $"node_result:{node.Id}";
            if (graph.Channels.Contains(channel) &&
                graph.Channels[channel].Get<NodeExecutionResult>() is NodeExecutionResult.Success success &&
                success.PortOutputs.TryGetValue(0, out var values) && values.Count > 0)
            {
                outputs[node.Id] = Text(values);
            }
        }

        return outputs;
    }

    private string? Result(Dictionary<string, string> outputs)
    {
        var ran = workflow.OutputNodes.Where(outputs.ContainsKey).ToList();
        return ran.Count switch
        {
            0 => null,
            1 => outputs[ran[0]],
            _ => string.Join("\n\n", ran.Select(node => $"[{node}]\n{outputs[node]}"))
        };
    }

    private static string Describe(GraphContext graph) =>
        string.Join("; ", graph.InternalFailedNodes.Select(pair => $"{pair.Key}: {pair.Value.Message}"));

    // A plain answer is its text. A handoff passes on only what the agent said, not its choice. A map's results are
    // listed one by one. Anything else, such as a structured answer or a code step's values, is shown as JSON.
    private static string Text(IReadOnlyDictionary<string, object> values)
    {
        if (values.ContainsKey(AnswerShape.HandoffTarget))
            return values.GetValueOrDefault(Answer) as string ?? string.Empty;
        if (values.Count == 1 && values.TryGetValue(Answer, out var answer) && answer is string text)
            return text;
        if (values.Count == 1 && values.TryGetValue("results", out var results) &&
            results is System.Collections.IEnumerable items and not string)
        {
            return string.Join("\n\n", items.Cast<object?>().Select((item, index) =>
                $"{index + 1}. " + (item is IReadOnlyDictionary<string, object> inner ? Text(inner) : Json(item))));
        }

        return Json(values);
    }

    private static string Json(object? value)
    {
        var json = new StringBuilder();
        Write(json, value);
        return json.ToString();

        static void Write(StringBuilder json, object? value)
        {
            switch (value)
            {
                case null:
                    json.Append("null");
                    break;
                case JsonElement element:
                    json.Append(element.GetRawText());
                    break;
                case bool flag:
                    json.Append(flag ? "true" : "false");
                    break;
                case string text:
                    json.Append('"').Append(JsonEncodedText.Encode(text)).Append('"');
                    break;
                case IReadOnlyDictionary<string, object> map:
                    json.Append('{');
                    foreach (var (key, item) in map)
                    {
                        if (json[^1] != '{')
                            json.Append(',');
                        Write(json, key);
                        json.Append(':');
                        Write(json, item);
                    }

                    json.Append('}');
                    break;
                case System.Collections.IEnumerable list:
                    json.Append('[');
                    foreach (var item in list)
                    {
                        if (json[^1] != '[')
                            json.Append(',');
                        Write(json, item);
                    }

                    json.Append(']');
                    break;
                case IFormattable number when value.GetType().IsPrimitive || value is decimal:
                    json.Append(number.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
                    break;
                default:
                    Write(json, value.ToString() ?? string.Empty);
                    break;
            }
        }
    }

    private sealed class AgentNodeHandlerOfRun(WorkflowExecution run) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => AgentNodes.HandlerName;

        public Task<NodeExecutionResult> ExecuteAsync(
            GraphContext context,
            HandlerInputs inputs,
            CancellationToken cancellationToken = default) =>
            run.RunAgentAsync(context, inputs, cancellationToken);
    }

    private sealed class ApproverOfRun(WorkflowExecution run) : INodeApprover
    {
        public Task<NodeApprovalDecision> RequestAsync(
            NodeApprovalRequest request,
            CancellationToken cancellationToken) =>
            run.ApproveAsync(request, cancellationToken);
    }

    // The orchestrator finds handlers, functions, and the approver through its services. Each run supplies its own.
    private sealed class RunServices(
        IGraphNodeHandler<GraphContext>[] handlers,
        IGraphFunction[] functions,
        INodeApprover approver,
        IServiceProvider? application) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IEnumerable<IGraphNodeHandler<GraphContext>>))
                return handlers;
            if (serviceType == typeof(IEnumerable<IGraphFunction>))
                return functions;
            if (serviceType == typeof(INodeApprover))
                return approver;
            return application?.GetService(serviceType) ??
                (serviceType == typeof(IEnumerable<IMapRouter>) ? Array.Empty<IMapRouter>() : null);
        }
    }
}
