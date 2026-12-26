using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>What was worked on in a window, by its elements' keys: what a view shown unasked is ranked by.</summary>
/// <param name="At">Acted on, changed by that, or with the keyboard now.</param>
/// <param name="Before">Worked on by earlier calls.</param>
internal sealed record ViewFocus(IReadOnlySet<string> At, IReadOnlySet<string> Before)
{
    /// <summary>
    /// What each element is worth: one worked on most; those in the same area (the dialog, the list, the page) by how near they
    /// are; one of an earlier call less; and the rest 0. Null when nothing worked on is in this window: all of it counts alike.
    /// </summary>
    public static int[]? Rank(TreeShape shape, int root, bool[] inView, ViewFocus focus)
    {
        var nodes = shape.Nodes;
        var at = Enumerable.Range(0, nodes.Count).Where(i => inView[i] && focus.At.Contains(shape.Keys[i])).ToList();
        if (at.Count == 0) return null;
        var rank = new int[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
            if (inView[i] && focus.Before.Contains(shape.Keys[i])) rank[i] = ProjectionRules.PriorityBefore;
        foreach (var area in at.Select(Area).Distinct().ToList())
        {
            var inside = Inside(area);
            var worked = inside.Select((n, k) => (n, k)).Where(x => focus.At.Contains(shape.Keys[x.n])).Select(x => x.k).ToList();
            for (int k = 0, next = 0; k < inside.Count; k++)
            {
                while (next + 1 < worked.Count && Math.Abs(worked[next + 1] - k) <= Math.Abs(worked[next] - k)) next++;
                var steps = worked.Count == 0 ? k : Math.Abs(worked[next] - k);
                rank[inside[k]] = Math.Max(rank[inside[k]], Math.Max(ProjectionRules.PriorityBefore + 1, ProjectionRules.PriorityNear - steps));
            }
        }
        foreach (var i in at) rank[i] = ProjectionRules.PriorityAt;
        return rank;

        // The nearest area around it that has enough in it to say where it is.
        int Area(int i)
        {
            for (int? a = i; a is { } k; a = k == root ? null : nodes[k].Parent)
                if (k == root || (ProjectionRules.ViewAreas.Contains(nodes[k].Role.Role) && (Whole(k) || Inside(k).Count >= ProjectionRules.ViewAreaMinLines))) return k;
            return root;
        }

        bool Whole(int i) => ProjectionRules.ViewWholeAreas.Contains(nodes[i].Role.Role);

        // An area's elements in their order; of the areas in it only the first line, unless it is one that is shown whole.
        List<int> Inside(int area)
        {
            var list = new List<int>();
            var whole = Whole(area);
            void Walk(int i)
            {
                foreach (var c in shape.Children[i])
                {
                    if (!inView[c]) continue;
                    if (!whole && ProjectionRules.ViewAreas.Contains(nodes[c].Role.Role)) continue;
                    if (!shape.Foldable[c]) list.Add(c);
                    Walk(c);
                }
            }
            list.Add(area);
            Walk(area);
            return list;
        }
    }
}

/// <summary>What a conversation worked on, window by window, the last one last: what an answer that shows the desktop by itself goes on from.</summary>
internal sealed class WorkRecord
{
    private readonly Lock _gate = new();
    private readonly OrderedDictionary<string, List<string>> _windows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _shown = new(StringComparer.Ordinal);
    private readonly HashSet<string> _whole = new(StringComparer.Ordinal);

    /// <summary>These elements of the window were worked on, after all others.</summary>
    public void Worked(string window, IEnumerable<string> keys)
    {
        lock (_gate)
        {
            if (!_windows.Remove(window, out var known)) known = [];
            foreach (var key in keys) { known.Remove(key); known.Add(key); }
            if (known.Count > ProjectionRules.ViewBeforeKept) known.RemoveRange(0, known.Count - ProjectionRules.ViewBeforeKept);
            _windows.Add(window, known);
        }
    }

    public IReadOnlyList<string> In(string window) { lock (_gate) return [.. _windows.GetValueOrDefault(window) ?? []]; }

    /// <summary>The windows worked in, the latest first.</summary>
    public IReadOnlyList<string> Windows { get { lock (_gate) return [.. _windows.Keys.Reverse()]; } }

    /// <summary>The whole of this window was shown once: from then on what is worked on decides what is.</summary>
    public void SawWhole(string window) { lock (_gate) _whole.Add(window); }

