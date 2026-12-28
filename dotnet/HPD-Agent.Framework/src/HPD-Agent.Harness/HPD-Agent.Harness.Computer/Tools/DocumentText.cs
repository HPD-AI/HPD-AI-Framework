using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// The text of a document whose own element has none: its paragraphs and headings in order, one line each, with what each part
/// looks like. Offsets count over the whole, so it is paged like any other text.
/// </summary>
/// <param name="Lines">How many parts the text has.</param>
/// <param name="NotRead">How many of them gave no text though they may have one.</param>
/// <param name="Missing">Why parts are missing altogether; null when the whole document is there.</param>
internal sealed record DocumentText(TextPage Page, IReadOnlyList<TextPiece> Runs, int Lines, int NotRead, string? Missing)
{
    /// <summary>Parts asked at the same time.</summary>
    private const int Together = 16;

    /// <summary>The page. Absent when nothing in the element has a text.</summary>
    public static async Task<Evidence<DocumentText>> ReadAsync(IAccessibilityBackend a11y, LiveElement root, int start, Deadline deadline, CancellationToken ct)
    {
        var tree = await a11y.ReadTreeAsync(root.Identity.Window, new TreeQuery(Root: root.Identity, Flow: true), deadline, ct).ConfigureAwait(false);
        var nodes = tree.Nodes;
        // A list item with a paragraph in it is that paragraph.
        var outer = new HashSet<int>();
        foreach (var n in nodes.Where(n => TextFlowRules.Roles.Contains(n.Role.Role)))
            for (var p = n.Parent; p is { } k && k >= 0 && k < nodes.Count && outer.Add(k); p = nodes[k].Parent) { }

        var parts = new List<(LiveElement Element, int Length, bool OutOfView)>();
        foreach (var some in nodes.Skip(1).Where(n => TextFlowRules.Roles.Contains(n.Role.Role) && !outer.Contains(n.Index) && !n.States.Present.Contains(State.Hidden)).Chunk(Together))
        {
            var lengths = await Task.WhenAll(some.Select(async n =>
            {
                if (await a11y.ResolveAsync(n.Identity, deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value: { } live }) return (null, Evidence<TextAnswer>.Unknown("the document changed during the read"));
                return ((LiveElement?)live, await a11y.TextAsync(live, TextOperation.Length, default, deadline, ct).ConfigureAwait(false));
            })).ConfigureAwait(false);
            for (var i = 0; i < some.Length; i++)
            {
                var (live, length) = lengths[i];
                if (length.IsAbsent) continue;
                if (!length.IsKnown || live is null) return Evidence<DocumentText>.Unknown(length.Reason ?? "not read");
                parts.Add((live, length.Value!.Length, some[i].States.Present.Contains(State.Offscreen)));
            }
        }
        if (parts.Count == 0) return Evidence<DocumentText>.Absent("no paragraph in it has a text");

        var lines = new List<(LiveElement? Element, string? Said, int At, int Length)>();
        var (total, notRead) = (0, 0);
        for (var i = 0; i < parts.Count; i++)
        {
            var run = i;
            while (run < parts.Count && parts[run] is { Length: 0, OutOfView: true }) run++;
            run -= i;
            if (lines.Count > 0) total++; // the line's end
            if (run >= TextFlowRules.BlankRun)
            {
                var said = $"[paragraphs {i + 1} to {i + run} gave no text: the app has it only near what is in view; go there and read again]";
                lines.Add((null, said, total, said.Length));
                (notRead, i) = (notRead + run, i + run - 1);
            }
            else lines.Add((parts[i].Element, null, total, parts[i].Length));
            total += lines[^1].Length;
        }

        start = Math.Min(start, total);
        var end = Math.Min(total, start + TextOperations.PageSize);
        var text = new StringBuilder();
        var runs = new List<TextPiece>();
        foreach (var (element, said, at, length) in lines)
        {
            if (at > start && at <= end) text.Append('\n');
            var (from, to) = (Math.Max(start, at), Math.Min(end, at + length));
            if (to <= from) continue;
            if (element is null) { text.Append(said, from - at, to - from); continue; }
            var part = new TextTarget(from - at, to - from);
            var words = await a11y.TextAsync(element, TextOperation.ReadRange, part, deadline, ct).ConfigureAwait(false);
            if (!words.IsKnown) return Evidence<DocumentText>.Unknown(words.Reason ?? "not read");
            text.Append(words.Value!.Text);
            var look = await a11y.TextAsync(element, TextOperation.ReadFormat, part, deadline, ct).ConfigureAwait(false);
            if (look.IsKnown) runs.AddRange(look.Value!.Pieces ?? []);
        }
        return Evidence<DocumentText>.Known(new DocumentText(new TextPage(text.ToString(), start, total), runs, parts.Count, notRead, tree.Complete ? null : tree.IncompleteReason ?? "not all of it was read"));
    }
}
