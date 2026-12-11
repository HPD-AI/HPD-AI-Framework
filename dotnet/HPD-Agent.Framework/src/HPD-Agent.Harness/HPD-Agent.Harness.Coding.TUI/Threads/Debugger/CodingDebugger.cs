using System.Text.Json;
using System.Xml.Linq;
using HPD.Agent.TUI.Threads;
using HPDOS.ToolHarnesses.Middleware;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// Shows the coding harness's debugger. Every debugger event is reduced into the trees, sessions and breakpoints of
/// <see cref="CodingDebuggerState"/>, and the transcript gets:
/// <list type="bullet">
/// <item>a provisional activity row per Debug call while it runs. A debugger event that shows the call (a session
/// starting, breakpoints set, an execution or state change) replaces it; a call whose action folds away on success
/// leaves nothing; any other call ends as a row saying how it ended;</item>
/// <item>a start row and a completion row per debug tree;</item>
/// <item>a stopped row per tree, session and stop, live until the session continues;</item>
/// <item>a breakpoints row per tree, call and breakpoint kind, updated as breakpoints resolve and are hit.</item>
/// </list>
/// Debug calls are claimed, so their default tool rows are not shown. A debugger event read again (by its event id,
/// among the last 4096) changes no counts.
/// </summary>
public sealed class CodingDebugger : ThreadEventExtension<CodingDebuggerState>
{
    /// <summary>The extension's key.</summary>
    public const string ExtensionKey = "hpd.coding.debugger";

    internal const string ToolName = "Debug";

    /// <summary>Creates the extension.</summary>
    public CodingDebugger() : base(ExtensionKey, static () => new CodingDebuggerState())
    {
    }

    /// <inheritdoc />
    public override bool Matches(AgentEvent @event)
        => @event switch
        {
            IDebugEvent => true,
            ToolCallStartEvent start => start.Name == ToolName,
            ToolCallResultEvent result => result.Name is null or ToolName,
            ToolCallArgsEvent => true,
            _ => false
        };

    /// <inheritdoc />
    public override CodingDebuggerState Reduce(CodingDebuggerState state, AgentEvent @event, ThreadEventContext context)
    {
        switch (@event)
        {
            case ToolCallStartEvent start:
                OnCallStart(state, start, context);
                break;
            case ToolCallArgsEvent args when state.FindCall(args.CallId) is { } call:
                OnCallArgs(call, args, context);
                break;
            case ToolCallResultEvent result when result.Name == ToolName || state.FindCall(result.CallId) is not null:
                OnCallResult(state, result, context);
                break;
            case IDebugEvent debug:
                // Counts and hits move once per event; rows are written again, since a turn read again drops them.
                var fresh = state.RecentEvents.Add(DebugEventId(debug));
                OnDebugEvent(state, @event, debug, fresh, context);
                break;
        }
        return state;
    }

    private static string DebugEventId(IDebugEvent debug) => debug.EventId;

    // ---------------------------------------------------------------- Debug calls

    private static void OnCallStart(CodingDebuggerState state, ToolCallStartEvent start, ThreadEventContext context)
    {
        context.Claim(start.CallId);
        var call = state.Call(start.CallId);
        if (call.Claim == DebugCallClaim.Pending)
            WriteActivity(call, context, active: true);
        else if (call.Row is { } row)
            context.Items.Upsert(call.RowId, row);
    }

    private static void OnCallArgs(DebugCall call, ToolCallArgsEvent args, ThreadEventContext context)
    {
        BindAction(call, args.ArgsJson);
        if (call.Claim == DebugCallClaim.Pending)
            WriteActivity(call, context, active: true);
    }

