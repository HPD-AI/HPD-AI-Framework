using System.Text;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Data;
using HPD.Events;
using Microsoft.Extensions.AI;

namespace HPD.Agent.TUI.Threads;

/// <summary>Where a message sits in a <see cref="ThreadProjection"/>.</summary>
public enum MessagePlacement
{
    /// <summary>In the transcript: user input, and assistant output outside a turn.</summary>
    Transcript,

    /// <summary>A draft inside a turn's work; the turn's last draft is promoted to <see cref="Final"/> when it finishes.</summary>
    Work,

    /// <summary>The reply that finished a turn, promoted out of its work.</summary>
    Final,

    /// <summary>Sent from this client and not yet confirmed by the runtime.</summary>
    Optimistic
}

/// <summary>What a message is doing.</summary>
public enum MessageStatus
{
    /// <summary>Text is arriving.</summary>
    Streaming,

    /// <summary>Waiting for the model to write.</summary>
    Thinking,

    /// <summary>A tool call the message made is running.</summary>
    Executing,

    /// <summary>Done.</summary>
    Complete
}

/// <summary>
/// One message of a thread. The projection owns it and changes it in place on its dispatcher; read it there.
/// </summary>
public sealed class ThreadMessage
{
    private readonly StringBuilder _text = new();
    private string? _textCache = string.Empty;
    private readonly List<AIContent> _contents = [];
    private readonly List<ToolCall> _toolCalls = [];

    internal ThreadMessage(string id, string role)
    {
        Id = id;
        Role = role;
    }

    /// <summary>The message id.</summary>
    public string Id { get; internal set; }

    /// <summary>The role: user, assistant, system or tool.</summary>
    public string Role { get; internal set; }

    /// <summary>The message's text so far.</summary>
    public string Text => _textCache ??= _text.ToString();

    /// <summary>The length of <see cref="Text"/>, without building it.</summary>
    public int TextLength => _text.Length;

    /// <summary>Reasoning carried inside the message (from history), if any.</summary>
    public string? Reasoning { get; internal set; }

    /// <summary>Content other than text: images, files, data. Text is in <see cref="Text"/>.</summary>
    public IReadOnlyList<AIContent> Contents => _contents;

    /// <summary>Application data carried with the message.</summary>
    public AdditionalPropertiesDictionary? AdditionalProperties { get; internal set; }

    /// <summary>Where the message came from.</summary>
    public AgentMessageSource Source { get; internal set; }

    /// <summary>Who sees the message.</summary>
    public AgentMessageVisibility Visibility { get; internal set; }

    /// <summary>Whether the message is kept in history.</summary>
    public AgentMessagePersistence Persistence { get; internal set; }

    /// <summary>Whether text is still arriving.</summary>
    public bool IsStreaming { get; internal set; }

    /// <summary>Whether the model is still thinking before writing.</summary>
    public bool IsThinking { get; internal set; }

    /// <summary>Whether the message stopped streaming because its turn or execution was stopped or failed, not because it ended.</summary>
    public bool WasCutOff { get; internal set; }

    /// <summary>When the message was created.</summary>
    public DateTimeOffset Timestamp { get; internal set; }

    /// <summary>The tool calls the message made.</summary>
    public IReadOnlyList<ToolCall> ToolCalls => _toolCalls;

    /// <summary>The author's display name, when one was given.</summary>
    public string? AuthorName { get; internal set; }

    /// <summary>The id the sending client gave its input, when known.</summary>
    public string? ClientInputId { get; internal set; }

    /// <summary>The turn the message belongs to, if any.</summary>
    public string? TurnId { get; internal set; }

    /// <summary>The execution the message belongs to, if known.</summary>
    public string? ExecutionId { get; internal set; }

    /// <summary>The journal sequence number of the event that started the message; null for live-only events.</summary>
    public long? SequenceNumber { get; internal set; }

    /// <summary>Where the message sits.</summary>
    public MessagePlacement Placement { get; internal set; }

    /// <summary>What the message is doing.</summary>
    public MessageStatus Status => IsThinking
        ? MessageStatus.Thinking
        : IsStreaming
            ? MessageStatus.Streaming
            : _toolCalls.Any(static tool => tool.IsActive) ? MessageStatus.Executing : MessageStatus.Complete;

    internal bool HasUncommittedText { get; set; }

    internal void AppendText(string text)
    {
        if (text.Length == 0)
            return;
        _text.Append(text);
        _textCache = null;
    }

    internal void SetText(string text)
    {
        _text.Clear().Append(text);
        _textCache = text;
    }

    internal bool TextEndsWith(string text)
    {
        if (text.Length > _text.Length)
            return false;
        var offset = _text.Length - text.Length;
        for (var index = 0; index < text.Length; index++)
        {
            if (_text[offset + index] != text[index])
                return false;
        }
        return true;
    }

    internal void AddContent(AIContent content) => _contents.Add(content);

    internal void SetContents(IEnumerable<AIContent> contents)
    {
        _contents.Clear();
        _contents.AddRange(contents);
    }

