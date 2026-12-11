using HPD.Agent.TUI.Threads;
using HPD.TUI.Components;
using HPD.TUI.Markdown;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI;

/// <summary>How a turn's work (reasoning, drafts and tool calls) is shown.</summary>
public enum WorkDisplay
{
    /// <summary>Every part on its own row: each reasoning, each draft and each tool call.</summary>
    Expanded,

    /// <summary>
    /// Reasoning and drafts on their own rows, and each run of consecutive tool calls as one row that grows in place
    /// ("Used 3 tools"). The default.
    /// </summary>
    Grouped,

    /// <summary>One row per turn summing up its work; the turn's reply is shown after it.</summary>
    Collapsed
}

/// <summary>What <see cref="AgentThreadTui.MapTranscript"/> shows and how.</summary>
public sealed record AgentTranscriptOptions
{
    /// <summary>Whether reasoning is shown. Defaults to true.</summary>
    public bool ShowReasoning { get; init; } = true;

    /// <summary>The muted title shown above reasoning. Defaults to "Thinking".</summary>
    public string ReasoningTitle { get; init; } = "Thinking";

    /// <summary>Options for the streams of assistant and reasoning messages; null for the defaults.</summary>
    public MarkdownStreamOptions? Markdown { get; init; }

    /// <summary>How a turn's work is shown. Defaults to <see cref="WorkDisplay.Grouped"/>.</summary>
    public WorkDisplay Work { get; init; } = WorkDisplay.Grouped;

    /// <summary>Whether requests leave a marker row: what they ask, then how they were answered. Defaults to true.</summary>
    public bool ShowRequests { get; init; } = true;

    /// <summary>
    /// Creates the cell for a tool call shown on its own row each time it changes; return null to hide the call. Null
    /// shows a <see cref="ToolCallCell"/>. Runs of several calls in <see cref="WorkDisplay.Grouped"/> show a
    /// <see cref="ToolGroupCell"/>.
    /// </summary>
    public Func<ToolCall, TranscriptCell?>? ToolCell { get; init; }

    private ItemRenderer[] _items = [];

    internal IReadOnlyList<ItemRenderer> ItemRenderers => _items;

    /// <summary>
    /// Shows extension rows (<see cref="ThreadExtensionItems"/>) whose payload is a <typeparamref name="TPayload"/>, and
    /// returns options that do. Register as many payload types as needed: a row is drawn by the registration for its
    /// payload's own type, else for its nearest base class, else for an interface it implements (the latest registered
    /// when several fit equally). A row no registration fits is not shown.
    /// </summary>
    /// <typeparam name="TPayload">The payload type.</typeparam>
    /// <param name="create">Creates the row's cell each time the row is written; return null to hide the row.</param>
    /// <param name="isFinal">
    /// Whether the row is done changing, so it can be written to scrollback. Null: a row in a turn's work is done when
    /// the turn is, and a row outside a turn is done at once (a later change to it rewrites the terminal's history).
    /// </param>
    public AgentTranscriptOptions Item<TPayload>(Func<TPayload, TranscriptCell?> create, Func<TPayload, bool>? isFinal = null)
    {
        ArgumentNullException.ThrowIfNull(create);
        var renderer = new ItemRenderer(
            typeof(TPayload),
            payload => create((TPayload)payload),
            isFinal is null ? null : payload => isFinal((TPayload)payload));
        return this with { _items = [.. _items, renderer] };
    }

    internal sealed record ItemRenderer(Type Type, Func<object, TranscriptCell?> Create, Func<object, bool>? IsFinal);
}

/// <summary>
/// Shows an <see cref="AgentThread"/>'s projection in a <see cref="TranscriptModel"/>: user messages as text, assistant
/// messages and reasoning as streaming Markdown, tool calls (one row per call, or per run of calls), request markers
/// and notices. Rows are keyed by message, call and request id and updated in place, so events read again after a
/// reconnect add nothing. Dispose to detach.
/// </summary>
/// <remarks>
/// Hidden messages are not shown, nor tool calls an extension claimed. Extension rows are shown by the cells
/// registered with <see cref="AgentTranscriptOptions.Item{TPayload}"/>, keyed <c>extension:{key length}:{key}:{id}</c>; in a turn's
/// work they are drawn among its parts, and in <see cref="WorkDisplay.Collapsed"/> they are folded away with them.
/// Subagent rows are indented by their depth. When the projection starts again (another
/// thread shown, or the history compacted), the transcript is cleared and drawn again from it.
/// </remarks>
public sealed class AgentTranscriptMapping : IDisposable
{
    private const string UserPrefix = "› ";
    private const string UserIndent = "  ";