    private static void OnCallResult(CodingDebuggerState state, ToolCallResultEvent result, ThreadEventContext context)
    {
        context.Claim(result.CallId);
        var call = state.Call(result.CallId);
        call.ResultText = ResultText(result.Result);
        call.Succeeded = result.Disposition == FunctionInvocationDisposition.Success && IsSuccess(call.ResultText);
        switch (call.Claim)
        {
            case DebugCallClaim.Lifecycle or DebugCallClaim.Breakpoint:
                context.Items.Remove(call.RowId);
                if (call.Claim == DebugCallClaim.Lifecycle && call.ResultText is { Length: > 0 } text &&
                    state.LifecycleByCall(call.ToolCallId) is { } lifecycle && HasNoStoppingStrategy(text))
                {
                    lifecycle.Detail = "No stopping strategy was configured; the process may complete before inspection.";
                    WriteLifecycle(lifecycle, context);
                }
                break;
            case DebugCallClaim.Execution or DebugCallClaim.Mutation:
                // The debugger event already wrote the call's row.
                if (call.Row is { } row)
                    context.Items.Upsert(call.RowId, row);
                break;
            default:
                if (call.Policy?.FoldOnSuccess == true && call.Succeeded)
                {
                    call.Claim = DebugCallClaim.Folded;
                    call.Row = null;
                    context.Items.Remove(call.RowId);
                }
                else
                {
                    call.Claim = DebugCallClaim.Fallback;
                    WriteActivity(call, context, active: false);
                }
                break;
        }
    }

    // A debugger event that shows a call takes over from its provisional row.
    private static DebugCall? ClaimCall(CodingDebuggerState state, string? toolCallId, DebugCallClaim claim, ThreadEventContext context)
    {
        if (toolCallId is not { Length: > 0 })
            return null;
        context.Claim(toolCallId);
        var call = state.Call(toolCallId);
        call.Claim = claim;
        if (claim is DebugCallClaim.Lifecycle or DebugCallClaim.Breakpoint)
        {
            call.Row = null;
            context.Items.Remove(call.RowId);
        }
        return call;
    }

    private static void WriteActivity(DebugCall call, ThreadEventContext context, bool active)
    {
        var action = DisplayAction(call.Action);
        var label = active
            ? call.Action == "unknown" ? "• Debugging" : $"• Debug · {action}"
            : call.Succeeded ? $"• Debug · {action}" : $"• Debug failed · {action}";
        var lines = active
            ? [call.Action == "unknown" ? "Preparing debugger request…" : "Running…"]
            : FallbackLines(call.ResultText);
        call.Row = new CodingDebugActivityRow(call.ToolCallId, call.Action, label, lines, active, !active && !call.Succeeded);
        context.Items.Upsert(call.RowId, call.Row);
    }

    private static void WriteSemanticActivity(DebugCall call, string action, string label, IReadOnlyList<string> lines, ThreadEventContext context)
    {
        call.Row = new CodingDebugActivityRow(call.ToolCallId, action, label, lines, IsActive: false, IsError: false);
        context.Items.Upsert(call.RowId, call.Row);
    }

    private static void BindAction(DebugCall call, string argsJson)
    {
        var arguments = ToolCallArguments.Parse(argsJson);
        if (!arguments.IsObject)
        {
            call.Action = "invalid request";
            return;
        }
        var request = arguments.Root.TryGetProperty("request", out var nested) ? nested : arguments.Root;
        if (!request.IsObject || !request.TryGetString("action", out var action) || string.IsNullOrWhiteSpace(action))
        {
            call.Action = "invalid request";
            return;
        }
        call.Action = action;
        call.Policy = DebugActionPresentationPolicy.TryGet(action, out var policy) ? policy : null;
    }

    // ---------------------------------------------------------------- debugger events

