using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

// Search, the focused element and the menu bar (accessibility-vocabulary.yaml search, menus;
// window-vocabulary.yaml queries.focused_element).
internal sealed partial class AtspiBackend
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
    /// <summary>What a FOCUSED state last named, and what a focus signal last named: a field in a toolbar may send only that one.</summary>
    private (string Bus, string Path)? _lastFocused, _lastAnnounced;
    private bool _announcedLast;
    /// <summary>What gained focus of late, the latest last: see <see cref="CursorTextAsync"/>.</summary>
    private readonly Queue<(string Bus, string Path)> _recentlyFocused = new();
    private const int Recent = 12;
    /// <summary>The descendant a container that manages its own (a sheet, a big list) last said is the active one.</summary>
    private (string Bus, string Path, string Child)? _lastActive;

    /// <summary>
    /// The focused element. AT-SPI has no "what has focus" query (window-vocabulary.yaml queries.focused_element): the last
    /// element a focus event (spec events.kinds.focus_changed) named is kept from the connection on, and checked against its FOCUSED state before it is returned;
    /// with nothing tracked what the active window shows is searched for the FOCUSED state.
    /// </summary>
    public async ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        Task tracking;
        lock (_focusGate) tracking = _focusTracking ??= TrackFocusAsync(deadline);
        await tracking.WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);

        ((string Bus, string Path)? At, bool Announced)[] tracked;
        lock (_focusGate) tracked = _announcedLast ? [(_lastAnnounced, true), (_lastFocused, false)] : [(_lastFocused, false), (_lastAnnounced, true)];
        var front = _frames?.Windows().FirstOrDefault(w => w.Active);
        foreach (var (at, announced) in tracked)
        {
            if (at is not { } t) continue;
            // The keyboard is in a window accessibility does not know: what an accessible app last said is not the answer.
            if (front is not null && await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(t.Bus), deadline, cancellationToken).ConfigureAwait(false) is { IsKnown: true } owner
                && owner.Value != front.ProcessId) continue;
            if (!await AnswersAsync(t.Bus, deadline, cancellationToken).ConfigureAwait(false)) continue;
            if (await FocusedNodeAsync(t.Bus, new ObjectPath(t.Path), deadline, cancellationToken).ConfigureAwait(false) is not { } node) continue;
            // The signal is also sent for the panels around: only a control that takes input is meant by it.
            if (announced && !RoleInfo.IsInteractive(node.Role.Role)) continue;
            return Evidence<ObservedNode>.Known(await InnermostAsync(await EditedAsync(node, deadline, cancellationToken).ConfigureAwait(false), deadline, cancellationToken).ConfigureAwait(false));
        }

        var windows = await ListWindowsAsync(deadline, cancellationToken).ConfigureAwait(false);
        var active = windows.Windows.Where(w => w.Focused.IsTrue()).ToList();
        if (active.Count == 0)
            return Evidence<ObservedNode>.Unknown(windows.Complete ? "no window is active" : "no window is known to be active (an app did not answer)");
        foreach (var w in active)
        {
            if (!TryDecodeWindow(w.Id, out _, out _, out var bus, out var path)) continue;
            if (bus == DisplayOnly || w.Silent) return Evidence<ObservedNode>.Known(DisplayNode(w));
            if (await FocusedUnderAsync(bus, new ObjectPath(path), deadline, cancellationToken).ConfigureAwait(false) is { } found
                && await NodeAsync(w.Id, found.Bus, found.Path, null, "", null, deadline, cancellationToken).ConfigureAwait(false) is { } focused)
                return Evidence<ObservedNode>.Known(await InnermostAsync(focused, deadline, cancellationToken).ConfigureAwait(false));
        }
        return Evidence<ObservedNode>.Unknown("nothing in the active window reports focus");
    }

    /// <summary>
    /// Where the keyboard is inside a container that says FOCUSED: toolkits mark the panel, the table in it and the editor over
    /// its cell all at once. The innermost holds it; for a table that manages its cells, its one selected cell, or else the one it
    /// last named as active: a sheet's cursor cell, or the end of the range being selected, counts as no selection. Of several
    /// selected ones that do not hold the one last named, the first.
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
                // Several are selected, and the one named is none of them: it was left by a jump (a range typed into the box for it).
                if (count is { IsKnown: true, Value: > 1 }
                    && !(inner is { } last && (await AtspiCall.Run(new Accessible(_a11y, last.Bus, last.Path).GetStateAsync, d, ct).ConfigureAwait(false)).Map(AtspiStates.Of) is { IsKnown: true, Value: var of } && of.Contains("SELECTED"))
                    && await AtspiCall.Run(() => selection.GetSelectedChildAsync(0), d, ct).ConfigureAwait(false) is { IsKnown: true } first && !IsNull(first.Value))
                    inner = (first.Value.Item1, first.Value.Item2);
            }
            else inner = await FocusedUnderAsync(bus, path, d, ct, inFocused: states.Value.Contains("FOCUSED")).ConfigureAwait(false);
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
    /// <param name="inFocused">The search starts at an element that says FOCUSED itself, as the document around a table does.</param>
    private async Task<(string Bus, ObjectPath Path)?> FocusedUnderAsync(string bus, ObjectPath window, Deadline d, CancellationToken ct, bool inFocused = false)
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
                if (role.IsKnown && AtspiNumbers.RoleName(role.Value) == "PARAGRAPH" && !await IsEditedAsync(b, p, d, ct).ConfigureAwait(false)) continue;
                if (inFocused && role.IsKnown && AtspiNumbers.RoleName(role.Value) == "TABLE_CELL" && !states.Value.Contains("SELECTED") && !await CellIsEditedAsync(b, p, d, ct).ConfigureAwait(false)) continue;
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

    /// <summary>Whether a paragraph has the cursor. One whose cursor cannot be read is taken to: only -1 says that it has none.</summary>
    private async Task<bool> IsEditedAsync(string bus, ObjectPath path, Deadline d, CancellationToken ct) =>
        await AtspiCall.Run(new Text(_a11y, bus, path).GetCaretOffsetAsync, d, ct).ConfigureAwait(false) is not { IsKnown: true, Value: < 0 };

    /// <summary>
    /// Whether a paragraph in a table's cell has the cursor. LibreOffice's slides say FOCUSED of the first cell of a table nobody
    /// used, and of every cell that was edited. A cell without paragraphs is taken at its word.
    /// </summary>
    private async Task<bool> CellIsEditedAsync(string bus, ObjectPath cell, Deadline d, CancellationToken ct)
    {
        const int Most = 20;
        var children = await AtspiCall.Run(new Accessible(_a11y, bus, cell).GetChildrenAsync, d, ct).ConfigureAwait(false);
        if (!children.IsKnown) return true;
        var paragraphs = 0;
        foreach (var (b, p) in children.Value!.Take(Most))
        {
            if (await AtspiCall.Run(new Accessible(_a11y, b, p).GetRoleAsync, d, ct).ConfigureAwait(false) is not { IsKnown: true, Value: var role } || AtspiNumbers.RoleName(role) != "PARAGRAPH") continue;
            paragraphs++;
            if (await IsEditedAsync(b, p, d, ct).ConfigureAwait(false)) return true;
        }
        return paragraphs == 0;
    }

    /// <summary>
    /// The object around a paragraph or a table's cell whose editing ended: LibreOffice's slides leave FOCUSED on every paragraph that was edited,
    /// but only the one being edited has a cursor. The object around it, a table or a box, is selected then and has the keyboard;
    /// with none selected the document has it.
    /// </summary>
    private async Task<ObservedNode> EditedAsync(ObservedNode node, Deadline d, CancellationToken ct)
    {
        const int Around = 4;
        if (node.NativeRole is not ("PARAGRAPH" or "TABLE_CELL") || !TrySplit(node.Identity.NativeId, out var bus, out var path)) return node;
        if (node.NativeRole == "PARAGRAPH" ? await IsEditedAsync(bus, path, d, ct).ConfigureAwait(false)
            : node.States.Present.Contains(State.Selected) || await CellIsEditedAsync(bus, path, d, ct).ConfigureAwait(false)) return node;
        ObjectPath? document = null;
        for (var i = 0; i < Around; i++)
        {
            var parent = await AtspiCall.Run(new Accessible(_a11y, bus, path).GetParentAsync, d, ct).ConfigureAwait(false);
            if (!parent.IsKnown || IsNull(parent.Value)) break;
            path = parent.Value.Item2;
            var states = (await AtspiCall.Run(new Accessible(_a11y, bus, path).GetStateAsync, d, ct).ConfigureAwait(false)).Map(AtspiStates.Of);
            if (!states.IsKnown) break;
            if (states.Value.Contains("SELECTED"))
                return await NodeAsync(node.Identity.Window, bus, path, null, "", null, d, ct).ConfigureAwait(false) ?? node;
            if (document is null && states.Value.Contains("FOCUSED")) document = path;
        }
        return document is { } around ? await NodeAsync(node.Identity.Window, bus, around, null, "", null, d, ct).ConfigureAwait(false) ?? node : node;
    }

    /// <summary>The element as a node in its window, when it still reports FOCUSED.</summary>
    private async Task<ObservedNode?> FocusedNodeAsync(string bus, ObjectPath path, Deadline d, CancellationToken ct)
    {
        var f = await AtspiNodeFacts.ReadAsync(_places, bus, path, null, d, ct).ConfigureAwait(false);
        if (f.NativeRole is null || !f.Has("FOCUSED")) return null;
        var window = await WindowOfAsync(bus, path, d, ct).ConfigureAwait(false);
        return window is { } w ? await NodeAsync(w, bus, path, null, "", null, d, ct).ConfigureAwait(false) : null;
    }

    /// <summary>
    /// The top-level window an element is in: its ancestor that the application lists. LibreOffice makes two objects of a
    /// window, and the elements lead up to the one it does not list, the window without its menu bar: the listed one is then the
    /// only one with its role and title. Where they are decides only between several: until the pointer was in the window they
    /// may be some pixels off.
    /// </summary>
    private async Task<WindowId?> WindowOfAsync(string bus, ObjectPath path, Deadline d, CancellationToken ct)
    {
        var pid = await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(bus), d, ct).ConfigureAwait(false);
        var tops = await AtspiCall.Run(new Accessible(_a11y, bus, RootPath).GetChildrenAsync, d, ct).ConfigureAwait(false);
        if (!pid.IsKnown || !tops.IsKnown) return null;
        var listed = tops.Value!.Where(t => t.Item1 == bus).Select(t => t.Item2).ToList();
        var current = path;
        for (var i = 0; i < 64; i++)
        {
            if (listed.Any(t => t.ToString() == current.ToString())) return Window(current);
            var parent = await AtspiCall.Run(new Accessible(_a11y, bus, current).GetParentAsync, d, ct).ConfigureAwait(false);
            if (!parent.IsKnown || parent.Value.Item2.ToString() == RootPath) return null;
            if (IsNull(parent.Value)) break;
            current = parent.Value.Item2;
        }
        var top = await LookAsync(current).ConfigureAwait(false);
        if (top is not { } own) return null;
        var looks = await Task.WhenAll(listed.Select(LookAsync)).ConfigureAwait(false);
        var alike = listed.Where((_, i) => looks[i] is { } l && (l.Role, l.Title) == (own.Role, own.Title)).ToList();
        if (alike.Count > 1) alike = [.. alike.Where(t => looks[listed.IndexOf(t)] is { } l && Within(own.Bounds, l.Bounds))];
        return alike.Count == 1 ? Window(alike[0]) : null;

        WindowId Window(ObjectPath found) => EncodeWindow((int)pid.Value, ProcessStart((int)pid.Value), bus, found);

        static bool Within(Rect a, Rect b) => a.X >= b.X && a.Y >= b.Y && a.X + a.Width <= b.X + b.Width && a.Y + a.Height <= b.Y + b.Height;

        async Task<(string Role, string Title, Rect Bounds)?> LookAsync(ObjectPath window)
        {
            var f = await AtspiNodeFacts.ReadAsync(_places, bus, window, null, d, ct).ConfigureAwait(false);
            return f is { NativeRole: { } role, Name: { IsKnown: true, Value: { } name }, Bounds.IsKnown: true } ? (role, name, f.Bounds.Value) : null;
        }
    }

    // Registers for focus events once, and keeps the last element that gained focus.
    private async Task TrackFocusAsync(Deadline deadline)
    {
        try
        {
            var registry = new Registry(_a11y, RegistryBus, RegistryPath);
            foreach (var native in EventInfo.Sources(AccessibilityPlatform.Atspi, EventKind.FocusChanged).Where(e => e.Mechanism == EventMechanism.AtspiSignal).SelectMany(e => e.Names))
            {
                if (EventInfo.AtspiSignal(native) is not { } signal) continue;
                // A state's signal says which state in its first argument: only this one is asked for.
                var state = signal.Member == "StateChanged" ? "focused" : null;
                await AtspiCall.Run(async () => { await registry.RegisterEventAsync(state is null ? signal.Registration : $"{signal.Registration}:{state}", [], "").ConfigureAwait(false); return true; }, deadline, default).ConfigureAwait(false);
                var rule = new MatchRule { Type = MessageType.Signal, Interface = signal.Interface, Member = signal.Member, Arg0 = state };
                _ = await _a11y.AddMatchAsync(rule,
                    (Message m, object? _) =>
                    {
                        var r = m.GetBodyReader();
                        r.ReadString();          // detail: the state
                        var on = r.ReadInt32();  // detail1: 1 gained, 0 lost; a focus signal is only sent for a gain and has no use for it
                        return (Sender: m.SenderAsString ?? "", Path: m.PathAsString ?? "", Gained: state is null || on == 1);
                    },
                    (Notification<(string Sender, string Path, bool Gained)> n) =>
                    {
                        if (!n.HasValue || !n.Value.Gained || n.Value.Sender.Length == 0) return;
                        lock (_focusGate)
                        {
                            _announcedLast = state is null;
                            if (state is null) { _lastAnnounced = (n.Value.Sender, n.Value.Path); return; }
                            _lastFocused = (n.Value.Sender, n.Value.Path);
                            if (_recentlyFocused.Count == Recent) _recentlyFocused.Dequeue();
                            _recentlyFocused.Enqueue(_lastFocused.Value);
                        }
                    },
                    emitOnCapturedContext: false, ObserverFlags.None).AsTask().WaitAsync(deadline.Remaining).ConfigureAwait(false);
            }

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
