using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Routing;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.AI;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Agent.Workflows;

/// <summary>One run of a workflow. Nothing in it is shared with another run.</summary>
internal sealed class WorkflowExecution(
    WorkflowFeature feature,
    AgentRuntimeFeatureContext context,
    WorkflowDefinition workflow,
    IReadOnlyList<IGraphNodeHandler<GraphContext>> handlers,
    IReadOnlyList<IGraphCondition> conditions)
{
    private const string Answer = "answer";

    private readonly string _runId = Guid.NewGuid().ToString("N");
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
        _request = input;
        if (sessionId is null)
        {
            sessionId = await context.Runtime.CreateSessionAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        else if (await context.SessionStore.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new KeyNotFoundException($"Session '{sessionId}' not found.");
        }

        var rootId = await context.Runtime.CreateThreadAsync(
                sessionId, $"wfrun.{workflow.Id}.{_runId}", $"{workflow.Id} run", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        _root = new ThreadKey(sessionId, rootId);
        started.TrySetResult(new WorkflowRunStart(_runId, sessionId, rootId));

        var outcome = WorkflowOutcome.Failed;
        string? error = null;
        string? output = null;
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        GraphContext? graphContext = null;
        try
        {
            await PublishAsync(new WorkflowStartedEvent
            {
                WorkflowName = workflow.Id,
                NodeCount = workflow.Graph.Nodes.Count(node => node.Id != workflow.Graph.EntryNodeId &&
                                                              node.Id != workflow.Graph.ExitNodeId)
            }, cancellationToken).ConfigureAwait(false);

            var services = new RunServices(
                [new AgentNodeHandlerOfRun(this), .. handlers], [.. conditions], new ApproverOfRun(this),
                context.Services);
            graphContext = new GraphContext(_runId, workflow.Graph, services);
            graphContext.Channels["input:request"].Set(input);
            await new GraphOrchestrator<GraphContext>(services)
                .ExecuteAsync(graphContext, cancellationToken)
                .ConfigureAwait(false);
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
        catch (Exception exception)
        {
            error = exception.Message;
            if (graphContext is not null)
                outputs = ReadOutputs(graphContext);
        }
        finally
        {
            await DeleteTemporaryThreadsAsync().ConfigureAwait(false);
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
        var plan = workflow.Agents[graph.CurrentNodeId!];
        var attempt = _attempts.AddOrUpdate(plan.NodeId, 1, (_, count) => count + 1);
        var labels = Labels(plan.NodeId, attempt);
        var success = false;
        string? errorMessage = null;
        try
        {
            var message = Message(graph.Graph, plan.NodeId, inputs, attempt);
            var threadId = await ThreadAsync(plan, cancellationToken).ConfigureAwait(false);
            await PublishAsync(
                new WorkflowAgentStartedEvent
                {
                    WorkflowName = workflow.Id,
                    AgentId = plan.NodeId,
                    AgentName = plan.AgentId,
                    Labels = labels
                },
                cancellationToken).ConfigureAwait(false);

            var turn = feature.ThreadTurns.GetOrAdd(new ThreadKey(_root.SessionId, threadId), _ => new SemaphoreSlim(1, 1));
            await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
            var shape = AnswerShape.For(plan.Output);
            AgentInputResult result;
            try
            {
                result = await context.Runtime.RunAsync(
                    new UserMessagesInputEvent
                    {
                        SessionId = _root.SessionId,
                        ThreadId = threadId,
                        AgentId = plan.AgentId,
                        Messages = [new ChatMessage(ChatRole.User, message)],
                        RunConfig = shape.RunConfig()
                    },
                    new AgentRunOptions { EventRoot = _root, Labels = labels, ResponseFormat = shape.ResponseFormat },
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                turn.Release();
            }

            if (result is not AgentInputResult.Completed completed)
            {
                throw new InvalidOperationException(
                    $"The thread of node '{plan.NodeId}' was busy, so the node did not get a turn of its own.");
            }

            var outputs = shape.Read(plan.NodeId, completed.TurnResult);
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

    // An approval is a request of the runtime on the run's root thread, answered like any other.
    private async Task<NodeApprovalDecision> ApproveAsync(
        NodeApprovalRequest request,
        CancellationToken cancellationToken)
    {
        var node = request.Node.Id;
        var source = $"workflow:{workflow.Id}";
        var labels = Labels(node, _attempts.GetValueOrDefault(node, 1));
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

    private Dictionary<string, string> Labels(string nodeId, int attempt) => new()
    {
        ["workflow.id"] = workflow.Id,
        ["workflow.run"] = _runId,
        ["workflow.node"] = nodeId,
        ["workflow.attempt"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };

    // The first turn gets the request and the answers just before the node. Later turns of a loop get only what is
    // new, because the thread already holds the rest.
    private string Message(GraphDefinition graph, string nodeId, HandlerInputs inputs, int attempt)
    {
        var text = new StringBuilder();
        if (attempt == 1)
            text.Append(_request);
        foreach (var source in graph.GetIncomingEdges(nodeId).Select(edge => edge.From).Distinct(StringComparer.Ordinal))
        {
            var values = inputs.GetNamespace<object>(source);
            if (values.Count == 0 || Text(values).Length == 0)
                continue;
            if (inputs.SourceResults.TryGetValue(source, out var result))
            {
                if (_delivered.TryGetValue((nodeId, source), out var seen) && ReferenceEquals(seen, result))
                    continue;
                _delivered[(nodeId, source)] = result;
            }

            if (text.Length > 0)
                text.Append("\n\n");
            text.Append('[').Append(source).Append("]\n").Append(Text(values));
        }

        return text.Length > 0 ? text.ToString() : "Continue.";
    }

    private async Task<string> ThreadAsync(WorkflowNodePlan plan, CancellationToken cancellationToken)
    {
        // Nodes running at the same time may share a thread, so it is created once.
        var threadId = await _creating.GetOrAdd(plan.ThreadName, name => new Lazy<Task<string>>(async () =>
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
                            _root.SessionId, id, $"{workflow.Id}: {name}", cancellationToken: cancellationToken)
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

        _used[plan.NodeId] = new WorkflowNodeThread(plan.NodeId, plan.AgentId, threadId, plan.Retention);
        return threadId;
    }

    private async Task DeleteTemporaryThreadsAsync()
    {
        foreach (var (name, threadId) in _threads)
        {
            feature.ThreadTurns.TryRemove(new ThreadKey(_root.SessionId, threadId), out _);
            if (!workflow.Agents.Values.Any(plan =>
                    plan.ThreadName == name && plan.Retention == ThreadRetention.DeleteAfterRun))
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

    private async ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken) =>
        await context.PublishAsync(_root, evt, cancellationToken).ConfigureAwait(false);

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

    // A plain answer is its text. A handoff passes on only what the agent said, not its choice. Anything else, such as
    // a structured answer or a code step's values, is shown as JSON.
    private static string Text(IReadOnlyDictionary<string, object> values)
    {
        if (values.ContainsKey(AnswerShape.HandoffTarget))
            return values.GetValueOrDefault(Answer) as string ?? string.Empty;
        if (values.Count == 1 && values.TryGetValue(Answer, out var answer) && answer is string text)
            return text;
        var json = new StringBuilder("{");
        foreach (var (key, value) in values)
        {
            if (json.Length > 1)
                json.Append(',');
            json.Append('"').Append(JsonEncodedText.Encode(key)).Append("\":");
            json.Append(value switch
            {
                null => "null",
                JsonElement element => element.GetRawText(),
                bool flag => flag ? "true" : "false",
                string s => $"\"{JsonEncodedText.Encode(s)}\"",
                IFormattable number when value.GetType().IsPrimitive || value is decimal =>
                    number.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => $"\"{JsonEncodedText.Encode(value.ToString() ?? string.Empty)}\""
            });
        }

        return json.Append('}').ToString();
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

    // The orchestrator finds handlers, conditions, and the approver through its services. Each run supplies its own.
    private sealed class RunServices(
        IGraphNodeHandler<GraphContext>[] handlers,
        IGraphCondition[] conditions,
        INodeApprover approver,
        IServiceProvider? application) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IEnumerable<IGraphNodeHandler<GraphContext>>))
                return handlers;
            if (serviceType == typeof(IEnumerable<IGraphCondition>))
                return conditions;
            if (serviceType == typeof(INodeApprover))
                return approver;
            return application?.GetService(serviceType) ??
                (serviceType == typeof(IEnumerable<IMapRouter>) ? Array.Empty<IMapRouter>() : null);
        }
    }
}