    private static void OnDebugEvent(CodingDebuggerState state, AgentEvent @event, IDebugEvent debug, bool fresh, ThreadEventContext context)
    {
        if (fresh && !ReduceTree(state, @event, debug))
            return;

        if (IsMaterialLifecycle(@event))
        {
            var lifecycle = state.Lifecycle(debug);
            ReduceLifecycle(lifecycle, @event);
            ClaimCall(state, lifecycle.ToolCallId, DebugCallClaim.Lifecycle, context);
            WriteLifecycle(lifecycle, context);
        }

        switch (@event)
        {
            case DebugExecutionCommandAppliedEvent execution:
                if (ClaimCall(state, execution.ToolCallId, DebugCallClaim.Execution, context) is { } stepped)
                {
                    var command = DisplayCommand(execution.Command);
                    WriteSemanticActivity(stepped, command, $"• {command}",
                        [execution.AdapterThreadId is { } threadId ? $"Thread {threadId}" : execution.DebugSessionId], context);
                }
                break;
            case DebugStateMutationAppliedEvent mutation:
                if (ClaimCall(state, mutation.ToolCallId, DebugCallClaim.Mutation, context) is { } changed)
                {
                    var (action, label, lines) = mutation.MutationKind switch
                    {
                        DebugStateMutationKind.Variable => ("setVariable", "• Changed variable", ValueLines(mutation)),
                        DebugStateMutationKind.Expression => ("setExpression", "• Changed expression", ValueLines(mutation)),
                        DebugStateMutationKind.Memory => ("writeMemory", "• Wrote memory",
                            [mutation.ByteCount is { } count ? $"{count} bytes" : "Memory updated."]),
                        _ => ("mutation", "• Changed debuggee state", new[] { "State updated." })
                    };
                    WriteSemanticActivity(changed, action, label, lines, context);
                }
                break;
            case DebugBreakpointSelectionAppliedEvent selection:
            {
                ClaimCall(state, selection.ToolCallId, DebugCallClaim.Breakpoint, context);
                var applied = fresh || !state.SelectionsByRow.ContainsKey(CodingDebuggerState.SelectionRowId(selection))
                    ? state.Apply(selection)
                    : state.SelectionsByRow[CodingDebuggerState.SelectionRowId(selection)];
                context.Items.Upsert(applied.RowId, applied.CreateRow());
                break;
            }
            case DebugBreakpointChangedEvent breakpointChanged:
                if (fresh && state.Reconcile(breakpointChanged) is { } reconciled)
                    context.Items.Upsert(reconciled.RowId, reconciled.CreateRow());
                break;
            case DebugSessionStoppedEvent stopped:
            {
                var session = state.Session(stopped.DebugTreeId, stopped.DebugSessionId);
                if (session.Status != "Stopped" || session.SuspensionEpoch != stopped.SuspensionEpoch)
                {
                    session.Status = "Stopped";
                    session.StoppedThreadId = stopped.AdapterThreadId;
                    session.StopReason = stopped.Reason;
                    session.SuspensionEpoch = stopped.SuspensionEpoch;
                    session.CurrentStop = null;
                }
                context.Items.Upsert(session.StopRowId, session.StopRow(active: true));
                break;
            }
            case DebugPrimaryStopAvailableEvent primary:
            {
                var session = state.Session(primary.DebugTreeId, primary.DebugSessionId);
                // Only the stop it describes takes the summary: a late summary of an earlier stop is dropped.
                if (session.Status != "Stopped" || session.SuspensionEpoch != primary.SuspensionEpoch ||
                    session.StoppedThreadId != primary.AdapterThreadId)
                    break;
                session.CurrentStop = primary;
                context.Items.Upsert(session.StopRowId, session.StopRow(active: true));
                var hits = fresh ? state.ObserveHits(primary) : state.SelectionsOfSession(primary.DebugTreeId, primary.DebugSessionId);
                foreach (var selection in hits)
                    context.Items.Upsert(selection.RowId, selection.CreateRow());
                break;
            }
            case DebugSessionContinuedEvent continued:
            {
                var session = state.Session(continued.DebugTreeId, continued.DebugSessionId);
                if (session.Status == "Stopped")
                    context.Items.Upsert(session.StopRowId, session.StopRow(active: false));
                session.Status = "Running";
                session.StoppedThreadId = null;
                session.StopReason = null;
                session.SuspensionEpoch = null;
                session.CurrentStop = null;
                break;
            }
        }
    }

