using HPD.TUI.Core;
using HPD.TUI.Markdown;
using HPD.TUI.Observability;
using HPD.TUI.Rendering;
using HPD.TUI.Terminal;

namespace HPD.TUI.Transcript;

/// <summary>Options for a <see cref="TranscriptView"/>.</summary>
public sealed record TranscriptViewOptions
{
    /// <summary>The most rows the view shows: the viewport height, or the live-tail height in scrollback mode. Defaults to 15.</summary>
    public int Height { get; init; } = 15;

    /// <summary>The most bytes of rendered entries kept for reuse. Defaults to 32 MiB.</summary>
    public long CacheByteBudget { get; init; } = 32 * 1024 * 1024;

    /// <summary>Where older history lives. Defaults to <see cref="TranscriptHistoryPresentation.Viewport"/>.</summary>
    public TranscriptHistoryPresentation History { get; init; } = TranscriptHistoryPresentation.Viewport;

    /// <summary>Counters that record retained-surface bytes and evictions, or <see langword="null"/>.</summary>
    public TuiPerformanceCounters? Counters { get; init; }
}

/// <summary>
/// Shows a <see cref="TranscriptModel"/>. Entries are rendered once per width and theme and reused. In
/// <see cref="TranscriptHistoryPresentation.TerminalScrollback"/> mode the view is an <see cref="IScrollbackSource"/>:
/// finished entries, and the stable start of streaming Markdown, are written into terminal scrollback and the view
/// shows only what is not yet written.
/// </summary>
/// <remarks>
/// The view redraws when the transcript changes and when a streaming <see cref="MarkdownStream"/> in one of its
/// <see cref="MarkdownCell"/> entries changes. PageUp and PageDown scroll the viewport by a page, or page through a
/// Markdown message too large for rich layout. While the view is focused, Up and Down scroll by a row, Home goes to
/// the oldest row and End to the newest. Other keys, and keys with Ctrl or Alt, are left to the parent. As the fill
/// child of a vertical <see cref="Layout.Stack"/> it takes the height the stack gives it.
/// </remarks>
public sealed class TranscriptView : Component, IScrollbackSource, IFocusable, IAllocatedHeight, IDisposable
{
    private readonly TranscriptModel _model;
    private readonly TranscriptRenderers _renderers;
    private IReadOnlyList<TranscriptEntry> _entries = TranscriptSequence.Empty;
    private readonly Dictionary<int, PreparedTranscriptEntry?> _renderedEntries = [];
    private readonly TranscriptLayoutCache _layoutCache;
    private readonly List<VisibleTranscriptRow> _visibleRows = [];
    private readonly HashSet<MarkdownStream> _observedStreams = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<MarkdownStream> _streamScratch = new(ReferenceEqualityComparer.Instance);
    private ulong _modelVersion;
    private int _renderWidth;
    private int _viewportWidth = 1;
    private int _viewportHeight = 1;
    private ThemeKey _renderThemeKey;
    private Theme _renderTheme = Theme.Default;
    private ColorSystem _renderColorSystem;
    private long _renderRendererRevision;
    private bool _cacheInitialized;
    private bool _disposed;
    private int _scrollOffset;
    private bool _isFocused;
    private int _height;
    private TranscriptHistoryPresentation _history;
    private int _committedCount;
    private long _committedRowSequence;
    private ScrollbackBatch? _pendingScrollback;
    private int _pendingEntryCount;
    private long _presentationEpoch;
    private readonly Dictionary<string, PublishedMarkdownPrefix> _publishedMarkdown = [];
    private KeyValuePair<string, PublishedMarkdownPrefix>? _pendingMarkdown;

    // Only the incompletely published final entry owns a frozen visual continuation.
    // Rows already accepted are released; resize wraps remaining cells without replaying history.
    private string? _continuationId;
    private List<ScrollbackRow> _continuation = [];
    private int _pendingContinuationRows;
    private bool _continuationAccepted;
    private int _continuationWidth;

    private sealed record PublishedMarkdownPrefix(MarkdownMessageDocument Document, int SourceEnd);

