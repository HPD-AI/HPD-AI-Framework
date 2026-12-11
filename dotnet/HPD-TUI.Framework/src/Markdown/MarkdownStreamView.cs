using HPD.TUI.Core;

namespace HPD.TUI.Markdown;

/// <summary>
/// Shows a <see cref="MarkdownStream"/> and redraws as source is appended. Only the changed tail is laid out again.
/// </summary>
/// <remarks>
/// A message too large for rich layout falls back to plain text in pages; PageDown and PageUp move between them.
/// </remarks>
public sealed class MarkdownStreamView : Component
{
    internal static readonly MarkdownLayoutEngine SharedEngine = new();
    private readonly MarkdownTheme? _theme;
    private MarkdownLayoutOptions? _lastOptions;
    private Theme? _derivedFrom;
    private MarkdownTheme? _derived;

    /// <summary>Creates a view over a stream.</summary>
    /// <param name="stream">The stream to show.</param>
    /// <param name="theme">The Markdown palette, or <see langword="null"/> to derive one from the UI theme.</param>
    public MarkdownStreamView(MarkdownStream stream, MarkdownTheme? theme = null)
    {
        Stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _theme = theme;
        ObserveModel(stream);
    }

    /// <summary>The stream this view shows.</summary>
    public MarkdownStream Stream { get; }

    /// <inheritdoc />
    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var width = Math.Max(1, constraints.MaxWidth);
        var layout = Resolve(in context, width);
        return new(Math.Min(width, 1), width, layout.Height);
    }

    /// <inheritdoc />
    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        if (output.MaxWidth <= 0) return;
        var layout = Resolve(in context, output.MaxWidth);
        for (var row = 0; row < layout.Rows.Length && output.CursorY < context.Height; row++)
        {
            if (row > 0 && !output.WriteLineBreak()) break;
            foreach (var run in layout.Rows[row].Line.Runs)
                output.Write(run.Text, run.Style, new TerminalRunMetadata(run.Hyperlink));
        }
    }

    /// <inheritdoc />
    public override bool HandleInput(in TuiInputEvent input)
    {
        if (input.Key is not (KeyCode.PageDown or KeyCode.PageUp) || _lastOptions is not { } options) return false;
        if (!Stream.Projection.TryNavigateRawPage(Stream.Document, options, SharedEngine, input.Key == KeyCode.PageDown))
            return false;
        InvalidateLayout();
        return true;
    }

    private MarkdownLayout Resolve(in RenderContext context, int width)
    {
        var options = new MarkdownLayoutOptions(width, _theme ?? Derive(context.Theme), context.ColorSystem);
        _lastOptions = options;
        return Stream.Projection.PrepareVisible(Stream.Document, options, SharedEngine);
    }

    private MarkdownTheme Derive(Theme theme)
    {
        if (!ReferenceEquals(theme, _derivedFrom) || _derived is null)
        {
            _derived = MarkdownTheme.FromTheme(theme);
            _derivedFrom = theme;
        }
        return _derived;
    }
}
