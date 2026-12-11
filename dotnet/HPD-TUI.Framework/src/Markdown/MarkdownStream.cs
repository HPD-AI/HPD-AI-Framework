using HPD.TUI.Models;

namespace HPD.TUI.Markdown;

/// <summary>Options for a <see cref="MarkdownStream"/>.</summary>
public sealed record MarkdownStreamOptions
{
    /// <summary>How the unfinished last line is shown while streaming. Defaults to <see cref="MarkdownIncompleteLinePolicy.StreamRich"/>.</summary>
    public MarkdownIncompleteLinePolicy IncompleteLines { get; init; } = MarkdownIncompleteLinePolicy.StreamRich;

    /// <summary>The most source, in UTF-16 code units, the stream accepts. Defaults to 4 Mi.</summary>
    public int MaxSourceLength { get; init; } = 4 * 1024 * 1024;

    /// <summary>The parser to use, or <see langword="null"/> for the default Markdig-based parser.</summary>
    public IMarkdownDocumentParser? Parser { get; init; }

    /// <summary>The Markdown pipeline to use, or <see langword="null"/> for <see cref="MarkdownPipelineFactory.CreateDefault"/>.</summary>
    public MarkdownPipelineDescriptor? Pipeline { get; init; }
}

/// <summary>
/// A Markdown message that arrives in pieces, such as a model response. Append source as it arrives; views that show
/// the stream redraw, and only the changed tail is parsed and laid out again.
/// </summary>
/// <remarks>
/// Change a stream on the application's dispatcher. Appends are coalesced: source appended between two frames is
/// parsed once, when the next frame reads <see cref="Document"/>.
/// </remarks>
public sealed class MarkdownStream : TuiModel
{
    private readonly MarkdownStreamSession _session;
    private MarkdownMessageDocument _document;
    private bool _dirty;

    /// <summary>Creates an empty, streaming message.</summary>
    /// <param name="id">The message id.</param>
    /// <param name="options">Stream options, or <see langword="null"/> for the defaults.</param>
    public MarkdownStream(string id, MarkdownStreamOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Options = options ?? new MarkdownStreamOptions();
        _session = new MarkdownStreamSession(id, Options.IncompleteLines, Options.Parser, Options.Pipeline,
            Options.MaxSourceLength);
        _document = _session.Refresh().Document;
    }

    /// <summary>The message id.</summary>
    public string Id => _session.MessageId;

    /// <summary>The options the stream was created with.</summary>
    public MarkdownStreamOptions Options { get; }

    /// <summary>The lifecycle state.</summary>
    public MarkdownMessageState State => _session.State;

    /// <summary>An immutable snapshot of the current source and state.</summary>
    public MarkdownMessageDocument Document
    {
        get
        {
            if (_dirty)
            {
                _document = _session.Refresh().Document;
                _dirty = false;
            }
            return _document;
        }
    }

    internal MarkdownMessageProjection Projection => _session.Projection;

    internal MarkdownStreamSession Session => _session;

    /// <summary>Appends source. Throws once the stream has finished or when the source would exceed <see cref="MarkdownStreamOptions.MaxSourceLength"/>.</summary>
    /// <param name="delta">The source to append.</param>
    public void Append(string delta)
    {
        if (!_session.Append(delta).SourceChanged) return;
        _dirty = true;
        OnChanged(ModelChange.Layout);
    }

    /// <summary>Marks the stream completed and parses all source, including an unfinished last line.</summary>
    public void Complete() => Finish(_session.Complete());

    /// <summary>Marks the stream interrupted, keeping the source received so far.</summary>
    public void Interrupt() => Finish(_session.Interrupt());

    /// <summary>Marks the stream cancelled, keeping the source received so far.</summary>
    public void Cancel() => Finish(_session.Cancel());

    /// <summary>Marks the stream failed, keeping the source received so far.</summary>
    /// <param name="detail">An optional failure detail, kept on <see cref="MarkdownMessageDocument.FailureDetail"/>.</param>
    public void Fail(string? detail = null) => Finish(_session.Fail(detail));

    /// <summary>The source with terminal control characters replaced, safe to copy or export.</summary>
    public string GetDisplayText() => Document.GetSafeDisplayText();

    private void Finish(MarkdownStreamUpdate update)
    {
        _document = update.Document;
        _dirty = false;
        OnChanged(ModelChange.Layout);
    }
}
