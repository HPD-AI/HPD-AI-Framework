using System.Globalization;
using System.Diagnostics;
using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>What some reads need beside accessibility: the window system (the clipboard) and the effects allowed.</summary>
internal sealed record ObserveDesk(IWindowSystem? Windows, Effect Allowed);

/// <summary>How much an observation may read and return, and for how long.</summary>
/// <param name="Timeout">The budget of one Observe call.</param>
/// <param name="WalkMaxNodes">Elements a read walks, whatever the view asks (D13).</param>
/// <param name="OutlineMaxChars">The character budget of a tree's outline, kept by the structural budget (D9).</param>
internal sealed record ObserveOptions(TimeSpan Timeout, int WalkMaxNodes = ProjectionRules.WalkMaxNodes, int OutlineMaxChars = ProjectionRules.OutlineMaxChars)
{
    /// <summary>Changes stay changes however many there are: for an answer nobody asked the whole window for.</summary>
    public bool ChangesOnly { get; init; }

    /// <summary>Lines of changes, beside the character budget.</summary>
    public int MaxLines { get; init; } = int.MaxValue;

    /// <summary>Elements whose changes are left out of the lines (never out of the sets), by ref: they keep changing.</summary>
    public IReadOnlySet<string>? Muted { get; init; }

    /// <summary>The window as it was read a moment ago, to use instead of reading it.</summary>
    public (ObservedTree Tree, DateTimeOffset At)? Ready { get; init; }

    /// <summary>For an answer that shows the window by itself (<see cref="AutomaticView"/>): it names no reads, since none are offered.</summary>
    public bool Automatic { get; init; }

    /// <summary>What was worked on, which decides what of the window is shown; null shows all of it alike.</summary>
    public ViewFocus? Focus { get; init; }

    /// <summary>The picture that is made for the same answer: places are shown in its pixels, or not at all without one. Null gives them on the screen.</summary>
    public Task<CapturedImage?>? Picture { get; init; }

    /// <summary>Is given the tree that was read.</summary>
    public Action<ObservedTree>? Read { get; init; }
}

/// <summary>
/// The Observe actions over one desktop's accessibility backend: reads only, refs from the session's table, and every
/// read's evidence kept (an unread value is listed as unknown, never shown as empty). Refs are issued only for the
/// elements a result returns, so a wide search does not push out the refs the model holds.
/// </summary>
internal static class ComputerObserver
{
    public const int MaxMatches = 100;

    /// <summary>The properties a read action returns when it names none.</summary>
    public static readonly Property[] DefaultProperties = [Property.Name, Property.Value, Property.Description, Property.Bounds];

    /// <param name="act">The session's Act state: a wait re-reads on its change feed and settles from its last input.</param>
    public static async Task<ObserveResult> RunAsync(IAccessibilityBackend? a11y, ObserveState state, ObserveRequest request, ObserveOptions options, CancellationToken ct, ActState? act = null, ObserveDesk? desk = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(request);
        if (a11y is null)
            return ObserveResult.Fail("no_accessibility", "The desktop's helper offers no accessibility backend.",
                "The helper could not reach the desktop's accessibility service (its permission, or the accessibility bus).");
        state.Picture.Listen();
        var deadline = Deadline.After(options.Timeout);
        return request switch
        {
            ObserveWindows => await WindowsAsync(a11y, state, deadline, ct).ConfigureAwait(false),
            ObserveTree tree => await TreeAsync(a11y, state, tree, options, deadline, ct).ConfigureAwait(false),
            ObserveFind find => await FindAsync(a11y, state, find, options, deadline, ct).ConfigureAwait(false),
            ObserveRead read => await ReadAsync(a11y, state.Refs, read, deadline, ct).ConfigureAwait(false),
            ObserveText text => await TextAsync(a11y, state.Refs, text, deadline, ct).ConfigureAwait(false),
            ObserveTable table => await TableAsync(a11y, state.Refs, table, deadline, ct).ConfigureAwait(false),
            ObserveWait wait => await WaitAsync(a11y, state, wait, act, ct).ConfigureAwait(false),
            ObserveClipboard clipboard => await ClipboardAsync(a11y, clipboard, desk, deadline, ct).ConfigureAwait(false),
            _ => ObserveResult.Fail("invalid_argument", $"Unknown observe action '{request.GetType().Name}'."),
        };
    }

    private static async Task<ObserveResult> WindowsAsync(IAccessibilityBackend a11y, ObserveState state, Deadline deadline, CancellationToken ct)
    {
        var refs = state.Refs;
        var inventory = await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
        state.Told.SeeAll(inventory);
        var windows = inventory.Windows.Select(w =>
        {
            var unknown = new List<string>();
            if (w.Title.IsUnknown) unknown.Add("title");
            if (w.Bounds.IsUnknown) unknown.Add("bounds");
            if (w.Focused.IsUnknown) unknown.Add("focused");
            return new WindowView(refs.Window(w.Id), w.Title.IsKnown ? w.Title.Value : null, w.ProcessId,
                w.Bounds.IsKnown ? View(w.Bounds.Value) : null, w.Focused.IsKnown ? w.Focused.Value : null, unknown.Count > 0 ? unknown : null);
        }).ToList();
        return new ObserveResult { Ok = true, Windows = windows, Complete = inventory.Complete, Issues = inventory.Issues.Count > 0 ? inventory.Issues : null };
    }

    /// <summary>
    /// A window's tree (TreeDistillation.Proposal.md 5.1): the walk (the whole window up to the walk budget, whatever is
    /// asked), the view the request selects (root, query, interactive, maxDepth counting only meaningful levels, from), and
    /// the presentation built from the view (folds, summaries, the structural budget, each omission counted with a read that
    /// shows it). Changes compare the view, never the presentation.
    /// </summary>
    private static async Task<ObserveResult> TreeAsync(IAccessibilityBackend a11y, ObserveState state, ObserveTree request, ObserveOptions options, Deadline deadline, CancellationToken ct)
    {
        var refs = state.Refs;
        if (!refs.TryWindow(request.Window, out var window)) return UnknownRef(request.Window, "window");
        if (request.MaxDepth is < 0) return ObserveResult.Fail("invalid_argument", "maxDepth cannot be negative.");
        if (request.From is < 0) return ObserveResult.Fail("invalid_argument", "from cannot be negative.");
        if (request.From is not null && request.Root is null) return ObserveResult.Fail("invalid_argument", "from pages a root's children: give the root too.");
        var readAt = options.Ready?.At ?? DateTimeOffset.UtcNow;
        var tree = options.Ready?.Tree ?? await ReadTreeAsync(a11y, window, options.WalkMaxNodes, deadline, ct).ConfigureAwait(false);
        // A page just built is there before its elements are, and they before they are laid out: the first look at a window waits.
        if (state.Told.LastAsked(request.Window) is null)
            for (var clock = Stopwatch.StartNew(); PageNotLaidOut(tree.Nodes) && clock.Elapsed < LongestForLayout && !deadline.Expired;)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
                tree = await ReadTreeAsync(a11y, window, options.WalkMaxNodes, deadline, ct).ConfigureAwait(false);
            }
        options.Read?.Invoke(tree);
        var nodes = await NearLabels.PlaceAsync(await NearLabels.MarkAsync(a11y, Believed(tree.Nodes, state, window), deadline, ct).ConfigureAwait(false), options.Picture).ConfigureAwait(false);
        tree = tree with { Nodes = nodes };
        state.Told.Asked(request);
        state.WorkedIn = request.Window;
        // The window's root element: what window steps act through (Act; rules.window_identity).
        if (nodes is [{ Parent: null, Depth: 0 } first, ..]) refs.WindowRoot(window, first.Identity);
        if (nodes.Count == 0)
            return new ObserveResult { Ok = true, Tree = Empty(request, tree) };

        // ---- the view: the real elements the request selects
        int root = 0;
        if (request.Root is "focused")
        {
            var focused = -1;
            for (var i = nodes.Count - 1; i >= 0; i--)
                if (nodes[i].States.Present.Contains(State.Focused)) { focused = i; break; }
            if (focused < 0)
                return ObserveResult.Fail("focus_unknown", "No element of this window reports keyboard focus.",
                    tree.Complete ? "The focus may be in another window; read the windows action for the focused one." : $"The walk was cut short ({tree.IncompleteReason}); the focused element may be past it.");
            root = focused;
        }
        else if (request.Root is { } rootRef)
        {
            var found = refs.LookUp(rootRef, out var identity);
            if (found != RefLookup.Found) return MissingRef(rootRef, found);
            root = -1;
            for (var i = 0; i < nodes.Count; i++)
                if (nodes[i].Identity.Key == identity.Key) { root = i; break; }
            if (root < 0)
                return ObserveResult.Fail("stale_element", $"{rootRef} is not in the window's tree now.",
                    tree.Complete ? "The element is gone or moved to another window; observe again." : $"The walk was cut short ({tree.IncompleteReason}) before reaching it; read the tree without a root, or with a nearer root.");
        }
        var shape = new TreeShape(nodes, a11y.Platform);
        var (inView, depthCut) = Select(shape, root, request);
        var whole = Track(shape, tree, state, request.Window, readAt, out var before);