    // Folds the event into its tree; false when the tree was evicted.
    private static bool ReduceTree(CodingDebuggerState state, AgentEvent @event, IDebugEvent debug)
    {
        if (@event is DebugTerminalRecordEvictedEvent)
        {
            state.Evict(debug.DebugTreeId);
            return false;
        }
        var tree = state.Tree(debug.DebugTreeId);
        tree.AdapterId = debug.AdapterId;
        switch (@event)
        {
            case DebugTreeStartedEvent:
                tree.Status = "Starting";
                break;
            case DebugSessionStateChangedEvent changed:
                tree.Status = changed.Status;
                break;
            case DebugSessionStoppedEvent:
                tree.Status = "Stopped";
                break;
            case DebugSessionContinuedEvent:
                tree.Status = "Running";
                break;
            case DebugBreakpointSelectionAppliedEvent selection:
                tree.Breakpoints = selection.Counts;
                break;
            case DebugThreadChangedEvent thread:
                tree.ThreadCount = AdjustCount(tree.ThreadCount, thread.Reason);
                break;
            case DebugModuleChangedEvent module:
                tree.ModuleCount = AdjustCount(tree.ModuleCount, module.Reason);
                break;
            case DebugLoadedSourceChangedEvent source:
                tree.SourceCount = AdjustCount(tree.SourceCount, source.Reason);
                break;
            case DebugOutputAvailableEvent output:
                if (!string.IsNullOrWhiteSpace(output.InlineText))
                    tree.AddOutput(output.InlineText);
                tree.DroppedOutputRecords += output.DroppedRecords;
                break;
            case DebugTreeCompletedEvent completed:
                tree.Status = completed.FinalStatus;
                tree.Breakpoints = completed.Breakpoints;
                tree.DroppedOutputRecords = Math.Max(tree.DroppedOutputRecords, completed.DroppedOutputRecords);
                break;
            case DebugTreeTerminatedEvent:
                tree.Status = "Terminated";
                break;
            case DebugTreeFaultedEvent:
                tree.Status = "Faulted";
                break;
        }
        state.Touch(debug.DebugTreeId);
        return true;
    }

    private static int AdjustCount(int count, string reason)
        => reason switch
        {
            "removed" => Math.Max(0, count - 1),
            "new" or "started" => count + 1,
            _ => count
        };

    // ---------------------------------------------------------------- lifecycle rows

    private static bool IsMaterialLifecycle(AgentEvent @event)
        => @event is DebugExecutionPlannedEvent
            or DebugExecutionActivatingEvent
            or DebugHostReadyEvent
            or DebugTreeStartedEvent
            or DebugRestartTransitionEvent
            or DebugChildSessionStartedEvent
            or DebugExecutionActivationFailedEvent
            or DebugSessionFailedEvent
            or DebugTreeFaultedEvent
            or DebugTreeCompletedEvent;