    internal void PutToolCall(ToolCall tool)
    {
        var index = _toolCalls.FindIndex(candidate => candidate.CallId == tool.CallId);
        if (index >= 0)
            _toolCalls[index] = tool;
        else
            _toolCalls.Add(tool);
    }

    /// <summary>A copy that later changes do not reach.</summary>
    public ThreadMessage Clone()
    {
        var copy = new ThreadMessage(Id, Role)
        {
            Reasoning = Reasoning,
            AdditionalProperties = AdditionalProperties,
            Source = Source,
            Visibility = Visibility,
            Persistence = Persistence,
            IsStreaming = IsStreaming,
            IsThinking = IsThinking,
            WasCutOff = WasCutOff,
            Timestamp = Timestamp,
            AuthorName = AuthorName,
            ClientInputId = ClientInputId,
            TurnId = TurnId,
            ExecutionId = ExecutionId,
            SequenceNumber = SequenceNumber,
            Placement = Placement,
            HasUncommittedText = HasUncommittedText
        };
        copy.SetText(Text);
        copy._contents.AddRange(_contents);
        copy._toolCalls.AddRange(_toolCalls);
        return copy;
    }
}

/// <summary>Where a tool call is.</summary>
public enum ToolCallStatus
{
    /// <summary>The call started; its arguments have not arrived.</summary>
    Pending,

    /// <summary>The arguments arrived and the call runs.</summary>
    Executing,

    /// <summary>The call returned a result.</summary>
    Completed,

    /// <summary>The function threw, or its arguments were not valid JSON.</summary>
    Failed,

    /// <summary>The run ended (stopped, or failed elsewhere) before this call finished.</summary>
    Cancelled
}

/// <summary>One tool call. The projection shares one instance between its work part, its message and the active tools.</summary>
public sealed class ToolCall
{
    internal ToolCall(string callId, string name, string messageId)
    {
        CallId = callId;
        Name = name;
        MessageId = messageId;
    }

    /// <summary>The call id.</summary>
    public string CallId { get; }

    /// <summary>The tool's name.</summary>
    public string Name { get; internal set; }

    /// <summary>The assistant message that made the call.</summary>
    public string MessageId { get; }

    /// <summary>Where the call is.</summary>
    public ToolCallStatus Status { get; internal set; }

    /// <summary>When the call started.</summary>
    public DateTimeOffset StartTime { get; internal set; }

    /// <summary>When the call ended; null while it runs.</summary>
    public DateTimeOffset? EndTime { get; internal set; }

    /// <summary>The call's arguments; empty until they arrive.</summary>
    public ToolCallArguments Arguments { get; internal set; } = ToolCallArguments.Empty;

    /// <summary>The result, once the call returned.</summary>
    public ToolResultPayload? Result { get; internal set; }

    /// <summary>The result as text: its text, else its JSON, else its content as JSON.</summary>
    public string? ResultText { get; internal set; }

    /// <summary>Why the call failed.</summary>
    public string? Error { get; internal set; }

    /// <summary>The toolkit the tool belongs to, if any.</summary>
    public string? ToolHarnessName { get; internal set; }

    /// <summary>What kind of tool was called.</summary>
    public ToolCallType? CallType { get; internal set; }

    /// <summary>The turn the call belongs to.</summary>
    public string? TurnId { get; internal set; }

    /// <summary>The execution the call belongs to.</summary>
    public string? ExecutionId { get; internal set; }

    /// <summary>The journal sequence number of the call's start event.</summary>
    public long? SequenceNumber { get; internal set; }

    /// <summary>What groups calls of one kind: the toolkit, else the call type, else the name.</summary>
    public string GroupKey { get; internal set; } = string.Empty;

    /// <summary>
    /// The key of the extension that claimed the call (<see cref="ThreadEventContext.Claim"/>) and shows it with its own
    /// rows; null when no extension did. A claimed call stays in the projection, but views leave it out.
    /// </summary>
    public string? ClaimedBy { get; internal set; }

    /// <summary>Whether an extension claimed the call.</summary>
    public bool IsClaimed => ClaimedBy is not null;

    /// <summary>Whether the call is still running.</summary>
    public bool IsActive => Status is ToolCallStatus.Pending or ToolCallStatus.Executing;

    /// <summary>How long the call took; null until it ended.</summary>
    public TimeSpan? Duration => EndTime is { } end ? end - StartTime : null;

    /// <summary>A copy that later changes do not reach, for views that keep what they showed.</summary>
    public ToolCall Clone() => (ToolCall)MemberwiseClone();
}

/// <summary>Where a turn's work is.</summary>
public enum ThreadWorkStatus
{
    /// <summary>The turn runs.</summary>
    Working,

    /// <summary>The turn finished.</summary>
    Worked,

    /// <summary>The turn failed.</summary>
    Failed,

    /// <summary>The turn was stopped.</summary>
    Cancelled
}

/// <summary>What a work part is.</summary>
public enum ThreadWorkPartKind
{
    /// <summary>A <see cref="ThreadReasoningPart"/>.</summary>
    Reasoning,