        // ---- the baseline for changes: the view's real elements, each with its semantic parent
        var isWhole = request is { Root: null, Query: null or "", Interactive: false, MaxDepth: null, From: null };
        var current = whole;
        var baseline = before;
        if (!isWhole)
        {
            current = View(shape, root, inView, tree);
            baseline = state.Told.SeeView(request.Window, string.Join('\u0001', request.Root ?? "", request.Query ?? "", request.Interactive ? "i" : "",
                request.MaxDepth?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", request.From?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""), current);
            KeepRefs(baseline, current, state.Refs);
        }
        if (!request.Changes) baseline = null;

        var result = baseline is null
            ? Present(shape, root, inView, depthCut, request, tree, state, options)
            : ChangesView(baseline, current, request, tree, state, options, () => Present(shape, root, inView, depthCut, request, tree, state, options));
        state.Gave(result.Elements.Select(e => e.Ref));
        return new ObserveResult { Ok = true, Tree = result };
    }

    /// <summary>The elements of a view as a baseline: what a later read of it compares with.</summary>
    private static TreeBaseline View(TreeShape shape, int root, bool[] inView, ObservedTree tree)
    {
        var nodes = shape.Nodes;
        var current = new OrderedDictionary<string, Seen>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
        {
            if (!inView[i] || shape.Foldable[i]) continue;
            var ancestors = new List<string>();
            for (var a = shape.SemanticParent(i); a is { } k; a = shape.SemanticParent(k)) ancestors.Add(shape.Keys[k]);
            var underCut = false;
            for (var a = nodes[i].Parent; a is { } k && !underCut; a = nodes[k].Parent) underCut = nodes[k].Unwalked is not null;
            var seen = Seen.Of(nodes[i], shape.Keys[i], i == root ? null : shape.SemanticParent(i) is { } sp ? nodes[sp].Identity : null, ancestors, underCut);
            current.Add(seen.Key, seen);
        }
        // A walk that stopped early, or was cut somewhere it does not say: nothing missing from it is known gone.
        var stopped = !tree.Complete && (tree.IncompleteReason is "max_nodes" or "deadline" || !nodes.Any(n => n.Unwalked is { Deliberate: false }));
        var cuts = nodes.Where(n => n.Unwalked is not null).Select(n => n.Identity.Key).ToHashSet(StringComparer.Ordinal);
        return new TreeBaseline(current, stopped, cuts);
    }

    /// <summary>
    /// Remembers the whole window a walk saw, whatever part of it was asked for: an action's changes are looked for everywhere,
    /// not only where the model last looked.
    /// </summary>
    private static TreeBaseline Track(TreeShape shape, ObservedTree tree, ObserveState state, string window, DateTimeOffset readAt, out TreeBaseline? before)
    {
        var whole = View(shape, 0, Select(shape, 0, new ObserveTree(window)).InView, tree) with { ReadAt = readAt };
        before = state.Told.SeeWhole(window, whole);
        KeepRefs(before, whole, state.Refs);
        return whole;
    }

    /// <summary>The elements told apart, with only the keyboard claims that can be believed; the others are remembered as doubted.</summary>
    private static IReadOnlyList<ObservedNode> Believed(IReadOnlyList<ObservedNode> nodes, ObserveState state, WindowId window)
    {
        var doubted = LookAlikes.Disbelieved(nodes);
        state.Picture.Doubt(state.Refs.Window(window), Enumerable.Range(0, nodes.Count).Where(i => doubted[i]).Select(i => nodes[i].Identity.Key).ToHashSet(StringComparer.Ordinal));
        return LookAlikes.OneFocus(LookAlikes.Mark(nodes));
    }

    /// <summary>Remembers a window as it is, showing nothing: so that an action in a window nobody read still has something to compare with.</summary>
    internal static async Task LookAsync(IAccessibilityBackend a11y, ObserveState state, WindowId window, ObserveOptions options, Deadline deadline, CancellationToken ct)
    {
        var readAt = DateTimeOffset.UtcNow;
        var tree = await ReadTreeAsync(a11y, window, options.WalkMaxNodes, deadline, ct).ConfigureAwait(false);
        if (tree.Nodes.Count == 0) return;
        tree = tree with { Nodes = Believed(tree.Nodes, state, window) };
        Track(new TreeShape(tree.Nodes, a11y.Platform), tree, state, state.Refs.Window(window), readAt, out _);
    }

    /// <summary>
    /// The elements an app took away and put back as new ones (LibreOffice rebuilds its slide list after every change): by the
    /// new one's key, the old one. Only where nothing else can be meant: the old one is known gone, and its role and name occur
    /// once under the same parent, before and now. One without a name is known by its place on the screen and what it holds.
    /// </summary>
    private static Dictionary<string, Seen> Rebuilt(TreeBaseline before, TreeBaseline now)
    {
        var pairs = new Dictionary<string, Seen>(StringComparer.Ordinal);
        if (now.Elements.Keys.All(before.Elements.ContainsKey)) return pairs;
        static string? Known(Seen e) => e.Name is { Length: > 0 } name ? name : e.Bounds is { Width: > 0, Height: > 0 } at ? $"\0{at}\0{e.Value}\0{e.Description}" : null;
        static (string, string, string)? Place(Seen e, Func<string, string> parent) =>
            Known(e) is { } known ? (e.Ancestors.Count > 0 ? parent(e.Ancestors[0]) : "", e.Role, known) : null;
        var was = before.Elements.Values.ToLookup(e => Place(e, k => k));
        var children = now.Elements.Values.ToLookup(e => (e.Ancestors.FirstOrDefault() ?? "", e.Role, Known(e)));
        foreach (var e in now.Elements.Values) // parents come first, so a child of a rebuilt element finds its place
        {
            if (before.Elements.ContainsKey(e.Key) || Place(e, k => pairs.TryGetValue(k, out var old) ? old.Key : k) is not { } place) continue;
            if (children[(e.Ancestors.FirstOrDefault() ?? "", e.Role, Known(e))].Count() != 1 || was[place].ToList() is not [var one]) continue;
            if (!now.Elements.ContainsKey(one.Key) && KnownGone(one, before, now)) pairs[e.Key] = one;
        }
        return pairs;
    }

    /// <summary>A ref keeps naming its element when the app only rebuilt it.</summary>
    private static void KeepRefs(TreeBaseline? before, TreeBaseline now, RefTable refs)
    {
        if (before is null) return;
        foreach (var (key, old) in Rebuilt(before, now)) refs.Rebuilt(old.Identity, now.Elements[key].Identity);
    }

    /// <summary>A missing element is gone only where neither walk stopped early or was cut above it.</summary>
    private static bool KnownGone(Seen e, TreeBaseline before, TreeBaseline now) =>
        !now.Stopped && !before.Stopped && !e.UnderCut && !e.Ancestors.Any(a => now.Cuts.Contains(a) || before.Cuts.Contains(a));

    /// <summary>
    /// The view: the root's subtree, maxDepth counted in meaningful levels (wrappers do not count, D2), from skipping the
    /// root's first semantic children, then query and interactive keeping matches with their ancestors. Also how many
    /// elements each shown element has below the depth cut.
    /// </summary>
    private static (bool[] InView, int[] DepthCut) Select(TreeShape shape, int root, ObserveTree request)
    {
        var nodes = shape.Nodes;
        var logical = shape.LogicalDepth(root);
        var inScope = new bool[nodes.Count];
        var depthCut = new int[nodes.Count];
        var skipped = new HashSet<int>();
        if (request.From is { } from)
            foreach (var c in shape.SemanticChildren(root, _ => true).Take(from)) skipped.Add(c);
        for (var i = 0; i < nodes.Count; i++)
        {
            if (logical[i] < 0) continue; // not under the root
            if (i != root && (skipped.Contains(i) || AncestorIn(shape, i, skipped))) continue;
            if (request.MaxDepth is { } d && logical[i] > d)
            {
                // Counted on the nearest ancestor that is in scope: "(+N inside)".
                var a = nodes[i].Parent;
                while (a is { } k && !inScope[k]) a = nodes[k].Parent;
                if (a is { } shown) depthCut[shown]++;
                continue;
            }
            inScope[i] = true;
        }
        // Two nodes reporting one identity cannot be told apart when found again for input: the first is in the view.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
            if (inScope[i] && !seen.Add(shape.Keys[i])) inScope[i] = false;
        if (request.Query is not { Length: > 0 } && !request.Interactive) return (inScope, depthCut);

        var keep = new bool[nodes.Count];
        keep[root] = true;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (!inScope[i] || !Matches(nodes[i], request)) continue;
            for (int? a = i; a is { } ai && ai >= 0 && ai < nodes.Count && inScope[ai] && !keep[ai]; a = nodes[ai].Parent) keep[ai] = true;
            if (request.Interactive || !ProjectionRules.QueryTextIn.Contains(nodes[i].Role.Role)) continue;
            var words = 0;
            for (var k = i + 1; k < nodes.Count && nodes[k].Depth > nodes[i].Depth && words < ProjectionRules.QueryTextMax; k++)
                if (inScope[k] && nodes[k].Parent == i && ProjectionRules.QueryTextRoles.Contains(nodes[k].Role.Role)) { keep[k] = true; words++; }
        }
        return (keep, depthCut);
    }

