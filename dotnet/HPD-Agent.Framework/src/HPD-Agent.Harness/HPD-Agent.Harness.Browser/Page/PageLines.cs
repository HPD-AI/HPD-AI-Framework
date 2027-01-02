using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>A line of a page, and what one goes by who chooses among them or compares them with earlier ones.</summary>
/// <param name="Text">As an agent is shown it, without its indent.</param>
/// <param name="Key">The same without what can be another one while it says the same: its refs, the keyboard, its number in a list.</param>
internal sealed record PageLine(string Text, string Key, int Depth = 0)
{
    /// <summary>What can be named in it, as <c>b12</c>.</summary>
    public IReadOnlyList<string> Refs { get; init; } = [];

    /// <summary>Its place among the lines of its document, and the ref of the frame that document is in. An agent asks for more with both.</summary>
    public int At { get; init; }
    public string? Within { get; init; }

    /// <summary>How many frames it is in.</summary>
    public int Frames { get; init; }

    public bool Sight { get; init; } = true;

    /// <summary>How many things to click or fill in it has, without those that lines in it have.</summary>
    public int Controls { get; init; }

    /// <summary>1 to 6, or 0.</summary>
    public int Heading { get; init; }

    /// <summary>A part of a page with a name of its own: a navigation, a form.</summary>
    public bool Area { get; init; }

    /// <summary>Other lines are said to be in it or under it.</summary>
    public bool Owner { get; init; }

    /// <summary>What lies over the page is in this, which is no thing of the page.</summary>
    public bool Front => Owner && !Area && Heading == 0 && Refs.Count == 0;

    /// <summary>The same answer has its words elsewhere.</summary>
    public bool Told { get; init; }

    /// <summary>How far it is from the middle of the screen.</summary>
    public int Far { get; init; }

    /// <summary>The role of a line that is one thing.</summary>
    public string Role => Refs.Count > 0 && Text.StartsWith(Refs[0], StringComparison.Ordinal) ? Key.Split(' ', 2)[0] : "";

    /// <summary>Without the dash of a list, which beside a mark would be one more.</summary>
    public string Said => Text.StartsWith("- ", StringComparison.Ordinal) && !Key.StartsWith("- ", StringComparison.Ordinal) ? Text[2..] : Text;

    public int Size => Text.Length + 2 * Depth + 1;

    /// <summary>With its indent, and what stands before its words.</summary>
    public string Indented(string mark = "") => Indent(Text, Depth, mark);

    public static string Indent(string text, int depth, string mark = "")
    {
        var indent = new string(' ', 2 * depth);
        return indent + mark + text.Replace("\n", $"\n{indent}  ", StringComparison.Ordinal);
    }

    /// <summary>Reads what the script says: what can be another one stands between two signs that no page has.</summary>
    public static PageLine Of(string said, int depth = 0)
    {
        if (!said.Contains('\u0001', StringComparison.Ordinal)) return new(said, said, depth);
        var (text, key, refs, aside) = (new StringBuilder(said.Length), new StringBuilder(said.Length), new List<string>(), -1);
        foreach (var c in said)
            switch (c)
            {
                case '\u0001': aside = text.Length; break;
                case '\u0002':
                    if (aside >= 0 && text.Length - aside > 1 && text[aside] == 'b' && char.IsAsciiDigit(text[aside + 1])) refs.Add(text.ToString(aside, text.Length - aside));
                    aside = -1;
                    break;
                default:
                    text.Append(c);
                    if (aside < 0) key.Append(c);
                    break;
            }
        return new(text.ToString(), key.ToString().TrimStart(), depth) { Refs = refs };
    }
}

/// <summary>A whole page, with nothing left out.</summary>
/// <param name="Document">Another document has another one, also when it has the same address.</param>
/// <param name="Keyboard">What has the keyboard, and what it holds; null when nothing has it.</param>
/// <param name="Total">How many lines it has without those of its frames.</param>
internal sealed record PageReading(string Document, string Url, string Title, int Status, bool Loading, IReadOnlyList<PageLine> Lines, string? Keyboard, bool Behind, int Drawn,
    double Screen, double Screens, int Total, IReadOnlyList<string> Unread)
{
    /// <summary>What an agent is shown when it has this many characters.</summary>
    public PageView View(int max)
    {
        var keep = PageCut.Keep(Lines, max);
        return new(Url, Title, Status, Loading, [.. PageCut.Lines(Lines, keep)], keep.Count < Lines.Count, Lines.Sum(static l => l.Size), Behind, Drawn, Screen, Screens) { Total = Total, Unread = Unread };
    }
}