    public bool Whole(string window) { lock (_gate) return _whole.Contains(window); }

    /// <summary>Whether this is another text than was last shown for the window.</summary>
    public bool IsNew(string window, string text)
    {
        lock (_gate)
        {
            if (_shown.GetValueOrDefault(window) == text) return false;
            _shown[window] = text;
            return true;
        }
    }
}

/// <summary>What a batch did, for the view after it.</summary>
/// <param name="Window">The window in front, or the one worked in.</param>
/// <param name="At">Keys of the elements acted on, changed, or with the keyboard.</param>
/// <param name="Cell">The table and place of the last cell acted on.</param>
/// <param name="Ready">That window as it was just read.</param>
/// <param name="Told">Its whole outline is in the answer already.</param>
internal sealed record ViewAfter(WindowId? Window, IReadOnlyCollection<string> At, (string Table, TableCellAddress At)? Cell = null, (ObservedTree Tree, DateTimeOffset At)? Ready = null, bool Told = false);

/// <summary>
/// What an answer shows of the desktop without being asked: the window worked in, ranked by what was worked on; the cells
/// around, where that is a table; the windows worked in before, in short; and the names of the others.
/// </summary>
internal static partial class AutomaticView
{
    /// <summary>What the model is told once, with the first look.</summary>
    public static string Guide(OfferedTools offered) =>
        "Each answer of Act shows what changed and then where you are working, in full; other parts of the window are a line each, and windows you worked in before are " +
        "shown in short. " +
        (offered.Observe ? "Do not read again what an answer shows; Observe reads what it leaves out. "
            : $"There is no separate tool for {(offered.Capture ? "reading" : "looking")}: to see more of something, go there and the answer shows it: scroll to it, or open the menu, tab, list or panel it is in. That is how to look here, and it changes nothing. ") +
        "A screenshot comes with the answer when text does not say enough; its id and pixels can be used in at. " +
        (offered.Capture ? "Capture takes one when you need another. " : "") + "All refs stay usable.";

    /// <summary>The view, and the tree it was made from (null when there is no window).</summary>
    public static async Task<(string Text, ObservedTree? Tree)> ComposeAsync(IAccessibilityBackend a11y, ObserveState state, ViewAfter after, WindowInventory windows, ObserveOptions options, Deadline deadline, CancellationToken ct)
    {
        if (windows.Windows.Count == 0) return (NothingOpen, null);
        var refs = state.Refs;
        var text = new StringBuilder();
        ObservedTree? tree = null;
        string? current = null;
        if (windows.Windows.FirstOrDefault(w => w.Id == after.Window) is { Silent: true } silent)
        {
            current = refs.Window(silent.Id);
            text.Append($"{current} \"{Title(silent)}\" cannot be read: its app does not answer\n");
        }
        else if (after.Window is { } window)
        {
            current = refs.Window(window);
            var worked = state.Work.In(current);
            var before = worked.Except(after.At).ToHashSet(StringComparer.Ordinal);
            var at = after.At.ToHashSet(StringComparer.Ordinal);
            // Nothing of this call is there: it goes on where it was.
            if (at.Count == 0) (at, before) = (before, at);
            var whole = !state.Work.Whole(current);
            var view = options with
            {
                Automatic = true, Ready = after.Ready, Read = t => tree = t,
                Focus = whole ? null : new ViewFocus(at, before), OutlineMaxChars = whole ? options.OutlineMaxChars : Math.Min(options.OutlineMaxChars, ProjectionRules.ViewMaxChars),
            };
            var read = await ComputerObserver.RunAsync(a11y, state, new ObserveTree(current), view, ct).ConfigureAwait(false);
            var shown = after.Told ? "" : read.Tree?.Outline ?? $"{current} could not be read: {read.Error?.Message}\n";
            if (read.Tree is not null) state.Work.SawWhole(current);
            state.Work.Worked(current, after.At);
            if (tree is not null && await CellsAsync(a11y, refs, tree, at, after.Cell, deadline, ct).ConfigureAwait(false) is { } cells) shown += cells;
            if (shown.Length > 0) text.Append(state.Work.IsNew(current, shown) ? shown : $"{current} looks as last shown\n");
        }
        var open = windows.Windows.ToDictionary(w => refs.Window(w.Id), w => w);
        var others = state.Work.Windows.Where(w => w != current && open.ContainsKey(w)).Take(ProjectionRules.ViewOtherWindows).ToList();
        foreach (var other in others) text.Append(Short(state, other, Title(open[other])));
        var rest = open.Where(w => w.Key != current && !others.Contains(w.Key)).ToList();
        if (rest.Count > 0) text.Append("also open: ").AppendJoin(", ", rest.Select(w => $"{w.Key} \"{Title(w.Value)}\"")).Append('\n');
        return (text.ToString(), tree);
    }

