using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Middleware;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Context;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// The handlers of the node kinds a compiled plan uses (<see cref="ToolGraphKinds"/>). A tool step's handler does not call the
/// tool: the ready-set executor submitted its call with the others of its ready set, and the handler turns the call's outcome into
/// the node's result. A data or value step is evaluated here. The structural nodes of a <c>choose</c> only settle.
/// </summary>
internal sealed class ToolGraphHandler(string name, ToolGraphRuntime runtime) : IGraphNodeHandler<GraphContext>
{
    /// <summary>The key a failed <c>continue</c> step writes its error under (048 4.5): dependents read <c>{"error": {"code", "message"}}</c>.</summary>
    public const string ErrorKey = "error";

    public string HandlerName => name;

    public async Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
    {
        var run = runtime.Current;
        switch (name)
        {
            case ToolGraphKinds.Call when run is not null:
                return await Settled(await Cancellable(run, () => CallAsync(run, cancellationToken)).ConfigureAwait(false)).ConfigureAwait(false);
            case ToolGraphKinds.Data when run is not null:
                return await Settled(Evaluate(run, () => runtime.Binder.Evaluate(ToolGraphDataSteps.ToExpression(run.Node.Config!.Value), run.Items))).ConfigureAwait(false);
            case ToolGraphKinds.Value when run is not null:
                return await Settled(Evaluate(run, () => runtime.Binder.Evaluate(JsonNode.Parse(run.Node.Config!.Value.GetProperty("value").GetRawText())!, run.Items))).ConfigureAwait(false);
            case ToolGraphKinds.Group when run is not null:
                return await Settled(await Cancellable(run, () => GroupAsync(context, inputs, run, cancellationToken)).ConfigureAwait(false)).ConfigureAwait(false);
            case ToolGraphKinds.Wrap when run is not null:
                return await WrapAsync(context, inputs, run, cancellationToken).ConfigureAwait(false);
            case ToolGraphKinds.Fallback when run is not null:
                return await FallbackAsync(context, inputs, run, cancellationToken).ConfigureAwait(false);
            case ToolGraphKinds.Choose or ToolGraphKinds.Branch or ToolGraphKinds.Join:
                return Success(new Dictionary<string, object>());
            default:
                return Failed(new ToolGraphStepException("internal_error", $"The runtime has no node to run '{context.CurrentNodeId}' ({name})."));
        }
    }

    // A step ended: the active running time so far is recorded (a durable plan resumes with the time it had left).
    private async Task<NodeExecutionResult> Settled(NodeExecutionResult result)
    {
        await runtime.CheckpointAsync().ConfigureAwait(false);
        return result;
    }