/// <summary>Chooses what is shown of a page that is too long, and counts the rest where it was.</summary>
internal static class PageCut
{
    /// <summary>
    /// What is in sight, and the headings and areas of the rest, the nearest first. When the screen is too full by itself, its headings and areas go first, and of the other lines the
    /// end is kept as well as the beginning: the button that sends a form is usually the last line. They stay beside each other, as the words before a button say what it is for.
    /// </summary>
    public static HashSet<int> Keep(IReadOnlyList<PageLine> lines, int max)
    {
        if (lines.Sum(static l => l.Size) <= max) return [.. Enumerable.Range(0, lines.Count)];
        HashSet<int> keep = [];
        var left = max;
        var sight = Enumerable.Range(0, lines.Count).Where(i => lines[i].Sight).ToList();
        if (sight.Sum(i => lines[i].Size) <= left) Take(sight);
        else
            foreach (var rank in sight.GroupBy(i => Rank(lines[i])).OrderBy(static g => g.Key)) Take(FromBothEnds([.. rank]));

        // Headings are not to fill what a page of text needs.
        left = Math.Min(left, Math.Max(max / 3, left / 2));
        Take(Enumerable.Range(0, lines.Count).Where(i => lines[i].Heading > 0 || lines[i].Area).OrderBy(i => lines[i].Heading > 0 ? lines[i].Heading : 2).ThenBy(i => lines[i].Far));
        return keep;

        void Take(IEnumerable<int> some)
        {
            foreach (var i in some)
                if (left >= lines[i].Size && keep.Add(i)) left -= lines[i].Size;
        }

        static int Rank(PageLine l) => l.Owner ? 0 : 1;
    }

    /// <summary>The first, the last, the second, the last but one.</summary>
    public static IEnumerable<T> FromBothEnds<T>(IReadOnlyList<T> all)
    {
        for (int a = 0, b = all.Count - 1; a <= b; a++, b--)
        {
            yield return all[a];
            if (a < b) yield return all[b];
        }
    }

    /// <summary>The lines that are kept, and between them how many were left out and how they are asked for.</summary>
    /// <param name="mark">What stands before a line.</param>
    public static IEnumerable<string> Lines(IReadOnlyList<PageLine> lines, IReadOnlySet<int> keep, Func<int, string>? mark = null)
    {
        PageGap? gap = null;
        for (var i = 0; i < lines.Count; i++)
        {
            if (gap is not null && (keep.Contains(i) || !gap.Takes(lines[i])))
            {
                yield return gap.Text;
                gap = null;
            }
            if (keep.Contains(i)) yield return lines[i].Indented(mark?.Invoke(i) ?? "");
            else (gap ??= new(lines[i])).Add(lines[i]);
        }
        if (gap is not null) yield return gap.Text;
    }
}

/// <summary>Lines that were left out, one after the other.</summary>
internal sealed class PageGap(PageLine first)
{
    private int _lines, _controls, _depth = first.Depth;

    /// <summary>A line can be asked for with those before it when it is of the same document, or of a frame among them.</summary>
    public bool Takes(PageLine line) => line.Frames > first.Frames || line.Within == first.Within;

    public void Add(PageLine line)
    {
        _lines++;
        _controls += line.Controls;
        _depth = Math.Min(_depth, line.Depth);
    }

    public string Text => PageLine.Indent(Said, _depth);

    public string Said => $"… {_lines} more {(_lines == 1 ? "line" : "lines")}{(_controls > 0 ? $", {_controls} to click or fill in" : "")} {From(first)}";

    /// <summary>What <c>tree</c> takes to go on from this line.</summary>
    public static string From(PageLine line) => $"[{(line.Within is { } frame ? $"on {frame} " : "")}from {line.At}]";
}
