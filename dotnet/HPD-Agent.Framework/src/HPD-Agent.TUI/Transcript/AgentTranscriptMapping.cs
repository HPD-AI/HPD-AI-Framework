using System.Text;
using HPD.TUI.Components;
using HPD.TUI.Markdown;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI;

/// <summary>
/// Writes an <see cref="AgentThread"/>'s events into a <see cref="TranscriptModel"/>: user messages as text, assistant
/// messages and reasoning as streaming Markdown, and one entry per tool call updated in place. Entries are keyed by
/// message and call id, so events read again after a reconnect do not add entries. Dispose to detach.
/// </summary>
/// <remarks>
/// Hidden messages are skipped. Subagent events are indented by their depth. A compaction of the thread replaces the
/// transcript's history with a notice, and showing another thread starts a new history epoch.
/// </remarks>
public sealed class AgentTranscriptMapping : IDisposable
{
    private const string UserPrefix = "› ";
    private const string UserIndent = "  ";

    private readonly AgentThread _thread;
    private readonly TranscriptModel _transcript;
    private readonly AgentTranscriptOptions _options;
    private readonly IDisposable _events;
    private readonly Dictionary<string, MessageState> _messages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolState> _tools = new(StringComparer.Ordinal);
    private readonly HashSet<string> _users = new(StringComparer.Ordinal);
    private IDisposable? _update;
    private bool _disposed;

    internal AgentTranscriptMapping(AgentThread thread, TranscriptModel transcript, AgentTranscriptOptions options)
    {
        _thread = thread;
        _transcript = transcript;
        _options = options;
        _events = thread.On<AgentEvent>(Apply);
        thread.BatchStarting += OnBatchStarting;
        thread.BatchEnded += OnBatchEnded;
        thread.Switched += OnSwitched;
    }

    /// <summary>The transcript written to.</summary>
    public TranscriptModel Transcript => _transcript;

