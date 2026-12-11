using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Markdown;
using HPD.TUI.Utilities;

namespace HPD.TUI.Transcript;

/// <summary>What a transcript renderer receives for one entry.</summary>
/// <typeparam name="TCell">The cell type the renderer handles.</typeparam>
public sealed class TranscriptRenderContext<TCell>
    where TCell : TranscriptCell
{
    internal TranscriptRenderContext(TranscriptEntry entry, TCell cell, int width, Theme theme, ColorSystem colorSystem)
    {
        Entry = entry;
        Cell = cell;
        Width = width;
        Theme = theme;
        ColorSystem = colorSystem;
    }

    /// <summary>The entry being rendered.</summary>
    public TranscriptEntry Entry { get; }

    /// <summary>The entry's cell.</summary>
    public TCell Cell { get; }

    /// <summary>The available width in columns, including the indent.</summary>
    public int Width { get; }

    /// <summary>The UI theme.</summary>
    public Theme Theme { get; }

    /// <summary>The terminal color system.</summary>
    public ColorSystem ColorSystem { get; }

    /// <summary>Spaces for the entry's <see cref="TranscriptEntry.Depth"/>: two per level.</summary>
    public string Indent => TranscriptRendering.IndentFor(Entry.Depth);
}

/// <summary>
/// Maps transcript cell types to the components that show them. <see cref="TextCell"/>, <see cref="MarkdownCell"/>,
/// <see cref="NoticeCell"/> and <see cref="ComponentCell"/> are registered already; adding a renderer for one of them
/// replaces the default.
/// </summary>
/// <remarks>
/// A replaced <see cref="MarkdownCell"/> renderer still redraws as its stream changes, but the transcript can no longer
/// write the stable start of a still-streaming message into scrollback, page through raw pages, or copy semantic text:
/// it treats the message as one block that is written once it is final.
/// </remarks>
public sealed class TranscriptRenderers
{
    private readonly Dictionary<Type, Func<TranscriptEntry, int, Theme, ColorSystem, IComponent>> _renderers = [];
    private Func<TranscriptRenderContext<MarkdownCell>, MarkdownTheme?>? _markdownTheme;
    private Theme? _derivedFrom;
    private MarkdownTheme? _derived;

    /// <summary>Creates renderers with the built-in cells registered.</summary>
    public TranscriptRenderers()
    {
        AddCore<TextCell>(RenderText);
        AddCore<MarkdownCell>(RenderMarkdown);
        AddCore<NoticeCell>(RenderNotice);
        AddCore<ComponentCell>(RenderComponent);
        BuiltInMarkdown = true;
    }

    internal long Revision { get; private set; } = 1;

    internal bool BuiltInMarkdown { get; private set; }

    /// <summary>Registers the renderer for <typeparamref name="TCell"/>, replacing any earlier one.</summary>
    /// <param name="create">Creates the component for one entry.</param>
    /// <returns>This instance.</returns>
    public TranscriptRenderers Add<TCell>(Func<TranscriptRenderContext<TCell>, IComponent> create)
        where TCell : TranscriptCell
    {
        ArgumentNullException.ThrowIfNull(create);
        AddCore(create);
        if (typeof(TCell) == typeof(MarkdownCell)) BuiltInMarkdown = false;
        return this;
    }

    /// <summary>
    /// Chooses the Markdown palette the built-in <see cref="MarkdownCell"/> renderer uses for each cell. Return
    /// <see langword="null"/> to use the palette derived from the UI theme.
    /// </summary>
    /// <param name="select">Picks the palette for one cell.</param>
    /// <returns>This instance.</returns>
    public TranscriptRenderers UseMarkdownTheme(Func<TranscriptRenderContext<MarkdownCell>, MarkdownTheme?> select)
    {
        _markdownTheme = select ?? throw new ArgumentNullException(nameof(select));
        Revision++;
        return this;
    }

