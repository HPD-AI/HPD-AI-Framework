using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What one omission hid, under which element, and the read that shows it (D12). The read is made from the element's
/// ref once refs are issued: a ref is only known for an element the result delivers.
/// </summary>
internal sealed record Omission(string Kind, int At, int Count, string Detail, Func<string, ObserveRequest> Next);

/// <summary>
/// The presentation of a view (TreeDistillation.Proposal.md 5.2): wrappers folded, decorative leaves and echo text left
/// out, closed menus and long runs summarized, cuts marked where they happen, then the structural budget. Every omission
/// is counted with a read that shows it. Nothing here changes a ref or what changes compares.
/// </summary>
internal sealed class TreeProjection
{
    /// <summary>A line: an element (with its suffix markers) or a marker standing for elements not shown.</summary>
    internal sealed class Item
    {
        public int Node = -1;                 // the element, or -1 for a marker
        public Omission? Marker;              // a marker line
        public List<Item> Children = [];
        public List<string> Suffix = [];      // "(closed: 12 items)", "(+57 inside)", "(not walked: ...)"
        public int SemanticIndex = -1;        // the element's place among its shown parent's semantic children
        public bool IsMarker => Marker is not null;
    }

    private readonly TreeShape _shape;
    private readonly int _root;
    private readonly bool[] _inView;
    private readonly int[] _depthCut;
    private readonly bool _fold;
    private readonly string _windowRef;
    private readonly ObserveTree _request;
    private readonly Func<ElementIdentity, string> _preview;
    private readonly Func<string, bool> _recentlyGiven;
    /// <summary>In an answer that shows the window by itself: what each element is worth there (0: only the area it is in is told); null elsewhere.</summary>
    private readonly int[]? _rank;
    private readonly bool _automatic;
    private readonly HashSet<int> _disambiguators = [];
    public readonly List<Omission> Omissions = [];
    public int Folded { get; private set; }
    public bool Trimmed { get; private set; }
    public Item Root { get; }

    public TreeProjection(TreeShape shape, int root, bool[] inView, int[] depthCut, ObserveTree request, string windowRef,
        Func<ElementIdentity, string> preview, Func<string, bool> recentlyGiven, ViewFocus? focus = null, bool automatic = false)
    {
        _shape = shape;
        _root = root;
        _inView = inView;
        _depthCut = depthCut;
        _fold = request.Fold;
        _request = request;
        _windowRef = windowRef;
        _preview = preview;
        _recentlyGiven = recentlyGiven;
        _automatic = automatic;
        _rank = focus is null ? null : ViewFocus.Rank(shape, root, inView, focus);
        if (_fold) MarkDisambiguators();
        Root = Build(root);
        if (_rank is not null) Shorten(Root);
    }

    private ObservedNode N(int i) => _shape.Nodes[i];
    private string Ref(int i) => _preview(N(i).Identity);

    // ------------------------------------------------------------------ building

