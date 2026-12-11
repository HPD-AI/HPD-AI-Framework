using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// Shows the commands the coding harness's ExecuteCommand tool runs: one <see cref="CodingCommandRow"/> per command,
/// from the command events and the tool's XML results (errors, background stop and output, the background list). A
/// background stop or output result updates the command's earlier row by its operation id, or adds a row when that
/// command was not seen. ExecuteCommand calls are claimed, so the default tool row is not shown.
/// </summary>
/// <remarks>
/// Output is kept within bounds (400 lines, 64 KB, 4 KB a line). An output chunk read twice is applied once, by its
/// cumulative byte count. Rows are written only when what they show changes, so progress alone does not redraw them.
/// </remarks>
public sealed class CodingCommands : ThreadEventExtension<CodingCommandsState>
{
    /// <summary>The extension's key.</summary>
    public const string ExtensionKey = "hpd.coding.commands";

    internal const string ToolName = "ExecuteCommand";

    /// <summary>Creates the extension.</summary>
    public CodingCommands() : base(ExtensionKey, static () => new CodingCommandsState())
    {
    }

    /// <inheritdoc />
    public override bool Matches(AgentEvent @event)
        => @event switch
        {
            AgentCommandEvent => true,
            ToolCallStartEvent start => start.Name == ToolName,
            ToolCallResultEvent result => result.Name is null or ToolName,
            _ => false
        };

    /// <inheritdoc />
    public override CodingCommandsState Reduce(CodingCommandsState state, AgentEvent @event, ThreadEventContext context)
    {
        CodingCommandExecution? command = null;
        switch (@event)
        {
            case ToolCallStartEvent start:
                state.Calls.Add(start.CallId);
                context.Claim(start.CallId);
                return state;
            case ExecuteCommandProcessStartedEvent started:
                command = state.GetOrCreate(started);
                if (Ended(command))
                    return Rewrite(state, command, context);
                command.Shell = started.Shell;
                command.StartedAt = started.StartedAt;
                command.IsBackground = started.Background;
                command.OperationId = started.Background ? started.CommandId : command.OperationId;
                command.BackgroundedAt = started.Background ? started.StartedAt : command.BackgroundedAt;
                command.AutoBackgroundEligible = started.AutoBackgroundEligible;
                command.ProcessId = started.ProcessId;
                command.TimeoutMilliseconds = started.TimeoutMilliseconds;
                command.State = started.Background ? CodingCommandState.Backgrounded : CodingCommandState.Running;
                state.IndexOperation(command);
                context.Claim(started.ToolCallId);
                break;
            case ExecuteCommandOutputChunkEvent chunk:
                command = state.Find(chunk);
                if (command is not { IsActive: true })
                    return state;
                if (chunk.CombinedBytesObserved > 0)
                {
                    if (chunk.CombinedBytesObserved <= command.OutputWatermark)
                        return state;
                    command.OutputWatermark = chunk.CombinedBytesObserved;
                }
                command.ApplyBase(chunk);
                command.OutputObserved = true;
                command.OutputTruncated |= chunk.Truncated;
                command.OutputEventsSuppressed |= chunk.Suppressed;
                command.BinaryOutputObserved |= chunk.Binary;
                command.CombinedOutputBytes = chunk.CombinedBytesObserved;
                var stream = chunk.Stream == ExecuteCommandStreamKind.Stderr
                    ? CodingCommandOutputStream.Stderr
                    : CodingCommandOutputStream.Stdout;
                if (stream == CodingCommandOutputStream.Stdout)
                    command.StdoutBytes = chunk.StreamBytesObserved;
                else
                    command.StderrBytes = chunk.StreamBytesObserved;
                command.Output.Append(stream, chunk.Text, chunk.Suppressed, chunk.Binary, chunk.Truncated);
                break;
            case ExecuteCommandProgressEvent progress:
                command = state.Find(progress);
                if (command is not { IsActive: true })
                    return state;
                command.ApplyBase(progress);
                command.DurationMilliseconds = progress.ElapsedMilliseconds;
                command.StdoutBytes = progress.StdoutBytes;
                command.StderrBytes = progress.StderrBytes;
                command.CombinedOutputBytes = progress.CombinedOutputBytes;
                command.CombinedBytesDiscarded = progress.CombinedBytesDiscarded;
                command.OutputObserved = progress.OutputObserved;
                command.OutputEventsSuppressed |= progress.OutputEventsSuppressed;
                break;
            case ExecuteCommandAutoBackgroundedEvent backgrounded:
                command = state.GetOrCreate(backgrounded);
                if (Ended(command))
                    return Rewrite(state, command, context);
                command.IsBackground = true;
                command.OperationId = backgrounded.OperationId;
                command.BackgroundedAt = backgrounded.BackgroundedAt;
                command.DurationMilliseconds = backgrounded.ElapsedMilliseconds;
                command.State = CodingCommandState.Backgrounded;
                state.IndexOperation(command);
                break;
            case ExecuteCommandProcessExitedEvent exited:
                command = state.GetOrCreate(exited);
                if (Ended(command))
                    return Rewrite(state, command, context);
                command.CompletedAt = exited.Timestamp;
                command.ExitCode = exited.ExitCode;
                command.CompletionKind = exited.CompletionKind;
                command.DurationMilliseconds = exited.DurationMilliseconds;
                command.StdoutBytes = exited.StdoutBytes;
                command.StderrBytes = exited.StderrBytes;
                command.CombinedOutputBytes = exited.CombinedOutputBytes;
                command.CombinedBytesDiscarded = exited.CombinedBytesDiscarded;
                command.OutputTruncated |= exited.OutputTruncated;
                command.OutputEventsSuppressed |= exited.OutputEventsSuppressed;
                command.DrainTimedOut = exited.OutputDrainTimedOut;
                command.State = StateFor(exited.CompletionKind, exited.ExitCode, status: null);
                break;
            case ToolCallResultEvent result:
                if (result.Name is null && !state.Calls.Contains(result.CallId))
                    return state;
                state.Calls.Remove(result.CallId);
                context.Claim(result.CallId);
                command = ApplyResult(state, result);
                break;
        }

        if (command is not null)
            Write(state, command, context);
        return state;
    }

