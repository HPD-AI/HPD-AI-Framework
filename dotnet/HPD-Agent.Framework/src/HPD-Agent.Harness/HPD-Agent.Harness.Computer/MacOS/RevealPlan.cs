namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// Scrolling a region that has no scroll bar: a part beyond the edge is brought into view, about one page away. Which part,
/// and where the region stands, are worked out from the parts' places alone.
/// </summary>
internal static class RevealPlan
{
    /// <summary>What one page moves, of the visible length: the rest stays in view, to keep context.</summary>
    public const double PageShare = 0.9;

    private const double Flat = 2;

    /// <summary>
    /// The part to reveal, or null when nothing lies beyond that edge. <paramref name="parts"/> are in document order. Some
    /// engines give parts out of view their real place, others flatten them against the edge (a point long, two once rounded to whole points): those
    /// are counted in rows, and as they come to the middle when revealed, half a view is already half a page.
    /// </summary>
    public static int? Pick(Rect view, string direction, IReadOnlyList<Rect> parts)
    {
        var vertical = direction is "up" or "down";
        var forward = direction is "down" or "right";
        var (start, length) = vertical ? (view.Y, view.Height) : (view.X, view.Width);
        var end = start + length;
        double From(Rect r) => vertical ? r.Y : r.X;
        double Long(Rect r) => vertical ? r.Height : r.Width;

        int? best = null, firstFlat = null, lastFlat = null;
        var gap = double.MaxValue;
        double rows = 0, sizes = 0;
        var seen = false;
        var goal = forward ? end + length * PageShare : start - length * PageShare;
        var flat = new List<int>();
        for (var i = 0; i < parts.Count; i++)
        {
            var (from, size) = (From(parts[i]), Long(parts[i]));
            var to = from + size;
            if (size <= Flat)
            {
                // Flattened: before the parts in view it is above, after them below.
                if (forward ? seen : !seen) { flat.Add(i); firstFlat ??= i; lastFlat = i; }
                continue;
            }
            if (from < end - 1 && to > start + 1) { seen = true; rows++; sizes += size; }
            if (size > length) continue; // holds the parts, is not one
            var beyond = forward ? to > end + 1 : from < start - 1;
            var off = Math.Abs((forward ? to : from) - goal);
            if (beyond && off < gap) (best, gap) = (i, off);
        }
        if (firstFlat is null || !seen) return best;
        var row = Math.Max(1, sizes / rows);
        var count = Math.Clamp((int)Math.Round(length * (PageShare - 0.5) / row + 0.5), 1, flat.Count);
        return forward ? flat[count - 1] : flat[^count];
    }

    /// <summary>
    /// Where the region stands once the page around it may have moved too: bringing a part into view scrolls everything that
    /// holds it. A region that was wholly in view is followed to where it is <paramref name="now"/>, so that only its own
    /// scrolling counts. One that reaches beyond the window also shows more when the page moves: it is looked at where it was,
    /// and followed only when nothing of it is left there.
    /// </summary>
    public static string? Position(Rect view, Rect region, Rect now, IReadOnlyList<Rect> parts)
    {
        var followed = new Rect(view.X + now.X - region.X, view.Y + now.Y - region.Y, view.Width, view.Height);
        var whole = view.Width > region.Width - 1 && view.Height > region.Height - 1;
        return whole ? Position(followed, parts) : Position(view, parts) ?? Position(followed, parts);
    }

    /// <summary>Where the region stands: the first part in view, and how far from the edge. Equal before and after means it did not move.</summary>
    public static string? Position(Rect view, IReadOnlyList<Rect> parts)
    {
        for (var i = 0; i < parts.Count; i++)
        {
            var r = parts[i];
            if (r.Width > Flat && r.Height > Flat && r.Y + r.Height > view.Y + 1 && r.Y < view.Y + view.Height - 1 && r.X + r.Width > view.X + 1 && r.X < view.X + view.Width - 1)
                return FormattableString.Invariant($"part {i + 1} at {r.X - view.X:0.#},{r.Y - view.Y:0.#}");
        }
        return null;
    }
}
