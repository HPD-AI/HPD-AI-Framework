using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

// Search, the focused element and the menu bar (accessibility-vocabulary.yaml search, menus;
// window-vocabulary.yaml queries.focused_element).
public sealed partial class AtspiBackend
{
    /// <summary>
    /// A filtered walk (spec search.native.atspi): the toolkit's own search visits every descendant, a spreadsheet's billion
    /// cells included, with the app frozen until it is done.
    /// </summary>
    public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken cancellationToken = default) =>
        ElementSearchRunner.WalkAsync(this, window, search, deadline, cancellationToken);

    /// <summary>One element as an observed node, or null when it is gone.</summary>
    private async Task<ObservedNode?> NodeAsync(WindowId window, string bus, ObjectPath path, Role? parentRole, string index, IReadOnlySet<Property>? properties, Deadline d, CancellationToken ct)
    {
        var f = await AtspiNodeFacts.ReadAsync(_places, bus, path, parentRole, d, ct).ConfigureAwait(false);
        if (f.NativeRole is null) return null;
        var role = RoleResolver.Resolve(AccessibilityPlatform.Atspi, f);
        var states = StateResolver.Resolve(AccessibilityPlatform.Atspi, role.Role, f);
        var props = properties is { Count: > 0 } wanted ? await ReadPropertiesAsync(f, wanted, states.MayBeSecure, d, ct).ConfigureAwait(false) : NoProperties;
        return new ObservedNode(0, null, 0, role, states, f.Name, f.Description, f.Bounds, Identity(window, f, index), f.NativeRole, null, Detail(f, all: false), props);
    }

    private static bool TrySplit(string nativeId, out string bus, out ObjectPath path)
    {
        var sep = nativeId.IndexOf('|');
        bus = sep < 0 ? "" : nativeId[..sep];
        path = sep < 0 ? default : new ObjectPath(nativeId[(sep + 1)..]);
        return sep > 0;
    }

    // ---------------------------------------------------------------- menu bar

    public async ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default)
    {
        // The menu bar is a descendant of the window with role MENU_BAR (spec menus.bar.atspi); toolkits nest it in panels.
        var found = await FindAsync(window, new ElementSearch(Roles: new HashSet<Role> { Role.MenuBar }, Limit: 1), deadline, cancellationToken).ConfigureAwait(false);
        if (found.Matches.Count > 0) return Evidence<ObservedNode>.Known(found.Matches[0]);
        return found.Complete ? Evidence<ObservedNode>.Absent("the window has no menu bar") : Evidence<ObservedNode>.Unknown(found.IncompleteReason);
    }

    // ---------------------------------------------------------------- focus

    private readonly object _focusGate = new();
    private Task? _focusTracking;
    private (string Bus, string Path)? _lastFocused;
    /// <summary>What gained focus of late, the latest last: see <see cref="CursorTextAsync"/>.</summary>
    private readonly Queue<(string Bus, string Path)> _recentlyFocused = new();
    private const int Recent = 12;
    /// <summary>The descendant a container that manages its own (a sheet, a big list) last said is the active one.</summary>
    private (string Bus, string Path, string Child)? _lastActive;

    /// <summary>
    /// The focused element. AT-SPI has no "what has focus" query (window-vocabulary.yaml queries.focused_element): the last
    /// element a focus event named is kept from the connection on, and checked against its FOCUSED state before it is returned;
    /// with nothing tracked what the active window shows is searched for the FOCUSED state.
    /// </summary>
    public async ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        Task tracking;
        lock (_focusGate) tracking = _focusTracking ??= TrackFocusAsync(deadline);
        await tracking.WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);

        (string Bus, string Path)? tracked;
        lock (_focusGate) tracked = _lastFocused;
        // The keyboard is in a window accessibility does not know: what an accessible app last said is not the answer.
        var front = _frames?.Windows().FirstOrDefault(w => w.Active);
        if (front is not null && tracked is { } last
            && await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(last.Bus), deadline, cancellationToken).ConfigureAwait(false) is { IsKnown: true } owner
            && owner.Value != front.ProcessId) tracked = null;
        if (tracked is { } t && await FocusedNodeAsync(t.Bus, new ObjectPath(t.Path), deadline, cancellationToken).ConfigureAwait(false) is { } node)
            return Evidence<ObservedNode>.Known(await InnermostAsync(node, deadline, cancellationToken).ConfigureAwait(false));

        var windows = await ListWindowsAsync(deadline, cancellationToken).ConfigureAwait(false);
        var active = windows.Windows.Where(w => w.Focused.IsTrue()).ToList();
        if (active.Count == 0)
            return Evidence<ObservedNode>.Unknown(windows.Complete ? "no window is active" : "no window is known to be active (an app did not answer)");
        foreach (var w in active)
        {
            if (!TryDecodeWindow(w.Id, out _, out _, out var bus, out var path)) continue;
            if (bus == DisplayOnly) return Evidence<ObservedNode>.Known(DisplayNode(w));
            if (await FocusedUnderAsync(bus, new ObjectPath(path), deadline, cancellationToken).ConfigureAwait(false) is { } found
                && await NodeAsync(w.Id, found.Bus, found.Path, null, "", null, deadline, cancellationToken).ConfigureAwait(false) is { } focused)
                return Evidence<ObservedNode>.Known(await InnermostAsync(focused, deadline, cancellationToken).ConfigureAwait(false));
        }
        return Evidence<ObservedNode>.Unknown("nothing in the active window reports focus");
    }

    /// <summary>
    /// Where the keyboard is inside a container that says FOCUSED: toolkits mark the panel, the table in it and the editor over
    /// its cell all at once. The innermost holds it; for a table that manages its cells, its one selected cell, or else the one it
    /// last named as active: a sheet's cursor cell, or the end of the range being selected, counts as no selection.
    /// </summary>
    private async Task<ObservedNode> InnermostAsync(ObservedNode node, Deadline d, CancellationToken ct)
    {
        for (var level = 0; level < 16 && !RoleInfo.IsInteractive(node.Role.Role) && TrySplit(node.Identity.NativeId, out var bus, out var path); level++)
        {
            var a = new Accessible(_a11y, bus, path);
            var states = (await AtspiCall.Run(a.GetStateAsync, d, ct).ConfigureAwait(false)).Map(AtspiStates.Of);
            if (!states.IsKnown) break;
            (string Bus, ObjectPath Path)? inner;
            if (states.Value.Contains("MANAGES_DESCENDANTS"))
            {
                var selection = new Selection(_a11y, bus, path);
                var count = await AtspiCall.Run(selection.GetNSelectedChildrenAsync, d, ct).ConfigureAwait(false);
                var cell = count is { IsKnown: true, Value: 1 } ? await AtspiCall.Run(() => selection.GetSelectedChildAsync(0), d, ct).ConfigureAwait(false) : default;
                (string Bus, string Path, string Child)? active;
                lock (_focusGate) active = _lastActive;
                inner = cell.IsKnown && !IsNull(cell.Value) ? (cell.Value.Item1, cell.Value.Item2)
                    : active is { } named && (named.Bus, named.Path) == (bus, path.ToString()) ? (named.Bus, new ObjectPath(named.Child)) : null;
            }
            else inner = await FocusedUnderAsync(bus, path, d, ct).ConfigureAwait(false);
            if (inner is not { } i || await NodeAsync(node.Identity.Window, i.Bus, i.Path, node.Role.Role, "", null, d, ct).ConfigureAwait(false) is not { } next || next.Identity.Key == node.Identity.Key) break;
            node = next;
        }
        return node.Role.Role == Role.Document && TrySplit(node.Identity.NativeId, out var app, out _) && await CursorTextAsync(app, d, ct).ConfigureAwait(false) is { } text
            && await NodeAsync(node.Identity.Window, app, text, Role.Group, "", null, d, ct).ConfigureAwait(false) is { } cursor ? cursor : node;
    }

    /// <summary>
    /// The paragraph the cursor is in, where the app says only that its document has the keyboard. LibreOffice's slides do so
    /// once a panel beside the slide was used: the text is still being edited and takes the keys, but no longer says FOCUSED.
    /// It does keep its cursor, and the paragraphs without one answer -1. Looked for beside the paragraph that last had focus.
    /// </summary>
    private async Task<ObjectPath?> CursorTextAsync(string bus, Deadline d, CancellationToken ct)
    {
        const int Most = 100;
        (string Bus, string Path)[] recent;
        lock (_focusGate) recent = [.. _recentlyFocused.Reverse().Distinct()];
        foreach (var (_, last) in recent.Where(e => e.Bus == bus))
        {
            var a = new Accessible(_a11y, bus, new ObjectPath(last));
            if (!await ParagraphAsync(a).ConfigureAwait(false)) continue;
            var parent = await AtspiCall.Run(a.GetParentAsync, d, ct).ConfigureAwait(false);
            if (!parent.IsKnown || IsNull(parent.Value)) return null;
            var children = await AtspiCall.Run(new Accessible(_a11y, bus, parent.Value.Item2).GetChildrenAsync, d, ct).ConfigureAwait(false);
            if (!children.IsKnown) return null;
            foreach (var (_, path) in children.Value!.Take(Most).OrderByDescending(c => c.Item2.ToString() == last))
            {
                var caret = await AtspiCall.Run(new Text(_a11y, bus, path).GetCaretOffsetAsync, d, ct).ConfigureAwait(false);
                if (caret is { IsKnown: true, Value: >= 0 } && await ParagraphAsync(new Accessible(_a11y, bus, path)).ConfigureAwait(false)) return path;
            }
            return null;
        }
        return null;

        async Task<bool> ParagraphAsync(Accessible a) => await AtspiCall.Run(a.GetRoleAsync, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: var role } && AtspiNumbers.RoleName(role) == "PARAGRAPH";
    }

    /// <summary>
    /// The first element under a window that says FOCUSED, among those showing: closed menus and other pages cannot have the
    /// keyboard. A container that manages its descendants is asked itself, never its children, but for a text document.
    /// </summary>
    private async Task<(string Bus, ObjectPath Path)?> FocusedUnderAsync(string bus, ObjectPath window, Deadline d, CancellationToken ct)
    {
        (string, ObjectPath)? otherwise = null;
        var stack = new Stack<Look>([new(bus, window)]);
        for (var visited = 0; stack.Count > 0 && visited < 5000 && !d.Expired; visited++)
        {
            // The next elements are asked together and taken in the document's order.
            var ahead = InFlight;
            foreach (var next in stack)
            {
                if (ahead-- == 0) break;
                next.Reading ??= AtspiCall.Run(new Accessible(_a11y, next.Bus, next.Path).GetStateAsync, d, ct);
            }
            var look = stack.Pop();
            var (b, p) = (look.Bus, look.Path);
            var a = new Accessible(_a11y, b, p);
            var states = (await look.Reading!.ConfigureAwait(false)).Map(AtspiStates.Of);
            if (!states.IsKnown || (visited > 0 && !states.Value.Contains("SHOWING"))) continue;
            if (visited > 0 && states.Value.Contains("FOCUSED"))
            {
                // A Qt tab bar's current tab says FOCUSED whatever holds the keyboard, and so does a sheet whose cell is being
                // edited: anything else goes first.
                var role = await AtspiCall.Run(a.GetRoleAsync, d, ct).ConfigureAwait(false);
                if (!states.Value.Contains("MANAGES_DESCENDANTS") && (!role.IsKnown || AtspiNumbers.RoleName(role.Value) != "PAGE_TAB")) return (b, p);
                otherwise ??= (b, p);
            }
            // A text document manages its paragraphs too, and hands out only the ones on screen. After a jump to another page
            // LibreOffice Writer does not say that focus moved, though the paragraph says it has it.
            if (states.Value.Contains("MANAGES_DESCENDANTS")
                && (await AtspiCall.Run(a.GetRoleAsync, d, ct).ConfigureAwait(false) is not { IsKnown: true, Value: var kind } || AtspiNumbers.RoleName(kind) != "DOCUMENT_TEXT")) continue;
            var children = await AtspiCall.Run(a.GetChildrenAsync, d, ct).ConfigureAwait(false);
            if (!children.IsKnown) continue;
            for (var i = children.Value!.Length - 1; i >= 0; i--) stack.Push(new(children.Value[i].Item1, children.Value[i].Item2));
        }
        return otherwise;
    }

    /// <summary>An element of that search still to be looked at, and its states once they are asked for.</summary>
    private sealed record Look(string Bus, ObjectPath Path)
    {
        public Task<Evidence<uint[]>>? Reading { get; set; }
    }

    /// <summary>The element as a node in its window, when it still reports FOCUSED.</summary>
    private async Task<ObservedNode?> FocusedNodeAsync(string bus, ObjectPath path, Deadline d, CancellationToken ct)
    {
        var f = await AtspiNodeFacts.ReadAsync(_places, bus, path, null, d, ct).ConfigureAwait(false);
        if (f.NativeRole is null || !f.Has("FOCUSED")) return null;
        var window = await WindowOfAsync(bus, path, d, ct).ConfigureAwait(false);
        return window is { } w ? await NodeAsync(w, bus, path, null, "", null, d, ct).ConfigureAwait(false) : null;
    }

    /// <summary>The top-level window an element is in: its ancestor whose parent is the application.</summary>
    private async Task<WindowId?> WindowOfAsync(string bus, ObjectPath path, Deadline d, CancellationToken ct)
    {
        var pid = await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(bus), d, ct).ConfigureAwait(false);
        if (!pid.IsKnown) return null;
        var current = path;
        for (var i = 0; i < 64; i++)
        {
            var parent = await AtspiCall.Run(new Accessible(_a11y, bus, current).GetParentAsync, d, ct).ConfigureAwait(false);
            if (!parent.IsKnown) return null;
            var (_, parentPath) = parent.Value;
            if (parentPath.ToString() == RootPath)
                return EncodeWindow((int)pid.Value, ProcessStart((int)pid.Value), bus, current);
            if (parentPath.ToString() is "/" or "/org/a11y/atspi/null") return null;
            current = parentPath;
        }
        return null;
    }

    // Registers for focus events once, and keeps the last element that gained focus.
    private async Task TrackFocusAsync(Deadline deadline)
    {
        try
        {
            var registry = new Registry(_a11y, RegistryBus, RegistryPath);
            await AtspiCall.Run(async () => { await registry.RegisterEventAsync("object:state-changed:focused", [], "").ConfigureAwait(false); return true; }, deadline, default).ConfigureAwait(false);
            var rule = new MatchRule { Type = MessageType.Signal, Interface = "org.a11y.atspi.Event.Object", Member = "StateChanged", Arg0 = "focused" };
            _ = await _a11y.AddMatchAsync(rule,
                static (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    r.ReadString();          // detail: "focused"
                    var gained = r.ReadInt32(); // detail1: 1 gained, 0 lost
                    return (Sender: m.SenderAsString ?? "", Path: m.PathAsString ?? "", Gained: gained == 1);
                },
                (Notification<(string Sender, string Path, bool Gained)> n) =>
                {
                    if (!n.HasValue || !n.Value.Gained || n.Value.Sender.Length == 0) return;
                    lock (_focusGate)
                    {
                        _lastFocused = (n.Value.Sender, n.Value.Path);
                        if (_recentlyFocused.Count == Recent) _recentlyFocused.Dequeue();
                        _recentlyFocused.Enqueue(_lastFocused.Value);
                    }
                },
                emitOnCapturedContext: false, ObserverFlags.None).AsTask().WaitAsync(deadline.Remaining).ConfigureAwait(false);

            await AtspiCall.Run(async () => { await registry.RegisterEventAsync("object:active-descendant-changed", [], "").ConfigureAwait(false); return true; }, deadline, default).ConfigureAwait(false);
            _ = await _a11y.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Interface = "org.a11y.atspi.Event.Object", Member = "ActiveDescendantChanged" },
                static (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    r.ReadString(); // detail
                    r.ReadInt32();  // the child's index, which overflows in a sheet
                    r.ReadInt32();
                    var child = r.ReadVariantValue();
                    return (Sender: m.SenderAsString ?? "", Path: m.PathAsString ?? "",
                        Child: child.Type == VariantValueType.Struct && child.Count == 2 ? child.GetItem(1).GetObjectPathAsString() : "");
                },
                (Notification<(string Sender, string Path, string Child)> n) =>
                {
                    if (!n.HasValue || n.Value.Child.Length == 0) return;
                    lock (_focusGate) _lastActive = n.Value;
                },
                emitOnCapturedContext: false, ObserverFlags.None).AsTask().WaitAsync(deadline.Remaining).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or DBusErrorReplyException or DBusConnectionClosedException or OperationCanceledException)
        {
            // Without tracking the search answers; a later call does not retry the registration.
        }
    }
}