    /// <summary>A <see cref="ThreadAssistantDraftPart"/>.</summary>
    AssistantDraft,

    /// <summary>A <see cref="ThreadToolPart"/>.</summary>
    Tool,

    /// <summary>A <see cref="ThreadToolGroupPart"/>, made by <see cref="ThreadToolGroups.Group"/>.</summary>
    ToolGroup,

    /// <summary>A <see cref="ThreadProgressPart"/>.</summary>
    Progress,

    /// <summary>A <see cref="ThreadHookPart"/>.</summary>
    Hook,

    /// <summary>A <see cref="ThreadWarningPart"/>.</summary>
    Warning,

    /// <summary>A <see cref="ThreadExtensionPart"/>.</summary>
    Extension
}

/// <summary>One piece of a turn's work.</summary>
public abstract class ThreadWorkPart
{
    private protected ThreadWorkPart(string id) => Id = id;

    /// <summary>The part's id, stable while the turn runs.</summary>
    public string Id { get; }

    /// <summary>What the part is.</summary>
    public abstract ThreadWorkPartKind Kind { get; }
}

/// <summary>Reasoning the model streamed.</summary>
public sealed class ThreadReasoningPart : ThreadWorkPart
{
    private readonly StringBuilder _text = new();
    private string? _textCache = string.Empty;

    internal ThreadReasoningPart(string id, string messageId) : base(id) => MessageId = messageId;

    /// <inheritdoc />
    public override ThreadWorkPartKind Kind => ThreadWorkPartKind.Reasoning;

    /// <summary>The message the reasoning belongs to.</summary>
    public string MessageId { get; }

    /// <summary>The reasoning so far.</summary>
    public string Text => _textCache ??= _text.ToString();

    /// <summary>Whether reasoning is still arriving.</summary>
    public bool IsStreaming { get; internal set; }

    /// <summary>The message turn of the latest reasoning event, if any.</summary>
    public string? TurnId { get; internal set; }

    /// <summary>The journal sequence number of the latest reasoning event.</summary>
    public long? SequenceNumber { get; internal set; }

    internal bool HasUncommittedText { get; set; }

    internal void AppendText(string text)
    {
        if (text.Length == 0)
            return;
        _text.Append(text);
        _textCache = null;
    }

    internal void SetText(string text)
    {
        _text.Clear().Append(text);
        _textCache = text;
    }
}

/// <summary>An assistant message written during a turn.</summary>
public sealed class ThreadAssistantDraftPart : ThreadWorkPart
{
    internal ThreadAssistantDraftPart(string id, ThreadMessage message) : base(id) => Message = message;

    /// <inheritdoc />
    public override ThreadWorkPartKind Kind => ThreadWorkPartKind.AssistantDraft;

    /// <summary>The message.</summary>
    public ThreadMessage Message { get; }
}

/// <summary>One tool call.</summary>
public sealed class ThreadToolPart : ThreadWorkPart
{
    internal ThreadToolPart(string id, ToolCall tool) : base(id) => Tool = tool;

    /// <inheritdoc />
    public override ThreadWorkPartKind Kind => ThreadWorkPartKind.Tool;

    /// <summary>The call.</summary>
    public ToolCall Tool { get; }
}

/// <summary>A run of consecutive tool calls shown as one, made by <see cref="ThreadToolGroups.Group"/>.</summary>
public sealed class ThreadToolGroupPart : ThreadWorkPart
{
    internal ThreadToolGroupPart(ThreadToolGroup group) : base(group.Id) => Group = group;

    /// <inheritdoc />
    public override ThreadWorkPartKind Kind => ThreadWorkPartKind.ToolGroup;

    /// <summary>The group.</summary>
    public ThreadToolGroup Group { get; }
}

/// <summary>Progress reported during a turn.</summary>
public sealed class ThreadProgressPart : ThreadWorkPart
{
    /// <summary>Creates a progress part.</summary>
    public ThreadProgressPart(string id, string label, AgentEvent? @event = null) : base(id)
    {
        Label = label;
        Event = @event;
    }

    /// <inheritdoc />
    public override ThreadWorkPartKind Kind => ThreadWorkPartKind.Progress;

    /// <summary>What is happening.</summary>
    public string Label { get; }

    /// <summary>The event that reported it.</summary>
    public AgentEvent? Event { get; }
}

/// <summary>A hook that ran during a turn.</summary>
public sealed class ThreadHookPart : ThreadWorkPart
{
    /// <summary>Creates a hook part.</summary>
    public ThreadHookPart(string id, string label, AgentEvent? @event = null) : base(id)
    {
        Label = label;
        Event = @event;
    }

    /// <inheritdoc />
    public override ThreadWorkPartKind Kind => ThreadWorkPartKind.Hook;

    /// <summary>What the hook did.</summary>
    public string Label { get; }

    /// <summary>The event that reported it.</summary>
    public AgentEvent? Event { get; }
}