    private static bool Ended(CodingCommandExecution command) => command.CompletedAt.HasValue && !command.IsActive;

    // An event read again changes nothing, but its row is written again: a turn read again from its start drops the
    // rows it held.
    private static CodingCommandsState Rewrite(CodingCommandsState state, CodingCommandExecution command, ThreadEventContext context)
    {
        if (context.Phase != ThreadEventPhase.Live && command.Row is { } row)
            context.Items.Upsert(command.CommandId, row);
        return state;
    }

    private static void Write(CodingCommandsState state, CodingCommandExecution command, ThreadEventContext context)
    {
        var row = command.CreateRow();
        command.Row = row;
        var key = CodingCommandExecution.KeyOf(row);
        if (key != command.RowKey || context.Phase != ThreadEventPhase.Live)
        {
            command.RowKey = key;
            context.Items.Upsert(command.CommandId, row);
        }
        if (!command.IsActive)
            state.Retire(command);
    }

    // ---------------------------------------------------------------- results

    private static CodingCommandExecution? ApplyResult(CodingCommandsState state, ToolCallResultEvent result)
    {
        var text = result.Result.Text?.TrimStart();
        if (string.IsNullOrWhiteSpace(text) || !text.StartsWith("<execute_command_", StringComparison.Ordinal))
            return null;
        XElement root;
        try
        {
            root = XDocument.Parse(text).Root!;
        }
        catch (Exception exception) when (exception is XmlException or ArgumentException or InvalidOperationException)
        {
            return null;
        }

        return root.Name.LocalName switch
        {
            "execute_command_error" => ApplyError(state, result, root),
            "execute_command_stop" => ApplyStop(state, result, root),
            "execute_command_output" => ApplyOutput(state, result, root),
            "execute_command_background" => ApplyBackgroundList(state, result, root),
            _ => null
        };
    }

