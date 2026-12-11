using HPD.Agent.TUI.Threads;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// Shows the coding harness's ReadFile, Grep, GlobSearch and ListDirectory calls as one
/// <see cref="CodingExplorationRow"/> per assistant message (or per call, for a call with no message), with at most
/// <see cref="MaxOperations"/> operations a row. These calls are claimed, so their default tool rows are not shown.
/// </summary>
public sealed class CodingExploration : ThreadEventExtension<CodingExplorationState>
{
    /// <summary>The extension's key.</summary>
    public const string ExtensionKey = "hpd.coding.exploration";

    /// <summary>The most operations a row keeps; later ones are counted, not kept.</summary>
    public const int MaxOperations = 64;

    /// <summary>Creates the extension.</summary>
    public CodingExploration() : base(ExtensionKey, static () => new CodingExplorationState())
    {
    }

    /// <inheritdoc />
    public override bool Matches(AgentEvent @event)
        => @event switch
        {
            ToolCallStartEvent start => CodingExplorationToolNames.IsExplorationTool(start.Name),
            ToolCallResultEvent result => result.Name is null || CodingExplorationToolNames.IsExplorationTool(result.Name),
            ToolCallArgsEvent or ToolCallEndEvent => true,
            _ => false
        };

    /// <inheritdoc />
    public override CodingExplorationState Reduce(CodingExplorationState state, AgentEvent @event, ThreadEventContext context)
    {
        CodingExplorationGroup? group;
        switch (@event)
        {
            case ToolCallStartEvent start:
                group = state.Start(start.CallId, start.Name, start.MessageId, start.Timestamp);
                context.Claim(start.CallId);
                break;
            case ToolCallArgsEvent args:
                group = state.Find(args.CallId);
                group?.Update(args.CallId, args.Timestamp, operation => operation with
                {
                    ArgsJson = args.ArgsJson,
                    State = operation.IsComplete ? operation.State : CodingExplorationOperationState.Running
                });
                break;
            case ToolCallResultEvent result:
            {
                var toolName = result.Name ?? state.Find(result.CallId)?.ToolName(result.CallId);
                if (!CodingExplorationToolNames.IsExplorationTool(toolName))
                    return state;
                group = state.Find(result.CallId) ?? state.Start(result.CallId, toolName!, result.MessageId, result.Timestamp);
                context.Claim(result.CallId);
                var summary = CodingExplorationResultParser.Parse(toolName!, result.Result);
                var failed = summary.IsError || result.Disposition.IsError();
                group.Update(result.CallId, result.Timestamp, operation => operation with
                {
                    ToolName = toolName!,
                    Summary = summary,
                    State = failed ? CodingExplorationOperationState.Failed : CodingExplorationOperationState.Completed,
                    CompletedAt = result.Timestamp
                });
                break;
            }
            case ToolCallEndEvent end:
                group = state.Find(end.CallId);
                group?.Update(end.CallId, end.Timestamp, operation => operation.IsComplete
                    ? operation
                    : operation with { State = CodingExplorationOperationState.Completed, CompletedAt = end.Timestamp });
                break;
            default:
                return state;
        }

        if (group is not null)
        {
            context.Items.Upsert(group.GroupId, group.CreateRow());
            state.Settle(group);
        }
        return state;
    }
}

/// <summary>The exploration <see cref="CodingExploration"/> has seen.</summary>
public sealed class CodingExplorationState
{
    // Groups whose calls all ended are kept, the oldest dropped past this many, so a call read again still finds its group.
    internal const int MaxSettledGroups = 64;

    private readonly Dictionary<string, CodingExplorationGroup> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CodingExplorationGroup> _groupByCallId = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _settled = new();
    private readonly HashSet<string> _settledIds = new(StringComparer.Ordinal);

    internal CodingExplorationState()
    {
    }

    /// <summary>How many exploration calls are running.</summary>
    public int ActiveOperationCount => _groups.Values.Sum(static group => group.ActiveCount);

    internal int GroupCount => _groups.Count;