/// <summary>A warning raised during a turn.</summary>
public sealed class ThreadWarningPart : ThreadWorkPart
{
    /// <summary>Creates a warning part.</summary>
    public ThreadWarningPart(string id, string message, AgentEvent? @event = null) : base(id)
    {
        Message = message;
        Event = @event;
    }

    /// <inheritdoc />
    public override ThreadWorkPartKind Kind => ThreadWorkPartKind.Warning;

    /// <summary>The warning.</summary>
    public string Message { get; }

    /// <summary>The event that raised it.</summary>
    public AgentEvent? Event { get; }
}

/// <summary>A row an extension wrote during a turn (<see cref="ThreadExtensionItems"/>).</summary>
public sealed class ThreadExtensionPart : ThreadWorkPart
{
    internal ThreadExtensionPart(ThreadExtensionRow row) : base(row.ItemId) => Row = row;

    /// <inheritdoc />
    public override ThreadWorkPartKind Kind => ThreadWorkPartKind.Extension;

    /// <summary>The row.</summary>
    public ThreadExtensionRow Row { get; }
}

/// <summary>
/// A row an extension keeps in a projection, written with <see cref="ThreadExtensionItems.Upsert"/>. The projection
/// owns it and changes it in place on its dispatcher.
/// </summary>
public sealed class ThreadExtensionRow
{
    internal ThreadExtensionRow(string extensionKey, string id, object payload, ThreadKey? thread, int depth, string? turnId,
        string? executionId)
    {
        ExtensionKey = extensionKey;
        Id = id;
        Payload = payload;
        Thread = thread;
        Depth = depth;
        TurnId = turnId;
        ExecutionId = executionId;
    }

    /// <summary>The id the extension gave the row; unique for the extension.</summary>
    public string Id { get; }

    /// <summary>The key of the extension that wrote the row.</summary>
    public string ExtensionKey { get; }

    /// <summary>The id of the row's timeline item or work part: <c>extension:{key length}:{key}:{id}</c>, so no two extensions' ids meet.</summary>
    public string ItemId => ItemIdOf(ExtensionKey, Id);

    /// <summary>What the row shows, as last written.</summary>
    public object Payload { get; internal set; }

    /// <summary>Counts the writes to the row: it grows each time the payload is written again.</summary>
    public long Version { get; internal set; }

    /// <summary>The thread whose event wrote the row first, when known.</summary>
    public ThreadKey? Thread { get; }

    /// <summary>0 for the projection's own thread, plus one for each subagent level beneath it.</summary>
    public int Depth { get; }

    /// <summary>The turn running when the row was added, if any.</summary>
    public string? TurnId { get; }

    /// <summary>The execution running when the row was added, if any.</summary>
    public string? ExecutionId { get; }

    internal ThreadWorkGroup? Work { get; set; }

    internal ThreadWorkPart? Part { get; set; }

    internal ThreadTimelineItem? Item { get; set; }

    internal static string ItemIdOf(string extensionKey, string id) => $"extension:{extensionKey.Length}:{extensionKey}:{id}";
}

/// <summary>Where a tool group is.</summary>
public enum ThreadToolGroupStatus
{
    /// <summary>A call still runs.</summary>
    Active,

    /// <summary>Every call returned.</summary>
    Completed,

    /// <summary>A call failed.</summary>
    Failed,

    /// <summary>The run was stopped before a call finished.</summary>
    Cancelled
}

/// <summary>A run of consecutive tool calls.</summary>
/// <param name="Id">The group's id, from its first call; it does not change while the run grows.</param>
/// <param name="Label">"Using 3 tools", "Used 3 tools" or "Stopped · 3 tools".</param>
/// <param name="Summary">The tools' names in the order first called, repeats counted: "multiply ×2, add".</param>
/// <param name="Status">Where the group is.</param>
/// <param name="Tools">The calls, in order.</param>
/// <param name="OpenByDefault">Whether a view shows the calls open: when one failed.</param>
public sealed record ThreadToolGroup(
    string Id,
    string Label,
    string Summary,
    ThreadToolGroupStatus Status,
    IReadOnlyList<ToolCall> Tools,
    bool OpenByDefault);

/// <summary>One turn's work: its reasoning, drafts and tool calls.</summary>
public sealed class ThreadWorkGroup
{
    internal readonly List<ThreadWorkPart> PartList = [];

    internal ThreadWorkGroup(string id) => Id = id;

    /// <summary>The group's id: <c>turn:{turnId}</c>, <c>execution:{executionId}</c> or <c>work:current</c>.</summary>
    public string Id { get; }

    /// <summary>The turn.</summary>
    public string? TurnId { get; internal set; }

    /// <summary>The execution.</summary>
    public string? ExecutionId { get; internal set; }

    /// <summary>Where the work is.</summary>
    public ThreadWorkStatus Status { get; internal set; }

    /// <summary>The agent's name, or "Work".</summary>
    public string Label { get; internal set; } = "Work";

    /// <summary>Whether a view shows the work open: while it runs. It collapses when the turn finishes.</summary>
    public bool OpenByDefault { get; internal set; } = true;

