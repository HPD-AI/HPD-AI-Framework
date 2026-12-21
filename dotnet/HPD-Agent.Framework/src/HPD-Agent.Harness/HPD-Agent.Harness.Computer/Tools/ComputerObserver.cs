using System.Globalization;
using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>How much an observation may read and for how long.</summary>
/// <param name="Timeout">The budget of one Observe call.</param>
/// <param name="TreeMaxNodes">Elements a tree action reads when the call does not say.</param>
internal sealed record ObserveOptions(TimeSpan Timeout, int TreeMaxNodes);

/// <summary>
/// The Observe actions over one desktop's accessibility backend: reads only, refs from the session's table, and every
/// read's evidence kept (an unread value is listed as unknown, never shown as empty).
/// </summary>
internal static class ComputerObserver
{
    public const int MaxTreeNodes = 2000, MaxMatches = 100, OutlineText = 80;

    /// <summary>The properties a read action returns when it names none.</summary>
    public static readonly Property[] DefaultProperties = [Property.Name, Property.Value, Property.Description, Property.Bounds];

    public static async Task<ObserveResult> RunAsync(IAccessibilityBackend? a11y, RefTable refs, ObserveRequest request, ObserveOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(refs);
        ArgumentNullException.ThrowIfNull(request);
        if (a11y is null)
            return ObserveResult.Fail("no_accessibility", "The desktop's helper offers no accessibility backend.",
                "The helper could not reach the desktop's accessibility service (its permission, or the accessibility bus).");
        var deadline = Deadline.After(options.Timeout);
        return request switch
        {
            ObserveWindows => await WindowsAsync(a11y, refs, deadline, ct).ConfigureAwait(false),
            ObserveTree tree => await TreeAsync(a11y, refs, tree, options, deadline, ct).ConfigureAwait(false),
            ObserveFind find => await FindAsync(a11y, refs, find, deadline, ct).ConfigureAwait(false),
            ObserveRead read => await ReadAsync(a11y, refs, read, deadline, ct).ConfigureAwait(false),
            ObserveText text => await TextAsync(a11y, refs, text, deadline, ct).ConfigureAwait(false),
            ObserveTable table => await TableAsync(a11y, refs, table, deadline, ct).ConfigureAwait(false),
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

    private static async Task<ObserveResult> TreeAsync(IAccessibilityBackend a11y, RefTable refs, ObserveTree request, ObserveOptions options, Deadline deadline, CancellationToken ct)
    {
        if (!refs.TryWindow(request.Window, out var window)) return UnknownRef(request.Window, "window");
        var max = Math.Clamp(request.MaxNodes ?? options.TreeMaxNodes, 1, MaxTreeNodes);
        var tree = await ReadTreeAsync(a11y, window, max, deadline, ct).ConfigureAwait(false);
        var elements = Elements(tree, refs);
        return new ObserveResult
        {
            Ok = true,
            Tree = new TreeView
            {
                Window = request.Window,
                Complete = tree.Complete,
                IncompleteReason = tree.IncompleteReason,
                Count = elements.Count,
                Outline = Outline(elements),
                Elements = elements,
            },
        };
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
        var limit = Math.Clamp(request.Limit, 1, MaxMatches);
        var matched = new List<ElementView>();
        var total = 0;
        foreach (var (node, view) in tree.Nodes.Zip(Elements(tree, refs)))
        {
            if (role is { } wantRole && node.Role.Role != wantRole) continue;
            if (state is { } wantState && !node.States.Present.Contains(wantState)) continue;
            if (request.Name is { Length: > 0 } name && !Contains(view.Name, name)) continue;
            if (request.Text is { Length: > 0 } text && !Contains(view.Name, text) && !Contains(view.Value, text) && !Contains(view.Description, text)) continue;
            if (++total <= limit) matched.Add(view);
        }
        return new ObserveResult
        {
            Ok = true,
            Matches = matched,
            Total = total,
            Complete = tree.Complete,
            Issues = tree.Complete ? null : [$"the tree was cut short ({tree.IncompleteReason}); elements past it were not searched"],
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
        var (element, failure) = await ResolveAsync(a11y, refs, request.Ref, deadline, ct).ConfigureAwait(false);
        if (failure is not null) return failure;
        var cells = await a11y.ReadTableAsync(element!, operation, new TableCellAddress(request.Row, request.Column), deadline, ct).ConfigureAwait(false);
        return cells.IsKnown
            ? new ObserveResult { Ok = true, Cells = cells.Value }
            : ObserveResult.Fail(cells.IsAbsent ? "no_table" : "table_unknown", $"The table could not be read ({cells.Reason}).");
    }

    private static ValueTask<ObservedTree> ReadTreeAsync(IAccessibilityBackend a11y, WindowId window, int maxNodes, Deadline deadline, CancellationToken ct) =>
        a11y.ReadTreeAsync(window, new TreeQuery(MaxNodes: maxNodes, Properties: new HashSet<Property> { Property.Value }), deadline, ct);

    /// <summary>The live element behind a ref, or why there is none (unknown ref, or stale: gone since it was seen).</summary>
    internal static async Task<(LiveElement? Element, ObserveResult? Failure)> ResolveAsync(IAccessibilityBackend a11y, RefTable refs, string reference, Deadline deadline, CancellationToken ct)
    {
        if (!refs.TryElement(reference, out var identity)) return (null, UnknownRef(reference, "element"));
        var live = await a11y.ResolveAsync(identity, deadline, ct).ConfigureAwait(false);
        return live.IsKnown
            ? (live.Value, null)
            : (null, ObserveResult.Fail("stale_element", $"{reference} could not be found again ({live.Reason}).", "The element is gone or changed since it was observed; observe again."));
    }

    internal static List<ElementView> Elements(ObservedTree tree, RefTable refs)
    {
        var ids = tree.Nodes.Select(n => refs.Element(n.Identity)).ToArray();
        var views = new List<ElementView>(tree.Nodes.Count);
        for (var i = 0; i < tree.Nodes.Count; i++)
        {
            var n = tree.Nodes[i];
            var unknown = new List<string>();
            if (n.Name.IsUnknown) unknown.Add("name");
            if (n.Description.IsUnknown) unknown.Add("description");
            if (n.Bounds.IsUnknown) unknown.Add("bounds");
            string? value = null;
            if (n.Properties.TryGetValue(Property.Value, out var v))
            {
                if (v.IsKnown) value = v.Value;
                else if (v.IsUnknown) unknown.Add("value");
            }
            unknown.AddRange(n.States.Unknown.Select(s => "state:" + StateInfo.Token(s)).Order(StringComparer.Ordinal));
            var parent = n.Parent is { } p && p >= 0 && p < ids.Length ? ids[p] : null;
            views.Add(new ElementView(ids[i], RoleInfo.Token(n.Role.Role), NonEmpty(n.Name), value, NonEmpty(n.Description),
                n.States.Present.Select(StateInfo.Token).Order(StringComparer.Ordinal).ToList(),
                n.Bounds.IsKnown ? View(n.Bounds.Value) : null, parent, n.Depth, unknown.Count > 0 ? unknown : null));
        }
        return views;
    }

    /// <summary>One line per element, indented by depth: <c>e12 button "Save" [focused] = "value"</c>.</summary>
    internal static string Outline(IReadOnlyList<ElementView> elements)
    {
        var minDepth = elements.Count > 0 ? elements.Min(e => e.Depth) : 0;
        var sb = new StringBuilder();
        foreach (var e in elements)
        {
            sb.Append(' ', 2 * (e.Depth - minDepth)).Append(e.Ref).Append(' ').Append(e.Role);
            if (e.Name is { } name) sb.Append(" \"").Append(Clip(name)).Append('"');
            if (e.States.Count > 0) sb.Append(" [").Append(string.Join(", ", e.States)).Append(']');
            if (e.Value is { Length: > 0 } value && value != e.Name) sb.Append(" = \"").Append(Clip(value)).Append('"');
            if (e.Unknown is { Count: > 0 } unknown) sb.Append(" (unknown: ").Append(string.Join(", ", unknown)).Append(')');
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static ObserveResult UnknownRef(string? reference, string what) =>
        ObserveResult.Fail("unknown_ref", $"'{reference}' is not a {what} ref of this session.",
            what == "window" ? "Use a window ref from the windows action, e.g. \"w1\"." : "Use an element ref from a tree or find result, e.g. \"e12\".");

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
