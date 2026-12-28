using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>How a menu walk ended: the outcome, the item activated (or that refused), and whether a menu may be left open.</summary>
internal sealed record MenuWalkResult(Outcome Outcome, ElementIdentity? Item, bool MayBeOpen);

/// <summary>
/// The menu walk (accessibility-vocabulary.yaml <c>menus</c>; Act.Proposal.md section 5.4): a path of labels from the menu
/// bar, or from the context menu a target's show_menu opens, each level opened through the generated menu actions and found
/// again in the live tree after the level above opened. Accessibility only, never pixels. A level is searched only among the
/// opened item's own items (and menus that opened as windows of the app), so a closed menu is never walked. A missing,
/// ambiguous or disabled label activates nothing and closes what was opened.
/// </summary>
internal static class MenuWalk
{
    public static async Task<MenuWalkResult> RunAsync(
        IAccessibilityBackend a11y, IInputBackend? input, IWindowSystem? windows, WindowSystem system,
        WindowId window, IReadOnlyList<string> path, LiveElement? target, Effect allowed, TimeSpan appear, ChangeFeed? feed,
        Deadline deadline, CancellationToken ct, Func<Outcome, Task<Outcome>>? otherwise = null)
    {
        var platform = a11y.Platform;
        var route = $"menu:{AccessibilityPlatformToken(platform)}";
        if (MenuActions(platform) is not var (open, leaf, close))
            return new(Outcome.Refused(RefusalCode.ActionUnsupported, route, "This platform has no menu actions in the vocabulary."), null, false);

        // The on-screen menu bar is the frontmost app's (macOS): the window comes to the front first.
        if (target is null && NativeMenus.ActivateWindow(platform))
        {
            var front = await WindowOperations.RunAsync(system, windows, a11y, window, new WindowRequest(WindowSubject.Activate), allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            if (front.Effect is not (ActionEffect.Confirmed or ActionEffect.Unverifiable))
                return new(front with { Route = $"{route}/{front.Route}", Hint = "The window could not be brought to the front, so its menu bar is not the one on screen. " + front.Hint }, null, false);
        }

        var before = (await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows;
        var pid = before.FirstOrDefault(w => w.Id == window)?.ProcessId;
        var known = before.Select(w => w.Id).ToHashSet();
        var opened = new List<ElementIdentity>();

        // Without opening a menu where the platform allows it: nothing appears, and nothing is left open to take the next click.
        if (target is null && NativeMenus.Unopened(platform)
            && await RunUnopenedAsync(a11y, window, path, leaf, route, deadline, ct).ConfigureAwait(false) is { } direct)
            return direct;

        // The first level: the menu bar's items, or the context menu the target opens.
        Level level;
        string? own = null;
        if (target is null)
        {
            var bar = await a11y.MenuBarAsync(window, deadline, ct).ConfigureAwait(false);
            if (!bar.IsKnown)
                return new(Outcome.Refused(RefusalCode.MenuItemNotFound, route, bar.IsAbsent
                    ? "The window has no menu bar; nothing sent. Its commands may be on buttons or a context menu (menu with a target)."
                    : $"The menu bar could not be read ({bar.Reason}); nothing sent."), null, false);
            level = new Level(bar.Value!.Identity, 1, Popups: false);
        }
        else
        {
            var shown = await a11y.PerformAsync(target, new AccessibleActionRequest(AccessibleAction.ShowMenu), deadline, CancellationToken.None).ConfigureAwait(false);
            HashSet<string>? menus = null;
            if (shown.Refusal == RefusalCode.ActionUnsupported && otherwise is not null)
            {
                menus = [.. (await MenusAsync(a11y, window, deadline, ct).ConfigureAwait(false)).Select(m => m.Key)];
                shown = await otherwise(shown).ConfigureAwait(false);
            }
            if (shown.Delivery == Delivery.NotDelivered || shown.Delivery == Delivery.DeliveryUncertain)
                return new(shown with { Route = $"{route}/{shown.Route}" }, target.Identity, shown.Delivery == Delivery.DeliveryUncertain);
            opened.Add(target.Identity);
            // A menu named by the target and again by the path is one level, not two.
            if (path.Count > 1 && await Choices.NodeAsync(a11y, target.Identity, deadline, ct).ConfigureAwait(false) is { Name.IsKnown: true } node && NativeMenus.ItemRoles.Contains(node.Role.Role) && Match([node], path[0]).Count > 0)
                own = path[0];
            level = new Level(target.Identity, NativeMenus.LevelDepth, Popups: true);
            // Opened by hand it can be a part of the window, nowhere near the element: it is the menu that was not there before.
            for (var until = DateTimeOffset.UtcNow + (appear < deadline.Remaining ? appear : deadline.Remaining); menus is not null && DateTimeOffset.UtcNow < until; await ActTargets.Pause(feed, ct).ConfigureAwait(false))
            {
                if ((await MenusAsync(a11y, window, deadline, ct).ConfigureAwait(false)).FirstOrDefault(m => !menus.Contains(m.Key)) is { } menu)
                    level = new Level(menu, ActRules.ShownMenuDepth, Popups: false);
                else if (!(await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows.Any(w => w.ProcessId == pid && !known.Contains(w.Id))) continue;
                break;
            }
        }

        for (var i = 0; i < path.Count; i++)
        {
            var label = path[i];
            var last = i == path.Count - 1;
            var (match, items, failure) = await FindAsync(a11y, level, label, i == 0 && own is not null, pid, known, appear, feed, deadline, ct).ConfigureAwait(false);
            if (match is null && failure is null) continue; // the target itself: the next label is in the menu already open
            if (failure is { } code)
            {
                var present = items.Select(n => n.Name.ValueOr("") ?? "").Where(n => n.Length > 0).Distinct().ToList();
                var why = code switch
                {
                    RefusalCode.MenuItemAmbiguous => $"Several items at level {i + 1} match \"{label}\".",
                    RefusalCode.MenuItemDisabled => $"\"{label}\" at level {i + 1} is disabled.",
                    _ => $"No item \"{label}\" at level {i + 1}.",
                };
                return await FailAsync(a11y, input, close, opened, target, window, allowed, deadline, route, code,
                    $"{why} Items there: {(present.Count == 0 ? "none found" : string.Join(", ", present.Select(p => $"\"{p}\"")))}.").ConfigureAwait(false);
            }

            var live = await a11y.ResolveAsync(match!.Identity, deadline, ct).ConfigureAwait(false);
            if (!live.IsKnown)
                return await FailAsync(a11y, input, close, opened, target, window, allowed, deadline, route, RefusalCode.StaleElement,
                    $"\"{label}\" could not be found again ({live.Reason}).").ConfigureAwait(false);

            // Only menus that open from here on belong to the next level (the level above may itself be a window).
            if (!last)
                foreach (var w in (await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows) known.Add(w.Id);
            var action = last ? leaf : open;
            var done = await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(action), deadline, CancellationToken.None).ConfigureAwait(false);
            var stepRoute = $"{route}/{string.Join(">", path.Take(i + 1))}:{done.Route}";
            if (last)
            {
                var evidence = done.Evidence.Count > 0 ? done.Evidence : [new EvidenceItem("menu", $"{string.Join(" > ", path)} activated")];
                var left = done.Delivery != Delivery.NotDelivered && target is null && opened.Count > 0
                    && await LeftOpenAsync(a11y, close, opened[0], deadline).ConfigureAwait(false);
                return new(done with { Route = stepRoute, Evidence = evidence }, match.Identity, left || done.Delivery == Delivery.DeliveryUncertain);
            }
            if (done.Delivery is Delivery.NotDelivered or Delivery.DeliveryUncertain)
            {
                var failed = await FailAsync(a11y, input, close, opened, target, window, allowed, deadline, route, done.Refusal ?? RefusalCode.DeliveryUncertain,
                    $"\"{label}\" did not open ({done.Hint ?? ResultInfo.Token(done.Delivery)}).").ConfigureAwait(false);
                return failed with { Outcome = done with { Route = stepRoute, Hint = failed.Outcome.Hint }, MayBeOpen = failed.MayBeOpen || done.Delivery == Delivery.DeliveryUncertain };
            }
            opened.Add(match.Identity);
            level = new Level(match.Identity, NativeMenus.LevelDepth, Popups: true);
        }
        return new(Outcome.Refused(RefusalCode.MenuItemNotFound, route, "The menu path is empty."), null, false);
    }

