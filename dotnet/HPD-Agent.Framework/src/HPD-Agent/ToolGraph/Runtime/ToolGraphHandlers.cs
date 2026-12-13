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
                return await CallAsync(run, cancellationToken).ConfigureAwait(false);
            case ToolGraphKinds.Data when run is not null:
                return Evaluate(run, () => runtime.Binder.Evaluate(ToolGraphDataSteps.ToExpression(run.Node.Config!.Value), run.Items));
            case ToolGraphKinds.Value when run is not null:
                return Evaluate(run, () => runtime.Binder.Evaluate(JsonNode.Parse(run.Node.Config!.Value.GetProperty("value").GetRawText())!, run.Items));
            case ToolGraphKinds.Fallback:
                // 6.5c: the fallback steps run as a graph of their own, with the outer values they read as its inputs.
                return Failed(new ToolGraphStepException("not_supported", "onError fallback runs in 6.5c."));
            case ToolGraphKinds.Choose or ToolGraphKinds.Branch or ToolGraphKinds.Join:
                return Success(new Dictionary<string, object>());
            default:
                return Failed(new ToolGraphStepException("internal_error", $"The runtime has no node to run '{context.CurrentNodeId}' ({name})."));
        }
    }

    private NodeExecutionResult Evaluate(ToolGraphNodeRun run, Func<JsonElement> compute)
    {
        try
        {
            var value = compute();
            runtime.State.Record(run.Step.NodeId, ItemOf(run), value, new ToolGraphStepRecord(ToolGraphStatus.Succeeded));
            return Success(new Dictionary<string, object> { [ToolGraphKinds.OutputKey] = value });
        }
        catch (ToolGraphStepException error)
        {
            return Fail(run, error);
        }
    }

    private async Task<NodeExecutionResult> CallAsync(ToolGraphNodeRun run, CancellationToken cancellationToken)
    {
        if (run.Failure is { } early)
            return Fail(run, early);

        ToolInvocationResult result;
        try
        {
            result = await run.Batch!.Add(run).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
                runtime.State.Terminate();
            return Fail(run, failure);
        }

        var value = result.Payload.Json ?? ToolGraphJson.ToElement(result.Payload.Text);
        runtime.State.Record(run.Step.NodeId, ItemOf(run), value, new ToolGraphStepRecord(ToolGraphStatus.Succeeded));
        return Success(new Dictionary<string, object> { [ToolGraphKinds.OutputKey] = value });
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

    private static int? ItemOf(ToolGraphNodeRun run) => run.Step.Each ? run.Items.Index : null;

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
            runtime.State.Record(run.Step.NodeId, ItemOf(run), written, record);
            return Success(new Dictionary<string, object> { [ErrorKey] = written.GetProperty(ErrorKey) });
        }
        runtime.State.RecordFailure(run.Step.NodeId, ItemOf(run), record);
        return Failed(error);
    }

    private static NodeExecutionResult Failed(ToolGraphStepException error) =>
        new NodeExecutionResult.Failure(error, ErrorSeverity.Fatal, false, TimeSpan.Zero, error.Code);

    private static NodeExecutionResult Success(Dictionary<string, object> outputs) =>
        NodeExecutionResult.Success.Single(outputs, TimeSpan.Zero, new NodeExecutionMetadata());
}