    /// <summary>The parts, in order.</summary>
    public IReadOnlyList<ThreadWorkPart> Parts => PartList;

    /// <summary>The draft promoted as the turn's reply, once it finished.</summary>
    public string? FinalMessageId { get; internal set; }

    /// <summary>When the turn started.</summary>
    public DateTimeOffset? StartedAt { get; internal set; }

    /// <summary>When the turn ended.</summary>
    public DateTimeOffset? CompletedAt { get; internal set; }

    /// <summary>Why the turn failed.</summary>
    public string? Error { get; internal set; }

    /// <summary>The tokens the turn used.</summary>
    public UsageDetails? Usage { get; internal set; }

    /// <summary>Finds a part by id.</summary>
    public ThreadWorkPart? FindPart(string id) => PartList.Find(part => part.Id == id);
}

/// <summary>What a timeline item is.</summary>
public enum ThreadTimelineItemKind
{
    /// <summary>A <see cref="ThreadMessageItem"/>.</summary>
    Message,

    /// <summary>A <see cref="ThreadWorkItem"/>.</summary>
    Work,

    /// <summary>A <see cref="ThreadRequestItem"/>.</summary>
    Request,

    /// <summary>A <see cref="ThreadProgressItem"/>.</summary>
    Progress,

    /// <summary>A <see cref="ThreadWarningItem"/>.</summary>
    Warning,

    /// <summary>A <see cref="ThreadExtensionItem"/>.</summary>
    Extension
}

/// <summary>One row of a thread's timeline.</summary>
public abstract class ThreadTimelineItem
{
    private protected ThreadTimelineItem(string id) => Id = id;

    /// <summary>The item's id: <c>message:{id}</c>, <c>timeline:{workId}</c>, <c>request:{id}</c> and so on.</summary>
    public string Id { get; internal set; }

    /// <summary>What the item is.</summary>
    public abstract ThreadTimelineItemKind Kind { get; }

    /// <summary>The turn the item belongs to.</summary>
    public virtual string? TurnId => null;

    /// <summary>The execution the item belongs to.</summary>
    public virtual string? ExecutionId => null;
}

/// <summary>A message in the timeline.</summary>
public sealed class ThreadMessageItem : ThreadTimelineItem
{
    internal ThreadMessageItem(ThreadMessage message) : base("message:" + message.Id) => Message = message;

    /// <inheritdoc />
    public override ThreadTimelineItemKind Kind => ThreadTimelineItemKind.Message;

    /// <summary>The message.</summary>
    public ThreadMessage Message { get; internal set; }

    /// <inheritdoc />
    public override string? TurnId => Message.TurnId;

    /// <inheritdoc />
    public override string? ExecutionId => Message.ExecutionId;
}

/// <summary>A turn's work in the timeline.</summary>
public sealed class ThreadWorkItem : ThreadTimelineItem
{
    internal ThreadWorkItem(ThreadWorkGroup work) : base("timeline:" + work.Id) => Work = work;

    /// <inheritdoc />
    public override ThreadTimelineItemKind Kind => ThreadTimelineItemKind.Work;

    /// <summary>The work.</summary>
    public ThreadWorkGroup Work { get; }

    /// <inheritdoc />
    public override string? TurnId => Work.TurnId;

    /// <inheritdoc />
    public override string? ExecutionId => Work.ExecutionId;
}

/// <summary>A request in the timeline. It stays after the request ends, with how it ended.</summary>
public sealed class ThreadRequestItem : ThreadTimelineItem
{
    internal ThreadRequestItem(RuntimeRequest request, string? turnId, string? executionId)
        : base("request:" + request.Id)
    {
        Request = request;
        RequestTurnId = turnId;
        RequestExecutionId = executionId;
    }

    private string? RequestTurnId { get; }
    private string? RequestExecutionId { get; }

    /// <inheritdoc />
    public override ThreadTimelineItemKind Kind => ThreadTimelineItemKind.Request;

    /// <summary>The request.</summary>
    public RuntimeRequest Request { get; internal set; }

    /// <inheritdoc />
    public override string? TurnId => RequestTurnId;

    /// <inheritdoc />
    public override string? ExecutionId => RequestExecutionId;
}

/// <summary>Progress in the timeline, such as a compaction of the history.</summary>
public sealed class ThreadProgressItem : ThreadTimelineItem
{
    internal ThreadProgressItem(string id, string label, AgentEvent? @event) : base(id)
    {
        Label = label;
        Event = @event;
    }

    /// <inheritdoc />
    public override ThreadTimelineItemKind Kind => ThreadTimelineItemKind.Progress;

    /// <summary>What happened.</summary>
    public string Label { get; }

    /// <summary>The event that reported it.</summary>
    public AgentEvent? Event { get; }
}

/// <summary>A warning in the timeline.</summary>
public sealed class ThreadWarningItem : ThreadTimelineItem
{
    internal ThreadWarningItem(string id, string message, AgentEvent? @event) : base(id)
    {
        Message = message;
        Event = @event;
    }