    /// <summary>The menus a window's own tree shows, outermost first; a closed one can be there and hidden.</summary>
    private static async Task<IEnumerable<ElementIdentity>> MenusAsync(IAccessibilityBackend a11y, WindowId window, Deadline deadline, CancellationToken ct) =>
        (await a11y.ReadTreeAsync(window, new TreeQuery(), deadline, ct).ConfigureAwait(false)).Nodes.Where(n => n.Role.Role == Role.Menu && !ProjectionRules.HiddenStates.Any(n.States.Present.Contains)).Select(n => n.Identity);

    /// <summary>A level to search: under this element, to this depth; and, for an opened item, in menus that opened as windows.</summary>
    private sealed record Level(ElementIdentity Root, int Depth, bool Popups);

    /// <summary>
    /// The level's items, waiting for the label to appear (an opened menu fills in after the open returns): exact names
    /// first, then names normalized (ellipsis, mnemonics, a tab and its shortcut). Several matches are ambiguous, a disabled
    /// match is refused; both say so without acting. Neither a match nor a failure: the label is the opened menu's own and
    /// no item in it has the same one.
    /// </summary>
    private static async Task<(ObservedNode? Match, IReadOnlyList<ObservedNode> Items, RefusalCode? Failure)> FindAsync(
        IAccessibilityBackend a11y, Level level, string label, bool own, int? pid, HashSet<WindowId> known, TimeSpan appear, ChangeFeed? feed, Deadline deadline, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + (appear < deadline.Remaining ? appear : deadline.Remaining);
        while (true)
        {
            var items = await ItemsAsync(a11y, level, pid, known, deadline, ct).ConfigureAwait(false);
            var matches = Match(items, label);
            if (own && matches.Count == 0 && items.Count > 0) return (null, items, null);
            if (matches.Count > 0 || DateTimeOffset.UtcNow >= until)
            {
                if (matches.Count == 0) return (null, items, RefusalCode.MenuItemNotFound);
                if (matches.Count > 1) return (null, items, RefusalCode.MenuItemAmbiguous);
                if (matches[0].States.Present.Contains(State.Disabled)) return (null, items, RefusalCode.MenuItemDisabled);
                return (matches[0], items, null);
            }
            await ActTargets.Pause(feed, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The items directly in a level: named menu nodes whose nearest named menu ancestor is the level's root.</summary>
    private static async Task<IReadOnlyList<ObservedNode>> ItemsAsync(IAccessibilityBackend a11y, Level level, int? pid, HashSet<WindowId> known, Deadline deadline, CancellationToken ct)
    {
        var tree = await a11y.ReadTreeAsync(level.Root.Window, new TreeQuery(MaxNodes: 400, MaxDepth: level.Depth, Root: level.Root), deadline, ct).ConfigureAwait(false);
        // A closed menu the walk did not enter, directly under the level's own item: the level is that menu.
        if (tree.Nodes.Skip(1).FirstOrDefault(n => n.Parent == 0 && n.Unwalked?.Kind == WalkCut.ClosedMenu && !(n.Name.ValueOr("") is { Length: > 0 })) is { } cut && tree.Nodes.Count == 2)
            tree = await a11y.ReadTreeAsync(level.Root.Window, new TreeQuery(MaxNodes: 400, MaxDepth: 1, Root: cut.Identity), deadline, ct).ConfigureAwait(false);
        var items = Direct(LookAlikes.Mark(tree.Nodes), 0).ToList();
        if (items.Count == 0 && level.Popups && pid is { } p)
        {
            // A menu that opened as a window of the app (a classic Win32 menu, a GTK or Qt context menu).
            foreach (var w in (await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows.Where(w => w.ProcessId == p && !known.Contains(w.Id)))
            {
                var popup = await a11y.ReadTreeAsync(w.Id, new TreeQuery(MaxNodes: 400, MaxDepth: NativeMenus.LevelDepth + 1), deadline, ct).ConfigureAwait(false);
                // In a menu window the first menu node is the container (WinForms names it after its item: "File"), never an item.
                var container = -1;
                for (var c = 0; c < popup.Nodes.Count; c++)
                    if (NativeMenus.ItemRoles.Contains(popup.Nodes[c].Role.Role)) { container = c; break; }
                if (container >= 0) items.AddRange(Direct(LookAlikes.Mark(popup.Nodes), container));
            }
        }
        return items;
    }

    /// <summary>
    /// The items under <paramref name="root"/> (an opened item, the menu bar, a menu window's menu) with no item between.
    /// An item is a named menu node, except an item's dropdown: a menu node that is the only child of its parent and is
    /// unnamed or named like it (UIA names a WinForms dropdown after its item, "File"; AppKit's AXMenu; GTK's popup).
    /// GTK lists a closed submenu's items under its item, so a submenu item with children is still an item, and its
    /// children belong to it, not to this level.
    /// </summary>
    private static IEnumerable<ObservedNode> Direct(IReadOnlyList<ObservedNode> nodes, int root)
    {
        var children = new Dictionary<int, int>();
        foreach (var n in nodes) if (n.Parent is { } q) children[q] = children.GetValueOrDefault(q) + 1;
        string Name(int i) => nodes[i].Name.IsKnown ? nodes[i].Name.Value?.Trim() ?? "" : "";
        bool Dropdown(int i) => nodes[i].Role.Role == Role.Menu && nodes[i].Parent is { } p && children.GetValueOrDefault(p) == 1
                                && (Name(i).Length == 0 || string.Equals(Name(i), Name(p), StringComparison.OrdinalIgnoreCase));
        bool IsItem(int i) => NativeMenus.ItemRoles.Contains(nodes[i].Role.Role) && Name(i).Length > 0 && !Dropdown(i);
        for (var j = root + 1; j < nodes.Count; j++)
        {
            if (!IsItem(j)) continue;
            var p = nodes[j].Parent;
            while (p is { } k && k != root && k >= 0 && k < nodes.Count && !IsItem(k)) p = nodes[k].Parent;
            if (p == root) yield return nodes[j];
        }
    }

    /// <summary>Exact (trimmed, case-insensitive) matches; when there are none, matches after normalizing both sides.</summary>
    internal static List<ObservedNode> Match(IReadOnlyList<ObservedNode> items, string label)
    {
        var exact = items.Where(n => string.Equals(n.Name.Value!.Trim(), label.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) return exact;
        var want = Normalize(label);
        return items.Where(n => Normalize(n.Name.Value!) == want).ToList();
    }

    /// <summary>A label without its shortcut (after a tab), mnemonic markers and a trailing ellipsis, lower-cased.</summary>
    internal static string Normalize(string label)
    {
        var s = label;
        if (s.IndexOf('\t', StringComparison.Ordinal) is var tab and >= 0) s = s[..tab];
        s = s.Replace("&&", "\u0001", StringComparison.Ordinal).Replace("&", "", StringComparison.Ordinal).Replace("\u0001", "&", StringComparison.Ordinal)
             .Replace("__", "\u0001", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).Replace("\u0001", "_", StringComparison.Ordinal).Trim();
        if (s.EndsWith('…')) s = s[..^1];
        else if (s.EndsWith("...", StringComparison.Ordinal)) s = s[..^3];
        return s.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Closes what the walk opened, innermost first, through the generated close action or Escape where there is none, and
    /// refuses with <paramref name="code"/>. A close that was not delivered leaves a menu that may still be open: the hint says so.
    /// </summary>
    private static async Task<MenuWalkResult> FailAsync(IAccessibilityBackend a11y, IInputBackend? input, AccessibleAction? close, List<ElementIdentity> opened, LiveElement? target,
        WindowId window, Effect allowed, Deadline deadline, string route, RefusalCode code, string why)
    {
        var mayBeOpen = false;
        var layered = target is null && NativeMenus.OpenLayer(a11y.Platform) is not null;
        for (var i = layered ? Math.Min(0, opened.Count - 1) : opened.Count - 1; i >= 0; i--)
        {
            Outcome closed;
            // A context menu is not closed by its element's collapse: Escape closes it.
            var context = i == 0 && target is not null;
            if (close is { } action && !context)
            {
                var live = await a11y.ResolveAsync(opened[i], deadline, CancellationToken.None).ConfigureAwait(false);
                closed = live.IsKnown
                    ? await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(action), deadline, CancellationToken.None).ConfigureAwait(false)
                    : Outcome.Refused(RefusalCode.StaleElement, "menu.close");
                // Collapsing a level can be refused when closing its parent already closed it.
                if (closed.Refusal == RefusalCode.StaleElement && i < opened.Count - 1) continue;
            }
            else if (input is not null)
            {
                KeyInfo.Parse("escape", out var escape, out _, out _);
                closed = await input.SendAsync(new KeyChordInput([], escape) { Field = opened[i] }, window, allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            }
            else closed = Outcome.Refused(RefusalCode.ActionUnsupported, "menu.close");
            if (closed.Delivery is Delivery.NotDelivered or Delivery.DeliveryUncertain && closed.Effect != ActionEffect.Confirmed) mayBeOpen = true;
            // Success is no proof there: the backend confirms a close by the menu being off the screen.
            // One that was gone before it was closed may still be tracked by the app.
            if (layered && (closed.Effect != ActionEffect.Confirmed || closed.Delivery == Delivery.NotDelivered)) mayBeOpen = true;
        }
        var hint = why + (opened.Count == 0 ? " Nothing was opened."
            : mayBeOpen ? " A menu it opened may still be open: observe, and send escape before other input."
            : " The menus it opened were closed.");
        // A walk that opened anything sent input: the refusal is not "nothing happened", and it is not safe to retry.
        var refused = Outcome.Refused(code, route, hint);
        return new(opened.Count == 0 ? refused : refused with { Delivery = Delivery.DeliveredUnverified }, null, mayBeOpen);
    }

    /// <summary>
    /// The path through closed menus: each named level read once, the last item activated where it is. Null when an item is
    /// missing, disabled or cannot be found again that way: some menus fill in or enable only when opened.
    /// </summary>
    private static async Task<MenuWalkResult?> RunUnopenedAsync(IAccessibilityBackend a11y, WindowId window, IReadOnlyList<string> path, AccessibleAction leaf, string route, Deadline deadline, CancellationToken ct)
    {
        var bar = await a11y.MenuBarAsync(window, deadline, ct).ConfigureAwait(false);
        if (!bar.IsKnown || path.Count == 0) return null;
        var level = new Level(bar.Value!.Identity, 1, Popups: false);
        for (var i = 0; ; i++)
        {
            var (match, items, failure) = await FindAsync(a11y, level, path[i], false, null, [], TimeSpan.Zero, null, deadline, ct).ConfigureAwait(false);
            if (failure == RefusalCode.MenuItemAmbiguous)
                return new(Outcome.Refused(RefusalCode.MenuItemAmbiguous, route, $"Several items at level {i + 1} match \"{path[i]}\". Items there: {string.Join(", ", items.Select(n => $"\"{n.Name.Value}\"").Distinct())}. Nothing was opened."), null, false);
            if (failure is not null) return null;
            if (i < path.Count - 1)
            {
                level = new Level(match!.Identity, NativeMenus.LevelDepth, Popups: false);
                continue;
            }
            var live = await a11y.ResolveAsync(match!.Identity, deadline, ct).ConfigureAwait(false);
            if (!live.IsKnown) return null;
            var done = await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(leaf), deadline, CancellationToken.None).ConfigureAwait(false);
            IReadOnlyList<EvidenceItem> evidence = done.Evidence.Count > 0 ? done.Evidence : [new EvidenceItem("menu", $"{string.Join(" > ", path)} activated without opening a menu")];
            // An item that opens a submenu shows it when it is activated: that one may be open.
            return new(done with { Route = $"{route}/{string.Join(">", path)}:{done.Route}", Evidence = evidence }, match.Identity,
                done.Delivery == Delivery.DeliveryUncertain || i == 0 && match.Role.Role == Role.Menu);
        }
    }

    /// <summary>
    /// After an item in an opened menu ran, whether the menu is left open. It gets a moment to close by itself, then is closed.
    /// One whose item is gone (its window or app went with the command) is not said to be open.
    /// </summary>
    private static async Task<bool> LeftOpenAsync(IAccessibilityBackend a11y, AccessibleAction? close, ElementIdentity outermost, Deadline deadline)
    {
        if (close is not { } action || NativeMenus.OpenLayer(a11y.Platform) is null) return false;
        await Task.Delay(300).ConfigureAwait(false);
        var live = await a11y.ResolveAsync(outermost, deadline, CancellationToken.None).ConfigureAwait(false);
        return live.IsKnown && (await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(action), deadline, CancellationToken.None).ConfigureAwait(false)).Effect != ActionEffect.Confirmed;
    }

    private static (AccessibleAction Open, AccessibleAction Leaf, AccessibleAction? Close)? MenuActions(AccessibilityPlatform platform) =>
        NativeMenus.Open(platform) is { } open && NativeMenus.Leaf(platform) is { } leaf ? (open, leaf, NativeMenus.Close(platform)) : null;

    private static string AccessibilityPlatformToken(AccessibilityPlatform p) => p switch
    {
        AccessibilityPlatform.Uia => "uia",
        AccessibilityPlatform.Ax => "ax",
        _ => "atspi",
    };
}