    /// <summary>Creates a view over a transcript.</summary>
    /// <param name="model">The transcript.</param>
    /// <param name="renderers">The cell renderers, or <see langword="null"/> for the built-in ones.</param>
    /// <param name="options">View options, or <see langword="null"/> for the defaults.</param>
    public TranscriptView(TranscriptModel model, TranscriptRenderers? renderers = null, TranscriptViewOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        options ??= new TranscriptViewOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Height, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.CacheByteBudget, nameof(options));
        if (!Enum.IsDefined(options.History)) throw new ArgumentOutOfRangeException(nameof(options));

        _model = model;
        _renderers = renderers ?? new TranscriptRenderers();
        _height = options.Height;
        _history = options.History;
        _presentationEpoch = model.HistoryEpoch;
        CacheByteBudget = options.CacheByteBudget;
        _layoutCache = new TranscriptLayoutCache(options.CacheByteBudget, PrepareEntry, options.Counters);
        ObserveModel(model);
    }

    /// <summary>The transcript this view shows.</summary>
    public TranscriptModel Model => _model;

    /// <inheritdoc />
    public long HistoryRevision => _model.HistoryEpoch;

    /// <inheritdoc />
    public bool IsFullScreen => false;

    /// <inheritdoc />
    public ManagedTerminalRecoveryPolicy HistoryResetPolicy => _model.HistoryResetPolicy switch
    {
        HistoryChangePolicy.ClearAndReplay => ManagedTerminalRecoveryPolicy.ClearAndReplay,
        HistoryChangePolicy.SwitchToAlternateScreen => ManagedTerminalRecoveryPolicy.SwitchToAlternateScreen,
        _ => ManagedTerminalRecoveryPolicy.VisibleEpochBoundary
    };

    /// <summary>The most rows the view shows.</summary>
    public int Height
    {
        get => _height;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            SetLayout(ref _height, value);
        }
    }

    /// <inheritdoc />
    public bool IsFocused { get => _isFocused; set => SetPaint(ref _isFocused, value); }

    /// <summary>Sets <see cref="Height"/> to the rows a layout gives the view, at least one.</summary>
    public void AllocateHeight(int rows) => Height = Math.Max(1, rows);

    /// <summary>Where older history lives.</summary>
    public TranscriptHistoryPresentation History
    {
        get => _history;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            SetLayout(ref _history, value);
        }
    }

    /// <summary>The most bytes of rendered entries kept for reuse.</summary>
    public long CacheByteBudget { get; }

    /// <summary>Rows between the bottom of the viewport and the newest row; zero when scrolled to the end.</summary>
    public int ScrollOffset => _scrollOffset;

    internal TranscriptViewDiagnostics LastDiagnostics { get; private set; } = TranscriptViewDiagnostics.Empty;

    // Entries are captured per width, theme and color system; animation time does not change them.
    private static readonly ComponentDependencies TranscriptDependencies = new(
        RenderContextFields.All & ~RenderContextFields.Elapsed, RenderContextFields.All & ~RenderContextFields.Elapsed);

    /// <inheritdoc />
    public override ComponentDependencies Dependencies => TranscriptDependencies;

    /// <inheritdoc />
    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        if (_history != TranscriptHistoryPresentation.TerminalScrollback)
        {
            var refresh = new TranscriptViewDiagnosticsBuilder();
            RefreshCache(in context, constraints.MaxWidth, ref refresh);
            return new(Math.Min(constraints.MaxWidth, 20), constraints.MaxWidth, Height);
        }
        var diagnostics = new TranscriptViewDiagnosticsBuilder();
        RefreshCache(in context, constraints.MaxWidth, ref diagnostics);
        BuildVisibleRowsFromBottom(in context, constraints.MaxWidth, ref diagnostics);
        var height = _visibleRows.Count;
        _layoutCache.EndProjection();
        return new(Math.Min(constraints.MaxWidth, 20), constraints.MaxWidth, height);
    }

    /// <inheritdoc />
    public override void Render(in RenderContext context, ref DisplayListBuilder output)
        => RenderRows(in context, output.MaxWidth, ref output);

    /// <inheritdoc />
    public override bool HandleInput(in TuiInputEvent input)
    {
        if (_history == TranscriptHistoryPresentation.TerminalScrollback && _model.CommittedCount == _model.Count)
            return false;

        if ((input.Modifiers & (KeyModifiers.Ctrl | KeyModifiers.Alt)) != 0)
            return false;

        if (input.Key is KeyCode.PageUp or KeyCode.PageDown && TryNavigateFocusedMarkdownPage(input.Key == KeyCode.PageDown))
            return true;

        switch (input.Key)
        {
            case KeyCode.PageUp:
                ScrollUp(Height);
                return true;
            case KeyCode.PageDown:
                SetPaint(ref _scrollOffset, Math.Max(0, _scrollOffset - Height));
                return true;
            case KeyCode.UpArrow when _isFocused:
                ScrollUp(1);
                return true;
            case KeyCode.DownArrow when _isFocused:
                SetPaint(ref _scrollOffset, Math.Max(0, _scrollOffset - 1));
                return true;
            // An offset past the oldest row is clamped to it when the view is laid out.
            case KeyCode.Home when _isFocused:
                SetPaint(ref _scrollOffset, int.MaxValue);
                return true;
            case KeyCode.End when _isFocused:
                SetPaint(ref _scrollOffset, 0);
                return true;
            default:
                return false;
        }
    }

    private void ScrollUp(int rows)
        => SetPaint(ref _scrollOffset, _scrollOffset > int.MaxValue - rows ? int.MaxValue : _scrollOffset + rows);

    /// <summary>
    /// Copies a visual selection inside a <see cref="MarkdownCell"/> entry as text, without borders, list markers or
    /// other decoration, and with terminal control characters replaced.
    /// </summary>
    /// <param name="entryId">The entry id.</param>
    /// <param name="selection">The selection, relative to the Markdown body.</param>
    /// <param name="text">The copied text.</param>
    /// <returns><see langword="false"/> when the entry is not a Markdown entry shown by the built-in renderer, or the view has not rendered yet.</returns>
    public bool TryGetClipboardText(string entryId, MarkdownVisualSelection selection, out string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        text = string.Empty;
        if (!_cacheInitialized) return false;
        TranscriptEntry? entry = null;
        for (var index = _entries.Count - 1; index >= 0; index--)
        {
            if (!string.Equals(_entries[index].Id, entryId, StringComparison.Ordinal)) continue;
            entry = _entries[index];
            break;
        }
        if (entry is null || !_renderers.TryGetMarkdownLayout(entry, _renderWidth, _renderTheme, _renderColorSystem,
                out var cell, out var options, out _))
            return false;
        var layout = cell.Stream.Projection.PrepareVisible(cell.Stream.Document, options, MarkdownStreamView.SharedEngine);
        text = cell.Stream.Projection.GetSafeClipboardText(layout, selection);
        return true;
    }

    /// <summary>Releases the rendered entries kept for reuse.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _layoutCache.Dispose();
        _renderedEntries.Clear();
        _continuation.Clear();
        _continuationId = null;
        _publishedMarkdown.Clear();
        _pendingMarkdown = null;
        _pendingScrollback = null;
        foreach (var stream in _observedStreams) StopObservingModel(stream);
        _observedStreams.Clear();
    }

    /// <inheritdoc />
    public void ResetPresentation(long presentationEpoch, in RenderContext context)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(presentationEpoch);
        if (_pendingScrollback is not null)
        {
            _committedCount -= _pendingEntryCount;
            _pendingEntryCount = 0;
            _pendingScrollback = null;
        }
        _presentationEpoch = presentationEpoch;
        _model.ResetPublication();
        _publishedMarkdown.Clear();
        _continuationId = null;
        _continuationAccepted = false;
        _continuation.Clear();
        _pendingContinuationRows = 0;
        _pendingMarkdown = null;
        _committedRowSequence = 0;
        InvalidateLayout();
        var diagnostics = new TranscriptViewDiagnosticsBuilder();
        RefreshCache(in context, context.Width, ref diagnostics);
    }

    /// <inheritdoc />
    public ScrollbackBatch? PrepareScrollback(in RenderContext context, int maxRows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);
        if (_pendingScrollback is not null) return _pendingScrollback;

        var diagnostics = new TranscriptViewDiagnosticsBuilder();
        RefreshCache(in context, context.Width, ref diagnostics);
        if (_history != TranscriptHistoryPresentation.TerminalScrollback) return null;

        var rows = new List<ScrollbackRow>();
        var entryCount = 0;
        _layoutCache.BeginProjection();
        try
        {
            for (var index = _committedCount; index < _entries.Count; index++)
            {
                var source = _entries[index];
                if (source.Commit == TranscriptCommitPolicy.Never) break;
                if (_continuationId == source.Id)
                {
                    WrapContinuation(context.Width);
                    var take = Math.Min(maxRows - rows.Count, _continuation.Count);
                    rows.AddRange(_continuation.Take(take));
                    _pendingContinuationRows = take;
                    if (take == _continuation.Count) entryCount++;
                    break;
                }
                var mutable = IsMutable(source);
                var rendered = GetRenderedEntry(index, in context, context.Width, ref diagnostics);
                var startRow = PublishedRows(source, in context, context.Width);
                var endRow = rendered.LineCount;
                var sourceEnd = 0;
                MarkdownMessageDocument? document = null;
                if (mutable)
                {
                    if (!TryMarkdownLayout(source, in context, context.Width, out document, out var layout, out var rowOffset)) break;
                    // Reference-style syntax may resolve only when a later definition arrives.
                    // Keep that candidate mutable rather than publishing a layout that can change.
                    if ((document.Parsed.Features & (MarkdownDocumentFeatures.ReferenceDefinitions |
                        MarkdownDocumentFeatures.ExtensionGlobalState)) != 0) break;
                    endRow = 0;
                    for (var row = 0; row < layout.Rows.Length; row++)
                    {
                        var mapped = layout.Rows[row];
                        if (mapped.Kind == MarkdownLayoutRowKind.LiteralTail) break;
                        if (mapped.SourceEndExclusive is not { } end) continue;
                        if (end > document.StableSourceLength) break;
                        endRow = row + 1;
                        sourceEnd = end;
                    }
                    if (document.Parsed.Source.AsSpan(0, sourceEnd).IndexOf('[') >= 0) break;
                    if (endRow > 0) endRow += rowOffset;
                    endRow = Math.Min(endRow, rendered.LineCount);
                    if (endRow <= startRow) break;
                }
                var spacing = mutable ? 0 : source.Spacing;
                if (endRow - startRow + spacing > maxRows - rows.Count)
                {
                    if (rows.Count > 0) break;
                    if (mutable)
                    {
                        // Publish only complete stable source ranges. An oversized block stays
                        // mutable until finalization, when it can use a frozen continuation.
                        TryMarkdownLayout(source, in context, context.Width, out document, out var boundedLayout, out var rowOffset);
                        var limit = startRow + maxRows - rowOffset;
                        endRow = startRow;
                        sourceEnd = 0;
                        for (var row = 0; row < Math.Min(limit, boundedLayout.Rows.Length); row++)
                        {
                            if (boundedLayout.Rows[row].SourceEndExclusive is not { } end ||
                                end > document.StableSourceLength) continue;
                            // Repeated source ends belong to one block; do not split its rows.
                            if (row + 1 < boundedLayout.Rows.Length &&
                                boundedLayout.Rows[row + 1].SourceEndExclusive == end) continue;
                            endRow = row + 1 + rowOffset;
                            sourceEnd = end;
                        }
                        if (endRow <= startRow) break;
                    }
                    else
                    {
                        _continuationId = source.Id;
                        _continuationWidth = context.Width;
                        _continuationAccepted = false;
                        for (var line = startRow; line < endRow; line++)
                            _continuation.Add(rendered.CreateScrollbackRow($"{source.Id}:{line}", line));
                        for (var line = 0; line < spacing; line++)
                            _continuation.Add(new ScrollbackRow($"{source.Id}:space:{line}", Array.Empty<ScrollbackCell>()));
                        rows.AddRange(_continuation.Take(maxRows));
                        _pendingContinuationRows = maxRows;
                        break;
                    }
                }
                for (var line = startRow; line < endRow; line++)
                    rows.Add(rendered.CreateScrollbackRow($"{source.Id}:{line}", line));
                for (var line = 0; line < spacing; line++)
                    rows.Add(new ScrollbackRow($"{source.Id}:space:{line}", Array.Empty<ScrollbackCell>()));
                if (mutable)
                {
                    _pendingMarkdown = new(source.Id, new PublishedMarkdownPrefix(document!, sourceEnd));
                    break;
                }
                entryCount++;
            }
        }
        finally { _layoutCache.EndProjection(); }
        if (rows.Count == 0 && entryCount == 0) return null;
        InvalidateLayout();
        _pendingEntryCount = entryCount;
        _committedCount += entryCount;
        _pendingScrollback = new ScrollbackBatch(_presentationEpoch, _committedRowSequence, rows.ToArray());
        return _pendingScrollback;
    }

    /// <inheritdoc />
    public void CommitScrollback(ScrollbackBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (!ReferenceEquals(batch, _pendingScrollback))
            throw new InvalidOperationException("Only the currently prepared scrollback batch can be committed.");

        for (var index = _committedCount - _pendingEntryCount; index < _committedCount; index++)
            _publishedMarkdown.Remove(_entries[index].Id);
        _model.CommitPrefix(_committedCount - _pendingEntryCount, _pendingEntryCount);
        if (_pendingMarkdown is { } partial)
        {
            _publishedMarkdown[partial.Key] = partial.Value;
            _model.CommitPartialMarkdown(partial.Key, partial.Value.Document.Source[..partial.Value.SourceEnd]);
        }
        if (_pendingContinuationRows > 0)
        {
            _continuation.RemoveRange(0, _pendingContinuationRows);
            if (_continuation.Count == 0) _continuationId = null;
            else { _model.CommitPartialFinal(_continuationId!); _continuationAccepted = true; }
        }
        _pendingContinuationRows = 0;
        _pendingMarkdown = null;
        _committedRowSequence += batch.Rows.Count;
        _pendingEntryCount = 0;
        _pendingScrollback = null;
    }

    /// <inheritdoc />
    public void RollbackScrollback(ScrollbackBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (!ReferenceEquals(batch, _pendingScrollback))
            throw new InvalidOperationException("Only the currently prepared scrollback batch can be rolled back.");
        _committedCount -= _pendingEntryCount;
        _pendingEntryCount = 0;
        _pendingScrollback = null;
        _pendingMarkdown = null;
        _pendingContinuationRows = 0;
        if (!_continuationAccepted) { _continuationId = null; _continuation.Clear(); }
        InvalidateLayout();
    }

    // A final entry whose Markdown is still streaming is treated like a live one: only its stable start can publish.
    private static bool IsMutable(TranscriptEntry entry)
        => entry.State != TranscriptEntryState.Final ||
           entry.Cell is MarkdownCell { Stream.State: MarkdownMessageState.Streaming };

    private void WrapContinuation(int width)
    {
        if (_continuationWidth == width) return;
        _continuationWidth = width;
        if (_continuation.All(row => row.Cells.Sum(cell => cell.DisplayWidth) <= width)) return;
        var wrapped = new List<ScrollbackRow>();
        foreach (var row in _continuation)
        {
            var cells = new List<ScrollbackCell>();
            var columns = 0;
            var part = 0;
            foreach (var cell in row.Cells)
            {
                if (columns > 0 && columns + cell.DisplayWidth > width)
                {
                    wrapped.Add(new ScrollbackRow($"{row.Id}:wrap:{part++}", cells.ToArray()));
                    cells.Clear();
                    columns = 0;
                }
                cells.Add(cell);
                columns += cell.DisplayWidth;
            }
            wrapped.Add(new ScrollbackRow($"{row.Id}:wrap:{part}", cells.ToArray()));
        }
        _continuation = wrapped;
    }

    private int PublishedRows(TranscriptEntry entry, in RenderContext context, int width)
    {
        var prefix = _pendingMarkdown is { } pending && pending.Key == entry.Id ? pending.Value :
            _publishedMarkdown.GetValueOrDefault(entry.Id);
        if (prefix is null) return 0;
        if (!TryMarkdownLayout(entry, in context, width, out var document, out var layout, out var rowOffset))
            throw new InvalidOperationException("A published Markdown range cannot be replaced by another cell type.");
        var source = document.Source;
        var accepted = prefix.Document.Source;
        if (source.Length < prefix.SourceEnd ||
            !source.AsSpan(0, prefix.SourceEnd).SequenceEqual(accepted.AsSpan(0, prefix.SourceEnd)))
            throw new InvalidOperationException("A published Markdown prefix changed without a history transition.");
        var rows = 0;
        for (var row = 0; row < layout.Rows.Length; row++)
        {
            if (layout.Rows[row].SourceEndExclusive is not { } end) continue;
            if (end > prefix.SourceEnd) break;
            rows = row + 1;
        }
        return rows + (rows > 0 ? rowOffset : 0);
    }

    private bool TryMarkdownLayout(TranscriptEntry entry, in RenderContext context, int width,
        out MarkdownMessageDocument document, out MarkdownLayout layout, out int rowOffset)
    {
        if (!_renderers.TryGetMarkdownLayout(entry, width, context.Theme, context.ColorSystem,
                out var cell, out var options, out rowOffset))
        {
            document = null!;
            layout = null!;
            return false;
        }
        document = cell.Stream.Document;
        layout = cell.Stream.Projection.PrepareVisible(document, options, MarkdownStreamView.SharedEngine);
        return layout.DegradationReason == MarkdownDegradationReason.None &&
            layout.Key.Mode == MarkdownPresentationMode.Rich;
    }

    private bool TryNavigateFocusedMarkdownPage(bool forward)
    {
        if (!_cacheInitialized) return false;
        for (var index = _entries.Count - 1; index >= _committedCount; index--)
        {
            var entry = _entries[index];
            if (!_renderers.TryGetMarkdownLayout(entry, _renderWidth, _renderTheme, _renderColorSystem,
                    out var cell, out var options, out _))
                continue;
            var document = cell.Stream.Document;
            var projection = cell.Stream.Projection;
            projection.Prepare(document, options, MarkdownStreamView.SharedEngine);
            if (!projection.TryNavigateRawPage(document, options, MarkdownStreamView.SharedEngine, forward)) continue;
            _layoutCache.Remove(entry);
            _renderedEntries[index] = null;
            InvalidateLayout();
            return true;
        }
        return false;
    }

    private void RenderRows(in RenderContext context, int maxWidth, ref DisplayListBuilder output)
    {
        if (Height <= 0 || maxWidth <= 0)
        {
            LastDiagnostics = TranscriptViewDiagnostics.Empty;
            return;
        }

        var diagnostics = new TranscriptViewDiagnosticsBuilder();
        RefreshCache(in context, maxWidth, ref diagnostics);
        if (_entries.Count == 0)
        {
            LastDiagnostics = diagnostics.ToDiagnostics();
            return;
        }

        BuildVisibleRowsFromBottom(in context, maxWidth, ref diagnostics);
        for (var i = 0; i < _visibleRows.Count; i++)
        {
            if (i > 0) output.WriteLineBreak();
            WriteVisibleRow(_visibleRows[i], ref output);
        }
        _layoutCache.EndProjection();

        diagnostics.RenderedRows = _visibleRows.Count;
        LastDiagnostics = diagnostics.ToDiagnostics();
    }

    private void RefreshCache(in RenderContext context, int maxWidth, ref TranscriptViewDiagnosticsBuilder diagnostics)
    {
        _viewportWidth = context.ViewportWidth;
        _viewportHeight = context.ViewportHeight;
        var modelVersion = _model.Version;
        var themeKey = context.Theme.Key;
        if (_cacheInitialized &&
            modelVersion == _modelVersion &&
            maxWidth == _renderWidth &&
            themeKey == _renderThemeKey &&
            context.ColorSystem == _renderColorSystem &&
            _renderers.Revision == _renderRendererRevision)
            return;

        if (!_cacheInitialized ||
            maxWidth != _renderWidth ||
            themeKey != _renderThemeKey ||
            context.ColorSystem != _renderColorSystem ||
            _renderers.Revision != _renderRendererRevision)
            _renderedEntries.Clear();

        var snapshot = _model.Snapshot();
        _entries = snapshot.Entries;
        _committedCount = snapshot.CommittedCount;
        foreach (var index in _renderedEntries.Keys.ToArray())
        {
            var rendered = _renderedEntries[index];
            if (index < _committedCount || index >= _entries.Count || rendered is null ||
                !ReferenceEquals(rendered.Source, _entries[index]) || rendered.IsDisposed)
                _renderedEntries.Remove(index);
        }

        if (modelVersion != _modelVersion || !_cacheInitialized) SyncObservedStreams();
        _modelVersion = modelVersion;
        _renderWidth = maxWidth;
        _renderThemeKey = themeKey;
        _renderTheme = context.Theme;
        _renderColorSystem = context.ColorSystem;
        _renderRendererRevision = _renderers.Revision;
        _cacheInitialized = true;
    }

    // Observe the streams of Markdown entries that can still change and are not yet in scrollback, so an append
    // redraws the view; stop observing streams that finished or left the transcript.
    private void SyncObservedStreams()
    {
        if (_disposed) return;
        _streamScratch.Clear();
        for (var index = _committedCount; index < _entries.Count; index++)
            if (_entries[index].Cell is MarkdownCell { Stream: { State: MarkdownMessageState.Streaming } stream })
                _streamScratch.Add(stream);
        foreach (var stream in _observedStreams)
            if (!_streamScratch.Contains(stream)) StopObservingModel(stream);
        foreach (var stream in _streamScratch)
            if (!_observedStreams.Contains(stream)) ObserveModel(stream);
        _observedStreams.Clear();
        _observedStreams.UnionWith(_streamScratch);
        _streamScratch.Clear();
    }

    private void BuildVisibleRowsFromBottom(in RenderContext context, int maxWidth, ref TranscriptViewDiagnosticsBuilder diagnostics)
    {
        _visibleRows.Clear();
        _layoutCache.BeginProjection();
        var rowsToSkip = _scrollOffset;
        var totalRows = 0;

        var visibleRowLimit = Height;
        for (var index = _entries.Count - 1; index >= _committedCount && _visibleRows.Count < visibleRowLimit; index--)
        {
            var continuation = _entries[index].Id == _continuationId;
            var lineCount = continuation ? Math.Max(0, _continuation.Count - _entries[index].Spacing) :
                GetRenderedEntry(index, in context, maxWidth, ref diagnostics).LineCount;
            var firstLine = continuation ? _pendingContinuationRows : PublishedRows(_entries[index], in context, maxWidth);
            for (var line = lineCount - 1; line >= firstLine && _visibleRows.Count < visibleRowLimit; line--)
            {
                totalRows++;
                if (rowsToSkip > 0) rowsToSkip--;
                else _visibleRows.Add(new VisibleTranscriptRow(index, line));
            }

            if (index > _committedCount)
            {
                for (var spacing = 0;
                     spacing < _entries[index - 1].Spacing && _visibleRows.Count < visibleRowLimit;
                     spacing++)
                {
                    totalRows++;
                    if (rowsToSkip > 0) rowsToSkip--;
                    else _visibleRows.Add(VisibleTranscriptRow.Blank);
                }
            }
        }

        if (_visibleRows.Count < Height && _scrollOffset > 0)
        {
            SetPaint(ref _scrollOffset, Math.Max(0, totalRows - Height));
            BuildVisibleRowsFromBottom(in context, maxWidth, ref diagnostics);
            return;
        }

        _visibleRows.Reverse();
    }

    private PreparedTranscriptEntry GetRenderedEntry(int index, in RenderContext context, int maxWidth,
        ref TranscriptViewDiagnosticsBuilder diagnostics)
    {
        diagnostics.EntriesVisited++;
        var entry = _entries[index];
        var key = new TranscriptLayoutKey(maxWidth, context.Theme.Key, context.ColorSystem, _renderers.Revision,
            entry.Cell is MarkdownCell markdown ? markdown.Stream.Version : 0);
        var rendered = _renderedEntries.GetValueOrDefault(index);
        if (rendered is not null && !rendered.IsDisposed && rendered.Key == key)
        {
            rendered = _layoutCache.Resolve(entry, key);
            _renderedEntries[index] = rendered;
            diagnostics.CacheHits++;
            diagnostics.RowsMeasured++;
            return rendered;
        }

        diagnostics.CacheMisses++;
        diagnostics.RowsCaptured++;
        rendered = _layoutCache.Resolve(entry, key);
        _renderedEntries[index] = rendered;
        if (_layoutCache.LastResolveWasHit)
        {
            diagnostics.CacheHits++;
            diagnostics.CacheMisses--;
            diagnostics.RowsCaptured--;
        }
        diagnostics.RowsMeasured++;
        return rendered;
    }

    private void WriteVisibleRow(VisibleTranscriptRow row, ref DisplayListBuilder output)
    {
        if (row.IsBlank) return;

        if (_entries[row.EntryIndex].Id == _continuationId)
        {
            foreach (var cell in _continuation[row.LineIndex].Cells)
                output.Write(cell.Grapheme, cell.Style, cell.Metadata);
            return;
        }
        var entry = _renderedEntries[row.EntryIndex]
            ?? throw new InvalidOperationException("Visible transcript row was not captured.");
        entry.WriteLine(row.LineIndex, ref output);
    }

    private PreparedTranscriptEntry PrepareEntry(TranscriptEntry entry, TranscriptLayoutKey key)
    {
        var context = new RenderContext(key.Width, Math.Max(1, Height), _renderTheme, key.ColorSystem)
        {
            ViewportWidth = Math.Max(key.Width, _viewportWidth),
            ViewportHeight = Math.Max(1, _viewportHeight)
        };
        var component = _renderers.Create(entry, key.Width, _renderTheme, key.ColorSystem);
        var measuredHeight = Math.Max(1, component.Measure(in context,
            HPD.TUI.Layout.LayoutConstraints.Loose(key.Width, context.Height)).Height);
        var captureHeight = measuredHeight;
        while (true)
        {
            var grid = new TerminalGrid(key.Width, captureHeight);
            TuiCapture.RenderRegionToGrid(component, grid, in context);
            // A component that moved below the last row or broke past it did not fit: capture it taller.
            if (grid.CursorY < grid.Height && !grid.Overflowed)
                return new PreparedTranscriptEntry(entry, key, grid, Math.Max(1, TuiCapture.GetUsedLineCount(grid)));
            grid.Dispose();
            captureHeight = checked(captureHeight * 2);
        }
    }
}

internal sealed record TranscriptViewDiagnostics(
    int EntriesVisited,
    int RowsMeasured,
    int RowsCaptured,
    int CacheHits,
    int CacheMisses,
    int RenderedRows)
{
    public static TranscriptViewDiagnostics Empty { get; } = new(0, 0, 0, 0, 0, 0);
}

internal struct TranscriptViewDiagnosticsBuilder
{
    public int EntriesVisited;
    public int RowsMeasured;
    public int RowsCaptured;
    public int CacheHits;
    public int CacheMisses;
    public int RenderedRows;

    public readonly TranscriptViewDiagnostics ToDiagnostics()
        => new(EntriesVisited, RowsMeasured, RowsCaptured, CacheHits, CacheMisses, RenderedRows);
}

internal readonly record struct VisibleTranscriptRow(int EntryIndex, int LineIndex)
{
    public static VisibleTranscriptRow Blank { get; } = new(-1, -1);

    public bool IsBlank => EntryIndex < 0;
}