    /// <summary>The picture itself, or null when none could be made.</summary>
    internal static async Task<CapturedImage?> ShotOf(Task<CaptureResult> shooting)
    {
        try { return await shooting.ConfigureAwait(false) is { Ok: true, Shot: { } shot } ? shot : null; }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; } // who made it is told by its own task
    }

    /// <summary>The first look: every window, all of the one in front, and a picture (of that window, or of the screen when there are several).</summary>
    public static async Task<(string Text, CaptureResult? Picture)> OpenAsync(IAccessibilityBackend a11y, ICaptureBackend? capture, ObserveState state, OpeningView opening, ObserveOptions options, CancellationToken ct)
    {
        state.Picture.Listen();
        var deadline = Deadline.After(options.Timeout);
        var windows = await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
        state.Told.SeeAll(windows);
        if (windows.Windows.Count == 0) return (NothingOpen, null);
        var front = windows.Windows.FirstOrDefault(w => w.Focused.IsTrue()) ?? windows.Windows[0];
        var reference = state.Refs.Window(front.Id);
        var shooting = opening == OpeningView.Text || capture is null ? null : ComputerCapturer.RunAsync(a11y, capture, state,
            windows.Windows.Count == 1 ? new CaptureRequest { Window = reference } : new CaptureRequest { Display = "primary" }, options.Timeout, ct);
        if (shooting is not null) options = options with { Picture = ShotOf(shooting) };
        string text;
        if (opening == OpeningView.Picture)
        {
            // Read all the same: refs, and something to compare the first action's changes with.
            await ComputerObserver.LookAsync(a11y, state, front.Id, options, deadline, ct).ConfigureAwait(false);
            text = string.Join("\n", windows.Windows.Select(w => $"{state.Refs.Window(w.Id)} \"{Title(w)}\"{(w == front ? " (in front)" : "")}")) + "\n";
        }
        else (text, _) = await ComposeAsync(a11y, state, new ViewAfter(front.Id, []), windows, options, deadline, ct).ConfigureAwait(false);
        state.WorkedIn = reference;
        var picture = shooting is null ? null : await shooting.ConfigureAwait(false);
        if (picture is { Ok: true, Capture: { } c }) text += $"screenshot: {c.Id} of {c.Of.Window ?? "the screen"}, {c.Width}x{c.Height}\n";
        return (text, picture);
    }

    /// <summary>Said outright, or a model keeps guessing at titles of windows that are not there.</summary>
    private const string NothingOpen = "No window is open on this desktop: that is all there is to see. One that opens later is shown in the next answer.\n";

    private static string Title(WindowInfo w) => ComputerObserver.Clip(w.Title.ValueOr("") ?? "");