    private readonly AgentThread _thread;
    private readonly TranscriptModel _transcript;
    private readonly AgentTranscriptOptions _options;
    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
    private readonly Dictionary<(ThreadProjection Projection, string ItemId), List<string>> _itemRows = [];
    private readonly Dictionary<Type, AgentTranscriptOptions.ItemRenderer?> _renderers = [];
    private readonly Dictionary<string, (ThreadExtensionRow Row, long Version, TranscriptCell? Cell)> _extensionCells = new(StringComparer.Ordinal);
    private bool _disposed;

    internal AgentTranscriptMapping(AgentThread thread, TranscriptModel transcript, AgentTranscriptOptions options)
    {
        _thread = thread;
        _transcript = transcript;
        _options = options;
        thread.Changed += OnChanged;
        using (transcript.BeginUpdate())
            DrawAll();
    }

    /// <summary>The transcript written to.</summary>
    public TranscriptModel Transcript => _transcript;

    /// <summary>Stops writing to the transcript. Rows already written stay.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _thread.Changed -= OnChanged;
    }

    private void OnChanged(ThreadChangeSet changes)
    {
        if (_disposed)
            return;
        using var update = _transcript.BeginUpdate();
        if (changes.IsReset)
        {
            _rows.Clear();
            _itemRows.Clear();
            _extensionCells.Clear();
            _transcript.ClearAll();
            DrawAll();
            return;
        }

        var pending = new List<(ThreadProjection Projection, string ItemId)>();
        var seen = new HashSet<(ThreadProjection, string)>();
        foreach (var change in changes.Changes)
        {
            var key = (change.Projection, change.ItemId);
            switch (change.Kind)
            {
                case ThreadChangeKind.ItemRemoved:
                    RemoveRows(key, []);
                    _itemRows.Remove(key);
                    continue;
                case ThreadChangeKind.ItemUpdated when change.PreviousItemId is { } previous:
                    if (_itemRows.Remove((change.Projection, previous), out var moved))
                        _itemRows[key] = moved;
                    break;
            }
            if (seen.Add(key))
                pending.Add(key);
        }
        foreach (var (projection, itemId) in pending)
        {
            if (projection.FindItem(itemId) is { } item)
                Draw(projection, item);
        }
    }

    private void DrawAll()
    {
        var root = _thread.Projection;
        foreach (var item in root.Timeline)
            Draw(root, item);
        foreach (var child in root.Children)
        {
            foreach (var item in child.Timeline)
                Draw(child, item);
        }
    }

    private void Draw(ThreadProjection projection, ThreadTimelineItem item)
    {
        var specs = new List<RowSpec>();
        var prefix = projection.Parent is null || projection.Thread is not { } thread
            ? string.Empty
            : $"{thread.SessionId}/{thread.ThreadId}";
        var depth = projection.Depth;
        switch (item)
        {
            case ThreadMessageItem { Message: var message }:
                AddMessage(specs, prefix, depth, message, null);
                break;
            case ThreadWorkItem { Work: var work }:
                AddWork(specs, prefix, depth, work);
                break;
            case ThreadRequestItem { Request: var request } when _options.ShowRequests:
                specs.Add(RowSpec.ForCell(
                    "request:" + request.Id,
                    new NoticeCell(RequestText.Marker(request), Severity: request.Status switch
                    {
                        RuntimeRequestStatus.Pending => TranscriptSeverity.Warning,
                        RuntimeRequestStatus.Answered => TranscriptSeverity.Info,
                        _ => TranscriptSeverity.Warning
                    }),
                    request.Depth,
                    final: request.Status != RuntimeRequestStatus.Pending,
                    signature: RequestText.Marker(request)));
                break;
            case ThreadProgressItem progress:
                specs.Add(RowSpec.ForCell(Scoped(prefix, progress.Id), new NoticeCell(progress.Label), depth, true, progress.Label));
                break;
            case ThreadWarningItem warning:
                specs.Add(RowSpec.ForCell(Scoped(prefix, warning.Id), new NoticeCell(warning.Message, Severity: TranscriptSeverity.Warning),
                    depth, true, warning.Message));
                break;
            case ThreadExtensionItem { Row: var row }:
                AddExtensionRow(specs, prefix, depth, row, finalByDefault: true);
                break;
        }

        var key = (projection, item.Id);
        var keys = specs.Select(static spec => spec.Key).ToList();
        RemoveRows(key, keys);
        _itemRows[key] = keys;
        foreach (var spec in specs)
            Sync(spec, key);
    }

    private void AddMessage(List<RowSpec> specs, string prefix, int depth, ThreadMessage message, ThreadWorkGroup? work)
    {
        if (message.Role == "user")
        {
            if (message.TextLength == 0)
                return;
            var live = message.IsStreaming || message.Placement == MessagePlacement.Optimistic;
            specs.Add(RowSpec.ForCell(
                Scoped(prefix, "user:" + (message.ClientInputId ?? message.Id)),
                new TextCell(TranscriptRendering.Prefix(new Text(message.Text), UserPrefix, UserIndent)),
                depth,
                final: !live,
                signature: message.Text));
            return;
        }

        if (_options.ShowReasoning && !string.IsNullOrEmpty(message.Reasoning))
            specs.Add(RowSpec.ForMarkdown(Scoped(prefix, "reasoning:" + message.Id), message.Reasoning, false, _options.ReasoningTitle, depth, End.Complete, null));
        if (message.TextLength == 0 && !message.IsStreaming)
            return;
        var end = !message.WasCutOff
            ? End.Complete
            : work?.Status == ThreadWorkStatus.Failed
                ? End.Fail
                : work?.Status == ThreadWorkStatus.Cancelled || work is null ? End.Cancel : End.Interrupt;
        specs.Add(RowSpec.ForMarkdown(Scoped(prefix, "assistant:" + message.Id), message.Text, message.IsStreaming, null, depth, end, work?.Error));
    }

    private void AddWork(List<RowSpec> specs, string prefix, int depth, ThreadWorkGroup work)
    {
        var working = work.Status == ThreadWorkStatus.Working;
        switch (_options.Work)
        {
            case WorkDisplay.Collapsed:
            {
                var tools = work.Parts.OfType<ThreadToolPart>().Select(static part => part.Tool)
                    .Where(static tool => !tool.IsClaimed).ToArray();
                var label = working
                    ? tools.Length == 0 ? $"{work.Label} · working" : $"{work.Label} · {ThreadToolGroups.CreateGroup(tools).Label}"
                    : tools.Length == 0
                        ? $"{work.Label} · {Status(work.Status)}"
                        : $"{work.Label} · {Status(work.Status)} · {ThreadToolGroups.CreateGroup(tools).Label} · {ThreadToolGroups.CreateGroup(tools).Summary}";
                if (working || tools.Length > 0 || work.Status != ThreadWorkStatus.Worked)
                {
                    specs.Add(RowSpec.ForCell(Scoped(prefix, "work:" + work.Id),
                        new NoticeCell(label, Severity: work.Status switch
                        {
                            ThreadWorkStatus.Failed => TranscriptSeverity.Error,
                            ThreadWorkStatus.Cancelled => TranscriptSeverity.Warning,
                            _ => TranscriptSeverity.Info
                        }),
                        depth, !working, label));
                }
                return;
            }
            case WorkDisplay.Expanded:
                foreach (var part in work.Parts)
                    AddPart(specs, prefix, depth, work, part, last: false);
                return;
            default:
            {
                var parts = ThreadToolGroups.Group(work.Parts, minSize: 1);
                for (var index = 0; index < parts.Count; index++)
                    AddPart(specs, prefix, depth, work, parts[index], last: index == parts.Count - 1);
                return;
            }
        }
    }

    private void AddPart(List<RowSpec> specs, string prefix, int depth, ThreadWorkGroup work, ThreadWorkPart part, bool last)
    {
        switch (part)
        {
            case ThreadReasoningPart reasoning when _options.ShowReasoning:
                if (reasoning.Text.Length > 0 || reasoning.IsStreaming)
                {
                    specs.Add(RowSpec.ForMarkdown(Scoped(prefix, "reasoning:" + reasoning.MessageId), reasoning.Text, reasoning.IsStreaming,
                        _options.ReasoningTitle, depth, End.Complete, null));
                }
                break;
            case ThreadAssistantDraftPart draft:
                if (!ThreadToolGroups.IsBlankDraft(draft))
                    AddMessage(specs, prefix, depth, draft.Message, work);
                break;
            case ThreadToolPart { Tool.IsClaimed: true }:
                break;
            case ThreadToolPart tool:
                AddTool(specs, Scoped(prefix, "tool:" + tool.Tool.CallId), depth, tool.Tool);
                break;
            case ThreadExtensionPart { Row: var row }:
                AddExtensionRow(specs, prefix, depth, row, finalByDefault: work.Status != ThreadWorkStatus.Working);
                break;
            case ThreadToolGroupPart { Group: var group }:
            {
                var key = Scoped(prefix, "tools:" + group.Tools[0].CallId);
                // A run of one call shows the call; the row becomes the run's summary in place when a second call joins.
                if (group.Tools.Count == 1)
                {
                    AddTool(specs, key, depth, group.Tools[0]);
                    break;
                }
                var copy = group with { Tools = group.Tools.Select(static tool => tool.Clone()).ToArray() };
                // The run can still grow while it is the work's last part.
                var final = group.Status != ThreadToolGroupStatus.Active && !(last && work.Status == ThreadWorkStatus.Working);
                specs.Add(RowSpec.ForCell(key, new ToolGroupCell(copy), depth, final,
                    string.Join("|", group.Tools.Select(ToolSignature))));
                break;
            }
            case ThreadProgressPart progress:
                specs.Add(RowSpec.ForCell(Scoped(prefix, progress.Id), new NoticeCell(progress.Label), depth, true, progress.Label));
                break;
            case ThreadHookPart hook:
                specs.Add(RowSpec.ForCell(Scoped(prefix, hook.Id), new NoticeCell(hook.Label), depth, true, hook.Label));
                break;
            case ThreadWarningPart warning:
                specs.Add(RowSpec.ForCell(Scoped(prefix, warning.Id), new NoticeCell(warning.Message, Severity: TranscriptSeverity.Warning),
                    depth, true, warning.Message));
                break;
        }
    }

    private void AddTool(List<RowSpec> specs, string key, int depth, ToolCall tool)
    {
        var copy = tool.Clone();
        var cell = _options.ToolCell is { } create ? create(copy) : new ToolCallCell(copy);
        specs.Add(cell is null
            ? RowSpec.Hidden(key)
            : RowSpec.ForCell(key, cell, depth, !tool.IsActive, ToolSignature(tool)));
    }

    private void AddExtensionRow(List<RowSpec> specs, string prefix, int depth, ThreadExtensionRow row, bool finalByDefault)
    {
        if (Renderer(row.Payload.GetType()) is not { } renderer)
            return;
        var key = Scoped(prefix, row.ItemId);
        TranscriptCell? cell;
        if (_extensionCells.TryGetValue(key, out var cached) && ReferenceEquals(cached.Row, row) && cached.Version == row.Version)
        {
            cell = cached.Cell;
        }
        else
        {
            cell = renderer.Create(row.Payload);
            _extensionCells[key] = (row, row.Version, cell);
        }
        if (cell is null)
        {
            specs.Add(RowSpec.Hidden(key));
            return;
        }
        var final = renderer.IsFinal?.Invoke(row.Payload) ?? finalByDefault;
        specs.Add(RowSpec.ForCell(key, cell, depth, final, (row, row.Version)));
    }

    // The registration for the payload's own type, else the most derived one it is assignable to; classes before
    // interfaces, the latest registered among equals.
    private AgentTranscriptOptions.ItemRenderer? Renderer(Type type)
    {
        if (_renderers.TryGetValue(type, out var found))
            return found;
        var renderers = _options.ItemRenderers;
        found = renderers.LastOrDefault(renderer => renderer.Type == type);
        if (found is null)
        {
            var fits = renderers.Where(renderer => renderer.Type.IsAssignableFrom(type)).ToArray();
            var nearest = fits.Where(renderer => !fits.Any(other =>
                other.Type != renderer.Type && renderer.Type.IsAssignableFrom(other.Type))).ToArray();
            found = nearest.LastOrDefault(static renderer => !renderer.Type.IsInterface) ?? nearest.LastOrDefault();
        }
        _renderers[type] = found;
        return found;
    }

    // A subagent's rows are keyed with its thread, after the row's own key: "assistant:m1@session/thread".
    private static string Scoped(string thread, string key) => thread.Length == 0 ? key : key + "@" + thread;

    private static string ToolSignature(ToolCall tool)
        => $"{tool.Name}\u0001{tool.Status}\u0001{tool.Arguments.RawJson}\u0001{tool.ResultText}\u0001{tool.Error}";

    private static string Status(ThreadWorkStatus status) => status switch
    {
        ThreadWorkStatus.Worked => "done",
        ThreadWorkStatus.Failed => "failed",
        ThreadWorkStatus.Cancelled => "stopped",
        _ => "working"
    };

    private void RemoveRows((ThreadProjection, string) item, IReadOnlyCollection<string> keep)
    {
        if (!_itemRows.TryGetValue(item, out var keys))
            return;
        foreach (var key in keys)
        {
            if (keep.Contains(key) || !_rows.TryGetValue(key, out var row))
                continue;
            row.Owners.Remove(item);
            if (row.Owners.Count > 0)
                continue;
            _rows.Remove(key);
            _extensionCells.Remove(key);
            if (!_transcript.RemoveLive(key))
                _transcript.RemoveWhere(entry => entry.Key == key);
        }
    }

    private void Sync(RowSpec spec, (ThreadProjection, string) owner)
    {
        if (spec.IsHidden)
        {
            if (_rows.Remove(spec.Key))
                _transcript.RemoveWhere(entry => entry.Key == spec.Key);
            return;
        }

        if (!_rows.TryGetValue(spec.Key, out var row))
        {
            row = new Row();
            _rows[spec.Key] = row;
        }
        row.Owners.Add(owner);

        if (spec.Markdown is { } text)
        {
            SyncMarkdown(spec, row, text);
            return;
        }

        if (row.Written && row.Final == spec.Final && Equals(row.Signature, spec.Signature))
            return;
        if (row.Written && row.Final && !spec.Final)
            return; // A finished row stays finished.
        row.Signature = spec.Signature;
        row.Final = spec.Final;
        row.Written = true;
        var entry = new TranscriptEntry(spec.Key.Replace(':', '-'), spec.Cell!, spec.Key, spec.Depth);
        if (spec.Final)
            _transcript.FinalizeLive(spec.Key, entry);
        else
            _transcript.UpsertLive(entry);
    }

    private void SyncMarkdown(RowSpec spec, Row row, string text)
    {
        var replaced = false;
        if (row.Stream is null)
        {
            row.Stream = new MarkdownStream(spec.Key, _options.Markdown);
            row.Stream.Append(text);
            replaced = true;
        }
        else if (row.Shown != text)
        {
            if (row.Stream.State == MarkdownMessageState.Streaming && text.Length >= row.Shown.Length &&
                string.CompareOrdinal(text, 0, row.Shown, 0, row.Shown.Length) == 0)
            {
                row.Stream.Append(text[row.Shown.Length..]);
            }
            else
            {
                if (row.Final)
                    return; // A finished row stays as it was finished.
                row.Stream = new MarkdownStream(spec.Key, _options.Markdown);
                row.Stream.Append(text);
                replaced = true;
            }
        }
        row.Shown = text;

        if (!spec.Streaming && row.Stream.State == MarkdownMessageState.Streaming)
        {
            switch (spec.End)
            {
                case End.Cancel:
                    row.Stream.Cancel();
                    break;
                case End.Fail:
                    row.Stream.Fail(spec.Detail);
                    break;
                case End.Interrupt:
                    row.Stream.Interrupt();
                    break;
                default:
                    row.Stream.Complete();
                    break;
            }
        }

        var final = !spec.Streaming;
        if (row.Written && !replaced && row.Final == final)
            return;
        if (row.Written && row.Final && !final)
            return;
        row.Written = true;
        row.Final = final;
        var entry = new TranscriptEntry(spec.Key.Replace(':', '-'), new MarkdownCell(row.Stream, spec.Title), spec.Key, spec.Depth);
        if (final)
            _transcript.FinalizeLive(spec.Key, entry);
        else
            _transcript.UpsertLive(entry);
    }

    private enum End
    {
        Complete,
        Cancel,
        Fail,
        Interrupt
    }

    private sealed class Row
    {
        public HashSet<(ThreadProjection, string)> Owners { get; } = [];

        public MarkdownStream? Stream { get; set; }

        public string Shown { get; set; } = string.Empty;

        public bool Final { get; set; }

        public bool Written { get; set; }

        public object? Signature { get; set; }
    }

    private sealed record RowSpec(
        string Key,
        int Depth,
        bool Final,
        TranscriptCell? Cell = null,
        object? Signature = null,
        string? Markdown = null,
        bool Streaming = false,
        string? Title = null,
        End End = End.Complete,
        string? Detail = null,
        bool IsHidden = false)
    {
        public static RowSpec ForCell(string key, TranscriptCell cell, int depth, bool final, object? signature)
            => new(key, depth, final, cell, signature);

        public static RowSpec ForMarkdown(string key, string text, bool streaming, string? title, int depth, End end, string? detail)
            => new(key, depth, !streaming, Markdown: text, Streaming: streaming, Title: title, End: end, Detail: detail);

        public static RowSpec Hidden(string key) => new(key, 0, true, IsHidden: true);
    }
}