    private static bool AncestorIn(TreeShape shape, int i, HashSet<int> set)
    {
        for (var p = shape.Nodes[i].Parent; p is { } k; p = shape.Nodes[k].Parent) if (set.Contains(k)) return true;
        return false;
    }

    /// <summary>The distilled outline: the projection's lines under the character budget, refs issued for the lines delivered.</summary>
    private static TreeView Present(TreeShape shape, int root, bool[] inView, int[] depthCut, ObserveTree request, ObservedTree tree, ObserveState state, ObserveOptions options)
    {
        var refs = state.Refs;
        var nodes = shape.Nodes;
        var projection = new TreeProjection(shape, root, inView, depthCut, request, request.Window, refs.Preview, state.RecentlyGiven, options.Focus, options.Automatic);
        string Next(Omission o, string at) => options.Automatic ? "" : Call(o.Next(at), refs);
        // A walk stopped by its budget or deadline: everything after the stop is unknown, said at the end.
        if (!tree.Complete && tree.IncompleteReason is "max_nodes" or "deadline")
        {
            var stop = new Omission("walk_stopped", root, 0, $"the walk stopped ({tree.IncompleteReason}): later elements unknown",
                r => new ObserveTree(request.Window, Root: r, MaxDepth: 2));
            projection.Omissions.Add(stop);
            projection.Root.Children.Add(new TreeProjection.Item { Marker = stop });
        }
        // Measured with the refs the lines would get; refs are issued only for the lines delivered.
        int LineLength(TreeProjection.Item item, int depth) =>
            2 * depth + 1 + (item.IsMarker
                ? TreeProjection.MarkerText(item.Marker!, Next(item.Marker!, refs.Preview(nodes[item.Marker!.At].Identity))).Length
                : ElementLine(nodes[item.Node], refs.Preview(nodes[item.Node].Identity), item.Suffix, projection.TextChars(item.Node)).Length);
        projection.Budget(options.OutlineMaxChars, LineLength);

        var sb = new StringBuilder();
        var delivered = new List<ElementView>();
        foreach (var (item, depth, parent) in projection.Lines())
        {
            sb.Append(' ', 2 * depth);
            if (item.IsMarker)
            {
                var o = item.Marker!;
                sb.Append(TreeProjection.MarkerText(o, Next(o, refs.Element(nodes[o.At].Identity)))).Append('\n');
                continue;
            }
            var n = nodes[item.Node];
            var reference = refs.Element(n.Identity);
            sb.Append(ElementLine(n, reference, item.Suffix, projection.TextChars(item.Node))).Append('\n');
            delivered.Add(ElementOf(n, reference, parent is { } p ? refs.Element(nodes[p].Identity) : null) with { Depth = depth });
        }
        var omissions = projection.Omissions.Select(o =>
        {
            var at = refs.Element(nodes[o.At].Identity);
            return new OmissionView(o.Kind, at, o.Count, o.Detail, o.Next(at));
        }).ToList();
        var omitted = projection.Omissions.Where(o => o.Kind is not ("virtualized" or "not_walked" or "walk_stopped")).Sum(o => o.Count);
        var viewed = inView.Count(v => v);
        var title = $"{request.Window} \"{Clip(nodes[0].Name.ValueOr("") ?? "")}\"";
        var header = options.Automatic ? title + (tree.Complete || tree.IncompleteReason?.StartsWith("virtualized", StringComparison.Ordinal) == true ? "" : $"  incomplete: {tree.IncompleteReason}") + "\n"
            : $"{title}  walked {nodes.Count} ({(tree.Complete ? "complete" : "incomplete: " + tree.IncompleteReason)})  " +
              $"shown {delivered.Count}  folded {projection.Folded}  omitted {omitted} in {omissions.Count(o => o.Count > 0)} places\n";
        return new TreeView
        {
            Window = request.Window,
            Root = request.Root is null ? null : refs.Element(nodes[root].Identity),
            Complete = tree.Complete,
            IncompleteReason = tree.IncompleteReason,
            Walked = nodes.Count,
            Viewed = viewed,
            Shown = delivered.Count,
            Folded = projection.Folded,
            Omitted = omitted,
            Truncated = projection.Trimmed,
            Outline = header + sb.ToString(),
            Elements = delivered,
            Omissions = omissions,
            // Asked for changes with nothing to compare with: the whole view, and it says so.
            Changes = request.Changes ? TreeChanges.NoBaseline : null,
        };
    }

    /// <summary>
    /// What changed in the view since its baseline (TreeDistillation.Proposal.md 5.5), on real elements and their semantic
    /// parents, so a wrapper appearing or a fold is never a change. Lines come by kind: surfaces that opened, focus that
    /// moved, states and values that changed, what was added (each new subtree as an overview two levels deep, with
    /// counts), what was removed. A removal is claimed only where neither walk was cut above it; elsewhere it is unknown.
    /// When the changes would be most of the outline, the whole outline comes back instead, with the sets.
    /// </summary>
    private static TreeView ChangesView(TreeBaseline baseline, TreeBaseline view, ObserveTree request,
        ObservedTree tree, ObserveState state, ObserveOptions options, Func<TreeView> full)
    {
        var refs = state.Refs;
        var now = view.Elements;
        var current = now.Values;
        // An element its app only rebuilt is the one it was.
        var rebuilt = Rebuilt(baseline, view);
        Seen? Before(Seen e) => baseline.Elements.GetValueOrDefault(e.Key) ?? rebuilt.GetValueOrDefault(e.Key);
        string KeyThen(string key) => rebuilt.TryGetValue(key, out var old) ? old.Key : key;
        var kept = rebuilt.Values.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var added = current.Where(e => Before(e) is null).ToList();
        var changed = current.Where(e => Before(e) is { } before && !before.SameAs(e, KeyThen)).ToList();
        var gone = baseline.Elements.Values.Where(b => !now.ContainsKey(b.Key) && !kept.Contains(b.Key)).ToList();

        // Removals by region: not when either walk stopped early, nor under a container either walk did not read.
        var claimed = new List<Seen>();
        var unknownUnder = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in gone)
        {
            if (KnownGone(g, baseline, view)) { claimed.Add(g); continue; }
            if (g.Ancestors.FirstOrDefault(a => view.Cuts.Contains(a) && now.ContainsKey(a)) is { } container) unknownUnder.Add(container);
        }
        var removals = gone.Count == claimed.Count ? "all" : claimed.Count > 0 ? "partial" : "none";

