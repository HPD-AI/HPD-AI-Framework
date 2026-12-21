using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>What some reads need beside accessibility: the window system (the clipboard) and the effects allowed.</summary>
internal sealed record ObserveDesk(IWindowSystem? Windows, Effect Allowed);

/// <summary>How much an observation may read and return, and for how long.</summary>
/// <param name="Timeout">The budget of one Observe call.</param>
/// <param name="TreeMaxNodes">Elements a tree action returns when the call does not say.</param>
/// <param name="OutlineMaxChars">The character budget of a tree's outline; it is cut on a line boundary and says so.</param>
internal sealed record ObserveOptions(TimeSpan Timeout, int TreeMaxNodes, int OutlineMaxChars = 24_000);

/// <summary>
/// The Observe actions over one desktop's accessibility backend: reads only, refs from the session's table, and every
/// read's evidence kept (an unread value is listed as unknown, never shown as empty). Refs are issued only for the
/// elements a result returns, so a wide search does not push out the refs the model holds.
/// </summary>
internal static class ComputerObserver
{
    public const int MaxTreeNodes = 2000, MaxMatches = 100, OutlineText = 80;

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
        var deadline = Deadline.After(options.Timeout);
        return request switch
        {
            ObserveWindows => await WindowsAsync(a11y, state.Refs, deadline, ct).ConfigureAwait(false),
            ObserveTree tree => await TreeAsync(a11y, state, tree, options, deadline, ct).ConfigureAwait(false),
            ObserveFind find => await FindAsync(a11y, state.Refs, find, deadline, ct).ConfigureAwait(false),
            ObserveRead read => await ReadAsync(a11y, state.Refs, read, deadline, ct).ConfigureAwait(false),
            ObserveText text => await TextAsync(a11y, state.Refs, text, deadline, ct).ConfigureAwait(false),
            ObserveTable table => await TableAsync(a11y, state.Refs, table, deadline, ct).ConfigureAwait(false),
            ObserveWait wait => await WaitAsync(a11y, state.Refs, wait, act, ct).ConfigureAwait(false),
            ObserveClipboard clipboard => await ClipboardAsync(a11y, clipboard, desk, deadline, ct).ConfigureAwait(false),
            _ => ObserveResult.Fail("invalid_argument", $"Unknown observe action '{request.GetType().Name}'."),
        };
    }

    private static async Task<ObserveResult> WindowsAsync(IAccessibilityBackend a11y, RefTable refs, Deadline deadline, CancellationToken ct)
    {
        var inventory = await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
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

    private static async Task<ObserveResult> TreeAsync(IAccessibilityBackend a11y, ObserveState state, ObserveTree request, ObserveOptions options, Deadline deadline, CancellationToken ct)
    {
        var refs = state.Refs;
        if (!refs.TryWindow(request.Window, out var window)) return UnknownRef(request.Window, "window");
        if (request.MaxDepth is < 0) return ObserveResult.Fail("invalid_argument", "maxDepth cannot be negative.");
        var narrowed = request.Root is not null || request.Query is { Length: > 0 } || request.Interactive || request.MaxDepth is not null;
        var limit = Math.Clamp(request.MaxNodes ?? options.TreeMaxNodes, 1, MaxTreeNodes);
        // A narrowed read walks what the cap allows and keeps the part asked for; the walk itself is the window's.
        var tree = await ReadTreeAsync(a11y, window, narrowed ? MaxTreeNodes : limit, deadline, ct).ConfigureAwait(false);
        var nodes = tree.Nodes;
        state.ReadTree(request);
        // The window's root element: what window steps act through (Act; rules.window_identity).
        if (nodes is [{ Parent: null, Depth: 0 } first, ..]) refs.WindowRoot(window, first.Identity);

        // The root: an element ref found in this walk, or the focused element.
        int? root = null;
        if (request.Root is "focused")
        {
            for (var i = nodes.Count - 1; i >= 0; i--)
                if (nodes[i].States.Present.Contains(State.Focused)) { root = i; break; }
            if (root is null)
                return ObserveResult.Fail("focus_unknown", "No element of this window reports keyboard focus.",
                    tree.Complete ? "The focus may be in another window; read the windows action for the focused one." : $"The walk was cut short ({tree.IncompleteReason}); the focused element may be past it.");
        }
        else if (request.Root is { } rootRef)
        {
            var found = refs.LookUp(rootRef, out var identity);
            if (found != RefLookup.Found) return MissingRef(rootRef, found);
            var key = Key(identity);
            for (var i = 0; i < nodes.Count; i++)
                if (Key(nodes[i].Identity) == key) { root = i; break; }
            if (root is null)
                return ObserveResult.Fail("stale_element", $"{rootRef} is not in the window's tree now.",
                    tree.Complete ? "The element is gone or moved to another window; observe again." : $"The walk was cut short ({tree.IncompleteReason}) before reaching it; read the tree without a root, or with a nearer root.");
        }

        var kept = Select(nodes, root, request);
        var shownCount = Math.Min(kept.Count, limit);
        // Elements are compared and remembered by identity; a ref is issued only for an element a line delivers.
        var keptSet = kept.ToHashSet();
        var current = new List<Seen>(shownCount);
        // Two nodes reporting one identity cannot be told apart when found again for input: the first is shown and gets
        // the ref, the other is left out.
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var i in kept.Take(shownCount))
        {
            if (!seenKeys.Add(Key(nodes[i].Identity))) continue;
            // The parent shown is the nearest kept ancestor, so a filtered outline still reads as a tree.
            var parent = nodes[i].Parent;
            while (parent is { } p && !keptSet.Contains(p)) parent = p >= 0 && p < nodes.Count ? nodes[p].Parent : null;
            current.Add(Seen.Of(nodes[i], i != root && parent is { } pp ? nodes[pp].Identity : null));
        }
        var minDepth = current.Count > 0 ? current.Min(e => e.Depth) : 0;
        var viewKey = string.Join('\u0001', request.Window, request.Root ?? "", request.Query ?? "", request.Interactive ? "i" : "",
            request.MaxDepth?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var whole = tree.Complete && shownCount == kept.Count;
        var baseline = request.Changes ? state.Baseline(viewKey) : null;
        state.Remember(viewKey, new TreeBaseline(current.ToDictionary(e => e.Key, StringComparer.Ordinal), whole));

        // The lines to deliver: the outline, or what changed since the baseline.
        var lines = new List<(char Mark, Seen Element)>();
        TreeChanges? changes = null;
        List<string> added = [], changed = [], removed = [];
        if (baseline is not null)
        {
            var now = current.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var e in current)
            {
                if (!baseline.Elements.TryGetValue(e.Key, out var before)) lines.Add(('+', e));
                else if (!before.SameAs(e)) lines.Add(('~', e));
            }
            if (whole && baseline.Whole)
                foreach (var gone in baseline.Elements.Values.Where(b => !now.Contains(b.Key))) lines.Add(('-', gone));
        }
        else
        {
            lines.AddRange(current.Select(e => (' ', e)));
        }

        var sb = new StringBuilder();
        var delivered = new List<ElementView>();
        var cut = false;
        foreach (var (mark, e) in lines)
        {
            // Measured with the ref it would get, and issued only once the line fits.
            var line = (mark == ' ' ? new string(' ', 2 * (e.Depth - minDepth)) : mark + " ") + Line(e.ViewAs(refs.Preview(e.Identity))) + "\n";
            if (sb.Length + line.Length > options.OutlineMaxChars && sb.Length > 0)
            {
                sb.Append($"[truncated: showing {delivered.Count} of {lines.Count}; narrow with root, query, interactive or maxDepth]\n");
                cut = true;
                break;
            }
            var view = e.View(refs);
            sb.Append(line);
            switch (mark)
            {
                case '+': added.Add(view.Ref); delivered.Add(view); break;
                case '~': changed.Add(view.Ref); delivered.Add(view); break;
                case '-': removed.Add(view.Ref); break;
                default: delivered.Add(view); break;
            }
        }
        if (request.Changes)
            changes = baseline is null
                ? new TreeChanges("none", [], [], [], false)
                : new TreeChanges("used", added, changed, removed, whole && baseline.Whole && !cut);

        return new ObserveResult
        {
            Ok = true,
            Tree = new TreeView
            {
                Window = request.Window,
                Root = root is { } rr ? refs.Element(nodes[rr].Identity) : null,
                Complete = tree.Complete,
                IncompleteReason = tree.IncompleteReason,
                Count = kept.Count,
                Shown = delivered.Count,
                Truncated = cut || shownCount < kept.Count,
                Outline = sb.ToString(),
                Elements = delivered,
                Changes = changes,
            },
        };
    }

    /// <summary>
    /// The node indexes a tree read keeps, in document order: the root's subtree to the depth asked, then, with a query or
    /// the interactive filter, the matching elements and their ancestors (so the outline still shows where they are).
    /// </summary>
    private static List<int> Select(IReadOnlyList<ObservedNode> nodes, int? root, ObserveTree request)
    {
        var inScope = new bool[nodes.Count];
        var baseDepth = root is { } r ? nodes[r].Depth : nodes.Count > 0 ? nodes.Min(n => n.Depth) : 0;
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            var under = root is null || i == root || (n.Parent is { } p && p >= 0 && p < i && inScope[p]);
            inScope[i] = under && (request.MaxDepth is not { } d || n.Depth - baseDepth <= d);
        }
        var filtered = request.Query is { Length: > 0 } || request.Interactive;
        if (!filtered) return Enumerable.Range(0, nodes.Count).Where(i => inScope[i]).ToList();

        var keep = new bool[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            if (!inScope[i] || !Matches(nodes[i], request)) continue;
            // The match and its ancestors up to the root.
            for (int? a = i; a is { } ai && ai >= 0 && ai < nodes.Count && inScope[ai] && !keep[ai]; a = nodes[ai].Parent) keep[ai] = true;
        }
        return Enumerable.Range(0, nodes.Count).Where(i => keep[i]).ToList();
    }

    private static bool Matches(ObservedNode n, ObserveTree request)
    {
        if (request.Interactive && RoleInfo.Kind(n.Role.Role) != RoleKind.Interactive) return false;
        if (request.Query is not { Length: > 0 } q) return true;
        return Contains(NonEmpty(n.Name), q) || Contains(ValueOf(n), q) || Contains(NonEmpty(n.Description), q);
    }

    private static async Task<ObserveResult> FindAsync(IAccessibilityBackend a11y, RefTable refs, ObserveFind request, Deadline deadline, CancellationToken ct)
    {
        if (!refs.TryWindow(request.Window, out var window)) return UnknownRef(request.Window, "window");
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
        var tree = await ReadTreeAsync(a11y, window, MaxTreeNodes, deadline, ct).ConfigureAwait(false);
        var nodes = tree.Nodes;
        var limit = Math.Clamp(request.Limit, 1, MaxMatches);
        var matched = new List<ElementView>();
        var total = 0;
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (role is { } wantRole && node.Role.Role != wantRole) continue;
            if (state is { } wantState && !node.States.Present.Contains(wantState)) continue;
            if (request.Name is { Length: > 0 } name && !Contains(NonEmpty(node.Name), name)) continue;
            if (request.Text is { Length: > 0 } text && !Contains(NonEmpty(node.Name), text) && !Contains(ValueOf(node), text) && !Contains(NonEmpty(node.Description), text)) continue;
            // Refs only for what is returned: a wide search must not push out the refs the model holds.
            if (++total <= limit)
            {
                var parent = node.Parent is { } p && p >= 0 && p < nodes.Count ? refs.Element(nodes[p].Identity) : null;
                matched.Add(ElementOf(node, refs.Element(node.Identity), parent));
            }
        }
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
        foreach (var token in request.Properties ?? [])
        {
            if (!PropertyInfo.TryParse(token, out var p))
                return ObserveResult.Fail("invalid_argument", $"'{token}' is not a property.", "Properties: " + string.Join(", ", PropertyInfo.All.Select(PropertyInfo.Token)));
            properties.Add(p);
        }
        if (properties.Count == 0) properties.AddRange(DefaultProperties);
        var (element, failure) = await ResolveAsync(a11y, refs, request.Ref, deadline, ct).ConfigureAwait(false);
        if (failure is not null) return failure;
        var read = await a11y.ReadPropertiesAsync(element!, properties, deadline, ct).ConfigureAwait(false);
        var views = properties.Select(p => read.TryGetValue(p, out var e)
            ? new PropertyView(PropertyInfo.Token(p), Kind(e.Kind), e.IsKnown ? e.Value : null, e.Reason)
            : new PropertyView(PropertyInfo.Token(p), "unknown", null, "not read")).ToList();
        return new ObserveResult { Ok = true, Properties = views };
    }

    private static async Task<ObserveResult> TextAsync(IAccessibilityBackend a11y, RefTable refs, ObserveText request, Deadline deadline, CancellationToken ct)
    {
        var (element, failure) = await ResolveAsync(a11y, refs, request.Ref, deadline, ct).ConfigureAwait(false);
        if (failure is not null) return failure;
        var page = await TextOperations.ReadAsync(a11y, element!, Math.Max(0, request.Start), TextOperations.PageSize, deadline, ct).ConfigureAwait(false);
        if (page.IsKnown) return new ObserveResult { Ok = true, Text = new TextView(page.Value!.Text, page.Value.Start, page.Value.Total, page.Value.Next) };
        if (page.Reason == TextOperations.SecureReason)
            return ObserveResult.Fail("secure_text", "The element is a secure field; its text is never read.");
        return ObserveResult.Fail(page.IsAbsent ? "no_text" : "text_unknown", $"The element's text could not be read ({page.Reason}).",
            page.IsAbsent ? "The element has no text interface; read its value instead." : null);
    }

    private static async Task<ObserveResult> TableAsync(IAccessibilityBackend a11y, RefTable refs, ObserveTable request, Deadline deadline, CancellationToken ct)
    {
        if (!TableOperationInfo.TryParse(request.Operation, out var operation))
            return ObserveResult.Fail("invalid_argument", $"'{request.Operation}' is not a table operation.", "Operations: " + string.Join(", ", TableOperationInfo.All.Select(TableOperationInfo.Token)));
        if (operation == TableOperation.CellAt && (request.Row is not { } row || request.Column is not { } column))
            return ObserveResult.Fail("invalid_argument", "cell_at needs a row and a column (0-based).");
        if (request.Row is < 0 || request.Column is < 0) return ObserveResult.Fail("invalid_argument", "Rows and columns are 0-based and cannot be negative.");
        var (element, failure) = await ResolveAsync(a11y, refs, request.Ref, deadline, ct).ConfigureAwait(false);
        if (failure is not null) return failure;
        var cells = await a11y.ReadTableAsync(element!, operation, new TableCellAddress(request.Row ?? 0, request.Column ?? 0), deadline, ct).ConfigureAwait(false);
        return cells.IsKnown
            ? new ObserveResult { Ok = true, Cells = cells.Value }
            : ObserveResult.Fail(cells.IsAbsent ? "no_table" : "table_unknown", $"The table could not be read ({cells.Reason}).");
    }

    /// <summary>
    /// A wait that only reads: no input lock, safe to replay. Its own budget is the wait's timeout, not ObserveTimeout. A
    /// timeout is an answer ("not yet"), so the result is ok with satisfied false.
    /// </summary>
    private static async Task<ObserveResult> WaitAsync(IAccessibilityBackend a11y, RefTable refs, ObserveWait request, ActState? act, CancellationToken ct)
    {
        if (WaitEngine.Validate(request.Until, request.TimeoutMs, refs) is { } invalid) return new ObserveResult { Ok = false, Error = invalid };
        WindowId? window = null;
        if (request.Window is { } w)
        {
            if (!refs.TryWindow(w, out var id)) return UnknownRef(w, "window");
            window = id;
        }
        var feed = act is null ? null : await act.FeedAsync(ct).ConfigureAwait(false);
        var timeout = WaitEngine.Timeout(request.TimeoutMs);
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

    private static ValueTask<ObservedTree> ReadTreeAsync(IAccessibilityBackend a11y, WindowId window, int maxNodes, Deadline deadline, CancellationToken ct) =>
        a11y.ReadTreeAsync(window, new TreeQuery(MaxNodes: maxNodes, Properties: new HashSet<Property> { Property.Value }), deadline, ct);

    /// <summary>The live element behind a ref, or why there is none (never issued, aged out, or gone since it was seen).</summary>
    internal static async Task<(LiveElement? Element, ObserveResult? Failure)> ResolveAsync(IAccessibilityBackend a11y, RefTable refs, string reference, Deadline deadline, CancellationToken ct)
    {
        var found = refs.LookUp(reference, out var identity);
        if (found != RefLookup.Found) return (null, MissingRef(reference, found));
        var live = await a11y.ResolveAsync(identity, deadline, ct).ConfigureAwait(false);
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
        unknown.AddRange(n.States.Unknown.Select(s => "state:" + StateInfo.Token(s)).Order(StringComparer.Ordinal));
        return new ElementView(reference, RoleInfo.Token(n.Role.Role), NonEmpty(n.Name), ValueOf(n), NonEmpty(n.Description),
            n.States.Present.Select(StateInfo.Token).Order(StringComparer.Ordinal).ToList(),
            n.Bounds.IsKnown ? View(n.Bounds.Value) : null, parent, n.Depth, unknown.Count > 0 ? unknown : null);
    }

    /// <summary>One line per element, indented by depth: <c>e12 button "Save" [focused] = "value"</c>.</summary>
    internal static string Outline(IReadOnlyList<ElementView> elements) => string.Concat(OutlineLines(elements));

    private static IEnumerable<string> OutlineLines(IReadOnlyList<ElementView> elements)
    {
        var minDepth = elements.Count > 0 ? elements.Min(e => e.Depth) : 0;
        foreach (var e in elements) yield return new string(' ', 2 * (e.Depth - minDepth)) + Line(e) + "\n";
    }

    private static string Line(ElementView e)
    {
        var sb = new StringBuilder().Append(e.Ref).Append(' ').Append(e.Role);
        if (e.Name is { } name) sb.Append(" \"").Append(Clip(name)).Append('"');
        if (e.States.Count > 0) sb.Append(" [").Append(string.Join(", ", e.States)).Append(']');
        if (e.Value is { Length: > 0 } value && value != e.Name) sb.Append(" = \"").Append(Clip(value)).Append('"');
        if (e.Unknown is { Count: > 0 } unknown) sb.Append(" (unknown: ").Append(string.Join(", ", unknown)).Append(')');
        return sb.ToString();
    }

    private static ObserveResult UnknownRef(string? reference, string what) =>
        ObserveResult.Fail("unknown_ref", $"'{reference}' is not a {what} ref of this session.",
            what == "window" ? "Use a window ref from the windows action, e.g. \"w1\"." : "Use an element ref from a tree or find result, e.g. \"e12\".");

    private static ObserveResult MissingRef(string reference, RefLookup found) => found == RefLookup.Expired
        ? ObserveResult.Fail("stale_element", $"{reference} has expired: this session has seen many elements since.", "Observe again for a current ref.")
        : UnknownRef(reference, "element");

    private static string Key(ElementIdentity identity) => Seen.KeyOf(identity);

    private static string? ValueOf(ObservedNode n) => n.Properties.TryGetValue(Property.Value, out var v) && v.IsKnown ? v.Value : null;

    private static string? NonEmpty(Evidence<string> e) => e.IsKnown && !string.IsNullOrEmpty(e.Value) ? e.Value : null;

    private static bool Contains(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static string Clip(string s)
    {
        s = s.Replace('\n', ' ').Replace('\r', ' ');
        return TextUnits.CodePoints(s) <= OutlineText ? s : TextUnits.Slice(s, 0, OutlineText - 1) + "…";
    }

    private static string Kind(EvidenceKind kind) => kind switch
    {
        EvidenceKind.Known => "known",
        EvidenceKind.Absent => "absent",
        _ => "unknown",
    };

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
    string Role,
    string? Name,
    string? Value,
    string? Description,
    IReadOnlyList<string> States,
    IReadOnlyList<string>? Unknown,
    RectView? Bounds,
    int Depth)
{
    public static Seen Of(ObservedNode n, ElementIdentity? parent)
    {
        var v = ComputerObserver.ElementOf(n, "", null);
        return new Seen(KeyOf(n.Identity), n.Identity, parent, v.Role, v.Name, v.Value, v.Description, v.States, v.Unknown, v.Bounds, n.Depth);
    }

    /// <summary>The element as it would be shown under <paramref name="reference"/>, issuing nothing (to measure a line).</summary>
    public ElementView ViewAs(string reference) => new(reference, Role, Name, Value, Description, States, Bounds, null, Depth, Unknown);

    public ElementView View(RefTable refs) =>
        new(refs.Element(Identity), Role, Name, Value, Description, States, Bounds, ParentIdentity is { } p ? refs.Element(p) : null, Depth, Unknown);

    /// <summary>
    /// The same element showing the same thing: role, name, value, description, states, parent and what is unknown.
    /// Bounds and depth are left out: layout moves without the element changing.
    /// </summary>
    public bool SameAs(Seen other) =>
        Role == other.Role && Name == other.Name && Value == other.Value && Description == other.Description &&
        (ParentIdentity is null ? "" : KeyOf(ParentIdentity)) == (other.ParentIdentity is null ? "" : KeyOf(other.ParentIdentity)) &&
        States.SequenceEqual(other.States) && (Unknown ?? []).SequenceEqual(other.Unknown ?? []);

    public static string KeyOf(ElementIdentity identity) => identity.Key;
}
