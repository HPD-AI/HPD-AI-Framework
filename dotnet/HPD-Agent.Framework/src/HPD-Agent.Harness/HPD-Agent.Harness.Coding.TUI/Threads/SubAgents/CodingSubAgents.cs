using HPD.Agent.TUI.Threads;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// Shows each delegation to a subagent as one <see cref="CodingSubAgentRow"/> per parent tool call: the SubAgents tool
/// (and the explore, worker and reviewer tools) and the subagent invocation events. These calls are claimed, so their
/// default tool rows are not shown. What the subagent itself does lands in its own thread.
/// </summary>
public sealed class CodingSubAgents : ThreadEventExtension<CodingSubAgentsState>
{
    /// <summary>The extension's key.</summary>
    public const string ExtensionKey = "hpd.coding.subagents";

    internal const string SubAgentsTool = "SubAgents";
    private const int PromptLimit = 160;
    private const int SummaryLimit = 240;
    private const int ErrorLimit = 160;

    /// <summary>Creates the extension.</summary>
    public CodingSubAgents() : base(ExtensionKey, static () => new CodingSubAgentsState())
    {
    }

    /// <inheritdoc />
    public override bool Matches(AgentEvent @event)
        => @event switch
        {
            ToolCallStartEvent start => IsDelegation(start.Name),
            ToolCallResultEvent result => result.Name is null || IsDelegation(result.Name),
            ToolCallArgsEvent or ToolCallEndEvent => true,
            SubAgentInvocationStartedEvent or SubAgentInvocationCompletedEvent or SubAgentInvocationFailedEvent
                or SubAgentInvocationCancelledEvent => true,
            _ => false
        };

    /// <inheritdoc />
    public override CodingSubAgentsState Reduce(CodingSubAgentsState state, AgentEvent @event, ThreadEventContext context)
    {
        CodingSubAgentRow? row = null;
        switch (@event)
        {
            case ToolCallStartEvent start:
                context.Claim(start.CallId);
                row = state.ByCall.GetValueOrDefault(start.CallId)
                      ?? new CodingSubAgentRow(start.CallId, start.Name, null, CodingSubAgentState.Preparing, null, null, null);
                break;
            case ToolCallArgsEvent args when state.ByCall.TryGetValue(args.CallId, out var known):
                row = ApplyArgs(known, args.ArgsJson);
                break;
            case SubAgentInvocationStartedEvent started:
                context.Claim(started.ParentToolCallId);
                state.CallByInvocation[started.InvocationId] = started.ParentToolCallId;
                row = (state.ByCall.GetValueOrDefault(started.ParentToolCallId)
                       ?? new CodingSubAgentRow(started.ParentToolCallId, started.RoleName, null, CodingSubAgentState.Preparing, null, null, null))
                    with
                    {
                        RoleName = started.RoleName,
                        ContextPolicy = started.ContextPolicy,
                        Mode = started.Mode,
                        State = CodingSubAgentState.Running
                    };
                break;
            case SubAgentInvocationCompletedEvent completed:
                row = Invocation(state, completed.InvocationId) with
                {
                    State = CodingSubAgentState.Completed,
                    Detail = Limit(completed.Summary, SummaryLimit)
                };
                break;
            case SubAgentInvocationFailedEvent failed:
                row = Invocation(state, failed.InvocationId) with
                {
                    State = CodingSubAgentState.Failed,
                    Detail = Limit(failed.Message, ErrorLimit)
                };
                break;
            case SubAgentInvocationCancelledEvent cancelled:
                row = Invocation(state, cancelled.InvocationId) with
                {
                    State = CodingSubAgentState.Cancelled,
                    Detail = Limit(cancelled.Reason, ErrorLimit)
                };
                break;
            case ToolCallResultEvent result when state.ByCall.TryGetValue(result.CallId, out var known):
                // The invocation events say how a delegation ended; a call that never started one ends with its result.
                row = known.State != CodingSubAgentState.Preparing
                    ? known
                    : known with
                    {
                        State = result.Disposition.IsError() ? CodingSubAgentState.Failed : CodingSubAgentState.Completed,
                        Detail = Limit(result.Result.Text ?? result.Result.Json?.GetRawText(), SummaryLimit)
                    };
                break;
            case ToolCallEndEvent end when state.ByCall.TryGetValue(end.CallId, out var known):
                row = known.State == CodingSubAgentState.Preparing ? known with { State = CodingSubAgentState.Completed } : known;
                break;
        }

        if (row is not null)
        {
            state.ByCall[row.CallId] = row;
            context.Items.Upsert(row.CallId, row);
        }
        return state;
    }

    private static bool IsDelegation(string? name) => name is SubAgentsTool or "explore" or "worker" or "reviewer";

    private static CodingSubAgentRow Invocation(CodingSubAgentsState state, string invocationId)
    {
        if (!state.CallByInvocation.TryGetValue(invocationId, out var callId))
        {
            callId = $"invocation:{invocationId}";
            state.CallByInvocation[invocationId] = callId;
        }
        return state.ByCall.GetValueOrDefault(callId)
               ?? new CodingSubAgentRow(callId, "subagent", null, CodingSubAgentState.Preparing, null, null, null);
    }

    private static CodingSubAgentRow ApplyArgs(CodingSubAgentRow row, string argsJson)
    {
        var arguments = ToolCallArguments.Parse(argsJson);
        if (!arguments.IsObject)
            return row;
        var request = arguments.Root.TryGetObject("request", out var nested) ? nested : arguments.Root;
        if (request.TryGetString("action", out var action) && !string.IsNullOrWhiteSpace(action))
            row = row with { RoleName = action };
        if (request.TryGetString("child", out var child))
            row = row with { TaskName = child };
        if (request.TryGetString("input", out var input))
            row = row with { Detail = Limit(input, PromptLimit) };
        return row;
    }

    private static string? Limit(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var normalized = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= limit ? normalized : $"{normalized[..(limit - 1)]}…";
    }
}

/// <summary>One delegation to a subagent.</summary>
/// <param name="CallId">The parent tool call; the row's id.</param>
/// <param name="RoleName">The subagent's role, or the action asked of it.</param>
/// <param name="TaskName">The child task's name.</param>
/// <param name="State">Where the delegation is.</param>
/// <param name="ContextPolicy">What context the subagent was given.</param>
/// <param name="Mode">Whether the parent waits for it.</param>
/// <param name="Detail">The prompt while it runs, then its summary or error.</param>
public sealed record CodingSubAgentRow(
    string CallId,
    string RoleName,
    string? TaskName,
    CodingSubAgentState State,
    SubAgentContextPolicy? ContextPolicy,
    AgentInvocationMode? Mode,
    string? Detail);

/// <summary>Where a delegation is.</summary>
public enum CodingSubAgentState
{
    /// <summary>The call is being prepared.</summary>
    Preparing,
    /// <summary>The subagent runs.</summary>
    Running,
    /// <summary>The subagent finished.</summary>
    Completed,
    /// <summary>The subagent failed.</summary>
    Failed,
    /// <summary>The delegation was cancelled.</summary>
    Cancelled
}

/// <summary>The delegations <see cref="CodingSubAgents"/> has seen.</summary>
public sealed class CodingSubAgentsState
{
    internal CodingSubAgentsState()
    {
    }

    internal Dictionary<string, CodingSubAgentRow> ByCall { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, string> CallByInvocation { get; } = new(StringComparer.Ordinal);

    /// <summary>Each delegation, by parent call id.</summary>
    public IReadOnlyDictionary<string, CodingSubAgentRow> Delegations => ByCall;
}