    private static CodingCommandExecution ApplyError(CodingCommandsState state, ToolCallResultEvent result, XElement root)
    {
        var operationId = Attr(root, "operation_id");
        var command = state.FindByToolCall(result.CallId) ?? state.GetOrCreateSynthetic(
            operationId ?? $"error-{result.CallId}", result.CallId, Attr(root, "command") ?? ToolName,
            ExecuteCommandCategory.Unknown, Attr(root, "cwd") ?? "");
        if (Ended(command))
            return command;
        command.OperationId = operationId ?? command.OperationId;
        command.CompletedAt = result.Timestamp;
        command.ExitCode = ParseInt(Attr(root, "exit_code"));
        command.CompletionKind = Attr(root, "kind") switch
        {
            "cancelled" => ExecuteCommandCompletionKind.Cancelled,
            "start_failed" => ExecuteCommandCompletionKind.FailedToStart,
            _ => ExecuteCommandCompletionKind.Faulted
        };
        command.State = command.CompletionKind == ExecuteCommandCompletionKind.Cancelled
            ? CodingCommandState.Cancelled
            : CodingCommandState.Failed;
        if (!string.IsNullOrWhiteSpace(root.Value))
        {
            command.Output.Append(CodingCommandOutputStream.Stderr, root.Value.Trim() + "\n", false, false, false);
            command.OutputObserved = true;
        }
        state.IndexOperation(command);
        return command;
    }

    private static CodingCommandExecution ApplyStop(CodingCommandsState state, ToolCallResultEvent result, XElement root)
    {
        var operationId = Attr(root, "operation_id");
        var command = (operationId is null ? null : state.FindByOperation(operationId)) ?? state.GetOrCreateSynthetic(
            operationId ?? $"stop-{result.CallId}", result.CallId, Attr(root, "command") ?? "Stop background command",
            ExecuteCommandCategory.Server, Attr(root, "cwd") ?? "");
        command.IsBackground = true;
        command.OperationId = operationId ?? command.OperationId;
        command.CompletedAt ??= result.Timestamp;
        command.ExitCode = ParseInt(Attr(root, "exit_code"));
        command.CompletionKind = ParseCompletionKind(Attr(root, "completion_kind"));
        command.State = StateFor(command.CompletionKind, command.ExitCode, Attr(root, "status"));
        ApplyOutputHandle(command, root.Element("combined_output"));
        state.IndexOperation(command);
        return command;
    }

    private static CodingCommandExecution ApplyOutput(CodingCommandsState state, ToolCallResultEvent result, XElement root)
    {
        var operationId = Attr(root, "operation_id");
        var command = (operationId is null ? null : state.FindByOperation(operationId)) ?? state.GetOrCreateSynthetic(
            operationId ?? $"output-{result.CallId}", result.CallId, Attr(root, "command") ?? "Read background output",
            ExecuteCommandCategory.Server, Attr(root, "cwd") ?? "");
        command.IsBackground = true;
        command.OperationId = operationId ?? command.OperationId;
        command.ExitCode = ParseInt(Attr(root, "exit_code"));
        command.State = StateFor(command.CompletionKind, command.ExitCode, Attr(root, "status"));
        if (command.State is not CodingCommandState.Backgrounded)
            command.CompletedAt ??= result.Timestamp;
        if (root.Element("combined_output") is { } combined)
        {
            // Each output result is read once: a result replayed for the same call adds nothing.
            if (!string.IsNullOrEmpty(combined.Value) && command.OutputResults.Add(result.CallId))
            {
                command.Output.Append(CodingCommandOutputStream.Stdout, combined.Value, false, false, false);
                command.OutputObserved = true;
            }
            ApplyOutputHandle(command, combined);
        }
        state.IndexOperation(command);
        return command;
    }