    /// <summary>A window worked in before, as it was last read: its areas in a line each, and what was worked on in them.</summary>
    private static string Short(ObserveState state, string window, string title)
    {
        var text = new StringBuilder($"{window} \"{title}\" (worked in before, as last seen)\n");
        if (state.Told.Whole(window) is not { } whole) return text.ToString();
        var worked = state.Work.In(window).Where(whole.Elements.ContainsKey).ToHashSet(StringComparer.Ordinal);
        bool IsArea(string key) => whole.Elements.TryGetValue(key, out var e) && RoleInfo.TryParse(e.Role, out var role) && ProjectionRules.ViewAreas.Contains(role);
        static bool OutOfSight(Seen e) => e.States.Contains("hidden") || e.States.Contains("offscreen");
        // What was worked on first; then the other areas, as far as there is room.
        var areas = worked.Select(k => whole.Elements[k].Ancestors.FirstOrDefault(IsArea)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var lines = whole.Elements.Values.Where(e => worked.Contains(e.Key) || areas.Contains(e.Key)).ToList();
        lines.AddRange(whole.Elements.Values.Where(e => !areas.Contains(e.Key) && !worked.Contains(e.Key) && !OutOfSight(e) && IsArea(e.Key) && !e.Ancestors.Any(IsArea)));
        foreach (var e in lines)
        {
            var line = (areas.Contains(e.Key) || !worked.Contains(e.Key) ? "  " : "    ") + ComputerObserver.Line(e.ViewAs(state.Refs.Element(e.Identity))) + "\n";
            if (text.Length + line.Length > ProjectionRules.ViewOtherWindowChars) break;
            text.Append(line);
        }
        return text.ToString();
    }

    /// <summary>The cells around the one worked on, where that is a table whose cells the tree does not have; null elsewhere.</summary>
    private static async Task<string?> CellsAsync(IAccessibilityBackend a11y, RefTable refs, ObservedTree tree, HashSet<string> at, (string Table, TableCellAddress At)? cell, Deadline deadline, CancellationToken ct)
    {
        var tables = tree.Nodes.Where(n => n.Role.Role is Role.Table or Role.Grid && n.Unwalked is { Kind: WalkCut.Virtualized } && !n.States.Present.Contains(State.Offscreen) && !n.States.Present.Contains(State.Hidden)).ToList();
        // The one acted on, the one worked in, or the only one there is.
        var table = tables.FirstOrDefault(t => cell is { } c && refs.Element(t.Identity) == c.Table) ?? tables.FirstOrDefault(t => at.Contains(t.Identity.Key)) ?? (tables is [var only] ? only : null);
        if (table is null) return null;
        var reference = refs.Element(table.Identity);
        var (row, column) = cell is { } on && on.Table == reference ? on.At : default;
        var row0 = row < ProjectionRules.ViewTableRows ? 0 : row - ProjectionRules.ViewTableAbove;
        var column0 = column < ProjectionRules.ViewTableColumns ? 0 : column - ProjectionRules.ViewTableColumns / 2;
        var read = await ComputerObserver.CellsAsync(a11y, refs, new ObserveTable(reference, ComputerObserver.TableCells) { Rows = ProjectionRules.ViewTableRows, Columns = ProjectionRules.ViewTableColumns }, deadline, ct, new(row0, column0)).ConfigureAwait(false);
        if (read.Rows is not { } rows) return read.Error is { Code: "table_unknown" } e ? $"cells of {reference}: {e.Message}\n" : null;
        var first = read.Named ? 1 : 0;
        var text = new StringBuilder(read.Named
            ? $"cells of {reference} by the sheet's own names (act on one with cell {{\"table\":\"{reference}\",\"at\":\"{CellNames.Of(new(row0, column0))}\"}})\n  row: {string.Join(" | ", Enumerable.Range(column0, Math.Max(1, rows.Select(r => r.Cells.Count).DefaultIfEmpty().Max())).Select(CellNames.Column))}\n"
            : $"cells of {reference} from column {column0.ToString(CultureInfo.InvariantCulture)}, as row: text | text (counted from 0; act on one with cell {{\"table\":\"{reference}\",\"at\":\"row,column\"}})\n");
        foreach (var r in rows) text.Append("  ").Append(r.Row).Append(": ").AppendJoin(" | ", r.Cells.Select(c => c is null ? "?" : ComputerObserver.Clip(c))).Append('\n');
        if (rows.Count == 0) text.Append("  all empty\n");
        else if (rows[^1].Row == row0 + first + ProjectionRules.ViewTableRows - 1) text.Append(CultureInfo.InvariantCulture, $"  … rows from {rows[^1].Row + 1} on not shown\n");
        if (rows.Any(r => r.Cells.Count == ProjectionRules.ViewTableColumns)) text.Append(CultureInfo.InvariantCulture, $"  … columns from {(read.Named ? CellNames.Column(column0 + ProjectionRules.ViewTableColumns) : $"{column0 + ProjectionRules.ViewTableColumns}")} on not shown\n");
        return text.ToString();
    }

    // ------------------------------------------------------------------ when a picture is needed

    /// <summary>Whether the answer brings a picture: a sign that text does not say what is there now.</summary>
    /// <param name="signs">What the batch did.</param>
    /// <param name="shot">The window as it looks now, with what changed in it since its last picture.</param>
    /// <param name="told">Where on the screen the changes are that the answer tells.</param>
    public static bool NeedsPicture(IReadOnlySet<ProjectionRules.PictureSign> signs, CapturedImage shot, ObservedTree? tree, IReadOnlyList<Rect> told)
    {
        if (ProjectionRules.PictureNeverWhen.Any(signs.Contains)) return false;
        if (ProjectionRules.PictureAfter.Any(signs.Contains)) return true;
        if (!ProjectionRules.PictureAfter.Contains(ProjectionRules.PictureSign.Changed) || shot.Changed is not { } changed) return false;
        var all = shot.NativeBounds.Width * shot.NativeBounds.Height;
        // A change as large as the page says nothing of what in it is different.
        var known = told.Where(r => r.Width * r.Height < all * 0.45).ToList();
        var untold = changed.Count(t => !known.Any(k => t.X < k.X + k.Width + Margin && k.X - Margin < t.X + t.Width && t.Y < k.Y + k.Height + Margin && k.Y - Margin < t.Y + t.Height));
        return untold >= (tree is not null && HasCanvas(tree) ? ProjectionRules.PictureCanvasTiles : ProjectionRules.PictureChangedTiles);
    }

    private const double Margin = 10;

    /// <summary>A drawing nothing is said of fills much of the window.</summary>
    internal static bool HasCanvas(ObservedTree tree)
    {
        if (tree.Nodes is not [{ Bounds: { IsKnown: true, Value: var all } }, ..]) return false;
        var parents = tree.Nodes.Select(n => n.Parent).OfType<int>().ToHashSet();
        return tree.Nodes.Where((n, i) => !parents.Contains(i) && n.Unwalked is null && ProjectionRules.CanvasRoles.Contains(n.Role.Role)
            && !n.States.Present.Contains(State.Hidden) && !n.States.Present.Contains(State.Offscreen)
            && string.IsNullOrEmpty(n.Name.ValueOr("")) && string.IsNullOrEmpty(n.Properties.TryGetValue(Property.Value, out var v) ? v.ValueOr("") : "")
            && n.Bounds is { IsKnown: true, Value: var b } && b.Width * b.Height * 100 >= all.Width * all.Height * ProjectionRules.CanvasShare).Any();
    }

    /// <summary>Too little of the window can be read to work by.</summary>
    internal static bool Unread(ObservedTree tree) => tree.Nodes.Count(n => !string.IsNullOrEmpty(n.Name.ValueOr("")) || RoleInfo.Kind(n.Role.Role) == RoleKind.Interactive) < 3;

    /// <summary>
    /// The words of an answer without advice to call a tool that is not there: the answer has the view that would have shown.
    /// </summary>
    public static string? WithoutAbsent(string? text, OfferedTools offered)
    {
        if (text is null || offered is { Observe: true, Capture: true }) return text;
        bool Absent(string said) => !offered.Observe && Reads().IsMatch(said) || !offered.Capture && Captures().IsMatch(said);
        if (!offered.Observe) text = Before().Replace(text, m => m.Value[0] is 'O' ? "See the view before retrying" : "see the view before retrying").Replace(", or read the element", " and the view", StringComparison.Ordinal);
        if (!Absent(text)) return text;
        var kept = new List<string>();
        foreach (var sentence in Sentence().Split(text))
        {
            var said = Absent(sentence) ? string.Join("; ", Part().Split(sentence).Where(part => !Absent(part))).Trim() : sentence.Trim();
            if (said.Length > 0) kept.Add(char.ToUpperInvariant(said[0]) + said[1..]);
        }
        var left = string.Join(". ", kept);
        return left.Length == 0 ? null : left[^1] is '.' or '!' or '?' ? left : left + ".";
    }

    /// <summary>A refusal without that advice.</summary>
    public static ComputerError WithoutAbsent(ComputerError e, OfferedTools offered) =>
        e with { Message = WithoutAbsent(e.Message, offered) ?? e.Message, Hint = WithoutAbsent(e.Hint, offered) };

    [GeneratedRegex("[Oo]bserve (the window )?(before (acting again|retrying|going on)|to check)")]
    private static partial Regex Before();

    [GeneratedRegex(@"\b[Oo]bserve\b|\b[Rr]ead the (element|target|field|windows|tree|cells)\b")]
    private static partial Regex Reads();

    [GeneratedRegex(@"\b[Cc]apture again|\bCapture\b(?! id)")]
    private static partial Regex Captures();

    [GeneratedRegex(@"(?<!e\.g)\. ")]
    private static partial Regex Sentence();

    [GeneratedRegex("; |, or ")]
    private static partial Regex Part();
}
