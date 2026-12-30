namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>The decoration a window manager draws around a client window, in pixels.</summary>
internal readonly record struct FrameInsets(int Left, int Right, int Top, int Bottom)
{
    public static FrameInsets None { get; } = new(0, 0, 0, 0);
    public int Horizontal => Left + Right;
    public int Vertical => Top + Bottom;

    /// <summary>The decoration between a frame and the client inside it; null when the client is not inside.</summary>
    public static FrameInsets? Between(Rect frame, Rect client)
    {
        var left = (int)(client.X - frame.X);
        var top = (int)(client.Y - frame.Y);
        var right = (int)(frame.X + frame.Width - (client.X + client.Width));
        var bottom = (int)(frame.Y + frame.Height - (client.Y + client.Height));
        return left < 0 || top < 0 || right < 0 || bottom < 0 ? null : new FrameInsets(left, right, top, bottom);
    }
}

/// <summary>A window as the display server shows it: its application may not be on the accessibility bus at all.</summary>
/// <param name="Id">The display server's id for it.</param>
/// <param name="Active">Whether it has the keyboard.</param>
internal sealed record DisplayWindow(string Id, int ProcessId, string? Title, Rect Bounds, bool Active);

/// <summary>Where a window's own coordinates begin on the screen.</summary>
internal sealed record WindowOrigin(string? Title, double X, double Y);

/// <summary>
/// What the display server knows of windows and accessibility does not. Where a toplevel's frame and client area differ. Under a reparenting window manager GTK reports a window's frame
/// through AT-SPI (GetExtents) but applies a requested size to the client area (SetExtents); the display server knows
/// both rectangles (lessons ledger O47).
/// </summary>
internal interface IWindowFrames
{
    /// <summary>
    /// The decoration around the window of <paramref name="processId"/> whose frame is <paramref name="frame"/>;
    /// <see cref="FrameInsets.None"/> without a window manager, null when no such window is found.
    /// </summary>
    FrameInsets? Insets(int processId, Rect frame);

    /// <summary>Where the viewable windows of the process begin on the screen: the corner inside its decorations and shadow.</summary>
    IReadOnlyList<WindowOrigin> Origins(int processId);

    /// <summary>The applications' windows on the desktop, minimized ones included; not menus, tooltips or the window manager's own.</summary>
    IReadOnlyList<DisplayWindow> Windows();
}