        // Lines by kind. An added element under another added element is part of that one's overview.
        var addedKeys = added.Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        var addedRoots = added.Where(a => a.Ancestors.Count == 0 || !addedKeys.Contains(a.Ancestors[0])).ToList();
        // Each line carries its element's own ref, issued here: a preview names the next ref to be issued, the same one for
        // every new element. (Every change is listed by ref in the sets below, so none is issued in vain.)
        var lines = new List<(string Text, Seen? Element, char Mark)>();
        void Add(char mark, Seen e, int indent, string suffix = "") =>
            lines.Add((new string(' ', 2 * indent) + mark + " " + Line(e.ViewAs(refs.Element(e.Identity))) + Beside(e.Near, e.Place) + suffix, e, mark));
        // What is out of sight before and now (items of closed menus, controls a toolbar has no room for) is a count, and so is
        // what only came into sight or left it, unless nothing else changed.
        static bool Bar(string role) => role is "toolbar" or "menubar" or "menu" or "menuitem";
        bool OutOfSight(Seen e, TreeBaseline at) => e.States.Contains("hidden") ||
            (e.States.Contains("offscreen") && (Bar(e.Role) || e.Ancestors.Any(a => at.Elements.TryGetValue(a, out var held) && Bar(held.Role))));
        var outOfSight = changed.Where(e => (OutOfSight(e, view) && OutOfSight(Before(e)!, baseline)) || Before(e)!.OnlySightDiffers(e, KeyThen))
            .Concat(added.Where(e => OutOfSight(e, view))).Concat(claimed.Where(e => OutOfSight(e, baseline))).ToHashSet();
        // A menu, panel or page that opened: nothing in it was in sight before, and now something is. Its items were there all along.
        static bool InSight(Seen e) => !e.States.Contains("hidden") && !e.States.Contains("offscreen");
        var seenBefore = baseline.Elements.Values.Where(InSight).Select(e => e.Ancestors.FirstOrDefault()).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var opened = changed.Where(e => InSight(e) && !InSight(Before(e)!) && e.Ancestors.Count > 0 && !seenBefore.Contains(KeyThen(e.Ancestors[0]))).ToList();
        outOfSight.ExceptWith(opened);
        // An action opens and closes menus on its way: only what can be seen tells that it did something.
        var beyondFocus = added.Concat(claimed).Concat(changed.Where(e => !Before(e)!.OnlyFocusDiffers(e, KeyThen))).Count(e => !outOfSight.Contains(e));
        var turned = changed.Where(e => outOfSight.Contains(e) && e.Turned(Before(e)!)).Select(e => refs.Element(e.Identity)).ToList();
        if (outOfSight.Count == added.Count + changed.Count + claimed.Count) outOfSight.Clear();
        bool Muted(Seen e) => options.Muted is { Count: > 0 } muted && muted.Contains(refs.Preview(e.Identity));
        foreach (var e in addedRoots.Where(e => e.Surface && !outOfSight.Contains(e))) Overview(e);
        int Rank(Seen e) => Before(e) is { } was && e.Focused != was.Focused ? 0 : e.Name != Before(e)!.Name || e.Value != Before(e)!.Value ? 1 : 2;
        var openedNow = opened.Where(e => Before(e)!.OnlySightDiffers(e, KeyThen)).ToHashSet();
        foreach (var e in changed.Where(e => !outOfSight.Contains(e) && !openedNow.Contains(e) && !Muted(e)).OrderBy(Rank)) Add('~', e, 0, e.How(Before(e)!));
        foreach (var e in addedRoots.Where(e => !e.Surface && !outOfSight.Contains(e))) Overview(e);
        foreach (var group in openedNow.GroupBy(e => e.Ancestors[0]))
        {
            if (now.TryGetValue(group.Key, out var holder) && !openedNow.Contains(holder)) lines.Add(($"in sight now, in {Line(holder.ViewAs(refs.Element(holder.Identity)))}:", holder, '~'));
            foreach (var e in group) lines.Add(("  " + Line(e.ViewAs(refs.Element(e.Identity))) + Beside(e.Near, e.Place), e, '~'));
        }
        // What went with a removed element is part of it.
        var claimedKeys = claimed.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var e in claimed.Where(e => !outOfSight.Contains(e)).Where(e => e.Ancestors.Count == 0 || !claimedKeys.Contains(e.Ancestors[0])))
            Add('-', e, 0, claimed.Count(c => c.Ancestors.Contains(e.Key)) is var inside and > 0 ? $" (+{inside} inside)" : "");
        void Overview(Seen root)
        {
            // The new subtree: its root, and what was added under it two levels deep; deeper parts are counted.
            var under = added.Where(a => a.Ancestors.Contains(root.Key) && !outOfSight.Contains(a)).ToList();
            static int Level(Seen a, string key) { for (var k = 0; k < a.Ancestors.Count; k++) if (a.Ancestors[k] == key) return k; return -1; }
            var deep = under.Count(a => Level(a, root.Key) >= 2);
            Add('+', root, 0, deep > 0 ? $" (+{deep} inside)" : "");
            foreach (var a in under.Where(a => Level(a, root.Key) is 0 or 1)) Add('+', a, Level(a, root.Key) + 1);
        }

        var sb = new StringBuilder();
        var delivered = new List<ElementView>();
        var shownRemoved = new List<string>();
        var cut = false;
        foreach (var (text, e, mark) in lines)
        {
            if ((sb.Length + text.Length + 1 > options.OutlineMaxChars && sb.Length > 0) || delivered.Count + shownRemoved.Count >= options.MaxLines)
            {
                var rest = lines.Count - delivered.Count - shownRemoved.Count;
                sb.Append($"… {rest} more changes not shown (over the budget){(options.Automatic ? "" : $" [{Call(request with { Changes = false }, refs)}]")}\n");
                cut = true;
                break;
            }
            var line = e!.View(refs);
            sb.Append(text).Append('\n');
            if (mark == '-') shownRemoved.Add(line.Ref);
            else delivered.Add(line);
        }
        if (unknownUnder.Count > 0) sb.Append($"… what is gone under {string.Join(", ", unknownUnder.Select(k => refs.Element(now[k].Identity)))} is unknown: not all of it was read\n");
        if (outOfSight.Count > 0 && !cut) sb.Append($"… {outOfSight.Count} more changed out of sight (closed menus, hidden controls)\n");
        var sets = new TreeChanges("used", "changes")
        {
            Added = added.Select(a => refs.Element(a.Identity)).ToList(), Changed = changed.Select(c => refs.Element(c.Identity)).ToList(),
            Removed = claimed.Select(c => refs.Element(c.Identity)).ToList(), Removals = removals, UnknownUnder = unknownUnder.Select(k => refs.Element(now[k].Identity)).ToList(),
        };

        // Most of the window changed: the whole outline reads better than a list of changes.
        if (!options.ChangesOnly && full() is var whole && sb.Length > whole.Outline.Length * 6 / 10)
            return whole with { Changes = sets with { Form = "full" }, BeyondFocus = beyondFocus, TurnedOutOfSight = turned };
        return new TreeView
        {
            Window = request.Window,
            Root = null,
            Complete = tree.Complete,
            IncompleteReason = tree.IncompleteReason,
            Walked = tree.Nodes.Count,
            Viewed = now.Count,
            Shown = delivered.Count,
            Folded = 0,
            Omitted = 0,
            Truncated = cut,
            Outline = sb.ToString(),
            Elements = delivered,
            Omissions = [],
            Changes = sets,
            BeyondFocus = beyondFocus,
            TurnedOutOfSight = turned,
            // What came or was given other words; not every control that an app turns on or off beside it.
            Worked = [.. addedRoots.Concat(openedNow).Concat(changed.Where(e => Rank(e) == 1)).Where(e => !outOfSight.Contains(e) && e.Role is not ("toolbar" or "menubar")
                && !e.Ancestors.Any(a => now.TryGetValue(a, out var held) && held.Role == "toolbar")).Select(e => e.Key).Distinct()],
        };
    }

    private static TreeView Empty(ObserveTree request, ObservedTree tree) => new()
    {
        Window = request.Window, Root = null, Complete = tree.Complete, IncompleteReason = tree.IncompleteReason,
        Walked = 0, Viewed = 0, Shown = 0, Folded = 0, Omitted = 0, Truncated = false,
        Outline = $"{request.Window}  walked 0 ({(tree.Complete ? "complete" : "incomplete: " + tree.IncompleteReason)})\n", Elements = [], Omissions = [],
        Changes = request.Changes ? TreeChanges.NoBaseline : null,
    };

    /// <summary>A read as the outline names it: <c>tree root=e20 from=3</c>.</summary>
    private static string Call(ObserveRequest r, RefTable refs) => r switch
    {
        ObserveTree t => "tree" + (t.Root is { } root ? " root=" + root : "") + (t.From is { } f ? $" from={f}" : "") + (t.MaxDepth is { } d ? $" maxDepth={d}" : "")
                         + (t.Fold ? "" : " fold=false") + (t.Query is { } q ? $" query=\"{q}\"" : "") + (t.Interactive ? " interactive" : ""),
        ObserveTable t => $"table {t.Ref} {t.Operation}",
        ObserveRead rd => $"read {string.Join(' ', rd.Refs)}",
        _ => r.GetType().Name,
    };

    /// <summary>What tells an unnamed field from the others: <c> near "City" at 40,120</c>.</summary>
    private static string Beside(string? near, string? place) =>
        near is null ? "" : (near.Length > 0 ? $" near \"{near}\"" : "") + (place is null ? "" : " at " + place);

    /// <summary>One element line with its markers: <c>e12 button "Save" [focused] = "value" (closed: 12 items)</c>.</summary>
    private static string ElementLine(ObservedNode n, string reference, IReadOnlyList<string> suffix, int chars = ProjectionRules.ClipChars)
    {
        var line = Line(ElementOf(n, reference, null), chars);
        // Nothing names it: the words beside it, and where it is, tell it from the others.
        line += Beside(n.Near, n.Place);
        return suffix.Count == 0 ? line : line + " " + string.Join(' ', suffix);
    }

    private static bool Matches(ObservedNode n, ObserveTree request)
    {
        if (request.Interactive && RoleInfo.Kind(n.Role.Role) != RoleKind.Interactive) return false;
        if (request.Query is not { Length: > 0 } q) return true;
        return Contains(NonEmpty(n.Name), q) || Contains(ValueOf(n), q) || Contains(NonEmpty(n.Description), q) || Contains(n.Near, q);
    }

    private static async Task<ObserveResult> FindAsync(IAccessibilityBackend a11y, ObserveState observed, ObserveFind request, ObserveOptions options, Deadline deadline, CancellationToken ct)
    {
        var refs = observed.Refs;
        if (!refs.TryWindow(request.Window, out var window)) return UnknownRef(request.Window, "window");
        observed.WorkedIn = request.Window;
        Role? role = null;
        if (request.Role is { Length: > 0 } roleToken)
        {
            if (!RoleInfo.TryParse(roleToken, out var r)) return ObserveResult.Fail("invalid_argument", $"'{roleToken}' is not a role.", "Use a role the tree shows, e.g. button, textbox, checkbox, link, menuitem.");
            role = r;
        }
        State? state = null;
        if (request.State is { Length: > 0 } stateToken)
        {
            if (!StateInfo.TryParse(stateToken, out var s)) return ObserveResult.Fail("invalid_argument", $"'{stateToken}' is not a state.", "Use a state the tree shows, e.g. focused, checked, disabled, selected, expanded.");
            state = s;
        }
        var readAt = DateTimeOffset.UtcNow;
        var tree = await ReadTreeAsync(a11y, window, options.WalkMaxNodes, deadline, ct).ConfigureAwait(false);
        var nodes = await NearLabels.PlaceAsync(await NearLabels.MarkAsync(a11y, Believed(tree.Nodes, observed, window), deadline, ct).ConfigureAwait(false), options.Picture).ConfigureAwait(false);
        tree = tree with { Nodes = nodes };
        var limit = Math.Clamp(request.Limit, 1, MaxMatches);
        var shape = new TreeShape(nodes, a11y.Platform);
        if (nodes.Count > 0) Track(shape, tree, observed, request.Window, readAt, out _);
        var hits = new HashSet<int>();
        var matched = new List<ElementView>();
        var total = 0;
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (role is { } wantRole && node.Role.Role != wantRole) continue;
            if (state is { } wantState && !node.States.Present.Contains(wantState)) continue;
            if (request.Name is { Length: > 0 } name && !Contains(NonEmpty(node.Name), name)) continue;
            if (request.Text is { Length: > 0 } text && !Contains(NonEmpty(node.Name), text) && !Contains(ValueOf(node), text) && !Contains(NonEmpty(node.Description), text) && !Contains(node.Near, text)) continue;
            if (shape.Repeats(i) && hits.Contains(node.Parent!.Value)) continue; // the element it repeats is found
            hits.Add(i);
            // Refs only for what is returned: a wide search must not push out the refs the model holds.
            if (++total <= limit)
            {
                var parent = node.Parent is { } p && p >= 0 && p < nodes.Count ? refs.Element(nodes[p].Identity) : null;
                matched.Add(ElementOf(node, refs.Element(node.Identity), parent));
            }
        }
        observed.Gave(matched.Select(m => m.Ref));
        return new ObserveResult
        {
            Ok = true,
            Matches = matched,
            Total = total,
            Complete = tree.Complete,
            Issues = tree.Complete ? null : [$"the tree was cut short ({tree.IncompleteReason}); elements past it were not searched, so total is a lower bound"],
        };
    }

    private static async Task<ObserveResult> ReadAsync(IAccessibilityBackend a11y, RefTable refs, ObserveRead request, Deadline deadline, CancellationToken ct)
    {
        var properties = new List<Property>();
        bool states = false, role = false;
        foreach (var token in request.Properties ?? [])
        {
            if (token is "states" or "state") states = true;
            else if (token is "role") role = true;
            else if (PropertyInfo.TryParse(token, out var p)) properties.Add(p);
            else return ObserveResult.Fail("invalid_argument", $"'{token}' is not a property.", "Properties: role, states, " + string.Join(", ", PropertyInfo.All.Select(PropertyInfo.Token)));
        }
        var asked = properties.Count > 0 || states || role;
        if (!asked) properties.AddRange(DefaultProperties);
        if (request.Refs is not { Count: >= 1 and <= MaxRead }) return ObserveResult.Fail("invalid_argument", $"refs names 1 to {MaxRead} elements.");
        var elements = new List<ElementRead>();
        foreach (var reference in request.Refs)
        {
            var (element, failure) = await ResolveAsync(a11y, refs, reference, deadline, ct).ConfigureAwait(false);
            if (failure is not null)
            {
                if (request.Refs.Count == 1) return failure;
                elements.Add(new ElementRead(reference, null, failure.Error));
                continue;
            }
            var read = await a11y.ReadPropertiesAsync(element!, properties, deadline, ct).ConfigureAwait(false);
            var (values, none, unknown) = (new Dictionary<string, string>(), new Dictionary<string, string>(), new Dictionary<string, string>());
            if ((states || role) && await Choices.NodeAsync(a11y, element!.Identity, deadline, ct).ConfigureAwait(false) is var node)
            {
                if (role) (node is null ? unknown : values)["role"] = node is null ? "not read" : RoleInfo.Token(node.Role.Role);
                if (states) (node is null ? unknown : values)["states"] = node is null ? "not read" : string.Join(", ", Tokens(node.States.Present));
            }
            foreach (var p in properties)
            {
                var e = read.TryGetValue(p, out var known) ? known : Evidence<string>.Unknown("not read");
                if (e.IsKnown) values[PropertyInfo.Token(p)] = e.Value ?? "";
                else if (e.IsUnknown) unknown[PropertyInfo.Token(p)] = e.Reason ?? "not read";
                else if (asked || e.Reason == TextOperations.SecureReason) none[PropertyInfo.Token(p)] = e.Reason ?? "the element has none";
            }
            elements.Add(new ElementRead(reference, values) { None = none.Count > 0 ? none : null, Unknown = unknown.Count > 0 ? unknown : null });
        }
        return elements.All(e => e.Error is not null)
            ? new ObserveResult { Ok = false, Error = elements[0].Error, Read = elements }
            : new ObserveResult { Ok = true, Read = elements };
    }

    private const int MaxRead = 100;

    private static async Task<ObserveResult> TextAsync(IAccessibilityBackend a11y, RefTable refs, ObserveText request, Deadline deadline, CancellationToken ct)
    {
        var (element, failure) = await ResolveAsync(a11y, refs, request.Ref, deadline, ct).ConfigureAwait(false);
        if (failure is not null) return failure;
        var page = await TextOperations.ReadAsync(a11y, element!, Math.Max(0, request.Start), TextOperations.PageSize, deadline, ct).ConfigureAwait(false);
        if (page.IsKnown)
        {
            var view = new TextView(page.Value!.Text, page.Value.Start, page.Value.Total, page.Value.Next);
            var format = await a11y.TextAsync(element!, TextOperation.ReadFormat, new TextTarget(view.Start, TextUnits.CodePoints(view.Text)), deadline, ct).ConfigureAwait(false);
            return new ObserveResult { Ok = true, Text = format.IsKnown ? Formatted(view, format.Value!.Pieces ?? []) : view };
        }
        if (page.Reason == TextOperations.SecureReason)
            return ObserveResult.Fail("secure_text", "The element is a secure field; its text is never read.");
        if (page.IsAbsent)
        {
            var whole = await DocumentText.ReadAsync(a11y, element!, Math.Max(0, request.Start), deadline, ct).ConfigureAwait(false);
            if (whole.IsUnknown) return ObserveResult.Fail("text_unknown", $"The text of the paragraphs in it could not be read ({whole.Reason}).");
            if (whole.IsKnown)
            {
                var (all, runs, lines, notRead, missing) = whole.Value!;
                return new ObserveResult
                {
                    Ok = true,
                    Text = Formatted(new TextView(all.Text, all.Start, all.Total, all.Next), runs),
                    Note = $"the {lines} paragraphs in it, one line each"
                        + (missing is null ? ", those out of view included" : $"; more may be missing ({missing})")
                        + (notRead > 0 ? $"; {notRead} of them gave no text and may have one" : ""),
                };
            }
        }
        return ObserveResult.Fail(page.IsAbsent ? "no_text" : "text_unknown", $"The element's text could not be read ({page.Reason}).",
            page.IsAbsent ? "The element has no text interface; read its value instead." : null);
    }

    /// <summary>A page with its formatting: what most of it looks like, and the parts that differ.</summary>
    private static TextView Formatted(TextView view, IReadOnlyList<TextPiece> runs)
    {
        if (runs.Count == 0) return view;
        var most = runs.GroupBy(r => string.Join(", ", r.Format ?? [])).MaxBy(g => g.Sum(r => r.Length))!;
        var usual = most.First().Format ?? [];
        var parts = runs.Where(r => !string.IsNullOrWhiteSpace(r.Text)).Select(r => (How: TextFormats.Difference(r.Format ?? [], usual), Text: Clip(r.Text)))
            .Where(r => r.How.Length > 0).GroupBy(r => r.How, StringComparer.Ordinal).Select(g => new FormattedParts(g.Key, [.. g.Select(r => r.Text)])).ToList();
        return view with { Format = most.Key.Length > 0 ? most.Key : null, Formatting = parts.Count > 0 ? parts : null };
    }

    private static async Task<ObserveResult> TableAsync(IAccessibilityBackend a11y, RefTable refs, ObserveTable request, Deadline deadline, CancellationToken ct)
    {
        if (request.Operation == TableCells) return await CellsAsync(a11y, refs, request, deadline, ct).ConfigureAwait(false);
        if (!TableOperationInfo.TryParse(request.Operation, out var operation))
            return ObserveResult.Fail("invalid_argument", $"'{request.Operation}' is not a table operation.", "Operations: cells, " + string.Join(", ", TableOperationInfo.All.Select(TableOperationInfo.Token)));
        if (operation == TableOperation.CellAt && request.At is null) return ObserveResult.Fail("invalid_argument", "cell_at needs at: the cell.");
        var (element, failure) = await ResolveAsync(a11y, refs, request.Ref, deadline, ct).ConfigureAwait(false);
        if (failure is not null) return failure;
        var (at, named, wrong) = await PlaceAsync(a11y, element!, request, null, deadline, ct).ConfigureAwait(false);
        if (wrong is not null) return wrong;
        if (operation == TableOperation.SelectedBlock && await BlockLook.SelectedAsync(a11y, element!, deadline, ct).ConfigureAwait(false) is { } block)
            return new ObserveResult { Ok = true, Cells = [BlockLook.Name(block.First, block.Last, block.Named)] };
        var cells = await a11y.ReadTableAsync(element!, operation, at, deadline, ct).ConfigureAwait(false);
        return cells.IsKnown
            ? new ObserveResult { Ok = true, Cells = named && operation is TableOperation.VisibleRows or TableOperation.SelectedRows ? AsNamed(cells.Value!) : cells.Value }
            : ObserveResult.Fail(cells.IsAbsent ? "no_table" : "table_unknown", $"The table could not be read ({cells.Reason}).");
    }

    /// <summary>Row numbers as the sheet has them.</summary>
    private static IReadOnlyList<string> AsNamed(IReadOnlyList<string> rows) =>
        [.. rows.Select(r => int.TryParse(r, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? (n + 1).ToString(CultureInfo.InvariantCulture) : r)];

    /// <summary>
    /// The cell a table request starts at, and whether the table names its cells (A12). Such a table takes names only, and any other
    /// numbers only: a sheet's row 12 and the row counted 12 are different ones, and nothing would show the mistake.
    /// </summary>
    private static async Task<(TableCellAddress At, bool Named, ObserveResult? Fail)> PlaceAsync(IAccessibilityBackend a11y, LiveElement table, ObserveTable request, TableCellAddress? ours, Deadline deadline, CancellationToken ct)
    {
        var (at, byName) = (ours ?? default, false);
        if (request.At is { } said && !CellNames.TryParsePlace(said, out at, out byName)) return (at, false, ObserveResult.Fail("invalid_argument", NoPlace(said)));
        var cell = await a11y.CellAsync(table, at, deadline, ct).ConfigureAwait(false);
        var fail = request.At is not null && MisnamedCell(request.Ref, byName, at, cell) is { } wrong ? ObserveResult.Fail(wrong.Code, wrong.Message, wrong.Hint) : null;
        return (at, cell.IsKnown && CellNames.Holds(cell.Value!, at), fail);
    }

    internal static string NoPlace(string? said) => $"'{said}' is not a cell: a spreadsheet's go by their own name, e.g. \"A12\", any other table's by \"row,column\" from 0, e.g. \"3,1\".";

    /// <summary>Why this table's cell cannot be given in this way, by its name or by numbers; null when it can, or when there is no such cell.</summary>
    internal static ComputerError? MisnamedCell(string table, bool byName, TableCellAddress at, Evidence<ObservedNode> cell)
    {
        if (!cell.IsKnown || CellNames.Holds(cell.Value!, at) == byName) return null;
        return byName ? new("invalid_argument", $"The cells of {table} have no names like {CellNames.Of(at)}.", "Give row and column, both counted from 0, e.g. \"3,1\".")
            : new("invalid_argument", $"The cells of {table} have names: row {at.Row}, column {at.Column} counted from 0 is {CellNames.Of(at)}.", $"Give the one you mean by its name, e.g. \"{CellNames.Of(at)}\".");
    }

    /// <summary>The table operation this layer adds to the platform's: a block of cells, read one by one through cell_at.</summary>
    internal const string TableCells = "cells";

    /// <summary>
    /// A block of a table's cells as text. A row or column past the table's end stops it; a cell that cannot be read is
    /// null, never empty text.
    /// </summary>
    /// <param name="ours">Where the block starts, when it is not the model that says it.</param>
    internal static async Task<ObserveResult> CellsAsync(IAccessibilityBackend a11y, RefTable refs, ObserveTable request, Deadline deadline, CancellationToken ct, TableCellAddress? ours = null)
    {
        int rows = request.Rows ?? 20, columns = request.Columns ?? 10;
        if (rows is < 1 or > 100 || columns is < 1 or > 50 || rows * columns > 1000)
            return ObserveResult.Fail("invalid_argument", "A block is 1 to 100 rows by 1 to 50 columns, at most 1000 cells.");
        var (element, failure) = await ResolveAsync(a11y, refs, request.Ref, deadline, ct).ConfigureAwait(false);
        if (failure is not null) return failure;
        var ((row0, column0), named, wrong) = await PlaceAsync(a11y, element!, request, ours, deadline, ct).ConfigureAwait(false);
        if (wrong is not null) return wrong;
        var first = row0 + (named ? 1 : 0); // the number the answer gives the block's first row
        var read = new List<TableRowView>();
        var notes = new List<string>();
        string? unread = null;
        var blank = new List<int>(); // empty rows since the last one with something in it
        var left = new List<string>();
        if (request.Formatting && rows * columns > BlockLook.MaxCells) return ObserveResult.Fail("invalid_argument", $"With formatting a block is at most {BlockLook.MaxCells} cells.");
        if (request.Formatting && !NativeTextRoutes.For(a11y.Platform, TextOperation.ReadFormat).Any()) notes.Add("how cells look cannot be read on this system yet");
        var looks = new List<TextPiece>();
        for (var r = 0; r < rows; r++)
        {
            if (deadline.Expired) { notes.Add($"time ran out before row {first + r}"); break; }
            var cells = new List<string?>();
            for (var c = 0; c < columns; c++)
            {
                var cell = await a11y.ReadTableAsync(element!, TableOperation.CellAt, new TableCellAddress(row0 + r, column0 + c), deadline, ct).ConfigureAwait(false);
                if (cell.IsAbsent)
                {
                    if (c > 0) { columns = c; break; } // the table's last column
                    if (r == 0) return ObserveResult.Fail("no_table", $"There is no cell {request.At ?? CellNames.Say(new(row0, column0), named)} ({cell.Reason}).");
                    notes.Add($"the table ends at row {first + r - 1}");
                    r = rows;
                    break;
                }
                if (!cell.IsKnown) unread ??= cell.Reason ?? "unknown";
                cells.Add(cell.IsKnown ? string.Join(' ', cell.Value!) : null);
                if (request.Formatting && await BlockLook.OfCellAsync(a11y, element!, new TableCellAddress(row0 + r, column0 + c), deadline, ct).ConfigureAwait(false) is { Look: var look }
                    // Of a cell with nothing in it only the fill and the lines can be seen.
                    && (cells[^1] is { Length: > 0 } || look.Any(f => TextFormats.ShowsWhenEmpty(f) && f != "borders none")))
                    looks.Add(new TextPiece(0, 1, $"{CellNames.Say(new(row0 + r, column0 + c), named)}{(cells[^1] is { Length: > 0 } said ? $" \"{said}\"" : "")}", Format: look));
            }
            if (r >= rows) break;
            while (cells.Count > 0 && cells[^1] is "") cells.RemoveAt(cells.Count - 1);
            if (cells.Count == 0) { blank.Add(first + r); continue; }
            // A row that is missing without a word is counted over: a few empty ones are shown, a long run is told.
            if (blank.Count <= EmptyRowsShown) read.AddRange(blank.Select(b => new TableRowView(b, [])));
            else left.Add($"{blank[0]} to {blank[^1]}");
            blank.Clear();
            read.Add(new TableRowView(first + r, cells));
        }
        if (blank.Count > 0) left.Add(blank.Count == 1 ? $"{blank[0]}" : $"{blank[0]} to {blank[^1]}");
        if (read.Count > 0 && read.All(r => r.Cells.Count > 0 && r.Cells.All(c => c is null))) return ObserveResult.Fail("table_unknown", $"The cells could not be read ({unread}).");
        if (read.Count > 0) notes.Add($"{(named ? $"rows are numbered as the sheet has them and start at column {CellNames.Column(column0)}; " : "")}act on a cell with cell, e.g. {{\"table\":\"{request.Ref}\",\"at\":\"{CellNames.Say(new(read[0].Row - first + row0, column0), named)}\"}}");
        if (read.Count == 0 && await OpenFormulaAsync(a11y, element!.Identity.Window, deadline, ct).ConfigureAwait(false) is { } formula)
            return ObserveResult.Fail("table_unknown", $"The cells could not be read: a formula is being edited ({refs.Element(formula)}), and until that ends the app shows every cell as empty.",
                "End the edit first (keys Return keeps it, Escape drops it), then read the cells again.");
        if (left.Count > 0) notes.Add($"empty rows, not shown: {string.Join(", ", left)}");
        if (unread is not null) notes.Add($"null cells could not be read ({unread})");
        var shown = Formatted(new TextView("", 0, 0, null), looks);
        return new ObserveResult { Ok = true, Rows = read, Named = named, Format = shown.Format, Formatting = shown.Formatting, Note = notes.Count > 0 ? string.Join("; ", notes) : null };
    }

    /// <summary>
    /// The text that has the keyboard in this window, when it is a formula: with one open, a spreadsheet can hand out all of its
    /// cells without their text (LibreOffice Calc does).
    /// </summary>
    private static async Task<ElementIdentity?> OpenFormulaAsync(IAccessibilityBackend a11y, WindowId window, Deadline deadline, CancellationToken ct)
    {
        if (await a11y.FocusedAsync(deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value.Identity: var editor } || editor.Window != window || editor.IsWindowOnly) return null;
        if (await a11y.ResolveAsync(editor, deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value: { } live }) return null;
        return await Commits.ValueAsync(a11y, live, deadline, ct).ConfigureAwait(false) is { IsKnown: true, Value: { } text } && text.StartsWith('=') ? editor : null;
    }

    /// <summary>The longest run of empty rows between others that is shown row by row.</summary>
    private const int EmptyRowsShown = 3;

    /// <summary>
    /// A wait that only reads: no input lock, safe to replay. Its own budget is the wait's timeout, not ObserveTimeout. A
    /// timeout is an answer ("not yet"), so the result is ok with satisfied false.
    /// </summary>
    private static async Task<ObserveResult> WaitAsync(IAccessibilityBackend a11y, ObserveState state, ObserveWait request, ActState? act, CancellationToken ct)
    {
        var refs = state.Refs;
        if (WaitEngine.Validate(request.Until, request.TimeoutMs, refs) is { } invalid) return new ObserveResult { Ok = false, Error = invalid };
        WindowId? window = null;
        if (request.Window is { } w)
        {
            if (!refs.TryWindow(w, out var id)) return UnknownRef(w, "window");
            window = id;
        }
        var feed = await state.Picture.FeedAsync(ct).ConfigureAwait(false);
        var timeout = WaitEngine.Timeout(request.Until, request.TimeoutMs);
        var started = DateTimeOffset.UtcNow;
        var r = await WaitEngine.RunAsync(a11y, refs, request.Until, window, act?.LastInput ?? started, feed, timeout, Deadline.After(timeout), ct).ConfigureAwait(false);
        if (!r.Satisfied && r.Refusal is not (RefusalCode.WaitTimeout or RefusalCode.NoChange))
            return ObserveResult.Fail(RefusalInfo.Token(r.Refusal ?? RefusalCode.ActionUnsupported), r.Note ?? r.Detail);
        return new ObserveResult
        {
            Ok = true,
            Wait = new WaitView(r.Satisfied, r.Matched, r.Window is { } mw ? refs.Window(mw) : null, r.Detail,
                (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds, r.Satisfied ? r.Note : r.Note ?? r.Detail),
        };
    }

    /// <summary>
    /// The clipboard's text, a page at a time. Reading it can expose what the user or another app copied (effect
    /// clipboard_read): refused unless the host allows it; a Windows desktop unit refuses it as clipboard_shared.
    /// </summary>
    private static async Task<ObserveResult> ClipboardAsync(IAccessibilityBackend a11y, ObserveClipboard request, ObserveDesk? desk, Deadline deadline, CancellationToken ct)
    {
        var system = desk?.Windows?.System ?? a11y.Platform switch
        {
            AccessibilityPlatform.Uia => WindowSystem.Windows,
            AccessibilityPlatform.Ax => WindowSystem.MacOS,
            _ => WindowSystem.LinuxX11,
        };
        var read = await ClipboardOperations.ReadAsync(system, desk?.Windows, desk?.Allowed ?? Effect.None, deadline, ct).ConfigureAwait(false);
        if (read.Refusal is { } refused)
            return ObserveResult.Fail(RefusalInfo.Token(refused), read.Hint ?? RefusalInfo.Meaning(refused),
                refused == RefusalCode.PolicyDenied ? "The host allows reading the clipboard with computer.allowEffects: [\"clipboard_read\"]." : null);
        if (!read.Text.IsKnown)
            return ObserveResult.Fail(read.Text.IsAbsent ? "no_text" : "text_unknown", $"The clipboard holds no text ({read.Text.Reason}).");
        var all = read.Text.Value!;
        var total = TextUnits.CodePoints(all);
        var start = Math.Clamp(request.Start, 0, total);
        var length = Math.Min(TextOperations.PageSize, total - start);
        var next = start + length < total ? start + length : (int?)null;
        return new ObserveResult { Ok = true, Text = new TextView(TextUnits.Slice(all, start, length), start, total, next) };
    }

    private static readonly TimeSpan LongestForLayout = TimeSpan.FromSeconds(2);

    /// <summary>Whether a page in view has neither title nor elements yet, or holds elements and every one of them is hidden.</summary>
    private static bool PageNotLaidOut(IReadOnlyList<ObservedNode> nodes)
    {
        static bool Hidden(ObservedNode n) => ProjectionRules.HiddenStates.Any(n.States.Present.Contains);
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Role.Role != Role.WebArea || Hidden(nodes[i]) || nodes[i].States.Present.Contains(State.Offscreen)) continue;
            var end = i + 1;
            if ((end == nodes.Count || nodes[end].Depth <= nodes[i].Depth) && !(nodes[i].Name.IsKnown && nodes[i].Name.Value is { Length: > 0 })) return true;
            while (end < nodes.Count && nodes[end].Depth > nodes[i].Depth && Hidden(nodes[end])) end++;
            if (end > i + 1 && (end == nodes.Count || nodes[end].Depth <= nodes[i].Depth)) return true;
        }
        return false;
    }

    internal static ValueTask<ObservedTree> ReadTreeAsync(IAccessibilityBackend a11y, WindowId window, int maxNodes, Deadline deadline, CancellationToken ct) =>
        a11y.ReadTreeAsync(window, new TreeQuery(MaxNodes: maxNodes, Properties: new HashSet<Property> { Property.Value }), deadline, ct);

    /// <summary>The live element behind a ref, or why there is none (never issued, aged out, or gone since it was seen).</summary>
    internal static async Task<(LiveElement? Element, ObserveResult? Failure)> ResolveAsync(IAccessibilityBackend a11y, RefTable refs, string reference, Deadline deadline, CancellationToken ct)
    {
        var found = refs.LookUp(reference, out var identity);
        if (found != RefLookup.Found) return (null, MissingRef(reference, found));
        var live = await LookAlikes.ResolveAsync(a11y, identity, deadline, ct).ConfigureAwait(false);
        return live.IsKnown
            ? (live.Value, null)
            : (null, ObserveResult.Fail("stale_element", $"{reference} could not be found again ({live.Reason}).", "The element is gone or changed since it was observed; observe again."));
    }

    internal static ElementView ElementOf(ObservedNode n, string reference, string? parent)
    {
        var unknown = new List<string>();
        if (n.Name.IsUnknown) unknown.Add("name");
        if (n.Description.IsUnknown) unknown.Add("description");
        if (n.Bounds.IsUnknown) unknown.Add("bounds");
        if (n.Properties.TryGetValue(Property.Value, out var v) && v.IsUnknown) unknown.Add("value");
        if (n.States.Unknown.Count > 0) unknown.AddRange(n.States.Unknown.Select(s => "state:" + StateInfo.Token(s)).Order(StringComparer.Ordinal));
        return new ElementView(reference, RoleInfo.Token(n.Role.Role), NonEmpty(n.Name), ValueOf(n), NonEmpty(n.Description),
            Tokens(n.States.Present),
            n.Bounds.IsKnown ? View(n.Bounds.Value) : null, parent, n.Depth, unknown.Count > 0 ? unknown : null) { Near = n.Near is { Length: > 0 } ? n.Near : null };
    }

    /// <summary>The states' tokens in order, one list for all elements in the same states: a window has few different ones.</summary>
    private static IReadOnlyList<string> Tokens(IReadOnlySet<State> states)
    {
        ulong set = 0;
        foreach (var s in states) set |= 1UL << (int)s; // fewer than 64 states
        return StateTokens.GetOrAdd(set, _ => states.Select(StateInfo.Token).Order(StringComparer.Ordinal).ToArray());
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, IReadOnlyList<string>> StateTokens = [];

    /// <summary>One line per element, indented by depth: <c>e12 button "Save" [focused] = "value"</c>, or <c>e13 button "Send" [disabled] (app says: "Add a recipient")</c>.</summary>
    internal static string Outline(IReadOnlyList<ElementView> elements) => string.Concat(OutlineLines(elements));

    private static IEnumerable<string> OutlineLines(IReadOnlyList<ElementView> elements)
    {
        var minDepth = elements.Count > 0 ? elements.Min(e => e.Depth) : 0;
        foreach (var e in elements) yield return new string(' ', 2 * (e.Depth - minDepth)) + Line(e) + "\n";
    }

    private static readonly HashSet<string> DescribeStates = ProjectionRules.DescribeStates.Select(StateInfo.Token).ToHashSet(StringComparer.Ordinal);

    private static bool Describes(ElementView e) => e.States.Any(DescribeStates.Contains)
        || (ProjectionRules.DescribeUnnamed && e.Name is null && RoleInfo.TryParse(e.Role, out var role) && RoleInfo.Kind(role) == RoleKind.Interactive);

    internal static string Line(ElementView e, int chars = ProjectionRules.ClipChars)
    {
        var sb = new StringBuilder().Append(e.Ref).Append(' ').Append(e.Role);
        if (e.Name is { } name) sb.Append(" \"").Append(Clip(name, chars)).Append('"');
        if (e.States.Count > 0) sb.Append(" [").Append(string.Join(", ", e.States)).Append(']');
        if (e.Value is { Length: > 0 } value && value != e.Name) sb.Append(" = \"").Append(Clip(value, chars)).Append('"');
        if (e.Description is { Length: > 0 } says && says != e.Name && Describes(e)) sb.Append(" (app says: \"").Append(Clip(says)).Append("\")");
        if (e.Unknown is { Count: > 0 } unknown) sb.Append(" (unknown: ").Append(string.Join(", ", unknown)).Append(')');
        return sb.ToString();
    }

    private static ObserveResult UnknownRef(string? reference, string what) =>
        ObserveResult.Fail("unknown_ref", $"'{reference}' is not a {what} ref of this session.",
            what == "window" ? "Use a window ref from the windows action, e.g. \"w1\"." : "Use an element ref from a tree or find result, e.g. \"e12\".");

    private static ObserveResult MissingRef(string reference, RefLookup found) => found == RefLookup.Expired
        ? ObserveResult.Fail("stale_element", RefTable.ExpiredMessage(reference), "Observe again for a current ref.")
        : UnknownRef(reference, "element");

    private static string Key(ElementIdentity identity) => Seen.KeyOf(identity);

    private static string? ValueOf(ObservedNode n) => n.Properties.TryGetValue(Property.Value, out var v) && v.IsKnown ? v.Value : null;

    private static string? NonEmpty(Evidence<string> e) => e.IsKnown && !string.IsNullOrEmpty(e.Value) ? e.Value : null;

    private static bool Contains(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    internal static string Clip(string s, int chars = ProjectionRules.ClipChars)
    {
        s = s.Replace('\n', ' ').Replace('\r', ' ');
        return TextUnits.CodePoints(s) <= chars ? s : TextUnits.Slice(s, 0, chars - 1) + "…";
    }

    internal static RectView View(Rect r) => new(Math.Round(r.X, 1), Math.Round(r.Y, 1), Math.Round(r.Width, 1), Math.Round(r.Height, 1));
}

/// <summary>
/// An element as one tree read saw it, kept by identity (not by ref): what a later read compares with, and what becomes
/// an <see cref="ElementView"/> (and gets a ref) only when a result delivers it.
/// </summary>
internal sealed record Seen(
    string Key,
    ElementIdentity Identity,
    ElementIdentity? ParentIdentity,
    IReadOnlyList<string> Ancestors,
    bool UnderCut,
    string Role,
    string? Name,
    string? Value,
    string? Description,
    IReadOnlyList<string> States,
    IReadOnlyList<string>? Unknown,
    RectView? Bounds,
    int Depth)
{
    /// <param name="parent">The semantic parent (the nearest ancestor that is not a wrapper): what a change of place compares.</param>
    /// <param name="ancestors">The keys of the semantic ancestors, nearest first: where a removal is claimed by region.</param>
    /// <param name="underCut">An ancestor's children were not all read in this walk.</param>
    public static Seen Of(ObservedNode n, string key, ElementIdentity? parent, IReadOnlyList<string> ancestors, bool underCut)
    {
        var v = ComputerObserver.ElementOf(n, "", null);
        return new Seen(key, n.Identity, parent, ancestors, underCut, v.Role, v.Name, v.Value, v.Description, v.States, v.Unknown, v.Bounds, n.Depth) { Near = n.Near, Place = n.Place };
    }

    /// <summary>The words beside it (<see cref="ObservedNode.Near"/>): shown, not compared.</summary>
    public string? Near { get; init; }

    /// <summary>Where it is (<see cref="ObservedNode.Place"/>): shown, not compared.</summary>
    public string? Place { get; init; }

    public bool Focused => States.Contains("focused");

    public bool Surface => RoleInfo.TryParse(Role, out var r) && RoleInfo.Kind(r) == RoleKind.Surface;

    /// <summary>The element as it would be shown under <paramref name="reference"/>, issuing nothing (to measure a line).</summary>
    public ElementView ViewAs(string reference) => new(reference, Role, Name, Value, Description, States, Bounds, null, Depth, Unknown);

    public ElementView View(RefTable refs) =>
        new(refs.Element(Identity), Role, Name, Value, Description, States, Bounds, ParentIdentity is { } p ? refs.Element(p) : null, Depth, Unknown);

    /// <summary>
    /// The same element showing the same thing: role, name, value, description, states, parent and what is unknown.
    /// Bounds and depth are left out: layout moves without the element changing.
    /// </summary>
    /// <param name="keyThen">The key an ancestor had when this was seen (an app can rebuild it).</param>
    public bool SameAs(Seen other, Func<string, string> keyThen) =>
        SameBut(other, keyThen) && States.SequenceEqual(other.States);

    /// <summary>The same but for having the keyboard focus or not.</summary>
    public bool OnlyFocusDiffers(Seen other, Func<string, string> keyThen) =>
        SameBut(other, keyThen) && States.Where(s => s != "focused").SequenceEqual(other.States.Where(s => s != "focused"));

    /// <summary>The same but for being on screen or not.</summary>
    public bool OnlySightDiffers(Seen other, Func<string, string> keyThen) =>
        SameBut(other, keyThen) && States.Where(s => s is not ("hidden" or "offscreen")).SequenceEqual(other.States.Where(s => s is not ("hidden" or "offscreen")));

    /// <summary>It is ticked, pressed or named otherwise: what activating it does to it, and opening a menu around it does not.</summary>
    public bool Turned(Seen other) => Name != other.Name || Value != other.Value ||
        !States.Where(s => s is "checked" or "mixed" or "pressed").SequenceEqual(other.States.Where(s => s is "checked" or "mixed" or "pressed"));

    private bool SameBut(Seen other, Func<string, string> keyThen) =>
        Role == other.Role && Name == other.Name && Value == other.Value && Description == other.Description &&
        !MovedTo(other, keyThen) &&
        (Unknown ?? []).SequenceEqual(other.Unknown ?? []);

    /// <summary>
    /// It hangs elsewhere now. A level that came or went between it and what held it (a wrapper that got a name or the
    /// keyboard) is not a move.
    /// </summary>
    private bool MovedTo(Seen other, Func<string, string> keyThen)
    {
        if (Ancestors.Count == 0 || other.Ancestors.Count == 0 || keyThen(other.Ancestors[0]) == Ancestors[0]) return false;
        var then = other.Ancestors.Select(keyThen).ToList();
        return !then.Contains(Ancestors[0]) && !Ancestors.Contains(then[0]);
    }

    /// <summary>What is different from <paramref name="before"/>: <c> (was "Slide 1 of 12"; now selected)</c>. What it is now is on its line.</summary>
    public string How(Seen before)
    {
        var how = new List<string>();
        if (Value != before.Value) how.Add(before.Value is { Length: > 0 } value ? $"was \"{ComputerObserver.Clip(value)}\"" : "had no value");
        if (Name != before.Name && !(Value == Name && before.Value == before.Name)) how.Add(before.Name is { } name ? $"was named \"{ComputerObserver.Clip(name)}\"" : "had no name");
        if (Description != before.Description) how.Add(before.Description is { Length: > 0 } said ? $"was described \"{ComputerObserver.Clip(said)}\"" : "had no description");
        how.AddRange(States.Except(before.States).Select(s => "now " + s));
        how.AddRange(before.States.Except(States).Select(s => "no longer " + s));
        if (how.Count == 0 && (Unknown ?? []).SequenceEqual(before.Unknown ?? [])) how.Add("moved");
        return how.Count > 0 ? $" ({string.Join("; ", how)})" : "";
    }

    public static string KeyOf(ElementIdentity identity) => identity.Key;
}
