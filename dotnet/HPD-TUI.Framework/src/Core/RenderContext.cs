namespace HPD.TUI.Core;

/// <summary>Provides immutable terminal and frame state to component measurement and painting.</summary>
/// <remarks>
/// <see cref="Width"/> and <see cref="Height"/> are the size of the surface being drawn: the terminal for the
/// application's root, or a smaller region drawn on its own, such as a grid cell, an overlay or a transcript entry.
/// <see cref="ViewportWidth"/> and <see cref="ViewportHeight"/> stay the terminal's size inside those regions.
/// </remarks>
public readonly record struct RenderContext
{
    private readonly int _viewportWidth;
    private readonly int _viewportHeight;

    /// <summary>Creates a render context for one admitted frame.</summary>
    /// <param name="width">Physical screen width in cells.</param>
    /// <param name="height">Physical screen height in cells.</param>
    /// <param name="theme">Theme used to resolve semantic styles.</param>
    /// <param name="colorSystem">Terminal color encoding level.</param>
    /// <param name="elapsed">Admitted animation time.</param>
    /// <param name="capabilities">Optional terminal capabilities.</param>
    public RenderContext(
        int width,
        int height,
        Theme theme,
        ColorSystem colorSystem = ColorSystem.TrueColor,
        TimeSpan elapsed = default,
        TerminalCapabilities capabilities = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        Width = width;
        Height = height;
        Theme = theme ?? throw new ArgumentNullException(nameof(theme));
        ColorSystem = colorSystem;
        Elapsed = elapsed;
        Capabilities = capabilities;
    }

    /// <summary>Gets the width of the surface being drawn, in cells: the terminal's, or a region drawn on its own.</summary>
    public int Width { get; }

    /// <summary>Gets the height of the surface being drawn, in cells: the terminal's, or a region drawn on its own.</summary>
    public int Height { get; }

    /// <summary>
    /// Gets the terminal width in cells. It stays the terminal's inside regions drawn on their own, such as grid cells;
    /// it defaults to <see cref="Width"/>.
    /// </summary>
    public int ViewportWidth
    {
        get => _viewportWidth > 0 ? _viewportWidth : Width;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _viewportWidth = value;
        }
    }

    /// <summary>
    /// Gets the terminal height in cells. It stays the terminal's inside regions drawn on their own, such as grid
    /// cells; it defaults to <see cref="Height"/>.
    /// </summary>
    public int ViewportHeight
    {
        get => _viewportHeight > 0 ? _viewportHeight : Height;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _viewportHeight = value;
        }
    }

    /// <summary>Gets the active theme.</summary>
    public Theme Theme { get; }

    /// <summary>Gets the terminal color encoding level.</summary>
    public ColorSystem ColorSystem { get; }

    /// <summary>Gets animation time admitted for this frame.</summary>
    public TimeSpan Elapsed { get; }

    /// <summary>Gets terminal features that may affect layout or painting.</summary>
    public TerminalCapabilities Capabilities { get; }

    /// <summary>A context for a region of <paramref name="width"/> by <paramref name="height"/> drawn on its own, keeping the viewport and everything else.</summary>
    internal RenderContext ForRegion(int width, int height) =>
        new(width, height, Theme, ColorSystem, Elapsed, Capabilities)
        {
            ViewportWidth = ViewportWidth,
            ViewportHeight = ViewportHeight
        };
}

/// <summary>Describes terminal capabilities observable by components.</summary>
[Flags]
public enum TerminalCapabilities
{
    /// <summary>No optional terminal capability is available.</summary>
    None = 0,
    /// <summary>Absolute cursor positioning is available.</summary>
    AbsoluteCursorAddressing = 1 << 0,
    /// <summary>Synchronized output is available.</summary>
    SynchronizedOutput = 1 << 1,
    /// <summary>OSC 8 hyperlinks are available.</summary>
    Hyperlinks = 1 << 2,
    /// <summary>Erase-in-line is available.</summary>
    EraseInLine = 1 << 3,
    /// <summary>Automatic wrapping can be disabled and restored.</summary>
    ControllableAutowrap = 1 << 4,
    /// <summary>The terminal supports all capabilities known by this framework version.</summary>
    All = AbsoluteCursorAddressing | SynchronizedOutput | Hyperlinks | EraseInLine | ControllableAutowrap
}

/// <summary>Identifies a terminal color encoding level.</summary>
public enum ColorSystem
{
    /// <summary>Legacy ANSI colors.</summary>
    Legacy = 0,
    /// <summary>The ANSI 256-color palette.</summary>
    Ansi256 = 1,
    /// <summary>Twenty-four-bit RGB color.</summary>
    TrueColor = 2
}