    internal CodingExplorationGroup Start(string callId, string toolName, string? messageId, DateTimeOffset at)
    {
        var groupId = string.IsNullOrWhiteSpace(messageId) ? $"call:{callId}" : $"message:{messageId}";
        if (!_groups.TryGetValue(groupId, out var group))
        {
            group = new CodingExplorationGroup(groupId, string.IsNullOrWhiteSpace(messageId) ? null : messageId, at);
            _groups[groupId] = group;
        }
        if (_settledIds.Remove(groupId))
            _settled.Remove(groupId);
        _groupByCallId[callId] = group;
        group.Start(callId, toolName, at);
        return group;
    }

    internal CodingExplorationGroup? Find(string callId) => _groupByCallId.GetValueOrDefault(callId);

    internal void Settle(CodingExplorationGroup group)
    {
        if (group.IsActive || !_settledIds.Add(group.GroupId))
            return;
        _settled.AddLast(group.GroupId);
        while (_settled.Count > MaxSettledGroups)
        {
            var oldest = _settled.First!.Value;
            _settled.RemoveFirst();
            _settledIds.Remove(oldest);
            if (!_groups.Remove(oldest, out var dropped))
                continue;
            foreach (var callId in dropped.CallIds)
            {
                if (_groupByCallId.TryGetValue(callId, out var owner) && ReferenceEquals(owner, dropped))
                    _groupByCallId.Remove(callId);
            }
        }
    }
}

/// <summary>One message's exploration calls.</summary>
internal sealed class CodingExplorationGroup(string groupId, string? messageId, DateTimeOffset startedAt)
{
    private readonly List<CodingExplorationOperation> _operations = [];
    private readonly Dictionary<string, int> _indexByCallId = new(StringComparer.Ordinal);

    // Calls past the row's bound: their tool names, and those still running.
    private readonly Dictionary<string, string> _overflow = new(StringComparer.Ordinal);
    private readonly HashSet<string> _overflowActive = new(StringComparer.Ordinal);

    public string GroupId { get; } = groupId;

    public DateTimeOffset StartedAt { get; } = startedAt;

    public DateTimeOffset LastUpdatedAt { get; private set; } = startedAt;

    public bool IsActive => ActiveCount > 0;

    public int ActiveCount => _operations.Count(static operation => !operation.IsComplete) + _overflowActive.Count;

    public IEnumerable<string> CallIds => _indexByCallId.Keys.Concat(_overflow.Keys);

    public string? ToolName(string callId)
        => _indexByCallId.TryGetValue(callId, out var index) ? _operations[index].ToolName : _overflow.GetValueOrDefault(callId);

    public void Start(string callId, string toolName, DateTimeOffset at)
    {
        Touch(at);
        if (_indexByCallId.TryGetValue(callId, out var index))
        {
            if (!_operations[index].IsComplete)
                _operations[index] = _operations[index] with { ToolName = toolName, State = CodingExplorationOperationState.Running };
            return;
        }
        if (_overflow.ContainsKey(callId))
            return;
        if (_operations.Count >= CodingExploration.MaxOperations)
        {
            _overflow[callId] = toolName;
            _overflowActive.Add(callId);
            return;
        }
        _indexByCallId[callId] = _operations.Count;
        _operations.Add(new CodingExplorationOperation(callId, toolName, CodingExplorationOperationState.Running, null, at, null, null));
    }

    public void Update(string callId, DateTimeOffset at, Func<CodingExplorationOperation, CodingExplorationOperation> update)
    {
        Touch(at);
        if (_indexByCallId.TryGetValue(callId, out var index))
        {
            _operations[index] = update(_operations[index]);
            return;
        }
        if (_overflow.TryGetValue(callId, out var toolName))
        {
            var probe = update(new CodingExplorationOperation(callId, toolName, CodingExplorationOperationState.Running, null, at, null, null));
            if (probe.IsComplete)
                _overflowActive.Remove(callId);
        }
    }

    public CodingExplorationRow CreateRow()
    {
        var operations = _operations.ToArray();
        return new CodingExplorationRow(
            GroupId,
            messageId,
            IsActive,
            StartedAt,
            LastUpdatedAt,
            operations,
            _overflow.Count,
            CodingExplorationDisplayFormatter.BuildRows(operations, _overflow.Count));
    }

    private void Touch(DateTimeOffset at)
    {
        if (at > LastUpdatedAt)
            LastUpdatedAt = at;
    }
}
