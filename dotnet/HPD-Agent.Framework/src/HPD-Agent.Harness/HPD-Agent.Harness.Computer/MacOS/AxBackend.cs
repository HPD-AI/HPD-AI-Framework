using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>An AX element resolved live, immediately before acting on it.</summary>
[SupportedOSPlatform("macos")]
internal sealed class AxElement : LiveElement
{
    internal AxElement(ElementIdentity identity, AxNodeFacts facts, RoleResolution role, CFRef window, Evidence<Rect> windowBounds) : base(identity)
    {
        Facts = facts;
        Role = role;
        Window = window;
        WindowBounds = windowBounds;
    }

    internal AxNodeFacts Facts { get; }
    internal CFRef Window { get; }
    internal Evidence<Rect> WindowBounds { get; }
    public RoleResolution Role { get; }
}

/// <summary>
/// The macOS Accessibility (AX) backend. Roles and states come from the generated vocabulary
/// through <see cref="RoleResolver"/> and <see cref="StateResolver"/>; actions follow the generated
/// AX route ladders (child steps included) and are verified by the shared <see cref="Readback"/>;
/// properties come through <see cref="PropertyResolver"/>; events through AXObserver. Every call is
/// bounded by the caller's <see cref="Deadline"/> and by a per-application AX messaging timeout.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed partial class AxBackend : IAccessibilityBackend, IAccessibilityEvents
{
    private AxBackend() { }

    public AccessibilityPlatform Platform => AccessibilityPlatform.Ax;

    public BackendCapabilities Capabilities { get; } = new(
        NativeActionRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Ax && r.Steps.Length > 0).Select(r => r.Action)
            .Concat([AccessibleAction.Check, AccessibleAction.Uncheck]).ToHashSet(),
        new HashSet<string> { "read back after every action", "process generation checked before every action", "AX messaging timeout 2 s" });

    /// <summary>
    /// Opens the backend. AX answers nothing without the Accessibility (TCC) permission, so a process
    /// without it is refused here, with the reason, instead of reading empty trees later.
    /// </summary>
    public static AxBackend Connect()
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("The AX backend needs macOS.");
        if (AX.AXIsProcessTrusted() == 0)
            throw new InvalidOperationException($"{RefusalInfo.Token(RefusalCode.PermissionMissing)}: this process has no Accessibility permission (System Settings > Privacy & Security > Accessibility).");
        return new AxBackend();
    }

    internal static CFRef App(int pid) => CFRef.Own(AX.AXUIElementCreateApplication(pid));

    // ---------------------------------------------------------------- windows

    /// <summary>How many menus of a process are on screen: windows at the spec's menus.close layer. Unknown when the window list cannot be read.</summary>
    internal static Evidence<int> MenuWindows(int pid) => MenuFrames(pid).Map(f => f.Count);

    private static Evidence<List<Rect>> MenuFrames(int pid)
    {
        var info = CG.CGWindowListCopyWindowInfo(CG.OnScreenOnly | CG.ExcludeDesktopElements, 0);
        if (info == 0) return Evidence<List<Rect>>.Unknown("the window list could not be read");
        using var list = CFRef.Own(info);
        var owner = pid.ToString(CultureInfo.InvariantCulture);
        var menuLayer = NativeMenus.OpenLayer(AccessibilityPlatform.Ax)?.ToString(CultureInfo.InvariantCulture);
        var menus = new List<Rect>();
        var n = CF.CFArrayGetCount(info);
        for (nint i = 0; i < n; i++)
        {
            var dict = CF.CFArrayGetValueAtIndex(info, i);
            if (AxCall.Render(CF.CFDictionaryGetValue(dict, CF.Str("kCGWindowLayer"))) is { IsKnown: true } layer && layer.Value == menuLayer
                && AxCall.Render(CF.CFDictionaryGetValue(dict, CF.Str("kCGWindowOwnerPID"))) is { IsKnown: true } p && p.Value == owner) menus.Add(AxCaptureBackend.Frame(dict) ?? new Rect(0, 0, 0, 0));
        }
        return Evidence<List<Rect>>.Known(menus);
    }

    /// <summary>The outermost open menu of an app, found where its window is on screen: a browser's open dropdown is nowhere in the page.</summary>
    private static unsafe CFRef? MenuOnScreen(int pid)
    {
        if (MenuFrames(pid) is not { IsKnown: true, Value: var frames }) return null;
        using var app = App(pid);
        foreach (var f in frames)
        {
            nint hit;
            if (AX.AXUIElementCopyElementAtPosition(app.Ptr, (float)(f.X + f.Width / 2), (float)(f.Y + f.Height / 2), &hit) != AXError.Success || hit == 0) continue;
            CFRef? menu = null;
            var at = CFRef.Own(hit);
            for (var up = 0; up < 20; up++)
            {
                if (AxCall.CopyText(at.Ptr, "AXRole") is { IsKnown: true, Value: "AXMenu" }) menu = at;
                if (AxCall.Copy(at.Ptr, "AXParent") is not { IsKnown: true } parent) break;
                at = parent.Value!;
            }
            if (menu is not null) return menu;
        }
        return null;
    }

    /// <summary>Process ids that own an on-screen window in the normal layer (CGWindowList).</summary>
    internal static List<int> WindowOwners()
    {
        var pids = WindowOwners(CG.OnScreenOnly);
        // An app with every window minimized or hidden has none on screen. So have the many processes that keep a window
        // never shown: only an app in the Dock (activation policy regular, 0) is asked for its windows.
        var pool = ObjC.PoolPush();
        try
        {
            foreach (var pid in WindowOwners(0))
                if (!pids.Contains(pid) && ObjC.Send(ObjC.Class("NSRunningApplication"), "runningApplicationWithProcessIdentifier:", pid) is var app && app != 0 && ObjC.Send(app, "activationPolicy") == 0)
                    pids.Add(pid);
        }
        finally { ObjC.PoolPop(pool); }
        return pids;
    }

    private static List<int> WindowOwners(uint option)
    {
        var pids = new List<int>();
        var info = CG.CGWindowListCopyWindowInfo(option | CG.ExcludeDesktopElements, 0);
        if (info == 0) return pids;
        try
        {
            var n = CF.CFArrayGetCount(info);
            for (nint i = 0; i < n; i++)
            {
                var dict = CF.CFArrayGetValueAtIndex(info, i);
                var layer = AxCall.Render(CF.CFDictionaryGetValue(dict, CF.Str("kCGWindowLayer")));
                if (!layer.IsKnown || layer.Value != "0") continue;
                var owner = AxCall.Render(CF.CFDictionaryGetValue(dict, CF.Str("kCGWindowOwnerPID")));
                if (owner.IsKnown && int.TryParse(owner.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && !pids.Contains(pid)) pids.Add(pid);
            }
        }
        finally { CF.CFRelease(info); }
        return pids;
    }

    internal static Evidence<List<CFRef>> Windows(CFRef app) => AxCall.Items(app.Ptr, "AXWindows", missingIsEmpty: true);

    /// <summary>How many apps are asked for their windows at the same time.</summary>
    private const int AppsAtOnce = 8;

    public async ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        var owners = await AxCall.Run(() => Evidence<List<int>>.Known(WindowOwners()), deadline, cancellationToken).ConfigureAwait(false);
        if (!owners.IsKnown) return new WindowInventory([], false, [$"window server: {owners}"]);
        var pids = owners.Value!;
        var found = new (List<WindowInfo> Windows, string? Issue)[pids.Count];
        await Parallel.ForAsync(0, pids.Count, new ParallelOptions { MaxDegreeOfParallelism = AppsAtOnce, CancellationToken = cancellationToken },
            async (i, ct) => found[i] = await WindowsOfAsync(pids[i], deadline, ct).ConfigureAwait(false)).ConfigureAwait(false);
        var issues = found.Select(f => f.Issue).OfType<string>().ToList();
        return new WindowInventory([.. found.SelectMany(f => f.Windows)], issues.Count == 0, issues);
    }

    internal static async Task<(List<WindowInfo> Windows, string? Issue)> WindowsOfAsync(int pid, Deadline deadline, CancellationToken cancellationToken)
    {
        var read = await AxCall.Run(() =>
        {
            using var app = App(pid);
            var ws = Windows(app);
            if (!ws.IsKnown) return Evidence<List<(AxNodeFacts Facts, Evidence<bool> InFront)>>.Unknown(ws.Reason);
            return Evidence<List<(AxNodeFacts Facts, Evidence<bool> InFront)>>.Known(ws.Value!.ConvertAll(w => (AxNodeFacts.ReadWindow(w), AppKitWindowSystem.Foreground(pid, w))));
        }, deadline, cancellationToken).ConfigureAwait(false);
        if (!read.IsKnown) return ([], $"pid {pid.ToString(CultureInfo.InvariantCulture)}: {read}");
        if (read.Value!.Count == 0) return ([], null);
        var start = LibC.ProcessStart(pid);
        _ = WebContent.Ask(pid, start); // so its page is there when a window is read
        // The running application's name: the application element's title (window-vocabulary.yaml queries.window_app.macos).
        var app = await AxCall.Run(() => { using var a = App(pid); return AxCall.CopyText(a.Ptr, "AXTitle"); }, deadline, cancellationToken).ConfigureAwait(false);
        return (read.Value.ConvertAll(w => new WindowInfo(EncodeWindow(pid, start, w.Facts.Token, w.Facts.Name.IsKnown ? w.Facts.Name.Value : null), pid, w.Facts.Name, w.Facts.Bounds, w.InFront, app)), null);
    }

    // ---------------------------------------------------------------- tree

    public async ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(window, out var pid, out var start, out var index)) return new ObservedTree(window, [], false, "not an AX window id");
        if (LibC.ProcessStart(pid) != start) return new ObservedTree(window, [], false, "the window's process exited or was restarted");
        await WebContent.Ask(pid, start).WaitAsync(deadline.Expired ? TimeSpan.Zero : deadline.Remaining / 2, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancellationToken.ThrowIfCancellationRequested();
        var root = await AxCall.Run(() => WindowAt(window), deadline, cancellationToken).ConfigureAwait(false);
        if (!root.IsKnown) return new ObservedTree(window, [], false, $"window: {root}");

        var nodes = new List<ObservedNode>();
        string? incomplete = null;
        Evidence<Rect> windowBounds = Evidence<Rect>.Unknown("not read");
        // The application's focused element, read once: each node is compared with it (states.focused.ax).
        var focus = await AxCall.Run(() => AppFocus(root.Value!.Ptr), deadline, cancellationToken).ConfigureAwait(false);
        using var focusRef = focus.IsKnown ? focus.Value : null;
        var stack = new Stack<(CFRef El, int? Parent, int Depth, Role? ParentRole, string Index)>();
        if (query.Root is { } subtree)
        {
            // A subtree: from the root's index path (the window's, or "m" for the application's menu bar). A root that is gone
            // is unknown, never an empty subtree.
            if (subtree.Window != window || !subtree.Fields.TryGetValue("index_path", out var rootPath)) // the path the walk continues from
                return new ObservedTree(window, [], false, TreeQuery.StaleRoot);
            var start0 = await AxCall.Run(() =>
            {
                windowBounds = AxNodeFacts.BoundsOf(root.Value!);
                return Locate(root.Value!, pid, subtree, null) is { } found ? Evidence<CFRef>.Known(found.Element) : Evidence<CFRef>.Absent("gone");
            }, deadline, cancellationToken).ConfigureAwait(false);
            if (!start0.IsKnown) return new ObservedTree(window, [], false, start0.IsAbsent ? TreeQuery.StaleRoot : $"root: {start0}");
            var rootParent = subtree.Fields.TryGetValue("parent_role", out var prt) && RoleInfo.TryParse(prt, out var prr) ? prr : (Role?)null;
            stack.Push((start0.Value!, null, 0, rootParent, rootPath));
        }
        else stack.Push((root.Value!, null, 0, null, "0"));
        while (stack.Count > 0)
        {
            if (nodes.Count >= query.MaxNodes) { incomplete = "max_nodes"; break; }
            if (deadline.Expired) { incomplete = "deadline"; break; }
            var (el, parent, depth, parentRole, ix) = stack.Pop();
            var read = await AxCall.Run(() => Evidence<(AxNodeFacts, Evidence<List<CFRef>>)>.Known(AxNodeFacts.ReadWithChildren(el, parentRole)), deadline, cancellationToken).ConfigureAwait(false);
            if (!read.IsKnown) { incomplete ??= $"element unreadable ({read})"; continue; }
            var (facts, kids) = read.Value;
            if (depth == 0 && query.Root is null) windowBounds = facts.Bounds;
            var role = RoleResolver.Resolve(AccessibilityPlatform.Ax, facts);
            var me = nodes.Count;
            var props = query.Properties is { Count: > 0 } wanted
                ? await ReadPropertiesAsync(facts, wanted, deadline, cancellationToken).ConfigureAwait(false)
                : NoProperties;
            nodes.Add(new ObservedNode(me, parent, depth, role, States(role.Role, facts, windowBounds, focus), facts.Name, facts.Description, facts.Bounds,
                Identity(window, facts, ix), facts.NativeRole, facts.NativeSubrole, Detail(facts, query.NativeFacts), props));

            if (!kids.IsKnown) { incomplete ??= Unwalked(nodes, me, new WalkCut(WalkCut.Unreadable, null, $"children unreadable ({kids})")); continue; }
            var children = kids.Value!;
            if (children.Count == 0) continue;
            // A closed menu: its child count, not its items (projection.closed_menus.walk_skip); never the walk's root.
            if (ProjectionRules.WalkSkips(role.Role, nodes[me].States, root: me == 0, parent: nodes[me].Parent is { } up ? nodes[up].Role.Role : null))
            {
                nodes[me] = nodes[me] with { Unwalked = new WalkCut(WalkCut.ClosedMenu, children.Count, "a menu nobody opened") };
                continue;
            }
            if (depth + 1 > query.MaxDepth) { incomplete ??= Unwalked(nodes, me, new WalkCut(WalkCut.MaxDepth, children.Count, "the walk's depth limit")); continue; }
            // A virtualized container's children are read only up to the generated bound (spec virtualization).
            if (children.Count > query.MaxManagedChildren && !Virtualization.Detect(AccessibilityPlatform.Ax, role.Role, facts).IsFalse())
            {
                incomplete ??= Unwalked(nodes, me, new WalkCut(WalkCut.Virtualized, children.Count, $"more than {query.MaxManagedChildren} children"));
                children = children.GetRange(0, query.MaxManagedChildren);
            }
            for (var i = children.Count - 1; i >= 0; i--)
                stack.Push((children[i], me, depth + 1, role.Role, $"{ix}.{i.ToString(CultureInfo.InvariantCulture)}"));
        }
        return new ObservedTree(window, nodes, incomplete is null, incomplete);
    }

    /// <summary>Marks a node whose children the walk did not all read, and returns the reason for the tree's.</summary>
    private static string Unwalked(List<ObservedNode> nodes, int index, WalkCut cut)
    {
        nodes[index] = nodes[index] with { Unwalked = cut };
        return cut.ToString();
    }

    /// <summary>
    /// The window an id names: the element it was made from, while the application still lists it. When it does not (a window
    /// replaced its element), the one window with the recorded title, or the app's only window; with several of that title,
    /// none, because nothing tells which it was.
    /// </summary>
    internal static Evidence<CFRef> WindowAt(WindowId id)
    {
        if (!TryDecodeWindow(id, out var pid, out _, out var token, out var title)) return Evidence<CFRef>.Absent("not an AX window id");
        using var app = App(pid);
        var ws = Windows(app);
        if (!ws.IsKnown) return Evidence<CFRef>.Unknown(ws.Reason);
        var list = ws.Value!;
        using var known = AxElements.Find(token);
        var pick = known is null ? null : list.Find(w => CF.CFEqual(w.Ptr, known.Ptr) != 0);
        if (pick is null)
        {
            // An app's only window is unambiguous even when its title is not the recorded one: in AppKit full screen
            // the app lists a single untitled window while it moves to its Space (live AX run, ledger O36).
            var titled = list.Where(w => title is null || AxCall.CopyText(w.Ptr, "AXTitle") is { IsKnown: true } t && t.Value == title).ToList();
            pick = titled.Count == 1 ? titled[0] : list.Count == 1 ? list[0] : null;
        }
        var seen = pick is null ? string.Join(", ", list.Select(w => AxCall.CopyText(w.Ptr, "AXTitle").ToString())) : "";
        foreach (var w in list) if (!ReferenceEquals(w, pick)) w.Dispose();
        return pick is not null ? Evidence<CFRef>.Known(pick) : Evidence<CFRef>.Absent($"gone (no single window titled {title} among {list.Count}: {seen})");
    }

    /// <summary>The element the application reports focused: what AX focus means (states.focused.ax).</summary>
    private static unsafe Evidence<CFRef> AppFocus(nint anyElement)
    {
        int pid;
        if (AX.AXUIElementGetPid(anyElement, &pid) != AXError.Success) return Evidence<CFRef>.Unknown("the element's process is unreadable");
        using var app = App(pid);
        return AxCall.Copy(app.Ptr, "AXFocusedUIElement");
    }

    /// <summary>
    /// States of one element, its application's focus read for it. The element (<paramref name="f"/>'s
    /// <see cref="AxNodeFacts.Element"/>) must still be alive: this asks AX about it.
    /// </summary>
    private static StateResolution States(Role role, AxNodeFacts f, Evidence<Rect> window)
    {
        var focus = AppFocus(f.Element.Ptr);
        try { return States(role, f, window, focus); }
        finally { if (focus.IsKnown) focus.Value!.Dispose(); }
    }

    /// <summary>
    /// Generated rules, then the spec's hand-written AX hooks: offscreen = outside the window's bounds; focused = the
    /// application's focused element (<paramref name="focus"/>, read once per walk).
    /// </summary>
    private static StateResolution States(Role role, AxNodeFacts f, Evidence<Rect> window, Evidence<CFRef> focus)
    {
        var s = StateResolver.Resolve(AccessibilityPlatform.Ax, role, f);
        if (!s.Hooks.Contains(State.Offscreen) && !s.Hooks.Contains(State.Focused)) return s;
        var present = new HashSet<State>(s.Present);
        var unknown = new HashSet<State>(s.Unknown);
        if (s.Hooks.Contains(State.Focused))
        {
            if (focus.IsKnown) { if (CF.CFEqual(focus.Value!.Ptr, f.Element.Ptr) != 0) present.Add(State.Focused); }
            else if (!focus.IsAbsent) unknown.Add(State.Focused); // no focused element: nothing is focused
        }
        if (!s.Hooks.Contains(State.Offscreen)) { unknown.ExceptWith(present); return new StateResolution(present, unknown, s.Hooks); }
        if (f.Bounds.IsKnown && window.IsKnown)
        {
            var b = f.Bounds.Value;
            var w = window.Value;
            if (b.X + b.Width <= w.X || b.Y + b.Height <= w.Y || b.X >= w.X + w.Width || b.Y >= w.Y + w.Height) present.Add(State.Offscreen);
        }
        else if (f.Bounds.IsUnknown || window.IsUnknown) unknown.Add(State.Offscreen);
        unknown.ExceptWith(present);
        return new StateResolution(present, unknown, s.Hooks);
    }

    private static Dictionary<string, IReadOnlyList<string>> Detail(AxNodeFacts f, bool all)
    {
        // A fact that could not be read has no key (unknown), never an empty list (none).
        var d = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (f.Actions.IsKnown) d["actions"] = f.Actions.Value!;
        if (!all) return d;
        foreach (var (name, e) in f.Values.OrderBy(p => p.Key, StringComparer.Ordinal))
            d["attribute." + name] = [e.IsKnown ? "known" : e.IsAbsent ? "absent" : "unknown", e.Value ?? e.Reason ?? ""];
        return d;
    }

    private static ElementIdentity Identity(WindowId window, AxNodeFacts f, string index)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["index_path"] = index };
        if (f.NativeRole is { } r) fields["role"] = r;
        // The parent's canonical role, so a parent-dependent rule (a tab in a tablist) resolves the same way again.
        if (f.ParentRole is { } pr) fields["parent_role"] = RoleInfo.Token(pr);
        if (f.Name is { IsKnown: true, Value.Length: > 0 } n) fields["name"] = n.Value!;
        if (f.Identifier is { IsKnown: true, Value.Length: > 0 } id) fields["ax_identifier"] = id.Value!;
        return new ElementIdentity(window, f.Token, fields);
    }

    // ---------------------------------------------------------------- resolve

    public async ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(identity.Window, out var pid, out var start, out var index)) return Evidence<LiveElement>.Absent("not an AX window id");
        if (LibC.ProcessStart(pid) != start) return Evidence<LiveElement>.Absent("stale: the window's process exited or was restarted");
        var found = await AxCall.Run(() =>
        {
            var w = WindowAt(identity.Window);
            if (!w.IsKnown) return Evidence<(AxNodeFacts, CFRef, Evidence<Rect>)>.Absent(w.Reason);
            var windowBounds = AxNodeFacts.BoundsOf(w.Value!);
            var parentRole = identity.Fields.TryGetValue("parent_role", out var pr) && RoleInfo.TryParse(pr, out var role) ? role : (Role?)null;
            return Locate(w.Value!, pid, identity, parentRole) is { } facts
                ? Evidence<(AxNodeFacts, CFRef, Evidence<Rect>)>.Known((facts, w.Value!, windowBounds))
                : Evidence<(AxNodeFacts, CFRef, Evidence<Rect>)>.Absent("gone");
        }, deadline, cancellationToken).ConfigureAwait(false);
        if (found.IsAbsent) return Evidence<LiveElement>.Absent("stale: the element is gone");
        if (!found.IsKnown) return Evidence<LiveElement>.Unknown(found.Reason);
        var (f, window, bounds) = found.Value;
        if (f.NativeRole is null) return Evidence<LiveElement>.Absent("stale: the element is gone");
        if (identity.Fields.TryGetValue("role", out var role) && role != f.NativeRole)
            return Evidence<LiveElement>.Absent($"stale: role changed from {role} to {f.NativeRole}");
        // Names are stable labels for controls; values never identify an element (lessons ledger E3).
        if (identity.Fields.TryGetValue("name", out var name) && f.Name.IsKnown && name != f.Name.Value)
            return Evidence<LiveElement>.Absent("stale: name changed");
        if (identity.Fields.TryGetValue("ax_identifier", out var id) && f.Identifier.IsKnown && id != f.Identifier.Value)
            return Evidence<LiveElement>.Absent("stale: identifier changed");
        return Evidence<LiveElement>.Known(new AxElement(identity, f, RoleResolver.Resolve(AccessibilityPlatform.Ax, f), window, bounds));
    }

    // ---------------------------------------------------------------- actions

    public async ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not AxElement el) throw new ArgumentException("Not an AX element.", nameof(element));
        var route = $"ax.{AccessibleActionInfo.Token(request.Action)}";

        // Composites (check, uncheck) run in the shared executor, from the generated rule.
        if (ActionReadback.Composite(request.Action) is { } composite)
            return await CompositeAction.RunAsync(composite, el.Role.Role, States(el.Role.Role, el.Facts, el.WindowBounds), route,
                (step, verify, c) => PerformStepAsync(el, step, verify, deadline, c), cancellationToken).ConfigureAwait(false);
        return await PerformStepAsync(el, request, null, deadline, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One plain action through the generated ladder, verified by its own read-back rule or <paramref name="verify"/>.</summary>
    private async Task<Outcome> PerformStepAsync(AxElement el, AccessibleActionRequest request, ReadbackRule? verify, Deadline deadline, CancellationToken cancellationToken)
    {
        var route = $"ax.{AccessibleActionInfo.Token(request.Action)}";
        var ladder = NativeActionRoutes.All.FirstOrDefault(r => r.Action == request.Action && r.Platform == AccessibilityPlatform.Ax);
        if (ladder is null || ladder.Steps.Length == 0) return Outcome.Refused(RefusalCode.ActionUnsupported, route);
        var proof = ActionReadback.For(request.Action)?.Proof ?? ReadbackProof.None;
        var before = Snapshot(el, el.Facts, proof).Value!;
        if (verify is null && Readback.AlreadyDone(request, route, before) is { } done) return done;
        if (Readback.Disabled(request, AccessibilityPlatform.Ax, el.Role.Role, route, before) is { } disabled) return disabled;

        // A file's name in a list only shows it: written, the text changes and reads back changed, and the file keeps its name.
        if (request.Action == AccessibleAction.SetValue && !el.Facts.Is("AXFocused", "true")
            && await AxCall.Run(() => AxCall.CopyText(el.Facts.Element.Ptr, "AXFilename"), deadline, cancellationToken).ConfigureAwait(false) is { IsKnown: true, Value.Length: > 0 })
            return Outcome.Refused(RefusalCode.ActionUnsupported, route, "This text shows a file's name: setting it would change what is shown, not the file. Rename the file the way the app does it: select it, press enter, type the name, press enter.");

        if (request.Action == AccessibleAction.Scroll) return await ScrollAsync(el, request, route, ladder, deadline, cancellationToken).ConfigureAwait(false);

        foreach (var step in ladder.Steps)
        {
            var rung = await AxCall.Run(() => Evidence<(string, Func<AXError>)?>.Known(Rung(el, step, request)), deadline, cancellationToken).ConfigureAwait(false);
            if (!rung.IsKnown || rung.Value is null) continue; // this rung does not apply to this element
            var (how, act) = rung.Value.Value;
            var stepRoute = $"{route}:{how}";
            var closesMenu = request.Action is AccessibleAction.Cancel or AccessibleAction.Collapse && step.Child is not null && NativeMenus.OpenLayer(AccessibilityPlatform.Ax) is not null;
            // Gone before it was closed: said as such (nothing sent), because the app may still be tracking it (spec menus.rules).
            if (closesMenu && TryDecodeWindow(el.Identity.Window, out var pid, out _, out _) && MenuWindows(pid) is { IsKnown: true, Value: 0 })
                return await MenusGoneAsync(el, stepRoute, deadline, cancellationToken).ConfigureAwait(false) with { Delivery = Delivery.NotDelivered };
            // A popup's own state may say nothing when it opens; its menu coming on screen does.
            int? menus = request.Action == AccessibleAction.Expand && step.Mechanism == "action" && TryDecodeWindow(el.Identity.Window, out var owner, out _, out _) && MenuWindows(owner) is { IsKnown: true } m ? m.Value : null;
            var result = await AxCall.Run(() => Evidence<AXError>.Known(act()), deadline, cancellationToken).ConfigureAwait(false);
            if (!result.IsKnown)
                return Outcome.Uncertain(stepRoute, result.Reason);
            switch (result.Value)
            {
                case AXError.Success:
                    break;
                case AXError.CannotComplete when menus is not null || closesMenu:
                    break; // an app that is showing a menu answers the press only once the menu closes: read what came of it
                case AXError.ActionUnsupported or AXError.AttributeUnsupported or AXError.IllegalArgument or AXError.NotImplemented:
                    return Outcome.Refused(RefusalCode.ActionUnsupported, stepRoute, $"The app refused the call ({result.Value}); nothing changed.");
                case AXError.CannotComplete:
                    // The messaging timeout passed after the request was sent (accessibility-vocabulary.yaml rules.timeouts).
                    return Outcome.Uncertain(stepRoute, "the app did not answer in time (AXError.CannotComplete)");
                default:
                    return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, stepRoute, [], Hint: $"The call returned {result.Value}; read the element before retrying.");
            }
            if (closesMenu)
                return await MenusGoneAsync(el, stepRoute, deadline, cancellationToken).ConfigureAwait(false);
            var sent = Stopwatch.StartNew();
            var outcome = await Readback.VerifyAsync(request, stepRoute, before,
                async c => await AxCall.Run(() =>
                {
                    // Dropped while the window animates (spec repeat): set again, then read.
                    if (step.Repeat is { } again && sent.ElapsedMilliseconds >= again.EveryMs)
                    {
                        sent.Restart();
                        if (Rung(el, step, request) is { } more) more.Act();
                    }
                    return Snapshot(el, AxNodeFacts.Read(el.Facts.Element, el.Facts.ParentRole), proof);
                }, deadline, c).ConfigureAwait(false),
                async c => await AxCall.Run(() => WindowGone(el), deadline, c).ConfigureAwait(false),
                deadline, cancellationToken, verify, step.Repeat is { } r ? TimeSpan.FromMilliseconds(r.ForMs) : null).ConfigureAwait(false);
            if (outcome.Effect == ActionEffect.Confirmed || menus is null) return outcome;
            if (TryDecodeWindow(el.Identity.Window, out var shows, out _, out _) && MenuWindows(shows) is { IsKnown: true } open && open.Value > menus)
                return new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, stepRoute, [new EvidenceItem("menu", "its menu is on screen")]);
            return result.Value == AXError.CannotComplete ? Outcome.Uncertain(stepRoute, "the app did not answer in time (AXError.CannotComplete)") : outcome;
        }
        return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"No AX route for {AccessibleActionInfo.Token(request.Action)} applies to this {el.Facts.NativeRole}.");
    }

    /// <summary>Whether the app's menus leave the screen within a second of the close (they fade): the only proof, the elements' states are none.</summary>
    private static async Task<Outcome> MenusGoneAsync(AxElement el, string route, Deadline deadline, CancellationToken cancellationToken)
    {
        if (!TryDecodeWindow(el.Identity.Window, out var pid, out _, out _)) return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, []);
        var tries = 0;
        for (var until = DateTimeOffset.UtcNow + Readback.Window; ; await Task.Delay(Readback.Pause(tries++), cancellationToken).ConfigureAwait(false))
        {
            var open = MenuWindows(pid);
            if (open is { IsKnown: true, Value: 0 })
            {
                await Task.Delay(NativeMenus.SettleMs(AccessibilityPlatform.Ax), cancellationToken).ConfigureAwait(false);
                return new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, route, [new EvidenceItem("menu", "no menu of the app is on screen")]);
            }
            if (deadline.Expired || Readback.Over(until, tries))
                return new Outcome(Delivery.DeliveredUnverified, open.IsKnown ? ActionEffect.SuspectedNoop : ActionEffect.Unverifiable, route, [new EvidenceItem("menu", open.IsKnown ? $"{open.Value} menus of the app are still on screen" : open.Reason ?? "")]);
        }
    }

    /// <summary>The call for one ladder rung, or null when the rung does not apply. Runs AX reads: call through AxCall.</summary>
    private static (string How, Func<AXError> Act)? Rung(AxElement el, ActionStep step, AccessibleActionRequest request)
    {
        if (!step.AppliesTo(el.Role.Role, el.Facts)) return null; // role limits and preconditions (spec when:)
        var target = el.Facts.Element;
        var targetFacts = el.Facts;
        var on = "";
        if (step.Child is { } child)
        {
            // { child_subrole: AXCloseButton, action: AXPress }: act on the child, never on the element itself.
            var found = child.StartsWith("screen:", StringComparison.Ordinal)
                ? TryDecodeWindow(el.Identity.Window, out var pid, out _, out _) && MenuOnScreen(pid) is { } open ? (open, AxNodeFacts.Read(open, null)) : ((CFRef, AxNodeFacts)?)null
                : FindChild(el.Facts.Element.Ptr, child);
            if (found is null) return null;
            (target, targetFacts) = found.Value;
            on = $"{child}.";
        }

        switch (step.Mechanism)
        {
            case "action" when targetFacts.HasAction(step.Target):
                return ($"{on}{step.Target}", () => AX.AXUIElementPerformAction(target.Ptr, CF.Str(step.Target)));
            case "set_attribute" when AxCall.Settable(target.Ptr, step.Target) is { IsKnown: true, Value: true }:
            {
                var arg = step.Arguments.FirstOrDefault();
                var value = arg switch
                {
                    "true" => CFRef.Retain(CF.True),
                    "false" => CFRef.Retain(CF.False),
                    "$value" when request.Value is { } v => ValueFor(targetFacts, step.Target, v),
                    "$point" or "$size" when Readback.TryPair(request.Value, out var a, out var b) => GeometryValue(arg, a, b),
                    _ => null,
                };
                if (value is null) return null;
                var focus = step.FocusFirstInPage && !targetFacts.Is("AXFocused", "true") && InPage(target);
                return ($"{on}{step.Target}={arg}", () =>
                {
                    using (value)
                    {
                        // Refused focus: the value could land in another field, so it is not sent.
                        if (focus && AX.AXUIElementSetAttributeValue(target.Ptr, CF.Str("AXFocused"), CF.True) is not AXError.Success and var refused) return refused;
                        return AX.AXUIElementSetAttributeValue(target.Ptr, CF.Str(step.Target), value.Ptr);
                    }
                });
            }
            case "parent_set_attribute":
            {
                var parent = AxCall.Copy(el.Facts.Element.Ptr, "AXParent");
                if (!parent.IsKnown) return null;
                var p = parent.Value!;
                var state = step.Arguments.FirstOrDefault(); // a state of the parent; without one, its list of chosen children
                if (AxCall.Settable(p.Ptr, step.Target) is not { IsKnown: true, Value: true }) { p.Dispose(); return null; }
                return ($"Parent.{step.Target}", () =>
                {
                    using (p)
                    if (state is not null) return AX.AXUIElementSetAttributeValue(p.Ptr, CF.Str(step.Target), state == "true" ? CF.True : CF.False);
                    else
                    using (var list = CFRef.Own(CF.CreateArray(el.Facts.Element.Ptr)))
                        return AX.AXUIElementSetAttributeValue(p.Ptr, CF.Str(step.Target), list.Ptr);
                });
            }
            default:
                return null;
        }
    }

    /// <summary>An AXValue holding a CGPoint ($point) or CGSize ($size), in points.</summary>
    private static unsafe CFRef GeometryValue(string kind, double a, double b)
    {
        if (kind == "$point")
        {
            var p = new CGPoint { X = a, Y = b };
            return CFRef.Own(AX.AXValueCreate(AXValueType.CGPoint, &p));
        }
        var s = new CGSize { Width = a, Height = b };
        return CFRef.Own(AX.AXValueCreate(AXValueType.CGSize, &s));
    }

    /// <summary>A CF value for an attribute: a number when the attribute holds one and the text parses, else a string.</summary>
    private static CFRef? ValueFor(AxNodeFacts f, string attribute, string text)
    {
        var numeric = f.Attr(attribute) is { IsKnown: true } current && double.TryParse(current.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
        if (numeric) return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? CFRef.Own(CF.CreateNumber(d)) : null;
        return CFRef.Own(CF.CreateString(text));
    }

    /// <summary>The first child matching <c>subrole:X</c> (native subrole) or <c>role:x</c> (canonical role).</summary>
    private static (CFRef, AxNodeFacts)? FindChild(nint element, string child)
    {
        var kids = AxNodeFacts.Children(element);
        if (!kids.IsKnown) return null;
        var colon = child.IndexOf(':', StringComparison.Ordinal);
        var (kind, want) = (child[..colon], child[(colon + 1)..]);
        foreach (var k in kids.Value!)
        {
            var f = AxNodeFacts.Read(k, null);
            var match = kind == "subrole"
                ? f.NativeSubrole == want
                : RoleInfo.TryParse(want, out var r) && RoleResolver.Resolve(AccessibilityPlatform.Ax, f).Role == r;
            if (match) return (k, f);
        }
        return null;
    }

    /// <summary>The element in canonical terms for <see cref="Readback"/>. The value of a secure field is never read.</summary>
    private static Evidence<ElementSnapshot> Snapshot(AxElement el, AxNodeFacts f, ReadbackProof proof)
    {
        if (f.NativeRole is null) return Evidence<ElementSnapshot>.Absent("gone");
        var value = f.Attr("AXValue");
        var number = f.Number("AXValue");
        var text = proof == ReadbackProof.ValueEquals && !f.Secure && value.IsKnown ? value : Evidence<string>.Unknown("not read");
        return Evidence<ElementSnapshot>.Known(new ElementSnapshot(States(el.Role.Role, f, el.WindowBounds), text, number,
            Evidence<string>.Absent("no scroll position on the element"), f.Secure) { Bounds = f.Bounds });
    }

    private static Evidence<bool> WindowGone(AxElement el)
    {
        var pid = AxCall.Copy(el.Window.Ptr, "AXRole"); // any read: an invalid element answers "gone"
        if (pid.IsAbsent && pid.Reason == "gone") return Evidence<bool>.Known(true);
        if (!TryDecodeWindow(el.Identity.Window, out var p, out _, out _)) return Evidence<bool>.Unknown("not an AX window id");
        using var app = App(p);
        var ws = Windows(app);
        if (!ws.IsKnown) return Evidence<bool>.Unknown(ws.Reason);
        var still = ws.Value!.Any(w => CF.CFEqual(w.Ptr, el.Window.Ptr) != 0);
        foreach (var w in ws.Value!) w.Dispose();
        return Evidence<bool>.Known(!still);
    }

    // ---------------------------------------------------------------- properties

    private static readonly IReadOnlyDictionary<Property, Evidence<string>> NoProperties = new Dictionary<Property, Evidence<string>>();

    public async ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not AxElement el) throw new ArgumentException("Not an AX element.", nameof(element));
        var fresh = await AxCall.Run(() => Evidence<AxNodeFacts>.Known(AxNodeFacts.Read(el.Facts.Element, el.Facts.ParentRole)), deadline, cancellationToken).ConfigureAwait(false);
        if (!fresh.IsKnown || fresh.Value!.NativeRole is null)
            return properties.Distinct().ToDictionary(p => p, _ => fresh.IsKnown ? Evidence<string>.Absent("gone") : Evidence<string>.Unknown(fresh.Reason));
        return await ReadPropertiesAsync(fresh.Value!, properties, deadline, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Property source kinds this backend reads; a unit test checks the generated sources against it.</summary>
    internal static bool Handles(PropertySource s) =>
        (s.Kind == PropertySourceKind.Attribute && s.Decode is null or "range_location") || (s.Kind == PropertySourceKind.Function && s.Members[0] == "AXUIElementGetPid");

    private static ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(AxNodeFacts f, IEnumerable<Property> properties, Deadline deadline, CancellationToken ct) =>
        PropertyResolver.ResolveAllAsync(AccessibilityPlatform.Ax, properties, f, f.Secure, source => new ValueTask<Evidence<string>>(
            AxCall.Run(() => ReadSource(f, source), deadline, ct)));

    private static unsafe Evidence<string> ReadSource(AxNodeFacts f, PropertySource source)
    {
        if (!Handles(source)) return Evidence<string>.Unknown($"source {string.Join("+", source.Members)} not handled by the AX backend");
        var el = f.Element.Ptr;
        if (source.Kind == PropertySourceKind.Function)
        {
            int pid;
            var e = AX.AXUIElementGetPid(el, &pid);
            return e == AXError.Success ? Evidence<string>.Known(PropertyFormat.Integer(pid)) : AxCall.Classify<string>(e);
        }
        if (source.Count) return AxCall.Count(el, source.Members[0]).Map(n => PropertyFormat.Integer(n));
        if (source.Members.Count == 2)
        {
            if (source.Members[0] == "AXPosition") return f.Bounds.Map(PropertyFormat.Rect);
            var lo = double.TryParse(AxCall.CopyText(el, source.Members[0]).Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var a);
            var hi = double.TryParse(AxCall.CopyText(el, source.Members[1]).Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var b);
            return lo && hi ? Evidence<string>.Known(PropertyFormat.Range(a, b)) : Evidence<string>.Unknown("range unreadable");
        }
        var member = source.Members[0];
        if (source.Decode == "range_location") return AxCall.Range(el, member).Map(r => PropertyFormat.Integer(r.Location));
        return f.Values.TryGetValue(member, out var cached) ? cached : AxCall.CopyText(el, member);
    }

    // ---------------------------------------------------------------- identity helpers

    /// <summary>ax|pid|process start|element token|escaped title (the title re-finds a window whose element was replaced).</summary>
    internal static WindowId EncodeWindow(int pid, long start, string token, string? title) =>
        new(string.Join('|', "ax", pid.ToString(CultureInfo.InvariantCulture), start.ToString(CultureInfo.InvariantCulture), token,
            title is null ? "" : "t" + Uri.EscapeDataString(title)));

    internal static bool TryDecodeWindow(WindowId id, out int pid, out long start, out string token) => TryDecodeWindow(id, out pid, out start, out token, out _);

    internal static bool TryDecodeWindow(WindowId id, out int pid, out long start, out string token, out string? title)
    {
        pid = 0; start = 0; token = ""; title = null;
        var p = id.Value.Split('|');
        if (p.Length is not (4 or 5) || p[0] != "ax"
            || !int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)
            || !long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out start)
            || (token = p[3]).Length == 0) return false;
        if (p.Length == 5 && p[4].StartsWith('t')) title = Uri.UnescapeDataString(p[4][1..]);
        return true;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
