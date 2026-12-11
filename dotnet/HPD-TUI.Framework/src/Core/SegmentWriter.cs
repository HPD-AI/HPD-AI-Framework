namespace HPD.TUI.Core;

/// <summary>Receives display-list commands for retained recording or immediate rasterization.</summary>
public interface ISegmentSink
{
    int CursorX { get; }

    int CursorY { get; }

    bool Write(scoped ReadOnlySpan<char> text, Style style, TerminalRunMetadata metadata = default);

    bool WriteLineBreak();

    void MoveTo(int x, int y);

    void SetTerminalCursor(int x, int y);

    /// <summary>The column a line break returns to; zero unless a component set it for its children.</summary>
    int LineStart => 0;

    /// <summary>
    /// Sets the column a line break returns to, so a component drawn at a column other than zero keeps its following
    /// lines there. A sink that does not support it keeps returning to column zero.
    /// </summary>
    void SetLineStart(int x)
    {
    }
}