    // A body that was running when the plan was cancelled or ran out of time is a failed step (cancelled; a timeout when the deadline did it).
    private async Task<NodeExecutionResult> Cancellable(ToolGraphNodeRun run, Func<Task<NodeExecutionResult>> body)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            runtime.State.Record(run.Step.NodeId, run.Items, null, new ToolGraphStepRecord(ToolGraphStatus.Failed, "cancelled", runtime.CutMessage(run, "The step was cancelled while it ran.")));
            throw;
        }
    }

    private NodeExecutionResult Evaluate(ToolGraphNodeRun run, Func<JsonElement> compute)
    {
        try
        {
            return Succeed(run, compute());
        }
        catch (ToolGraphStepException error)
        {
            return Fail(run, error);
        }
    }

    // A run that succeeded: its result is recorded, and a repeated step says whether its `until` holds (the loop edge reads it).
    private NodeExecutionResult Succeed(ToolGraphNodeRun run, JsonElement? value, Dictionary<string, object>? outputs = null)
    {
        runtime.State.Record(run.Step.NodeId, run.Items, value, new ToolGraphStepRecord(ToolGraphStatus.Succeeded));
        outputs ??= new Dictionary<string, object> { [ToolGraphKinds.OutputKey] = value ?? ToolGraphJson.Null };
        if (!IsRepeat(run))
            return Success(outputs);
        try
        {
            outputs[ToolGraphKinds.DoneKey] = Until(run);
            return Success(outputs);
        }
        catch (ToolGraphStepException error)
        {
            return Fail(run, error);
        }
    }

    private static bool IsRepeat(ToolGraphNodeRun run) => run.Node.Config is { } config && config.TryGetProperty("repeat", out _);

    // Whether `until` holds after the run just recorded; the step's own id reads its latest result.
    private bool Until(ToolGraphNodeRun run)
    {
        var until = JsonNode.Parse(run.Node.Config!.Value.GetProperty("repeat").GetProperty("until").GetRawText())!;
        var held = runtime.Binder.Test(until, run.Items);
        runtime.State.MarkUntil(run.Step.NodeId, run.Items, held);
        return held;
    }

    private async Task<NodeExecutionResult> CallAsync(ToolGraphNodeRun run, CancellationToken cancellationToken)
    {
        if (run.Failure is { } early)
            return Fail(run, early);

        ToolInvocationResult result;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runtime.StopToken);
            result = await run.Batch!.Add(run).WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (runtime.Stopped)
        {
            return Fail(run, new ToolGraphStepException("cancelled", runtime.CutMessage(run, "The plan was stopped by another step.")));
        }
        catch (OperationCanceledException)
        {
            // The call and this step have tokens of their own, and the call's can be cancelled first.
            return Fail(run, new ToolGraphStepException("cancelled", runtime.CutMessage(run, "The step was cancelled while it ran.")));
        }
        catch (ToolGraphStepException error)
        {
            return Fail(run, error);
        }
        catch (Exception error)
        {
            return Fail(run, new ToolGraphStepException("submit_failed", error.Message));
        }

        if (Interpret(result) is { } failure)
        {
            if (result.Outcome.Disposition == FunctionInvocationDisposition.Interrupted)
                runtime.Interrupt();
            return Fail(run, failure);
        }

        return Succeed(run, result.Payload.Json ?? ToolGraphJson.ToElement(result.Payload.Text));
    }

    // A group: its steps run as a graph of their own. It fails when a step in it failed and nothing took the failure (a fallback
    // that succeeded, onError continue); its result is the last step's.
    private async Task<NodeExecutionResult> GroupAsync(GraphContext context, HandlerInputs inputs, ToolGraphNodeRun run, CancellationToken cancellationToken)
    {
        var graph = run.Node.SubGraph!;
        var inner = await runtime.RunInnerAsync(graph, context, inputs, run, "g", cancellationToken).ConfigureAwait(false);
        if (FirstFailure(graph, inner) is { } failure)
            return Fail(run, new ToolGraphStepException(failure.ErrorCode ?? "error", $"{failure.Where}: {failure.Failure.Exception.Message}"));
        return Succeed(run, null, GroupOutputs(graph, inner));
    }

    // The graph a repeated step loops in: the step's own run recorded its result and failure, so this only passes them on.
    private async Task<NodeExecutionResult> WrapAsync(GraphContext context, HandlerInputs inputs, ToolGraphNodeRun run, CancellationToken cancellationToken)
    {
        var graph = run.Node.SubGraph!;
        var inner = await runtime.RunInnerAsync(graph, context, inputs, run, "w", cancellationToken).ConfigureAwait(false);
        if (FirstFailure(graph, inner) is { } failure)
            return Failed(new ToolGraphStepException(failure.ErrorCode ?? "error", failure.Failure.Exception.Message));
        return Success(GroupOutputs(graph, inner));
    }

    private static (string Where, NodeExecutionResult.Failure Failure, string? ErrorCode)? FirstFailure(HPD.Graph.Abstractions.Graph.Graph graph, GraphContext inner)
    {
        foreach (var node in graph.Nodes.Where(static node => !node.RecoveryOnly))
        {
            if (inner.Channels.Contains($"node_result:{node.Id}") && inner.Channels[$"node_result:{node.Id}"].Get<NodeExecutionResult>() is NodeExecutionResult.Failure failure)
                return (node.Id, failure, failure.ErrorCode);
        }
        return null;
    }

    // What an inner graph produced, as Graph's own sub-graph does: the outputs of its one output node, or an object of them by node id.
    private static Dictionary<string, object> GroupOutputs(HPD.Graph.Abstractions.Graph.Graph graph, GraphContext inner)
    {
        var ids = graph.OutputNodes is { Count: > 0 } named ? named : [.. graph.Edges.Where(edge => edge.To == graph.ExitNodeId).Select(static edge => edge.From).Distinct()];
        var produced = new List<(string Id, Dictionary<string, object> Values)>();
        foreach (var id in ids)
        {
            var channel = $"node_result:{id}";
            if (inner.Channels.Contains(channel) && inner.Channels[channel].Get<NodeExecutionResult>() is NodeExecutionResult.Success success && success.PortOutputs.TryGetValue(0, out var values))
                produced.Add((id, values));
        }
        return produced.Count switch
        {
            0 => new Dictionary<string, object>(),
            1 => new Dictionary<string, object>(produced[0].Values),
            _ => produced.ToDictionary(static item => item.Id, static item => (object)item.Values)
        };
    }

    // The recovery node of a step that failed: the fallback steps run as a graph of their own, with the failed step's items around
    // them. Its last step's result replaces the failed step's (an item's slot inside an each); the failure stays in the record.
    private async Task<NodeExecutionResult> FallbackAsync(GraphContext context, HandlerInputs inputs, ToolGraphNodeRun primary, CancellationToken cancellationToken)
    {
        var failed = runtime.State.RecordOf(primary.Step.NodeId, primary.Items);
        var original = new ToolGraphErrorInfo(failed?.Code ?? "error", failed?.Message ?? "The step failed.");
        if (runtime.Ended)
            return Failed(new ToolGraphStepException(original.Code, original.Message));
        // The primary may have taken effect: a fallback would be a second attempt at what may be done already.
        if (failed?.Status == ToolGraphStatus.EffectUnknown)
            return Failed(new ToolGraphStepException(original.Code, original.Message));

        var node = context.Graph.GetNode(primary.Node.ErrorPolicy!.FallbackNodeId!)!;
        var graph = node.SubGraph!;
        var inner = await runtime.RunInnerAsync(graph, context, inputs, primary, "f", cancellationToken).ConfigureAwait(false);
        var last = node.Config is { } config && config.TryGetProperty("result", out var id) ? runtime.Compilation.Steps.ByNodeId(id.GetString()!) : null;

        JsonElement value = default;
        var problem = FirstFailure(graph, inner) is { } failure ? $"{failure.Where}: {failure.Failure.Exception.Message}"
            : last is null || !runtime.State.TryGetResult(last, primary.Items, out value) ? "the fallback has no result" : null;
        if (problem is not null)
        {
            // The step fails with both reasons.
            var message = $"{original.Message}; the fallback failed too ({problem})";
            runtime.State.Amend(primary.Step.NodeId, primary.Items, null, new ToolGraphStepRecord(ToolGraphStatus.Failed, original.Code, message));
            return Failed(new ToolGraphStepException(original.Code, message));
        }

        runtime.State.Amend(primary.Step.NodeId, primary.Items, value, new ToolGraphStepRecord(ToolGraphStatus.Succeeded, Recovered: original));
        var outputs = new Dictionary<string, object> { [ToolGraphKinds.OutputKey] = value };
        if (IsRepeat(primary))
        {
            try
            {
                outputs[ToolGraphKinds.DoneKey] = Until(primary);
            }
            catch (ToolGraphStepException error)
            {
                return Failed(error);
            }
        }
        return Success(outputs);
    }

    // Typed outcomes to step errors (048 9.5): the disposition names the failure, the payload or reason says what happened.
    internal static ToolGraphStepException? Interpret(ToolInvocationResult result)
    {
        var outcome = result.Outcome;
        if (outcome.Disposition == FunctionInvocationDisposition.Success)
            return null;
        var code = outcome.Disposition switch
        {
            FunctionInvocationDisposition.InvalidInput => "invalid_input",
            FunctionInvocationDisposition.UnknownTarget => "unknown_tool",
            FunctionInvocationDisposition.Denied => "denied",
            FunctionInvocationDisposition.ShortCircuited => "short_circuited",
            FunctionInvocationDisposition.Failed => "error",
            FunctionInvocationDisposition.Interrupted => "interrupted",
            FunctionInvocationDisposition.Cancelled => "cancelled",
            FunctionInvocationDisposition.TimedOut => "timeout",
            FunctionInvocationDisposition.BackgroundAccepted => "background_accepted",
            FunctionInvocationDisposition.OutputToolTerminated => "output_tool",
            FunctionInvocationDisposition.EffectUnknown => "effect_unknown",
            _ => "error"
        };
        var message = result.Exception?.Message
            ?? (result.Payload.Text is { Length: > 0 } text ? text : null)
            ?? (outcome.ReasonCode is { } reason ? reason : $"The call ended {outcome.Disposition}.");
        return new ToolGraphStepException(outcome.ReasonCode is { } specific && code == "denied" ? specific : code, message);
    }

    private NodeExecutionResult Fail(ToolGraphNodeRun run, ToolGraphStepException error)
    {
        var status = error.Code == "effect_unknown" ? ToolGraphStatus.EffectUnknown : ToolGraphStatus.Failed;
        var record = new ToolGraphStepRecord(status, error.Code, error.Message);
        var onError = run.Node.Config is { } config && config.TryGetProperty("onError", out var mode) ? mode.GetString() : null;
        if (onError == "continue")
        {
            // Dependents run and read the failure as the step's result.
            var written = ToolGraphJson.ToElement(new Dictionary<string, object?>
            {
                [ErrorKey] = new Dictionary<string, object?> { ["code"] = error.Code, ["message"] = error.Message }
            });
            runtime.State.Record(run.Step.NodeId, run.Items, written, record);
            var outputs = new Dictionary<string, object> { [ErrorKey] = written.GetProperty(ErrorKey) };
            if (IsRepeat(run))
                outputs[ToolGraphKinds.DoneKey] = true;
            return Success(outputs);
        }
        runtime.State.Record(run.Step.NodeId, run.Items, null, record);
        // The plan stops here: the calls still running are cancelled and nothing more is admitted.
        if (onError == "stop")
            runtime.Stop();
        return Failed(error);
    }

    private static NodeExecutionResult Failed(ToolGraphStepException error) =>
        new NodeExecutionResult.Failure(error, ErrorSeverity.Fatal, false, TimeSpan.Zero, error.Code);

    private static NodeExecutionResult Success(Dictionary<string, object> outputs) =>
        NodeExecutionResult.Success.Single(outputs, TimeSpan.Zero, new NodeExecutionMetadata());
}