    private static CodingCommandExecution ApplyBackgroundList(CodingCommandsState state, ToolCallResultEvent result, XElement root)
    {
        var command = state.GetOrCreateSynthetic(
            $"background-list-{result.CallId}", result.CallId, "List background commands", ExecuteCommandCategory.Server, "");
        if (Ended(command))
            return command;
        command.BaseCommand = "background";
        command.CompletedAt = result.Timestamp;
        command.State = CodingCommandState.Completed;
        var rows = root.Elements("command")
            .Select(static entry => $"{Attr(entry, "status") ?? "unknown"} {Attr(entry, "operation_id") ?? "(unknown)"} {Attr(entry, "command") ?? ""}".TrimEnd())
            .ToArray();
        command.Output.Append(
            CodingCommandOutputStream.Stdout,
            rows.Length == 0 ? "No background commands.\n" : string.Join('\n', rows) + "\n",
            false, false, false);
        command.OutputObserved = true;
        return command;
    }

    private static void ApplyOutputHandle(CodingCommandExecution command, XElement? element)
    {
        if (element is null)
            return;
        command.SetArtifact("combined", Attr(element, "artifact_path"), Attr(element, "content_id"));
        command.SetArtifact("combined-local", Attr(element, "local_path"), null);
    }

    private static CodingCommandState StateFor(ExecuteCommandCompletionKind? completion, int? exitCode, string? status)
    {
        if (string.Equals(status, "running", StringComparison.OrdinalIgnoreCase))
            return CodingCommandState.Backgrounded;
        return completion switch
        {
            ExecuteCommandCompletionKind.Completed when exitCode is 0 => CodingCommandState.Completed,
            ExecuteCommandCompletionKind.Completed => CodingCommandState.Failed,
            ExecuteCommandCompletionKind.TimedOut => CodingCommandState.TimedOut,
            ExecuteCommandCompletionKind.Cancelled or ExecuteCommandCompletionKind.Stopped => CodingCommandState.Cancelled,
            ExecuteCommandCompletionKind.FailedToStart or ExecuteCommandCompletionKind.Faulted => CodingCommandState.Failed,
            _ when string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase) => CodingCommandState.Completed,
            _ when string.Equals(status, "stopped", StringComparison.OrdinalIgnoreCase) => CodingCommandState.Cancelled,
            _ => CodingCommandState.Exited
        };
    }

    private static ExecuteCommandCompletionKind? ParseCompletionKind(string? value)
        => Enum.TryParse<ExecuteCommandCompletionKind>(value, ignoreCase: true, out var kind) ? kind : null;

    private static int? ParseInt(string? value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

    private static string? Attr(XElement element, string name) => element.Attribute(name)?.Value;
}

/// <summary>The commands <see cref="CodingCommands"/> has seen, for pages and status.</summary>
public sealed class CodingCommandsState
{
    // Commands that ended are kept for the pages, the oldest dropped past this many.
    internal const int MaxEndedCommands = 256;

    private readonly Dictionary<string, CodingCommandExecution> _byCommandId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _commandIdByToolCallId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _commandIdByOperationId = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _ended = new();
    private readonly Dictionary<string, LinkedListNode<string>> _endedNodes = new(StringComparer.Ordinal);

    internal CodingCommandsState()
    {
    }

    /// <summary>ExecuteCommand calls started and not yet answered.</summary>
    internal HashSet<string> Calls { get; } = new(StringComparer.Ordinal);

    /// <summary>Every command kept, as its latest row, newest first.</summary>
    public IReadOnlyList<CodingCommandRow> Commands
        => _byCommandId.Values.Where(static command => command.Row is not null)
            .Select(static command => command.Row!)
            .OrderByDescending(static row => row.StartedAt ?? row.CompletedAt)
            .ToArray();

    /// <summary>Commands running in the foreground.</summary>
    public IReadOnlyList<CodingCommandRow> ActiveForeground
        => Commands.Where(static row => row.State == CodingCommandState.Running && !row.IsBackground).ToArray();

