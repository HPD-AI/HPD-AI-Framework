using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Facts about a walk that every stage shares and no request changes (TreeDistillation.Proposal.md 5.1): children,
/// which elements are wrappers with nothing of their own (D1), which sit in web content, and each element's semantic
/// parent, its nearest ancestor that is not a wrapper. Refs, find, waits and changes see the real elements; these only
/// decide what the outline shows.
/// </summary>
internal sealed class TreeShape
{
    public IReadOnlyList<ObservedNode> Nodes { get; }
    public AccessibilityPlatform Platform { get; }
    public List<int>[] Children { get; }
    public bool[] Foldable { get; }
    public bool[] InWeb { get; }

    /// <summary>Each element's key: its identity makes a new string each time it is asked.</summary>
    public string[] Keys { get; }

    public TreeShape(IReadOnlyList<ObservedNode> nodes, AccessibilityPlatform platform)
    {
        Nodes = nodes;
        Platform = platform;
        Keys = nodes.Select(n => n.Identity.Key).ToArray();
        Children = new List<int>[nodes.Count];
        Foldable = new bool[nodes.Count];
        InWeb = new bool[nodes.Count];
        for (var i = 0; i < nodes.Count; i++) Children[i] = [];
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Parent is { } p && p >= 0 && p < nodes.Count && p != i)
            {
                Children[p].Add(i);
                InWeb[i] = InWeb[p] || nodes[p].Role.Role is Role.WebArea or Role.Document;
            }
        }
        for (var i = 0; i < nodes.Count; i++) Foldable[i] = IsWrapper(i);
    }

    /// <summary>D1: a neutral container whose name, description and value are known empty, with no state and only ubiquitous actions.</summary>
    private bool IsWrapper(int i)
    {
        var n = Nodes[i];
        if (!ProjectionRules.FoldRoles.Contains(n.Role.Role)) return false;
        if (!Empty(n, ProjectionRules.FoldRequiresEmpty)) return false;
        if (ProjectionRules.FoldRequiresNoStates && (n.States.Present.Any(OwnState) || n.States.Unknown.Any(OwnState))) return false;
        // A scroll area with a scrollbar scrolls: it is not a wrapper.
        if (n.Role.Role == Role.ScrollArea && Children[i].Any(c => Nodes[c].Role.Role == Role.ScrollBar)) return false;
        return OnlyUbiquitousActions(i);
    }

    /// <summary>A state of the element's own: not where it is (offscreen, hidden).</summary>
    public static bool OwnState(State s) => !ProjectionRules.VisibilityStates.Contains(s);

    /// <summary>Known empty (or answered absent) for each field; a field that could not be read is not empty.</summary>
    public bool Empty(ObservedNode n, IReadOnlyList<string> fields)
    {
        foreach (var f in fields)
        {
            var e = f switch
            {
                "name" => n.Name,
                "description" => n.Description,
                _ => n.Properties.TryGetValue(Property.Value, out var v) ? v : Evidence<string>.Unknown("not read"),
            };
            if (e.IsUnknown || (e.IsKnown && !string.IsNullOrEmpty(e.Value))) return false;
        }
        return true;
    }

    /// <summary>The element's native actions are all ones every element has (D3); actions that could not be read are not.</summary>
    public bool OnlyUbiquitousActions(int i)
    {
        var u = ProjectionRules.Ubiquitous(Platform);
        if (!Nodes[i].NativeDetail.TryGetValue(u.Detail, out var actions)) return false;
        var routed = ProjectionRules.RoutedActions(Platform);
        return actions.All(a => u.Tokens.Contains(a, StringComparer.Ordinal) || (InWeb[i] && u.UnderWeb.Contains(a, StringComparer.Ordinal))
                                || (ProjectionRules.UnroutedActionsAreUbiquitous && !routed.Contains(a)));
    }

    /// <summary>
    /// Whether <see cref="OnlyUbiquitousActions"/> can come to be asked of an element, from what is known when it is walked:
    /// a nameless wrapper or decoration, or one repeating the name of an element around it. A backend whose actions each
    /// cost a call reads no others in a walk.
    /// </summary>
    public static bool AsksActions(Role role, Evidence<string> name, Evidence<string> description, Around? around)
    {
        if (name.IsUnknown) return false;
        if (string.IsNullOrEmpty(name.Value))
            return string.IsNullOrEmpty(description.Value) && (Array.IndexOf(ProjectionRules.FoldRoles, role) >= 0 || Array.IndexOf(ProjectionRules.DecorativeRoles, role) >= 0);
        var echo = Array.IndexOf(ProjectionRules.EchoRoles, role) >= 0;
        for (var a = around; a is not null; a = a.Up)
            if ((echo || a.Role == role) && a.Name is { Length: > 0 } said && Normal(said) == Normal(name.Value)) return true;
        return false;
    }

    /// <summary>The elements around one in a walk, nearest first.</summary>
    internal sealed record Around(Around? Up, Role Role, string? Name);

    /// <summary>
    /// A walk whose parts were read in another order, in the order of the tree: each element before what it holds, and that
    /// before what comes after it.
    /// </summary>
    public static List<ObservedNode> InOrder(IReadOnlyList<ObservedNode> nodes)
    {
        var kids = new List<int>?[nodes.Count];
        var todo = new Stack<int>();
        for (var i = nodes.Count - 1; i >= 0; i--)
            if (nodes[i].Parent is { } p) (kids[p] ??= []).Add(i); // last first, as the stack wants them
            else todo.Push(i);
        var (ordered, at) = (new List<ObservedNode>(nodes.Count), new int[nodes.Count]);
        while (todo.TryPop(out var i))
        {
            at[i] = ordered.Count;
            ordered.Add(nodes[i] with { Index = at[i], Parent = nodes[i].Parent is { } p ? at[p] : null });
            foreach (var k in kids[i] ?? []) todo.Push(k);
        }
        return ordered;
    }

    /// <summary>D5: an element repeating its parent's name: a text, or one in the parent's own role, with nothing of its own.</summary>
    public bool IsEcho(int c, int parent)
    {
        var n = Nodes[c];
        if (n.States.Present.Count > 0 || !SameName(c, parent)) return false;
        return IsButtonOf(c, parent) || ((ProjectionRules.EchoRoles.Contains(n.Role.Role) || SameRole(c, parent)) && n.States.Unknown.Count == 0 && OnlyUbiquitousActions(c));
    }

    /// <summary>An element that is its parent again and only repeats it: a search that finds the parent does not find it too.</summary>
    public bool Repeats(int c) => Nodes[c].Parent is { } p && p >= 0 && p < Nodes.Count && (IsButtonOf(c, p) || (SameRole(c, p) && IsEcho(c, p)));

    /// <summary>The button a menu button is made of. It does the work, so it has actions, and it can be focused or pressed, and is still nothing of its own.</summary>
    private bool IsButtonOf(int c, int parent) => Nodes[c].Role.Role == Role.Button && ProjectionRules.EchoButtonIn.Contains(Nodes[parent].Role.Role) && SameName(c, parent);

    private bool SameName(int c, int parent) =>
        Nodes[c].Name.IsKnown && Nodes[parent].Name.IsKnown && Normal(Nodes[c].Name.Value) is { Length: > 0 } a && a == Normal(Nodes[parent].Name.Value);

    private bool SameRole(int c, int parent) => ProjectionRules.EchoSameRoleAsParent && Nodes[c].Role.Role == Nodes[parent].Role.Role;

    /// <summary>The nearest ancestor that is not a wrapper: what an element's parent is for changes and rows.</summary>
    public int? SemanticParent(int i)
    {
        var p = Nodes[i].Parent;
        while (p is { } k && k >= 0 && k < Nodes.Count && Foldable[k]) p = Nodes[k].Parent;
        return p is { } q && q >= 0 && q < Nodes.Count ? q : null;
    }

    /// <summary>The children of <paramref name="i"/> with wrappers flattened away, in walk order (what from pages).</summary>
    public List<int> SemanticChildren(int i, Func<int, bool> include, Func<int, bool>? wrapper = null)
    {
        var list = new List<int>();
        wrapper ??= c => Foldable[c];
        void Add(int c)
        {
            if (!include(c)) return;
            if (wrapper(c)) { foreach (var g in Children[c]) Add(g); }
            else list.Add(c);
        }
        foreach (var c in Children[i]) Add(c);
        return list;
    }

    /// <summary>Levels below <paramref name="root"/> that count for maxDepth: wrappers do not (D2).</summary>
    public int[] LogicalDepth(int root)
    {
        var depth = new int[Nodes.Count];
        Array.Fill(depth, -1);
        depth[root] = 0;
        var stack = new Stack<int>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var i = stack.Pop();
            foreach (var c in Children[i])
            {
                depth[c] = depth[i] + (i != root && Foldable[i] ? 0 : 1);
                stack.Push(c);
            }
        }
        return depth;
    }

    public bool Descends(int node, int ancestor)
    {
        for (var p = Nodes[node].Parent; p is { } k; p = Nodes[k].Parent) if (k == ancestor) return true;
        return false;
    }

    /// <summary>A name as names are compared: trimmed, in one case.</summary>
    internal static string Normal(string? s) => (s ?? "").Trim().ToLowerInvariant();
}