    /// <inheritdoc />
    public override ThreadTimelineItemKind Kind => ThreadTimelineItemKind.Warning;

    /// <summary>The warning.</summary>
    public string Message { get; }

    /// <summary>The event that raised it.</summary>
    public AgentEvent? Event { get; }
}

/// <summary>A row an extension wrote outside a turn (<see cref="ThreadExtensionItems"/>).</summary>
public sealed class ThreadExtensionItem : ThreadTimelineItem
{
    internal ThreadExtensionItem(ThreadExtensionRow row) : base(row.ItemId) => Row = row;

    /// <inheritdoc />
    public override ThreadTimelineItemKind Kind => ThreadTimelineItemKind.Extension;

    /// <summary>The row.</summary>
    public ThreadExtensionRow Row { get; }

    /// <inheritdoc />
    public override string? TurnId => Row.TurnId;

    /// <inheritdoc />
    public override string? ExecutionId => Row.ExecutionId;
}

/// <summary>What a request asks for.</summary>
public enum RuntimeRequestKind
{
    /// <summary>A <see cref="PermissionRuntimeRequest"/>.</summary>
    Permission,

    /// <summary>A <see cref="QuestionRuntimeRequest"/>.</summary>
    Question,

    /// <summary>A <see cref="ClientToolRuntimeRequest"/>.</summary>
    ClientTool,

    /// <summary>A <see cref="CustomRuntimeRequest"/>: any other request event.</summary>
    Custom
}

/// <summary>Where a request is.</summary>
public enum RuntimeRequestStatus
{
    /// <summary>Waiting for an answer.</summary>
    Pending,

    /// <summary>Answered; <see cref="RuntimeRequest.Response"/> is the answer.</summary>
    Answered,

    /// <summary>Ended without an answer; <see cref="RuntimeRequest.Termination"/> says why.</summary>
    Terminated,

    /// <summary>No longer pending by the thread's state, with no answer or end event seen.</summary>
    Ended
}

/// <summary>A request the agent made of the user or the client.</summary>
public abstract class RuntimeRequest
{
    private protected RuntimeRequest(AgentEvent @event, string id, string sourceName)
    {
        Event = @event;
        Id = id;
        SourceName = sourceName;
        if (@event is IRequestEvent request)
        {
            ResponsePolicy = request.ResponsePolicy;
            Target = request.Target;
            Visibility = request.Visibility;
        }
        StartedAt = @event.Timestamp;
    }

    /// <summary>The request id; the answer carries it.</summary>
    public string Id { get; }

    /// <summary>What the request asks for.</summary>
    public abstract RuntimeRequestKind Kind { get; }

    /// <summary>What raised it.</summary>
    public string SourceName { get; }

    /// <summary>The request event.</summary>
    public AgentEvent Event { get; }

    /// <summary>Who may answer.</summary>
    public ResponsePolicy ResponsePolicy { get; }

    /// <summary>The responder the request names, if any.</summary>
    public ResponderTarget? Target { get; }

    /// <summary>Who may see the request.</summary>
    public RequestVisibility Visibility { get; }

    /// <summary>When the request was raised.</summary>
    public DateTimeOffset? StartedAt { get; internal set; }

    /// <summary>The thread that asked; answers go to it. Null when the events carried no thread.</summary>
    public ThreadKey? Thread { get; internal set; }

    /// <summary>0 for the thread itself, plus one for each subagent level beneath it.</summary>
    public int Depth { get; internal set; }

    /// <summary>Whether the request was read from history or the thread's state rather than raised while observed.</summary>
    public bool IsRestored { get; internal set; }

    /// <summary>Where the request is.</summary>
    public RuntimeRequestStatus Status { get; internal set; }

    /// <summary>The answer, once answered.</summary>
    public AgentEvent? Response { get; internal set; }

    /// <summary>How the request ended without an answer.</summary>
    public AgentRequestTerminatedEvent? Termination { get; internal set; }

    /// <summary>A one-line description, for lists of requests waiting.</summary>
    public abstract string Summary { get; }
}

/// <summary>A permission request.</summary>
public sealed class PermissionRuntimeRequest : RuntimeRequest
{
    internal PermissionRuntimeRequest(PermissionRequestEvent request)
        : base(request, request.RequestId, request.SourceName) => Request = request;

    /// <inheritdoc />
    public override RuntimeRequestKind Kind => RuntimeRequestKind.Permission;

    /// <summary>The request.</summary>
    public PermissionRequestEvent Request { get; }

    /// <inheritdoc />
    public override string Summary
    {
        get
        {
            var subject = Request.FunctionName ?? Request.Authority ?? Request.PermissionDomain;
            return string.IsNullOrWhiteSpace(Request.Action)
                ? $"Permission: {subject}"
                : $"Permission: {subject} · {Request.Action}";
        }
    }
}

