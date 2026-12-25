using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Where to click one box of a group (physical-vocabulary.yaml <c>act.crossed_boxes</c>). Boxes that cross each other are the lines
/// of a picture: it is drawn in the middle of what holds it, wherever the boxes say they are.
/// </summary>
internal static class CrossedBoxes
{
    private const int Parts = 16;

    /// <summary>A point in the box that is in no other one; null when there is none.</summary>
    public static (double X, double Y)? PointIn(Rect box, IReadOnlyList<Rect> others, Rect around)
    {
        double dx = 0, dy = 0;
        if (others.Any(o => Crosses(box, o)))
        {
            Rect[] all = [box, .. others];
            dx = around.X + around.Width / 2 - (all.Min(r => r.X) + all.Max(r => r.X + r.Width)) / 2;
            dy = around.Y + around.Height / 2 - (all.Min(r => r.Y) + all.Max(r => r.Y + r.Height)) / 2;
        }
        // One that has all of this box in it is a larger thing under it (a diagonal); one just like it can not be told from it.
        if (others.Contains(box)) return null;
        var rivals = others.Where(o => !(o.X <= box.X && o.Y <= box.Y && o.X + o.Width >= box.X + box.Width && o.Y + o.Height >= box.Y + box.Height)).ToList();
        var wide = box.Width >= box.Height;
        // From the middle outwards.
        for (var i = 0; i < Parts - 1; i++)
        {
            var along = (Parts / 2 + (i % 2 == 0 ? i / 2 : -(i / 2 + 1))) / (double)Parts;
            var (x, y) = wide ? (box.X + box.Width * along, box.Y + box.Height / 2) : (box.X + box.Width / 2, box.Y + box.Height * along);
            if (!rivals.Any(r => x > r.X - ActRules.CrossedBoxClear && x < r.X + r.Width + ActRules.CrossedBoxClear && y > r.Y - ActRules.CrossedBoxClear && y < r.Y + r.Height + ActRules.CrossedBoxClear))
                return (x + dx, y + dy);
        }
        return null;
    }

    private static bool Crosses(Rect a, Rect b) => a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
}
