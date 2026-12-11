namespace HPD.TUI.Core;

/// <summary>Records stable paint commands for deferred rasterization by a TUI compositor.</summary>
public ref struct DisplayListBuilder
{
    private readonly ISegmentSink _sink;
    private int _count;

    /// <summary>Creates a command builder over a display-list sink.</summary>
    /// <param name="sink">Destination that owns recorded command payloads.</param>
    /// <param name="maxWidth">Width available to the component.</param>
    public DisplayListBuilder(ISegmentSink sink, int maxWidth)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        ArgumentOutOfRangeException.ThrowIfNegative(maxWidth);
        MaxWidth = maxWidth;
    }

    /// <summary>Gets the width available to the current component.</summary>
    public int MaxWidth { get; }

    /// <summary>Gets the destination used by specialized command decorators.</summary>
    public ISegmentSink Sink => _sink;

    /// <summary>Gets the number of commands appended through this builder.</summary>
    public readonly int Count => _count;

    /// <summary>Gets the current raster cursor column.</summary>
    public int CursorX => _sink.CursorX;

    /// <summary>Gets the current raster cursor row.</summary>
    public int CursorY => _sink.CursorY;

    /// <summary>Appends an immutable text-run command.</summary>
    public bool Write(scoped ReadOnlySpan<char> text, Style style, TerminalRunMetadata metadata = default)
    { _count++; return _sink.Write(text, style, metadata); }

    /// <summary>Appends component-owned immutable text without copying it into the display-list generation.</summary>
    public bool Write(string text, Style style, TerminalRunMetadata metadata = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        _count++;
        return _sink is IOwnedTextSink owned
            ? owned.WriteOwned(text, style, metadata)
            : _sink.Write(text.AsSpan(), style, metadata);
    }

    /// <summary>Appends a one-character text-run command.</summary>
    public bool Write(char value, Style style)
    {
        _count++;
        if (_sink is IOwnedTextSink owned) return owned.WriteCharacter(value, style);
        Span<char> text = stackalloc char[1];
        text[0] = value;
        return _sink.Write(text, style);
    }

    /// <summary>Appends repeated glyphs without allocating a temporary string.</summary>
    public bool WriteRepeated(char value, int count, Style style)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        Span<char> buffer = stackalloc char[64];
        buffer.Fill(value);
        while (count > 0)
        {
            var length = Math.Min(count, buffer.Length);
            if (!Write(buffer[..length], style)) return false;
            count -= length;
        }
        return true;
    }

    /// <summary>Appends a line-break command.</summary>
    public bool WriteLineBreak() { _count++; return _sink.WriteLineBreak(); }

    /// <summary>The column a line break returns to.</summary>
    public readonly int LineStart => _sink.LineStart;

    /// <summary>
    /// Sets the column a line break returns to for what is drawn next, so a child drawn at that column keeps its
    /// following lines there. Restore the previous value after drawing the child.
    /// </summary>
    public void SetLineStart(int x)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        _sink.SetLineStart(x);
    }

    /// <summary>Moves the raster cursor for subsequent commands.</summary>
    public void MoveTo(int x, int y) => _sink.MoveTo(x, y);

    /// <summary>Sets the requested terminal cursor position.</summary>
    public void SetTerminalCursor(int x, int y) => _sink.SetTerminalCursor(x, y);

    /// <summary>Appends a rectangular fill command.</summary>
    public void Fill(Layout.LayoutRect bounds, char glyph, Style style)
    {
        if (bounds.IsEmpty) return;
        Record(new DisplayCommand(DisplayCommandKind.Fill, bounds, style, default,
            DisplayPayload.FromCharacter(glyph)));
    }

    /// <summary>Appends a single-cell border command around a rectangular region.</summary>
    public void Border(Layout.LayoutRect bounds, Style style, char glyph = '─')
    {
        if (bounds.IsEmpty) return;
        Record(new DisplayCommand(DisplayCommandKind.Border, bounds, style, default,
            DisplayPayload.FromCharacter(glyph)));
    }

    /// <summary>Pushes a rectangular clip for following display commands.</summary>
    public void PushClip(Layout.LayoutRect bounds) =>
        Record(new DisplayCommand(DisplayCommandKind.PushClip, bounds, default, default, default));

    /// <summary>Restores the clip active before the latest <see cref="PushClip"/> call.</summary>
    public void PopClip() =>
        Record(new DisplayCommand(DisplayCommandKind.PopClip, default, default, default, default));

    /// <summary>Appends an explicitly retained raster surface at the supplied screen origin.</summary>
    public void ReplaySurface(Rendering.TuiSurface surface, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(surface);
        Record(new DisplayCommand(DisplayCommandKind.ReplaySurface,
            new Layout.LayoutRect(x, y, surface.Width, surface.Height), default, default,
            DisplayPayload.FromSurface(surface)));
    }

    /// <summary>Records a child into a nested builder bounded to its allocated width.</summary>
    public void Render(IComponent child, in RenderContext context, int maxWidth)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child is Component component && !component.IsShown(in context))
            return;
        var retained = _sink as IRetainedDisplayListSink;
        if (retained is not null && retained.TryReuse(child, in context, maxWidth, out var reused))
        {
            _count += reused;
            return;
        }

        retained?.Begin(child, in context, maxWidth);
        var nested = new DisplayListBuilder(_sink, maxWidth);
        child.Render(in context, ref nested);
        retained?.End(child);
        _count += nested.Count;
    }

    private void Record(DisplayCommand command)
    {
        if (_sink is not IDisplayCommandSink sink)
            throw new InvalidOperationException("Structured display commands require a retained display-list destination.");
        sink.RecordCommand(command);
        _count++;
    }
}

internal interface IDisplayCommandSink
{
    void RecordCommand(DisplayCommand command);
}

internal interface IOwnedTextSink
{
    bool WriteOwned(string text, Style style, TerminalRunMetadata metadata);
    bool WriteCharacter(char value, Style style, TerminalRunMetadata metadata = default);
}

internal interface IRetainedDisplayListSink
{
    bool TryReuse(IComponent component, in RenderContext context, int maxWidth, out int commandCount);
    void Begin(IComponent component, in RenderContext context, int maxWidth);
    void End(IComponent component);
}