/// <summary>Questions for the user: every question of a <see cref="UserQuestionRequestEvent"/>, answered together.</summary>
public sealed class QuestionRuntimeRequest : RuntimeRequest
{
    internal QuestionRuntimeRequest(UserQuestionRequestEvent request)
        : base(request, request.RequestId, request.SourceName) => Request = request;

    /// <inheritdoc />
    public override RuntimeRequestKind Kind => RuntimeRequestKind.Question;

    /// <summary>The request.</summary>
    public UserQuestionRequestEvent Request { get; }

    /// <summary>The questions, one to three.</summary>
    public IReadOnlyList<AgentQuestion> Questions => Request.Questions;

    /// <inheritdoc />
    public override string Summary => Request.Questions.Length switch
    {
        0 => "Question",
        1 => $"Question: {Request.Questions[0].Text}",
        var count => $"{count} questions: {Request.Questions[0].Text}"
    };
}

/// <summary>A tool the agent asked the client to run.</summary>
public sealed class ClientToolRuntimeRequest : RuntimeRequest
{
    internal ClientToolRuntimeRequest(ClientToolInvokeRequestEvent request)
        : base(request, request.RequestId, request.SourceName) => Request = request;

    /// <inheritdoc />
    public override RuntimeRequestKind Kind => RuntimeRequestKind.ClientTool;

    /// <summary>The request.</summary>
    public ClientToolInvokeRequestEvent Request { get; }

    /// <inheritdoc />
    public override string Summary => string.IsNullOrWhiteSpace(Request.Description)
        ? $"Client tool: {Request.ToolName}"
        : $"Client tool: {Request.ToolName} · {Request.Description}";
}

/// <summary>Any other request event.</summary>
public sealed class CustomRuntimeRequest : RuntimeRequest
{
    internal CustomRuntimeRequest(AgentEvent request, string id, string sourceName) : base(request, id, sourceName)
    {
    }

    /// <inheritdoc />
    public override RuntimeRequestKind Kind => RuntimeRequestKind.Custom;

    /// <inheritdoc />
    public override string Summary => $"Request from {SourceName}";
}

/// <summary>Where a thread execution is.</summary>
public enum ThreadExecutionViewStatus
{
    /// <summary>Not known.</summary>
    Idle,

    /// <summary>Running.</summary>
    Active,

    /// <summary>Finished.</summary>
    Succeeded,

    /// <summary>Stopped.</summary>
    Cancelled,

    /// <summary>Failed.</summary>
    Failed,

    /// <summary>No longer running, with no end recorded.</summary>
    Interrupted
}

/// <summary>The thread's current or latest execution.</summary>
/// <param name="ThreadExecutionId">The execution id.</param>
/// <param name="AgentId">The agent running it.</param>
/// <param name="Status">Where it is.</param>
/// <param name="StartedAt">When it started, if known.</param>
/// <param name="FinishedAt">When it finished.</param>
/// <param name="ErrorType">The failure's type.</param>
/// <param name="ErrorMessage">The failure's message.</param>
/// <param name="Operations">Its background operations, when read from the thread's state.</param>
public sealed record ThreadExecutionView(
    string ThreadExecutionId,
    string AgentId,
    ThreadExecutionViewStatus Status,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? FinishedAt = null,
    string? ErrorType = null,
    string? ErrorMessage = null,
    IReadOnlyList<ThreadExecutionOperationDto>? Operations = null)
{
    internal static ThreadExecutionView From(ThreadExecutionDto execution) => new(
        execution.ThreadExecutionId,
        execution.AgentId,
        execution.Status switch
        {
            HPD.Agent.ThreadExecutionStatus.Active => ThreadExecutionViewStatus.Active,
            HPD.Agent.ThreadExecutionStatus.Succeeded => ThreadExecutionViewStatus.Succeeded,
            HPD.Agent.ThreadExecutionStatus.Failed => ThreadExecutionViewStatus.Failed,
            HPD.Agent.ThreadExecutionStatus.Cancelled => ThreadExecutionViewStatus.Cancelled,
            HPD.Agent.ThreadExecutionStatus.Interrupted => ThreadExecutionViewStatus.Interrupted,
            _ => ThreadExecutionViewStatus.Idle
        },
        execution.StartedAt,
        execution.FinishedAt,
        execution.Error?.Type,
        execution.Error?.Message,
        execution.Operations);
}

/// <summary>What the thread is doing.</summary>
public enum ThreadActivityStatus
{
    /// <summary>Nothing runs.</summary>
    Idle,

    /// <summary>A turn, an execution or a tool call runs.</summary>
    Working,

    /// <summary>A request waits for an answer.</summary>
    Requesting,

    /// <summary>The thread is in error, or its execution failed.</summary>
    Failed,

    /// <summary>The execution was stopped.</summary>
    Cancelled
}

/// <summary>What the agent is doing right now, for a status line.</summary>
public enum ThreadActivityPhase
{
    /// <summary>Not running.</summary>
    Idle,

    /// <summary>Working with nothing on screen yet: just after a message is sent, or between steps.</summary>
    Thinking,

    /// <summary>Reasoning text is streaming.</summary>
    Reasoning,