    private Item Build(int i)
    {
        var item = new Item { Node = i };
        var n = N(i);
        if (n.Unwalked is { Kind: WalkCut.ClosedMenu } closed && i != _root)
        {
            // A closed menu the walk did not descend: its child count stands for its items.
            var count = closed.Children ?? 0;
            item.Suffix.Add($"(closed: {count} items)");
            Omissions.Add(new Omission("closed_menu", i, count, "a menu nobody opened", r => new ObserveTree(_windowRef, Root: r)));
            return item;
        }
        if (n.Unwalked is { } cut && cut.Kind != WalkCut.ClosedMenu)
        {
            var virtualized = cut.Kind == WalkCut.Virtualized;
            var table = virtualized && n.Role.Role is Role.Table or Role.Grid;
            var count = cut.Children is { } c ? $"{c} children, " : "";
            // Without refs of their own the cells look unreachable: say how they are read and named.
            item.Suffix.Add(cut.Kind == WalkCut.ClosedTab ? $"(not the open tab: {cut.Children} inside, not read)" : table ? (_automatic ? "(act on a cell with cell {table, at})" : "(cells not walked: read them with Observe table, act on one with cell {table, at})")
                : virtualized ? $"(not walked: {count}{cut.Detail})" : $"(children not read: {count}{cut.Detail})");
            // A virtualized table is read a block of cells at a time; anything else by walking it again from there.
            Func<string, ObserveRequest> next = table
                ? r => new ObserveTable(r, ComputerObserver.TableCells)
                : r => new ObserveTree(_windowRef, Root: r, MaxDepth: 1);
            Omissions.Add(new Omission(virtualized ? "virtualized" : "not_walked", i, cut.Children ?? 0, cut.ToString(), next));
        }
        if (_depthCut[i] > 0)
        {
            item.Suffix.Add($"(+{_depthCut[i]} inside)");
            Omissions.Add(new Omission("depth", i, _depthCut[i], "below maxDepth", r => _request with { Root = r, From = null, Changes = false }));
        }
        if (_fold && i != _root && ClosedMenu(i) is var (items, selected))
        {
            item.Suffix.Add(selected.Count == 0 ? $"(closed: {items} items)"
                : $"(closed: {items} items, selected {string.Join(", ", selected.Select(n => $"\"{ComputerObserver.Clip(n)}\""))})");
            // Its items: walked ones read with fold off; ones the walk skipped by walking from the menu (a root is walked).
            Omissions.Add(new Omission("closed_menu", i, items, "a menu nobody opened", r => new ObserveTree(_windowRef, Root: r, Fold: false)));
            return item;
        }
        if (_fold && i != _root && HiddenDocument(i) is { } inside)
        {
            item.Suffix.Add($"(not shown: {inside} inside, out of view)");
            Omissions.Add(new Omission("hidden_document", i, inside, "a document out of view (a background tab)", r => new ObserveTree(_windowRef, Root: r)));
            return item;
        }

        if (_fold && i != _root && ClosedTab(i) is { } page)
        {
            item.Suffix.Add($"(not the open tab: {page} inside)");
            Omissions.Add(new Omission("closed_tab", i, page, "a tab that is not open", r => new ObserveTree(_windowRef, Root: r)));
            return item;
        }

        // The semantic children in view (wrappers flattened when folding), keeping each one's index for paging.
        var kids = _fold ? _shape.SemanticChildren(i, c => _inView[c], Wrapper) : _shape.Children[i].Where(c => _inView[c]).ToList();
        if (_fold) Folded += CountFoldedBetween(i);
        var echo = 0;
        var decorative = 0;
        var hiddenCount = 0;
        var shown = new List<(int Node, int Index)>();
        for (var k = 0; k < kids.Count; k++)
        {
            var c = kids[k];
            if (_fold && NotRendered(c) is { } within) { hiddenCount += within; continue; }
            if (_fold && EchoWithin(c, i) is { } repeated) { echo += repeated; continue; }
            if (_fold && _shape.Children[c].Count(x => _inView[x]) == 0 && IsDecorative(c)) { decorative++; continue; }
            shown.Add((c, k));
        }
        if (hiddenCount > 0) Omissions.Add(new Omission("hidden", i, hiddenCount, "elements not rendered", r => new ObserveTree(_windowRef, Root: r, Fold: false)));
        if (echo > 0) Omissions.Add(new Omission("echo", i, echo, "text repeating its parent's name", r => new ObserveTree(_windowRef, Root: r, Fold: false)));
        if (decorative > 0) Omissions.Add(new Omission("decorative", i, decorative, "unnamed images and separators", r => new ObserveTree(_windowRef, Root: r, Fold: false)));

        // D6: long runs of one collection role show their head and tail, and every item that matters.
        for (var s = 0; s < shown.Count;)
        {
            var role = N(shown[s].Node).Role.Role;
            var e = s;
            while (e < shown.Count && N(shown[e].Node).Role.Role == role) e++;
            var length = e - s;
            if (_fold && length >= ProjectionRules.RunMin && (ProjectionRules.RunRoles.Contains(role) || ProjectionRules.RunCollections.Contains(N(i).Role.Role)))
            {
                var hidden = new List<(int Node, int Index)>();
                var worked = _rank is null ? [] : Enumerable.Range(s, length).Where(r => Best(shown[r].Node) >= ProjectionRules.PriorityAt).ToList();
                for (var r = s; r < e; r++)
                {
                    var keep = r - s < ProjectionRules.RunHead || e - r <= ProjectionRules.RunTail || Matters(shown[r].Node)
                        || (_rank is not null && Best(shown[r].Node) > 0 && (worked.Count == 0 ? r - s : worked.Min(w => Math.Abs(w - r))) <= ProjectionRules.ViewAround);
                    if (keep)
                    {
                        Flush(item, hidden, i, role);
                        item.Children.Add(Child(shown[r]));
                    }
                    else hidden.Add(shown[r]);
                }
                Flush(item, hidden, i, role);
            }
            else
                for (var r = s; r < e; r++) item.Children.Add(Child(shown[r]));
            s = e;
        }
        return item;
    }

    private Item Child((int Node, int Index) c)
    {
        var child = Build(c.Node);
        child.SemanticIndex = c.Index;
        return child;
    }

    private void Flush(Item parent, List<(int Node, int Index)> hidden, int at, Role role)
    {
        if (hidden.Count == 0) return;
        var first = hidden[0].Index;
        var omission = new Omission("run", at, hidden.Count, $"{RoleInfo.Token(role)} {first + 1}-{hidden[^1].Index + 1}",
            r => new ObserveTree(_windowRef, Root: r, From: first, Query: _request.Query, Interactive: _request.Interactive));
        Omissions.Add(omission);
        parent.Children.Add(new Item { Marker = omission });
        hidden.Clear();
    }

    /// <summary>Wrappers folded between an element and its shown children (counted once, at the element above them).</summary>
    private int CountFoldedBetween(int i)
    {
        var count = 0;
        void Walk(int c)
        {
            if (!_inView[c] || !Wrapper(c)) return;
            count++;
            foreach (var g in _shape.Children[c]) Walk(g);
        }
        foreach (var c in _shape.Children[i]) Walk(c);
        return count;
    }

    /// <summary>
    /// D4: a menu whose items are all offscreen or hidden (or which is collapsed), as the number of its own entries;
    /// null when it is open or has none. Entries are counted one level down, through unnamed containers (a dropdown),
    /// not into submenus: a submenu is one entry, read by opening it. A container the walk skipped counts its children.
    /// </summary>
    private (int Items, List<string> Selected)? ClosedMenu(int i)
    {
        var n = N(i);
        if (!ProjectionRules.ClosedMenuRoles.Contains(n.Role.Role)) return null;
        if (ProjectionRules.ClosedWhenItems.Any(n.States.Present.Contains)) return null; // itself closed: its open ancestor says so
        var collapsed = ProjectionRules.ClosedStates.Any(n.States.Present.Contains); // closed whatever its items say
        var items = 0;
        var selected = new List<string>();
        var open = false;
        void Walk(int c)
        {
            foreach (var g in _shape.Children[c])
            {
                var gn = N(g);
                var entry = gn.Role.Role is Role.MenuItem or Role.Menu;
                if (entry && !collapsed && !ProjectionRules.ClosedWhenItems.Any(gn.States.Present.Contains)) { open = true; return; }
                var named = gn.Name.IsKnown && !string.IsNullOrEmpty(gn.Name.Value);
                if (entry && named)
                {
                    items++;
                    if (ProjectionRules.ClosedMenuNamesSelected && gn.States.Present.Contains(State.Selected)) selected.Add(gn.Name.Value!);
                    continue;
                }
                if (gn.Unwalked is { Kind: WalkCut.ClosedMenu, Children: { } k }) { items += k; continue; }
                Walk(g);
                if (open) return;
            }
        }
        Walk(i);
        if (open || items == 0) return null;
        return (items, selected);
    }

    /// <summary>An element not rendered (projection.hidden), as itself and its elements in view; null when it is rendered or holds the focus.</summary>
    private int? NotRendered(int i)
    {
        if (!ProjectionRules.HiddenStates.Any(N(i).States.Present.Contains)
            && !(ProjectionRules.HiddenWhenZeroSize.Contains(N(i).Role.Role) && N(i).Bounds is { IsKnown: true, Value: { Width: <= 0 } or { Height: <= 0 } })) return null;
        var count = 1;
        var focused = N(i).States.Present.Contains(State.Focused);
        void Walk(int c)
        {
            foreach (var g in _shape.Children[c])
            {
                if (!_inView[g]) continue;
                count++;
                if (N(g).States.Present.Contains(State.Focused)) focused = true;
                Walk(g);
            }
        }
        Walk(i);
        return focused ? null : count;
    }

    /// <summary>A document out of view (a background tab), as the number of its elements in view; null when it is not one or holds the focus.</summary>
    private int? HiddenDocument(int i)
    {
        var n = N(i);
        if (!ProjectionRules.HiddenDocumentRoles.Contains(n.Role.Role) || !ProjectionRules.HiddenDocumentStates.Any(n.States.Present.Contains)) return null;
        var inside = 0;
        var focused = false;
        void Walk(int c)
        {
            foreach (var g in _shape.Children[c])
            {
                if (!_inView[g]) continue;
                inside++;
                if (N(g).States.Present.Contains(State.Focused)) focused = true;
                Walk(g);
            }
        }
        Walk(i);
        return focused || inside == 0 ? null : inside;
    }

    /// <summary>
    /// A tab whose page does not show while another tab of its list is open, as the number of elements in the page; null when it
    /// is no such tab, or something in it shows or has the focus.
    /// </summary>
    private int? ClosedTab(int i)
    {
        static bool Open(ObservedNode n) => ProjectionRules.ClosedTabOpen.Any(n.States.Present.Contains);
        if (!ProjectionRules.ClosedTabRoles.Contains(N(i).Role.Role) || Open(N(i)) || N(i).Parent is not { } list
            || !_shape.Children[list].Any(t => ProjectionRules.ClosedTabRoles.Contains(N(t).Role.Role) && Open(N(t)))) return null;
        var inside = 0;
        bool Closed(int c) => _shape.Children[c].All(g =>
        {
            if (N(g).States.Present.Contains(State.Focused) || !ProjectionRules.ClosedTabInside.Any(N(g).States.Present.Contains)) return false;
            if (_inView[g]) inside++;
            return Closed(g);
        });
        return Closed(i) && inside > 0 ? inside : null;
    }

    /// <summary>An echo with nothing under it but echoes and decoration: GTK's grid nests a whole named cell in each cell. Null when it is not one.</summary>
    private int? EchoWithin(int c, int parent)
    {
        if (!_shape.IsEcho(c, parent)) return null;
        var count = 1;
        foreach (var k in _shape.SemanticChildren(c, x => _inView[x], Wrapper))
        {
            if (_shape.Children[k].Any(x => _inView[x]) || !(_shape.IsEcho(k, c) || IsDecorative(k))) return null;
            count++;
        }
        return count;
    }

    /// <summary>An unnamed image or separator leaf with nothing of its own.</summary>
    private bool IsDecorative(int c)
    {
        var n = N(c);
        return ProjectionRules.DecorativeRoles.Contains(n.Role.Role) && _shape.Empty(n, ProjectionRules.DecorativeRequiresEmpty)
               && n.States.Present.Count == 0 && n.States.Unknown.Count == 0 && _shape.OnlyUbiquitousActions(c);
    }

    /// <summary>An item a run never hides: it holds a state (other than being offscreen) or a ref the model was given lately.</summary>
    private bool Matters(int i) =>
        N(i).States.Present.Any(TreeShape.OwnState) || (!_automatic && _recentlyGiven(Ref(i))) || SubtreeMatters(i);

    private bool SubtreeMatters(int i) => _shape.Children[i].Any(c => N(c).States.Present.Contains(State.Focused) || SubtreeMatters(c));

    /// <summary>D7: for shown elements sharing role and name, the ancestors where their paths part are kept even if they would fold.</summary>
    private void MarkDisambiguators()
    {
        var groups = new Dictionary<(Role, string), List<int>>();
        for (var i = 0; i < _shape.Nodes.Count; i++)
        {
            if (!_inView[i] || _shape.Foldable[i] || !N(i).Name.IsKnown || string.IsNullOrEmpty(N(i).Name.Value)) continue;
            if (!ProjectionRules.DisambiguateKinds.Contains(RoleInfo.Kind(N(i).Role.Role))) continue; // only targets need telling apart
            var key = (N(i).Role.Role, N(i).Name.Value!);
            if (!groups.TryGetValue(key, out var g)) groups[key] = g = [];
            g.Add(i);
        }
        foreach (var g in groups.Values.Where(g => g.Count is >= 2 and <= 50))
            foreach (var a in g)
                foreach (var b in g)
                {
                    if (a >= b) continue;
                    var pathA = Ancestors(a);
                    var pathB = Ancestors(b).ToHashSet();
                    // The child of the lowest common ancestor on each side.
                    for (var k = 0; k < pathA.Count; k++)
                        if (pathB.Contains(pathA[k]))
                        {
                            if (k > 0 && _shape.Foldable[pathA[k - 1]]) _disambiguators.Add(pathA[k - 1]);
                            var below = Ancestors(b).TakeWhile(x => x != pathA[k]).LastOrDefault(-1);
                            if (below >= 0 && _shape.Foldable[below]) _disambiguators.Add(below);
                            break;
                        }
                }
    }

    /// <summary>Folded here: a wrapper (D1) that is not kept to tell same-named targets apart (D7). The shape is never changed.</summary>
    private bool Wrapper(int i) => _shape.Foldable[i] && !_disambiguators.Contains(i);

    private List<int> Ancestors(int i)
    {
        var list = new List<int>();
        for (var p = N(i).Parent; p is { } k; p = N(k).Parent) list.Add(k);
        return list;
    }

    public bool IsDisambiguator(int i) => _disambiguators.Contains(i);

    // ------------------------------------------------------------------ the areas not worked in

    /// <summary>What the element, or the best of what is in it, is worth to a view shown unasked.</summary>
    private int Best(int i) => Math.Max(_rank![i], _shape.Children[i].Select(Best).DefaultIfEmpty(0).Max());

    /// <summary>How much of an element's text is shown: most of the one worked on, more than usual beside it.</summary>
    public int TextChars(int i) => !_automatic ? ProjectionRules.ClipChars
        : _rank is null ? ProjectionRules.ViewTextCharsNear
        : _rank[i] >= ProjectionRules.PriorityAt ? ProjectionRules.ViewTextCharsAt
        : _rank[i] > ProjectionRules.PriorityBefore ? ProjectionRules.ViewTextCharsNear : ProjectionRules.ClipChars;

    /// <summary>
    /// Tells every area without anything worked on in a line, with the names of what it holds; of one where only something
    /// earlier was worked on, that element too. Its parts can be acted on by those names.
    /// </summary>
    private void Shorten(Item item)
    {
        foreach (var child in item.Children)
        {
            if (child.IsMarker || child.Children.Count == 0) continue;
            var best = BestOf(child);
            if (best > ProjectionRules.PriorityBefore) { Shorten(child); continue; }
            var area = ProjectionRules.ViewAreas.Contains(N(child.Node).Role.Role);
            if (best == 0 && !area && HoldsArea(child)) { Shorten(child); continue; }
            var kept = child.Children.Where(c => !c.IsMarker && BestOf(c) > 0).ToList();
            var left = child.Children.Except(kept).ToList();
            var names = left.SelectMany(Shown).Select(c => (Name: N(c.Node).Name.ValueOr(null!), On: N(c.Node).States.Present.Contains(State.Selected)))
                .Where(c => !string.IsNullOrEmpty(c.Name)).OrderByDescending(c => c.On).Select(c => c.On ? c.Name + " [selected]" : c.Name);
            var count = left.Sum(Count);
            if (count > 0) child.Suffix.Add($"({count}{(kept.Count > 0 ? " more" : "")} inside{(ComputerObserver.Clip(string.Join(", ", names), ProjectionRules.ViewNamesChars) is { Length: > 0 } named ? ": " + named : "")})");
            child.Children = kept;
            Shorten(child);
        }
        // What was left out below an area is told by its line.
        if (item == Root)
        {
            var shown = Shown(Root).Select(i => i.Node).ToHashSet();
            Omissions.RemoveAll(o => !shown.Contains(o.At));
        }
    }

    private int BestOf(Item item) => item.IsMarker ? 0 : Math.Max(_rank![item.Node], item.Children.Select(BestOf).DefaultIfEmpty(0).Max());

    private bool HoldsArea(Item item) => item.Children.Any(c => !c.IsMarker && (ProjectionRules.ViewAreas.Contains(N(c.Node).Role.Role) || HoldsArea(c)));

    private static IEnumerable<Item> Shown(Item item) => item.IsMarker ? [] : item.Children.SelectMany(Shown).Prepend(item);

    // ------------------------------------------------------------------ the structural budget (D9, D10)

    /// <summary>
    /// Trims the lowest-priority sibling runs from their ends until the outline fits, leaving one marker per trimmed run.
    /// Never trims the root, the focused element and its ancestors, an element with a state, a surface, a landmark's frame
    /// or a disambiguator, nor anything holding one.
    /// </summary>
    public void Budget(int maxChars, Func<Item, int, int> lineLength)
    {
        var total = Size(Root, 0, lineLength);
        while (total > maxChars)
        {
            (Item Parent, int Start, int End, int Priority, int Chars)? best = null;
            Visit(Root, 0);
            void Visit(Item parent, int depth)
            {
                // The last run of trimmable children (past budget markers and guarded elements), from its end, in chunks.
                var end = parent.Children.Count;
                while (end > 0 && (parent.Children[end - 1].IsMarker || !Trimmable(parent.Children[end - 1]))) end--;
                var start = end;
                while (start > 0 && end - start < ProjectionRules.BudgetChunk && !parent.Children[start - 1].IsMarker && Trimmable(parent.Children[start - 1])) start--;
                if (start < end)
                {
                    var chunk = parent.Children.GetRange(start, end - start);
                    var priority = chunk.Max(Priority);
                    var chars = chunk.Sum(c => Size(c, depth + 1, lineLength));
                    if (best is null || priority < best.Value.Priority || (priority == best.Value.Priority && chars > best.Value.Chars))
                        best = (parent, start, end, priority, chars);
                }
                foreach (var c in parent.Children) if (!c.IsMarker) Visit(c, depth + 1);
            }
            if (best is not { } b) break;
            var removed = b.Parent.Children.GetRange(b.Start, b.End - b.Start);
            var count = removed.Sum(Count);
            var from = removed[0].SemanticIndex;
            b.Parent.Children.RemoveRange(b.Start, b.End - b.Start);
            // Merged with the budget marker that follows (trimming grows backwards from the end).
            if (b.Start < b.Parent.Children.Count && b.Parent.Children[b.Start].Marker is { Kind: "budget" } after)
            {
                count += after.Count;
                Omissions.Remove(after);
                b.Parent.Children.RemoveAt(b.Start);
            }
            var omission = new Omission("budget", b.Parent.Node, count, "over the character budget",
                r => new ObserveTree(_windowRef, Root: r, From: from < 0 ? null : from, Query: _request.Query, Interactive: _request.Interactive));
            Omissions.Add(omission);
            b.Parent.Children.Insert(b.Start, new Item { Marker = omission });
            Trimmed = true;
            total = Size(Root, 0, lineLength);
        }
    }

    private bool Trimmable(Item item) => !Guarded(item);

    private bool Guarded(Item item)
    {
        if (item.IsMarker) return false;
        var n = N(item.Node);
        var guard = ProjectionRules.NeverTrim;
        if (guard.Contains(TrimGuard.State) && n.States.Present.Any(TreeShape.OwnState)) return true;
        if (guard.Contains(TrimGuard.FocusedPath) && n.States.Present.Contains(State.Focused)) return true;
        if (guard.Contains(TrimGuard.Surface) && RoleInfo.Kind(n.Role.Role) == RoleKind.Surface) return true;
        if (guard.Contains(TrimGuard.Landmark) && RoleInfo.Kind(n.Role.Role) == RoleKind.Landmark) return true;
        if (guard.Contains(TrimGuard.Disambiguator) && _disambiguators.Contains(item.Node)) return true;
        return item.Children.Any(Guarded);
    }

    private int Priority(Item item)
    {
        if (item.IsMarker) return 0;
        var n = N(item.Node);
        var own = _rank?[item.Node] is > 0 and var rank ? rank
            : n.States.Present.Any(TreeShape.OwnState) ? ProjectionRules.PriorityState
            : !_automatic && _recentlyGiven(Ref(item.Node)) ? ProjectionRules.PriorityGivenRef
            : RoleInfo.Kind(n.Role.Role) == RoleKind.Interactive ? ProjectionRules.PriorityActionable
            : n.Name.IsKnown && !string.IsNullOrEmpty(n.Name.Value) ? ProjectionRules.PriorityNamed
            : ProjectionRules.PriorityPlain;
        return item.Children.Count == 0 ? own : Math.Max(own, item.Children.Max(Priority));
    }

    private static int Count(Item item) => item.IsMarker ? item.Marker!.Count : 1 + item.Children.Sum(Count);

    private static int Size(Item item, int depth, Func<Item, int, int> lineLength) =>
        lineLength(item, depth) + item.Children.Sum(c => Size(c, depth + 1, lineLength));

    // ------------------------------------------------------------------ output

    /// <summary>The shown elements in outline order with their outline depth and shown parent.</summary>
    public IEnumerable<(Item Item, int Depth, int? Parent)> Lines()
    {
        var stack = new Stack<(Item, int, int?)>();
        stack.Push((Root, 0, null));
        while (stack.Count > 0)
        {
            var (item, depth, parent) = stack.Pop();
            yield return (item, depth, parent);
            for (var k = item.Children.Count - 1; k >= 0; k--)
                stack.Push((item.Children[k], depth + 1, item.IsMarker ? parent : item.Node));
        }
    }

    /// <summary>A marker line, with the read that shows what it stands for: <c>… 294 more listitem 4-297 [tree root=e20 from=3]</c>.</summary>
    public static string MarkerText(Omission o, string next) => next.Length == 0 ? MarkerText(o, "\0").Replace(" [\0]", "", StringComparison.Ordinal) : o.Kind switch
    {
        "run" => $"… {o.Count} more {o.Detail} [{next}]",
        "budget" => $"… {o.Count} more not shown ({o.Detail}) [{next}]",
        "walk_stopped" => $"… {o.Detail} [{next}]",
        _ => $"… {o.Count} {o.Kind} [{next}]",
    };
}