    private static void ReduceLifecycle(DebugLifecyclePresentation lifecycle, AgentEvent @event)
    {
        // The terminal outcome stands: late transport and teardown events do not rewrite it.
        if (lifecycle.Terminal)
            return;
        switch (@event)
        {
            case DebugExecutionPlannedEvent planned:
                lifecycle.Status = "preparing";
                lifecycle.Detail = $"{Display(planned.SemanticStartKind)} · {planned.AdapterId}";
                break;
            case DebugExecutionActivatingEvent:
                lifecycle.Status = "starting";
                lifecycle.Detail = $"Activating {lifecycle.AdapterId}…";
                break;
            case DebugHostReadyEvent ready:
                lifecycle.Status = "host ready";
                lifecycle.Detail = Display(ready.SafeProcessRole);
                break;
            case DebugTreeStartedEvent:
                lifecycle.Status = "running";
                lifecycle.Detail = lifecycle.AdapterId;
                break;
            case DebugRestartTransitionEvent restart:
                lifecycle.Status = "restarting";
                lifecycle.Detail = restart.InPlace ? "Restarting in place…" : "Starting replacement session…";
                break;
            case DebugChildSessionStartedEvent:
                lifecycle.Detail = $"{lifecycle.AdapterId} · child session started";
                break;
            case DebugExecutionActivationFailedEvent failed:
                Fail(lifecycle, failed.SafeReasonCode);
                break;
            case DebugSessionFailedEvent failed:
                Fail(lifecycle, failed.SafeReasonCode);
                break;
            case DebugTreeFaultedEvent faulted:
                Fail(lifecycle, faulted.SafeReasonCode);
                break;
            case DebugTreeCompletedEvent completed:
                lifecycle.Status = completed.FinalStatus;
                lifecycle.Terminal = true;
                lifecycle.Failed = !string.Equals(completed.FinalStatus, "Terminated", StringComparison.OrdinalIgnoreCase) ||
                    completed.ExitCode is not (null or 0);
                lifecycle.Detail = CompletionSummary(completed);
                break;
        }
    }

    private static void Fail(DebugLifecyclePresentation lifecycle, string reason)
    {
        lifecycle.Status = "failed";
        lifecycle.Detail = Display(reason);
        lifecycle.Terminal = true;
        lifecycle.Failed = true;
    }

    private static void WriteLifecycle(DebugLifecyclePresentation lifecycle, ThreadEventContext context)
    {
        var label = lifecycle.Failed ? "• Debugging failed"
            : lifecycle.Terminal ? "• Debug session completed"
            : lifecycle.Status == "running" ? "• Debugging started"
            : $"• Debugging · {lifecycle.Status}";
        var settled = lifecycle.Terminal || lifecycle.Status == "running";
        context.Items.Upsert(
            lifecycle.Terminal ? $"lifecycle:complete:{lifecycle.DebugTreeId}" : $"lifecycle:start:{lifecycle.DebugTreeId}",
            new CodingDebugActivityRow(
                lifecycle.ToolCallId ?? lifecycle.DebugTreeId,
                "launch",
                label,
                [string.IsNullOrWhiteSpace(lifecycle.Detail) ? lifecycle.AdapterId : lifecycle.Detail],
                IsActive: !settled,
                IsError: lifecycle.Failed));
    }

    private static string CompletionSummary(DebugTreeCompletedEvent summary)
    {
        var parts = new List<string>();
        if (summary.ExitCode is { } exitCode)
            parts.Add($"exit {exitCode}");
        parts.Add(CodingCommandText.FormatDuration(summary.DurationMilliseconds));
        if (summary.ChildSessionCount > 0)
            parts.Add($"{summary.ChildSessionCount} child session{(summary.ChildSessionCount == 1 ? "" : "s")}");
        if (summary.Breakpoints.Requested > 0)
            parts.Add($"{summary.Breakpoints.Verified}/{summary.Breakpoints.Requested} breakpoints resolved");
        if (summary.BreakpointStopCount > 0)
            parts.Add($"{summary.BreakpointStopCount} breakpoint stop{(summary.BreakpointStopCount == 1 ? "" : "s")}");
        return string.Join(" · ", parts);
    }

