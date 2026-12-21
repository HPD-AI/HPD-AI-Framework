namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>What the accessibility tree says about one window, to find it among the display server's windows of its process.</summary>
/// <param name="Title">Its accessible name; null when it has none.</param>
/// <param name="Bounds">Its rectangle on the desktop (the frame under X11; without a meaningful origin on Wayland).</param>
/// <param name="Active">Whether it says it is the active window.</param>
/// <param name="Siblings">How many windows its application lists, itself included.</param>
/// <param name="Twins">How many other windows of the application have the same name.</param>
/// <param name="Listed">Whether its application still lists it; when not, these are the last facts read and it is probably closed.</param>
public sealed record AccessibleWindow(string? Title, Rect? Bounds, bool? Active, int Siblings, int Twins, bool Listed = true);

/// <summary>Reads an accessible window's own facts (the AT-SPI backend).</summary>
public interface IAccessibleWindows
{
    /// <summary>The window's facts now, or the last ones read when it does not answer; null when it was never read.</summary>
    ValueTask<AccessibleWindow?> ReadWindowAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default);
}

/// <summary>A display-server window of the target's process. <paramref name="Rects"/> are its frame and its client area.</summary>
/// <param name="Popup">An unmanaged window (a menu, a tooltip): considered only when it is placed where the target is.</param>
internal sealed record WindowCandidate<T>(T Id, string? Title, IReadOnlyList<Rect> Rects, bool Active, bool Visible = true, bool Popup = false);

/// <summary>
/// Which display-server window an accessible window is. AT-SPI carries no X or compositor id, so the window is told apart by
/// process, title, place and activity, in that order (agent-desktop L8-4, L8-5). When these do not single one out the answer
/// is none, with the reason, never the likeliest; none without a reason means the window is gone: input sent to a sibling window changes the wrong document.
/// </summary>
internal static class WindowMatch
{
    public static (WindowCandidate<T>? Window, string? Why) Pick<T>(AccessibleWindow? target, IReadOnlyList<WindowCandidate<T>> all)
    {
        if (all.Count == 0) return (null, null);
        var managed = all.Where(c => !c.Popup).ToList();
        if (managed.Count == 0) managed = [.. all];
        if (target is null)
            return managed.Count == 1 ? (managed[0], null) : (null, $"its process has {managed.Count} windows and nothing tells which one it is");

        var titled = string.IsNullOrEmpty(target.Title) ? [] : managed.Where(c => c.Title == target.Title).ToList();
        if (titled.Count == 1 && target.Twins == 0) return (titled[0], null);

        IReadOnlyList<WindowCandidate<T>> left = titled.Count > 0 ? titled : all;
        if (target.Bounds is { } at)
        {
            var placed = left.Where(c => c.Rects.Any(r => Near(r, at))).ToList();
            if (placed.Count == 1) return (placed[0], null);
            if (placed.Count > 1) left = placed;
        }
        if (!target.Listed) return (null, null); // closed: a window that merely resembles it is another one
        if (target.Active == true && left.Where(c => c.Active).ToList() is [var active]) return (active, null);
        // Every window with the title is in view, and all but one are ruled out by activity.
        if (target.Active == false && titled.Count == target.Twins + 1 && left.Where(c => !c.Active).ToList() is [var idle]) return (idle, null);
        // Some toolkits title the two sides differently (a GTK message dialog); one window on each side can only be the same.
        if (titled.Count == 0 && managed.Count == 1 && target.Siblings <= 1) return (managed[0], null);
        return (null, titled.Count > 1 || target.Twins > 0
            ? $"its application has several windows titled \"{target.Title}\" and their place does not tell them apart"
            : $"none of its process's {managed.Count} windows can be shown to be \"{target.Title}\"");
    }

    private static bool Near(Rect a, Rect b) =>
        Math.Abs(a.X - b.X) <= 1 && Math.Abs(a.Y - b.Y) <= 1 && Math.Abs(a.Width - b.Width) <= 1 && Math.Abs(a.Height - b.Height) <= 1;

    /// <summary>
    /// Reads the target and matches it, again for a moment while nothing matches: a title or place that just changed reaches
    /// the accessibility tree and the display server at different times. Not <paramref name="placed"/>: a Wayland application does
    /// not know where its window is and may answer 0,0, so place is no evidence there.
    /// </summary>
    public static async ValueTask<(WindowCandidate<T>? Window, string? Why)> FindAsync<T>(IAccessibleWindows? a11y, WindowId window, Func<IReadOnlyList<WindowCandidate<T>>> candidates, Deadline deadline, CancellationToken ct, bool placed = true)
    {
        for (var attempt = 0; ; attempt++)
        {
            var target = a11y is null ? null : await a11y.ReadWindowAsync(window, deadline, ct).ConfigureAwait(false);
            if (!placed && target is not null) target = target with { Bounds = null };
            var found = Pick(target, candidates());
            if (found.Window is not null || found.Why is null || a11y is null || attempt == 3 || deadline.Expired) return found;
            await Task.Delay(75, ct).ConfigureAwait(false);
        }
    }
}
