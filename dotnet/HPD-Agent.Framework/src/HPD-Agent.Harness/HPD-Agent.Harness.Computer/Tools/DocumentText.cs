using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// The text of a document whose own element has none: its paragraphs and headings in order, one line each, with what each part
/// looks like. Offsets count over the whole, so it is paged like any other text.
/// </summary>
internal static class DocumentText
{
    private static readonly HashSet<Role> Blocks = [Role.Paragraph, Role.Heading, Role.Text, Role.ListItem];

    /// <summary>The page, the parts of it with their formatting, and how many lines the whole has. Absent when nothing in the element has a text.</summary>
    public static async Task<Evidence<(TextPage Page, IReadOnlyList<TextPiece> Runs, int Lines)>> ReadAsync(IAccessibilityBackend a11y, LiveElement root, int start, Deadline deadline, CancellationToken ct)
    {
        var tree = await a11y.ReadTreeAsync(root.Identity.Window, new TreeQuery(Root: root.Identity), deadline, ct).ConfigureAwait(false);
        var nodes = tree.Nodes;
        // A list item with a paragraph in it is that paragraph.
        var outer = new HashSet<int>();
        foreach (var n in nodes.Where(n => Blocks.Contains(n.Role.Role)))
            for (var p = n.Parent; p is { } k && k >= 0 && k < nodes.Count && outer.Add(k); p = nodes[k].Parent) { }
        var lines = new List<(LiveElement Element, int At, int Length)>();
        var total = 0;
        foreach (var n in nodes.Skip(1).Where(n => Blocks.Contains(n.Role.Role) && !outer.Contains(n.Index) && !n.States.Present.Contains(State.Hidden)))
        {
            if (await a11y.ResolveAsync(n.Identity, deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value: { } live }) return Unread("the document changed during the read");
            var length = await a11y.TextAsync(live, TextOperation.Length, default, deadline, ct).ConfigureAwait(false);
            if (length.IsAbsent) continue;
            if (!length.IsKnown) return Unread(length.Reason);
            if (lines.Count > 0) total++; // the line's end
            lines.Add((live, total, length.Value!.Length));
            total += length.Value.Length;
        }
        if (lines.Count == 0) return Evidence<(TextPage, IReadOnlyList<TextPiece>, int)>.Absent("no paragraph in it has a text");

        start = Math.Min(start, total);
        var end = Math.Min(total, start + TextOperations.PageSize);
        var text = new StringBuilder();
        var runs = new List<TextPiece>();
        foreach (var (element, at, length) in lines)
        {
            if (at > start && at <= end) text.Append('\n');
            var (from, to) = (Math.Max(start, at), Math.Min(end, at + length));
            if (to <= from) continue;
            var part = new TextTarget(from - at, to - from);
            var words = await a11y.TextAsync(element, TextOperation.ReadRange, part, deadline, ct).ConfigureAwait(false);
            if (!words.IsKnown) return Unread(words.Reason);
            text.Append(words.Value!.Text);
            var look = await a11y.TextAsync(element, TextOperation.ReadFormat, part, deadline, ct).ConfigureAwait(false);
            if (look.IsKnown) runs.AddRange(look.Value!.Pieces ?? []);
        }
        return Evidence<(TextPage, IReadOnlyList<TextPiece>, int)>.Known((new TextPage(text.ToString(), start, total), runs, lines.Count));

        static Evidence<(TextPage, IReadOnlyList<TextPiece>, int)> Unread(string? why) => Evidence<(TextPage, IReadOnlyList<TextPiece>, int)>.Unknown(why ?? "not read");
    }
}
