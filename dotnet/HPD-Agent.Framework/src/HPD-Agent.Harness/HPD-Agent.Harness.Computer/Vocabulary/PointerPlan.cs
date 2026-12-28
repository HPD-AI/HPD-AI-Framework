namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// The OS-independent part of pointer input: every point mapped through the capture it was planned on, the window
/// under it re-checked, and drags interpolated (spec pointer.drag: 300 ms default, a step per 16 ms, at most 4096).
/// </summary>
internal static class PointerPlan
{
    public const int DefaultDragMs = 300, MaxDragMs = 60000, MaxSteps = 4096, PickupMs = 200;

    /// <summary>The scroll unit (spec pointer.scroll): the model asks in notches, 1 to 50.</summary>
    public const int MaxNotches = 50;

    /// <summary>The keys held during a pointer request; none for a hover.</summary>
    public static IReadOnlyList<Modifier> Held(InputRequest request) => request switch
    {
        ClickInput c => c.Modifiers, ScrollInput s => s.Modifiers, DragInput d => d.Modifiers, _ => null,
    } ?? [];

    /// <summary>
    /// Maps every point of a request to native coordinates. Refused (nothing sent) when a point is outside its
    /// image, its capture is unknown (capture_expired), the points name different captures, or the captured window has
    /// moved (<paramref name="windowBounds"/> reads it now; layout_changed).
    /// </summary>
    public static (List<(double X, double Y)>? Points, Outcome? Refusal) Map(CaptureLedger ledger, IReadOnlyList<ScreenPoint> points, string route, Func<WindowId, Rect?> windowBounds)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(windowBounds);
        if (points.Count == 0) return (null, Outcome.Refused(RefusalCode.ActionUnsupported, route, "no points"));
        var id = points[0].CaptureId;
        if (points.Any(p => p.CaptureId != id)) return (null, Outcome.Refused(RefusalCode.LayoutChanged, route, "the points name different captures"));
        if (!ledger.TryGet(id, out _, out _, out _, out var window, out var then))
            return (null, Outcome.Refused(RefusalCode.CaptureExpired, route, $"capture {id} is unknown here (expired, or from an earlier computer helper); capture again"));
        if (window is { } w && windowBounds(w) is var now && (now is null || !Near(now.Value, then)))
            return (null, Outcome.Refused(RefusalCode.LayoutChanged, route, now is null ? "the captured window is gone" : $"the window moved since the capture ({then} -> {now})"));
        var mapped = new List<(double, double)>();
        foreach (var p in points)
        {
            var m = ledger.Map(p);
            if (!m.IsKnown) return (null, Outcome.Refused(RefusalCode.LayoutChanged, route, m.Reason));
            mapped.Add(m.Value);
        }
        return (mapped, null);
    }

    /// <summary>
    /// Refuses (background_occluded) a pointer step whose points another window would take: pointer events go to whatever is on
    /// top there. The window is raised once and has a moment to come up. <paramref name="cover"/> names what takes a point
    /// instead of the target; null when the target does, or when the system does not say.
    /// </summary>
    public static Outcome? Covered(IReadOnlyList<(double X, double Y)> points, string route, Func<(double X, double Y), string?> cover, Action? raise = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(cover);
        ((double X, double Y) At, string By)? First()
        {
            foreach (var p in points) if (cover(p) is { } by) return (p, by);
            return null;
        }
        if (First() is not { } covered) return null;
        raise?.Invoke();
        for (var until = DateTime.UtcNow + RaiseTime; DateTime.UtcNow < until;)
        {
            System.Threading.Thread.Sleep(25);
            if (First() is not { } still) return null;
            covered = still;
        }
        return Outcome.Refused(RefusalCode.BackgroundOccluded, route,
            $"{covered.By} is on top at {covered.At.X:0.#},{covered.At.Y:0.#} and would take it; nothing sent. Close or move that, or act on the element by its ref instead of a point.");
    }

    private static readonly TimeSpan RaiseTime = TimeSpan.FromMilliseconds(500);

    /// <summary>The interpolated path of a drag: the given points joined linearly, one step per 16 ms.</summary>
    /// <summary>
    /// A hover's outcome: the pointer moved and stays until the next pointer input. What it opened is observed, not proven by
    /// the move (window-vocabulary.yaml hover.readback).
    /// </summary>
    public static Outcome Hovered(string route, (double X, double Y) at) =>
        new(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [],
            Hint: $"pointer moved to {at.X:0.#},{at.Y:0.#} and left there; observe what the hover opened");

    public static List<(double X, double Y)> Interpolate(IReadOnlyList<(double X, double Y)> path, TimeSpan? duration, out TimeSpan stepDelay)
    {
        ArgumentNullException.ThrowIfNull(path);
        var ms = Math.Clamp((int)(duration?.TotalMilliseconds ?? DefaultDragMs), 1, MaxDragMs);
        var steps = Math.Clamp((int)Math.Ceiling(ms / 16.0), 1, MaxSteps);
        stepDelay = TimeSpan.FromMilliseconds((double)ms / steps);
        if (path.Count == 1) return [path[0]];
        var lengths = new List<double>();
        for (var i = 1; i < path.Count; i++) lengths.Add(Math.Sqrt(Math.Pow(path[i].X - path[i - 1].X, 2) + Math.Pow(path[i].Y - path[i - 1].Y, 2)));
        var total = Math.Max(lengths.Sum(), 1e-9);
        var result = new List<(double, double)> { path[0] };
        for (var s = 1; s <= steps; s++)
        {
            var d = total * s / steps;
            var seg = 0;
            while (seg < lengths.Count - 1 && d > lengths[seg]) { d -= lengths[seg]; seg++; }
            var t = lengths[seg] <= 0 ? 1 : Math.Min(1, d / lengths[seg]);
            result.Add((path[seg].X + (path[seg + 1].X - path[seg].X) * t, path[seg].Y + (path[seg + 1].Y - path[seg].Y) * t));
        }
        return result;
    }

    private static bool Near(Rect a, Rect b) =>
        Math.Abs(a.X - b.X) <= 1 && Math.Abs(a.Y - b.Y) <= 1 && Math.Abs(a.Width - b.Width) <= 1 && Math.Abs(a.Height - b.Height) <= 1;
}