    /// <summary>Creates the component for an entry. Cells with no renderer show their type name.</summary>
    public IComponent Create(TranscriptEntry entry, int width, Theme theme, ColorSystem colorSystem)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(theme);
        return _renderers.TryGetValue(entry.Cell.GetType(), out var create)
            ? create(entry, width, theme, colorSystem)
            : new Text(entry.Cell.GetType().Name, theme.Border);
    }

    /// <summary>
    /// Gets the Markdown layout options the built-in renderer uses for a <see cref="MarkdownCell"/> entry, and the
    /// fixed number of rows it draws above the Markdown.
    /// </summary>
    internal bool TryGetMarkdownLayout(TranscriptEntry entry, int width, Theme theme, ColorSystem colorSystem,
        out MarkdownCell cell, out MarkdownLayoutOptions options, out int rowOffset)
    {
        if (!BuiltInMarkdown || entry.Cell is not MarkdownCell markdown)
        {
            cell = null!;
            options = default;
            rowOffset = -1;
            return false;
        }
        cell = markdown;
        options = MarkdownOptions(new TranscriptRenderContext<MarkdownCell>(entry, markdown, width, theme, colorSystem));
        rowOffset = markdown.Title is null ? 0 : 1;
        return true;
    }

    private void AddCore<TCell>(Func<TranscriptRenderContext<TCell>, IComponent> create)
        where TCell : TranscriptCell
    {
        _renderers[typeof(TCell)] = (entry, width, theme, colorSystem) =>
        {
            var context = new TranscriptRenderContext<TCell>(entry, (TCell)entry.Cell, width, theme, colorSystem);
            return create(context) ?? throw new InvalidOperationException(
                $"The transcript renderer for '{typeof(TCell).Name}' returned null.");
        };
        Revision++;
    }

    private MarkdownLayoutOptions MarkdownOptions(TranscriptRenderContext<MarkdownCell> context)
    {
        var inset = context.Indent.Length + (context.Cell.Title is null ? 0 : 2);
        var theme = _markdownTheme?.Invoke(context) ?? Derive(context.Theme);
        return new MarkdownLayoutOptions(Math.Max(1, context.Width - inset), theme, context.ColorSystem);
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

    private static IComponent RenderText(TranscriptRenderContext<TextCell> context)
        => context.Entry.Depth <= 0
            ? context.Cell.Body
            : TranscriptRendering.Prefix(context.Cell.Body, context.Indent, context.Indent);

    private IComponent RenderMarkdown(TranscriptRenderContext<MarkdownCell> context)
    {
        var stream = context.Cell.Stream;
        var layout = stream.Projection.PrepareVisible(stream.Document, MarkdownOptions(context), MarkdownStreamView.SharedEngine);
        var body = new MarkdownView(layout);
        var indent = context.Indent;
        if (context.Cell.Title is not { } title) return TranscriptRendering.Prefix(body, indent, indent);
        var prefixed = TranscriptRendering.Prefix(body, indent + "  ", indent + "  ");
        return new TranscriptRenderComponent((in RenderContext renderContext, int maxWidth, ref DisplayListBuilder output) =>
        {
            output.Write(indent.AsSpan(), renderContext.Theme.Text);
            output.Write(title.AsSpan(), renderContext.Theme.Border);
            output.WriteLineBreak();
            output.Render(prefixed, in renderContext, maxWidth);
        }, prefixed);
    }

    private static IComponent RenderNotice(TranscriptRenderContext<NoticeCell> context)
    {
        var inset = context.Indent + "  ";
        var prefixed = context.Cell.Body is { } noticeBody ? TranscriptRendering.Prefix(noticeBody, inset, inset) : null;
        return new TranscriptRenderComponent((in RenderContext renderContext, int maxWidth, ref DisplayListBuilder output) =>
        {
            var marker = context.Cell.Severity switch
            {
                TranscriptSeverity.Error => "!! ",
                TranscriptSeverity.Warning => "! ",
                TranscriptSeverity.Success => "✓ ",
                _ => "• "
            };
            var style = TranscriptRendering.SeverityStyle(context.Cell.Severity, renderContext.Theme);
            output.Write(context.Indent.AsSpan(), renderContext.Theme.Text);
            output.Write(marker.AsSpan(), style);
            output.Write(context.Cell.Title.AsSpan(), style);
            if (prefixed is null) return;
            output.WriteLineBreak();
            output.Render(prefixed, in renderContext, maxWidth);
        }, prefixed);
    }

    private static IComponent RenderComponent(TranscriptRenderContext<ComponentCell> context)
    {
        var indent = context.Indent;
        if (context.Cell.Label is not { } label)
            return indent.Length == 0 ? context.Cell.Component : TranscriptRendering.Prefix(context.Cell.Component, indent, indent);
        var labeled = TranscriptRendering.Prefix(context.Cell.Component, indent + "  ", indent + "  ");
        return new TranscriptRenderComponent((in RenderContext renderContext, int maxWidth, ref DisplayListBuilder output) =>
        {
            output.Write(indent.AsSpan(), renderContext.Theme.Text);
            output.Write(label.AsSpan(), renderContext.Theme.Text with { Attributes = TextAttributes.Bold });
            output.WriteLineBreak();
            output.Render(labeled, in renderContext, maxWidth);
        }, labeled);
    }
}

/// <summary>Small helpers for writing transcript renderers.</summary>
public static class TranscriptRendering
{
    private static readonly string[] Indents = Enumerable.Range(0, 9).Select(static depth => new string(' ', depth * 2)).ToArray();