    /// <summary>Stops writing to the transcript. Entries already written stay.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _events.Dispose();
        _thread.BatchStarting -= OnBatchStarting;
        _thread.BatchEnded -= OnBatchEnded;
        _thread.Switched -= OnSwitched;
        OnBatchEnded();
    }

    private void OnBatchStarting()
    {
        if (!_disposed)
            _update ??= _transcript.BeginUpdate();
    }

    private void OnBatchEnded()
    {
        var update = _update;
        _update = null;
        update?.Dispose();
    }

    private void OnSwitched()
    {
        Forget();
        _transcript.ClearAll();
    }

    private void Forget()
    {
        _messages.Clear();
        _tools.Clear();
        _users.Clear();
    }

    private void Apply(AgentEvent evt, AgentEventContext context)
    {
        switch (evt)
        {
            case UserMessageEvent user:
                AddUser(user.MessageId, user.Text, context.Depth);
                break;
            case TextMessageStartEvent start:
                StartText(start, context);
                break;
            case TextDeltaEvent delta:
                Append(delta.MessageId, delta.Text, delta.ThreadSequenceNumber > 0, reasoning: false, context);
                break;
            case TextMessageEndEvent end:
                End(end.MessageId, reasoning: false);
                break;
            case ReasoningMessageStartEvent start:
                StartMessage(start.MessageId, reasoning: true, hidden: !_options.ShowReasoning, context);
                break;
            case ReasoningDeltaEvent delta:
                Append(delta.MessageId, delta.Text, delta.ThreadSequenceNumber > 0, reasoning: true, context);
                break;
            case ReasoningMessageEndEvent end:
                End(end.MessageId, reasoning: true);
                break;
            case ToolCallStartEvent start:
                UpdateTool(start.CallId, start.Name, context, tool => tool);
                break;
            case ToolCallArgsEvent args:
                UpdateTool(args.CallId, null, context, tool => tool with { Arguments = ToolCallArguments.Parse(args.ArgsJson) });
                break;
            case ToolCallEndEvent end:
                UpdateTool(end.CallId, end.Name, context, tool => tool.Arguments.IsValidJson || string.IsNullOrWhiteSpace(end.ArgsJson)
                    ? tool
                    : tool with { Arguments = ToolCallArguments.Parse(end.ArgsJson) });
                break;
            case ToolCallResultEvent result:
                UpdateTool(result.CallId, result.Name, context, tool => tool with
                {
                    Status = result.IsError ? ToolCallStatus.Failed : ToolCallStatus.Completed,
                    Result = result.Result
                });
                break;
            case ThreadExecutionFinishedEvent finished:
                Finish(finished, context.Thread);
                break;
            case ThreadHistoryCompactionCheckpointEvent compaction when context.Depth == 0:
                Compact(compaction);
                break;
        }
    }

    private void AddUser(string messageId, string text, int depth)
    {
        if (!_users.Add(messageId) || string.IsNullOrEmpty(text))
            return;
        var key = $"user:{messageId}";
        _transcript.FinalizeLive(key, new TranscriptEntry(
            $"user-{messageId}",
            new TextCell(TranscriptRendering.Prefix(new Text(text), UserPrefix, UserIndent)),
            key,
            Depth: depth));
    }

    private void StartText(TextMessageStartEvent start, AgentEventContext context)
    {
        if (string.Equals(start.Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            if (!_messages.ContainsKey(start.MessageId) && !_users.Contains(start.MessageId))
                _messages[start.MessageId] = new MessageState(start.MessageId, MessageKind.User, context.Thread, context.Depth);
            return;
        }
        StartMessage(start.MessageId, reasoning: false, hidden: start.Visibility == AgentMessageVisibility.Hidden, context);
    }

    private MessageState? StartMessage(string messageId, bool reasoning, bool hidden, AgentEventContext context)
    {
        if (_messages.TryGetValue(Slot(messageId, reasoning), out var existing))
            return existing;
        var state = new MessageState(
            messageId,
            hidden ? MessageKind.Hidden : reasoning ? MessageKind.Reasoning : MessageKind.Assistant,
            context.Thread,
            context.Depth);
        _messages[Slot(messageId, reasoning)] = state;
        if (state.Kind is MessageKind.Hidden)
            return state;
        state.Stream = new MarkdownStream(messageId, _options.Markdown);
        _transcript.UpsertLive(Entry(state));
        return state;
    }

    private void Append(string messageId, string text, bool committed, bool reasoning, AgentEventContext context)
    {
        // A delta whose start was not read (the thread was observed live from mid-message) starts the message.
        var state = _messages.TryGetValue(Slot(messageId, reasoning), out var known)
            ? known
            : StartMessage(messageId, reasoning, hidden: reasoning && !_options.ShowReasoning, context);
        if (state is null || state.Kind == MessageKind.Hidden || text.Length == 0)
            return;

        if (committed && state.HasUncommitted)
        {
            // The stored text after live chunks read before a reconnect: the stored text is the message whole.
            state.HasUncommitted = false;
            var shown = state.Text.ToString();
            if (text.StartsWith(shown, StringComparison.Ordinal) && state.Stream is { State: MarkdownMessageState.Streaming })
            {
                AppendToStream(state, text[shown.Length..]);
                return;
            }
            Replace(state, text);
            return;
        }

        if (!committed)
            state.HasUncommitted = true;
        AppendToStream(state, text);
    }

    private static void AppendToStream(MessageState state, string text)
    {
        if (text.Length == 0)
            return;
        state.Text.Append(text);
        if (state.Kind == MessageKind.User)
            return;
        if (state.Stream is { State: MarkdownMessageState.Streaming } stream)
            stream.Append(text);
    }

    private void Replace(MessageState state, string text)
    {
        state.Text.Clear().Append(text);
        if (state.Kind == MessageKind.User)
            return;
        var final = state.Final;
        state.Stream = new MarkdownStream(state.Id, _options.Markdown);
        state.Stream.Append(text);
        if (final)
        {
            state.Stream.Complete();
            _transcript.FinalizeLive(state.Key, Entry(state));
        }
        else
        {
            _transcript.UpsertLive(Entry(state));
        }
    }

    // Reasoning and the text after it may share a message id; they are separate entries.
    private static string Slot(string messageId, bool reasoning) => reasoning ? "reasoning\n" + messageId : messageId;

    private void End(string messageId, bool reasoning)
    {
        if (!_messages.TryGetValue(Slot(messageId, reasoning), out var state) || state.Final)
            return;
        state.Final = true;
        switch (state.Kind)
        {
            case MessageKind.Hidden:
                return;
            case MessageKind.User:
                AddUser(messageId, state.Text.ToString(), state.Depth);
                return;
        }
        if (state.Stream is { State: MarkdownMessageState.Streaming } stream)
            stream.Complete();
        _transcript.FinalizeLive(state.Key, Entry(state));
    }

    private void Finish(ThreadExecutionFinishedEvent finished, ThreadKey thread)
    {
        foreach (var state in _messages.Values.Where(state => !state.Final && state.Thread == thread).ToArray())
        {
            state.Final = true;
            if (state.Kind is MessageKind.Hidden or MessageKind.User || state.Stream is not { } stream)
                continue;
            if (stream.State == MarkdownMessageState.Streaming)
            {
                switch (finished.Outcome)
                {
                    case ThreadExecutionOutcome.Cancelled:
                        stream.Cancel();
                        break;
                    case ThreadExecutionOutcome.Failed:
                        stream.Fail(finished.Error?.Message);
                        break;
                    default:
                        stream.Interrupt();
                        break;
                }
            }
            _transcript.FinalizeLive(state.Key, Entry(state));
        }

        var status = finished.Outcome switch
        {
            ThreadExecutionOutcome.Cancelled => ToolCallStatus.Cancelled,
            ThreadExecutionOutcome.Failed => ToolCallStatus.Failed,
            _ => ToolCallStatus.Completed
        };
        foreach (var tool in _tools.Values.Where(tool => tool.Info.Status == ToolCallStatus.Running && tool.Thread == thread).ToArray())
            Show(tool, tool.Info with { Status = status });
    }

    private void UpdateTool(string callId, string? name, AgentEventContext context, Func<ToolCallInfo, ToolCallInfo> change)
    {
        if (!_tools.TryGetValue(callId, out var tool))
        {
            tool = new ToolState(
                new ToolCallInfo(callId, name ?? "tool", ToolCallArguments.Empty, ToolCallStatus.Running, null),
                context.Thread,
                context.Depth);
            _tools[callId] = tool;
        }
        var info = change(tool.Info);
        if (!string.IsNullOrWhiteSpace(name) && info.Name != name)
            info = info with { Name = name };
        if (tool.Shown && info == tool.Info)
            return;
        Show(tool, info);
    }

    private void Show(ToolState tool, ToolCallInfo info)
    {
        tool.Info = info;
        var cell = _options.ToolCell is { } create ? create(info) : new ToolCallCell(info);
        var key = $"tool:{info.CallId}";
        if (cell is null)
        {
            if (tool.Shown)
                _transcript.RemoveWhere(entry => entry.Key == key);
            tool.Shown = false;
            return;
        }
        var entry = new TranscriptEntry($"tool-{info.CallId}", cell, key, tool.Depth);
        if (info.Status == ToolCallStatus.Running)
            _transcript.UpsertLive(entry);
        else
            _transcript.FinalizeLive(key, entry);
        tool.Shown = true;
    }

    private void Compact(ThreadHistoryCompactionCheckpointEvent compaction)
    {
        Forget();
        var count = compaction.CompactedMessageIds.Count;
        _transcript.ReplaceHistoryWith(new TranscriptEntry(
            $"compaction-{compaction.CompactionId}",
            new NoticeCell(count == 1 ? "History compacted (1 message)" : $"History compacted ({count} messages)")));
    }

    private TranscriptEntry Entry(MessageState state)
        => new(
            state.EntryId,
            new MarkdownCell(state.Stream!, state.Kind == MessageKind.Reasoning ? _options.ReasoningTitle : null),
            state.Key,
            state.Depth);

    private enum MessageKind
    {
        User,
        Assistant,
        Reasoning,
        Hidden
    }

    private sealed class MessageState(string id, MessageKind kind, ThreadKey thread, int depth)
    {
        public string Id { get; } = id;
        public MessageKind Kind { get; } = kind;
        public ThreadKey Thread { get; } = thread;
        public int Depth { get; } = depth;
        public string Key { get; } = $"{(kind == MessageKind.Reasoning ? "reasoning" : "assistant")}:{id}";
        public string EntryId { get; } = $"{(kind == MessageKind.Reasoning ? "reasoning" : "assistant")}-{id}";
        public StringBuilder Text { get; } = new();
        public MarkdownStream? Stream { get; set; }
        public bool HasUncommitted { get; set; }
        public bool Final { get; set; }
    }

    private sealed class ToolState(ToolCallInfo info, ThreadKey thread, int depth)
    {
        public ToolCallInfo Info { get; set; } = info;
        public ThreadKey Thread { get; } = thread;
        public int Depth { get; } = depth;
        public bool Shown { get; set; }
    }
}