    /// <summary>Commands running in the background.</summary>
    public IReadOnlyList<CodingCommandRow> ActiveBackground
        => Commands.Where(static row => row.IsActive && (row.IsBackground || row.State == CodingCommandState.Backgrounded))
            .OrderByDescending(static row => row.BackgroundedAt ?? row.StartedAt)
            .ToArray();

    /// <summary>The ten commands that ended last.</summary>
    public IReadOnlyList<CodingCommandRow> RecentCompleted
        => Commands.Where(static row => !row.IsActive).OrderByDescending(static row => row.CompletedAt).Take(10).ToArray();

    /// <summary>The command with id <paramref name="commandId"/>, as its latest row.</summary>
    public CodingCommandRow? Find(string commandId)
        => _byCommandId.TryGetValue(commandId, out var command) ? command.Row : null;

    internal CodingCommandExecution GetOrCreate(AgentCommandEvent evt)
    {
        if (!_byCommandId.TryGetValue(evt.CommandId, out var command))
        {
            command = new CodingCommandExecution(evt.CommandId, evt.ToolCallId);
            _byCommandId[evt.CommandId] = command;
        }
        command.ApplyBase(evt);
        _commandIdByToolCallId[evt.ToolCallId] = evt.CommandId;
        IndexOperation(command);
        return command;
    }

    internal CodingCommandExecution GetOrCreateSynthetic(
        string commandId,
        string toolCallId,
        string commandLine,
        ExecuteCommandCategory category,
        string workingDirectory)
    {
        if (!_byCommandId.TryGetValue(commandId, out var command))
        {
            command = new CodingCommandExecution(commandId, toolCallId)
            {
                Command = commandLine,
                BaseCommand = BaseCommandOf(commandLine),
                Category = category,
                WorkingDirectory = workingDirectory
            };
            _byCommandId[commandId] = command;
        }
        _commandIdByToolCallId[toolCallId] = commandId;
        return command;
    }

    internal CodingCommandExecution? Find(AgentCommandEvent evt)
        => _byCommandId.TryGetValue(evt.CommandId, out var command) ? command : FindByToolCall(evt.ToolCallId);

    internal CodingCommandExecution? FindByToolCall(string toolCallId)
        => _commandIdByToolCallId.TryGetValue(toolCallId, out var id) && _byCommandId.TryGetValue(id, out var command)
            ? command
            : null;

    internal CodingCommandExecution? FindByOperation(string operationId)
        => _commandIdByOperationId.TryGetValue(operationId, out var id) && _byCommandId.TryGetValue(id, out var command)
            ? command
            : null;

    internal void IndexOperation(CodingCommandExecution command)
    {
        if (command.OperationId is not null)
            _commandIdByOperationId[command.OperationId] = command.CommandId;
    }

    // Notes that a command ended, and drops the commands that ended longest ago past the bound.
    internal void Retire(CodingCommandExecution command)
    {
        if (_endedNodes.ContainsKey(command.CommandId))
            return;
        _endedNodes[command.CommandId] = _ended.AddLast(command.CommandId);
        while (_ended.Count > MaxEndedCommands)
        {
            var oldest = _ended.First!.Value;
            _ended.RemoveFirst();
            _endedNodes.Remove(oldest);
            if (!_byCommandId.Remove(oldest, out var dropped))
                continue;
            if (_commandIdByToolCallId.TryGetValue(dropped.ToolCallId, out var byCall) && byCall == oldest)
                _commandIdByToolCallId.Remove(dropped.ToolCallId);
            if (dropped.OperationId is { } operation &&
                _commandIdByOperationId.TryGetValue(operation, out var byOperation) && byOperation == oldest)
                _commandIdByOperationId.Remove(operation);
        }
    }

    private static string BaseCommandOf(string command)
    {
        var trimmed = command.TrimStart();
        var end = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
        return end <= 0 ? trimmed : trimmed[..end];
    }
}