    /// <summary>A tool call runs.</summary>
    Tool,

    /// <summary>Reply text is streaming.</summary>
    Responding,

    /// <summary>A request waits for the user.</summary>
    Waiting
}

/// <summary>What the thread is doing.</summary>
/// <param name="Status">The overall state.</param>
/// <param name="IsStreaming">Whether anything runs: a turn, the execution or a tool call.</param>
/// <param name="IsReasoning">Whether reasoning text is streaming.</param>
/// <param name="ActiveToolCount">The tool calls running.</param>
/// <param name="PendingRequestCount">The requests waiting, the subagents' included.</param>
/// <param name="Phase">What the agent is doing right now.</param>
public sealed record ThreadActivityState(
    ThreadActivityStatus Status,
    bool IsStreaming,
    bool IsReasoning,
    int ActiveToolCount,
    int PendingRequestCount,
    ThreadActivityPhase Phase)
{
    /// <summary>Nothing runs.</summary>
    public static ThreadActivityState Idle { get; } = new(ThreadActivityStatus.Idle, false, false, 0, 0, ThreadActivityPhase.Idle);

    /// <summary>Whether the thread works or waits for an answer.</summary>
    public bool IsBusy => Status is ThreadActivityStatus.Working or ThreadActivityStatus.Requesting;
}

/// <summary>Where a delegation to a subagent is.</summary>
public enum SubAgentInvocationStatus
{
    /// <summary>The subagent runs.</summary>
    Active,

    /// <summary>It finished.</summary>
    Completed,

    /// <summary>It failed.</summary>
    Failed,

    /// <summary>It was stopped.</summary>
    Cancelled
}

/// <summary>One delegation to a subagent's thread, as the parent recorded it.</summary>
public sealed record SubAgentInvocation(
    string InvocationId,
    SubAgentInvocationStatus Status,
    string? ParentToolCallId = null,
    string? ChildAgentId = null,
    string? ChildSessionId = null,
    string? ChildThreadId = null,
    string? RoleName = null,
    AgentInvocationMode? Mode = null,
    string? Summary = null,
    string? ErrorType = null,
    string? ErrorMessage = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null)
{
    /// <summary>The child thread, when known.</summary>
    public ThreadKey? ChildThread => ChildSessionId is { Length: > 0 } session && ChildThreadId is { Length: > 0 } thread
        ? new ThreadKey(session, thread)
        : null;
}

/// <summary>The tokens the latest turn used: how full the context window is.</summary>
/// <param name="Usage">The usage.</param>
/// <param name="TurnId">The turn.</param>
/// <param name="ExecutionId">The execution.</param>
/// <param name="UpdatedAt">When it was reported.</param>
public sealed record ContextUsageView(
    UsageDetails Usage,
    string? TurnId,
    string? ExecutionId,
    DateTimeOffset? UpdatedAt);

/// <summary>What failed.</summary>
public enum ThreadErrorKind
{
    /// <summary>The thread's controller.</summary>
    Controller,

    /// <summary>The execution.</summary>
    Execution,

    /// <summary>A turn.</summary>
    Work,

    /// <summary>A tool call.</summary>
    Tool,

    /// <summary>The thread.</summary>
    Thread
}

/// <summary>One error in a thread, for an error list.</summary>
public sealed record ThreadErrorInfo(
    string Id,
    ThreadErrorKind Kind,
    string Message,
    string? Type = null,
    string? Source = null,
    string? ExecutionId = null,
    string? TurnId = null,
    string? ToolCallId = null,
    bool Recoverable = true);

/// <summary>Why text cannot be sent.</summary>
public enum TextSubmissionBlockedReason
{
    /// <summary>The thread is in error.</summary>
    Error,

    /// <summary>A request waits for an answer.</summary>
    RuntimeRequest,

    /// <summary>The thread cannot take input.</summary>
    NotSendable
}

/// <summary>Whether text can be sent, and why not.</summary>
/// <param name="CanSubmit">Whether text can be sent.</param>
/// <param name="Reason">Why not.</param>
public sealed record TextSubmissionState(bool CanSubmit, TextSubmissionBlockedReason? Reason);

/// <summary>How finished work is listed by <see cref="ThreadSelectors.GetTimeline"/>.</summary>
public enum CompletedWorkDisplay
{
    /// <summary>Listed; a view shows it closed. The default.</summary>
    Collapsed,

    /// <summary>Listed; a view shows it open.</summary>
    Expanded,

    /// <summary>Not listed.</summary>
    Hidden
}

/// <summary>Which items <see cref="ThreadSelectors.GetTimeline"/> returns.</summary>
public sealed record ThreadTimelineOptions
{
    /// <summary>How finished work is listed. Defaults to <see cref="CompletedWorkDisplay.Collapsed"/>.</summary>
    public CompletedWorkDisplay CompletedWork { get; init; } = CompletedWorkDisplay.Collapsed;

    /// <summary>Whether request items are included. Defaults to true.</summary>
    public bool IncludeRequests { get; init; } = true;
}