    /// <summary>
    /// Draws <paramref name="body"/> with <paramref name="firstPrefix"/> before its first line and
    /// <paramref name="subsequentPrefix"/> before each later line. The body gets the remaining width.
    /// </summary>
    /// <param name="body">The component to prefix.</param>
    /// <param name="firstPrefix">The text before the first line.</param>
    /// <param name="subsequentPrefix">The text before every later line.</param>
    /// <param name="prefixStyle">The prefix style, or <see langword="null"/> for the theme's border style.</param>
    public static IComponent Prefix(IComponent body, string firstPrefix, string subsequentPrefix, Style? prefixStyle = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(firstPrefix);
        ArgumentNullException.ThrowIfNull(subsequentPrefix);
        return new PrefixedComponent(body, firstPrefix, subsequentPrefix, prefixStyle);
    }

    /// <summary>Returns a copy of <paramref name="theme"/> with text and accents muted, keeping error and success colors.</summary>
    public static Theme MutedTheme(Theme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        return theme with
        {
            Text = theme.Border,
            Accent = theme.Border,
            Blue = theme.Border,
            Warning = theme.Border
        };
    }

    /// <summary>The theme style for a severity: muted for info, and the success, warning or error style otherwise.</summary>
    public static Style SeverityStyle(TranscriptSeverity severity, Theme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        return severity switch
        {
            TranscriptSeverity.Success => theme.Success,
            TranscriptSeverity.Warning => theme.Warning,
            TranscriptSeverity.Error => theme.Error,
            _ => theme.Border
        };
    }

    internal static string IndentFor(int depth)
    {
        if (depth <= 0) return string.Empty;
        return depth < Indents.Length ? Indents[depth] : new string(' ', depth * 2);
    }

    // Draws the body at the column after the prefix, with its line start there, so every line of the body, including
    // lines a grid or a wrapping stack places with MoveTo, stays in the body's column. The later prefixes are drawn
    // after the body, on each row it used.
    private sealed class PrefixedComponent(IComponent body, string firstPrefix, string subsequentPrefix, Style? prefixStyle)
        : Component
    {
        private readonly int _firstWidth = UnicodeWidth.GetWidth(firstPrefix);
        private readonly int _subsequentWidth = UnicodeWidth.GetWidth(subsequentPrefix);

        public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
        {
            var maxWidth = constraints.MaxWidth;
            if (maxWidth <= 0) return new Measurement(0, 0, 0);
            var prefixWidth = Math.Max(_firstWidth, _subsequentWidth);
            var measured = body.Measure(in context,
                HPD.TUI.Layout.LayoutConstraints.Loose(BodyWidth(maxWidth), constraints.MaxHeight));
            return new Measurement(Math.Min(maxWidth, measured.MinWidth + prefixWidth),
                Math.Min(maxWidth, measured.MaxWidth + prefixWidth), Math.Max(1, measured.Height));
        }

        public override void Render(in RenderContext context, ref DisplayListBuilder output)
        {
            var maxWidth = output.MaxWidth;
            if (maxWidth <= 0) return;
            var style = prefixStyle ?? context.Theme.Border;
            var originX = output.CursorX;
            var startY = output.CursorY;
            var lineStart = output.LineStart;
            output.Write(firstPrefix.AsSpan(), style);
            output.SetLineStart(originX + _subsequentWidth);
            output.Render(body, in context, BodyWidth(maxWidth));
            output.SetLineStart(lineStart);
            var endX = output.CursorX;
            var endY = output.CursorY;
            if (endY <= startY || subsequentPrefix.Length == 0) return;
            for (var row = startY + 1; row <= endY; row++)
            {
                output.MoveTo(originX, row);
                output.Write(subsequentPrefix.AsSpan(), style);
            }

            output.MoveTo(endX, endY);
        }

        public override bool HandleInput(in TuiInputEvent input) => body.HandleInput(in input);

        private int BodyWidth(int maxWidth) => Math.Max(1, maxWidth - Math.Max(_firstWidth, _subsequentWidth));
    }
}

internal delegate void RenderTranscriptComponent(in RenderContext context, int maxWidth, ref DisplayListBuilder output);

// A header row drawn by the renderer above an optional prefixed body, which sets the height.
internal sealed class TranscriptRenderComponent(RenderTranscriptComponent render, IComponent? body = null) : Component
{
    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var height = body is null ? 1 : 1 + body.Measure(in context, constraints).Height;
        return new(Math.Min(constraints.MaxWidth, 20), constraints.MaxWidth, height);
    }

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
        => render(in context, output.MaxWidth, ref output);
}