    private static bool HasNoStoppingStrategy(string resultText)
    {
        try
        {
            return XDocument.Parse(resultText).Root?.Attribute("warning")?.Value == "no_initial_stop_strategy";
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- text

    private static string[] ValueLines(DebugStateMutationAppliedEvent mutation)
        => mutation.SafeTargetName is { Length: > 0 } target
            ? [$"{target} = {mutation.SafeNewValue ?? "<updated>"}"]
            : [mutation.SafeNewValue ?? "Value updated."];

    private static string DisplayCommand(DebugExecutionCommand command)
        => command switch
        {
            DebugExecutionCommand.Continue => "Continued",
            DebugExecutionCommand.Pause => "Paused",
            DebugExecutionCommand.StepOver => "Stepped over",
            DebugExecutionCommand.StepIn => "Stepped in",
            DebugExecutionCommand.StepOut => "Stepped out",
            DebugExecutionCommand.StepBack => "Stepped back",
            DebugExecutionCommand.ReverseContinue => "Reverse continued",
            DebugExecutionCommand.RestartFrame => "Restarted frame",
            DebugExecutionCommand.Goto => "Moved execution",
            DebugExecutionCommand.TerminateThreads => "Terminated threads",
            _ => "Debug execution"
        };

    private static IReadOnlyList<string> FallbackLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ["The debugger returned an empty result."];
        if (TryValidationLines(text, out var validation))
            return validation;
        try
        {
            var root = XDocument.Parse(text).Root;
            if (root is null)
                return [Bound(text)];
            var message = string.Join(" ", root.Nodes().OfType<XText>().Select(node => node.Value.Trim()).Where(value => value.Length > 0));
            if (message.Length > 0)
                return [Bound(message)];
            var attributes = root.Attributes()
                .Where(attribute => attribute.Name.LocalName is not ("tool" or "action" or "success"))
                .Take(4)
                .Select(attribute => $"{attribute.Name.LocalName.Replace('_', ' ')}: {attribute.Value}")
                .ToArray();
            return attributes.Length == 0 ? ["Completed."] : attributes;
        }
        catch (System.Xml.XmlException)
        {
            return [Bound(text)];
        }
    }

    private static bool TryValidationLines(string text, out IReadOnlyList<string> lines)
    {
        lines = [];
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("error_type", out var type) ||
                type.ValueKind != JsonValueKind.String ||
                type.GetString() != "validation_error")
                return false;
            if (!root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array)
            {
                lines = ["The debugger request is invalid."];
                return true;
            }
            lines = errors.EnumerateArray()
                .Take(4)
                .Select(error =>
                {
                    if (error.ValueKind != JsonValueKind.Object)
                        return Bound("The debugger request is invalid.");
                    var property = error.TryGetProperty("property", out var propertyNode) && propertyNode.ValueKind == JsonValueKind.String
                        ? propertyNode.GetString()
                        : null;
                    var message = error.TryGetProperty("error_message", out var messageNode)
                        ? messageNode.ValueKind == JsonValueKind.String ? messageNode.GetString() : null
                        : "Invalid value.";
                    return Bound(string.IsNullOrWhiteSpace(property) ? message ?? "Invalid value." : $"{property}: {message}");
                })
                .ToArray();
            if (lines.Count == 0)
                lines = ["The debugger request is invalid."];
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsSuccess(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        try
        {
            var root = XDocument.Parse(text).Root;
            return root?.Name.LocalName == "debug" &&
                   !string.Equals(root.Attribute("success")?.Value, "false", StringComparison.OrdinalIgnoreCase);
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
    }

    private static string? ResultText(ToolResultPayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.Text))
            return payload.Text;
        return payload.Json is not { } json ? null : json.ValueKind == JsonValueKind.String ? json.GetString() : json.GetRawText();
    }

    private static string DisplayAction(string action)
        => action.Length == 0
            ? "operation"
            : string.Concat(action.Select((character, index) =>
                index > 0 && char.IsUpper(character) ? $" {char.ToLowerInvariant(character)}" : character.ToString()));

    private static string Display(object value)
    {
        var text = value.ToString() ?? "unknown";
        return string.Concat(text.Select((character, index) =>
                index > 0 && char.IsUpper(character) ? $" {char.ToLowerInvariant(character)}" : character.ToString()))
            .Replace('_', ' ');
    }

    private static string Bound(string value)
    {
        var compact = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= 240 ? compact : compact[..237] + "…";
    }
}
