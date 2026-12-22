using System.Globalization;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

// Search over a walk, the focused element, the application's menu bar and index paths (accessibility-vocabulary.yaml search,
// menus; window-vocabulary.yaml queries.focused_element).
public sealed partial class AxBackend
{
    /// <summary>The index path root of the application's menu bar: it belongs to the application, outside every window walk.</summary>
    internal const string MenuBarPath = "m";

    /// <summary>AX has no general search (spec search.native.ax): the helper filters a walk.</summary>
    public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken cancellationToken = default) =>
        ElementSearchRunner.WalkAsync(this, window, search, deadline, cancellationToken);

    public async ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(window, out var pid, out var start, out _)) return Evidence<ObservedNode>.Absent("not an AX window id");
        if (LibC.ProcessStart(pid) != start) return Evidence<ObservedNode>.Absent("stale: the window's process exited or was restarted");
        // States are read while the element is alive: they ask AX about it (its application's focus).
        var read = await AxCall.Run(() =>
        {
            var bar = MenuBar(pid);
            if (!bar.IsKnown) return bar.IsAbsent ? Evidence<(AxNodeFacts, RoleResolution, StateResolution)>.Absent(bar.Reason) : Evidence<(AxNodeFacts, RoleResolution, StateResolution)>.Unknown(bar.Reason);
            using var b = bar.Value!;
            var facts = AxNodeFacts.Read(b, null);
            var r = RoleResolver.Resolve(AccessibilityPlatform.Ax, facts);
            return Evidence<(AxNodeFacts, RoleResolution, StateResolution)>.Known((facts, r, States(r.Role, facts, Evidence<Rect>.Unknown("menu bar"))));
        }, deadline, cancellationToken).ConfigureAwait(false);
        if (!read.IsKnown) return read.IsAbsent ? Evidence<ObservedNode>.Absent("the application has no menu bar") : Evidence<ObservedNode>.Unknown(read.Reason);
        var (f, role, states) = read.Value;
        return Evidence<ObservedNode>.Known(new ObservedNode(0, null, 0, role, states, f.Name, f.Description, f.Bounds,
            Identity(window, f, MenuBarPath), f.NativeRole, f.NativeSubrole, Detail(f), NoProperties));
    }

    /// <summary>The application's AXMenuBar (spec menus.bar.ax: from the application element).</summary>
    private static Evidence<CFRef> MenuBar(int pid)
    {
        using var app = App(pid);
        return AxCall.Copy(app.Ptr, "AXMenuBar");
    }

    /// <summary>
    /// Follows an index path from the window (<c>0.3.1</c>) or from the application's menu bar (<c>m.2.0</c>).
    /// Absent when a step no longer exists.
    /// </summary>
    internal static Evidence<CFRef> ElementAtPath(CFRef window, int pid, string path)
    {
        var parts = path.Split('.');
        CFRef el;
        if (parts[0] == MenuBarPath)
        {
            var bar = MenuBar(pid);
            if (!bar.IsKnown) return bar.IsAbsent ? Evidence<CFRef>.Absent("gone") : bar;
            el = bar.Value!;
        }
        else el = window;
        foreach (var part in parts.Skip(1))
        {
            var kids = AxNodeFacts.Children(el.Ptr);
            if (!kids.IsKnown) return Evidence<CFRef>.Unknown(kids.Reason);
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) || i >= kids.Value!.Count) return Evidence<CFRef>.Absent("gone");
            el = kids.Value[i];
        }
        return Evidence<CFRef>.Known(el);
    }

    /// <summary>
    /// The element an identity names (accessibility-vocabulary.yaml resolution): the retained element while it is alive and in
    /// the window. When it is not, the application removed or rebuilt it, and what is now at its place is accepted only when
    /// the identity says nothing else had its role and label (the caller compares them).
    /// </summary>
    private static AxNodeFacts? Locate(CFRef window, int pid, ElementIdentity identity, Role? parentRole)
    {
        var path = identity.Fields.GetValueOrDefault("index_path");
        if (AxElements.Find(identity.NativeId) is { } kept)
        {
            var facts = AxNodeFacts.Read(kept, parentRole);
            if (facts.NativeRole is not null && Attached(kept, window, path)) return facts;
            kept.Dispose();
        }
        if (path is null || !(identity.Fields.ContainsKey(ElementIdentity.Unique) || path is "0" or MenuBarPath)) return null;
        var at = ElementAtPath(window, pid, path);
        return at.IsKnown ? AxNodeFacts.Read(at.Value!, parentRole) : null;
    }

    /// <summary>Whether a live element is still in the window: a view taken out of it can go on answering.</summary>
    private static bool Attached(CFRef element, CFRef window, string? path)
    {
        if (CF.CFEqual(element.Ptr, window.Ptr) != 0 || path?.Split('.')[0] == MenuBarPath) return true;
        var inWindow = AxCall.Copy(element.Ptr, "AXWindow");
        if (inWindow.IsKnown) { using var w = inWindow.Value!; return CF.CFEqual(w.Ptr, window.Ptr) != 0; }
        var parent = AxCall.Copy(element.Ptr, "AXParent");
        if (!parent.IsKnown) return false;
        parent.Value!.Dispose();
        return true;
    }

    /// <summary>The focused element of the focused application (AXFocusedUIElement on the system-wide element).</summary>
    public async ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        var read = await AxCall.Run(() => Evidence<(AxNodeFacts, RoleResolution, StateResolution, string, WindowId)?>.Known(Focused()), deadline, cancellationToken).ConfigureAwait(false);
        if (!read.IsKnown) return Evidence<ObservedNode>.Unknown(read.Reason);
        if (read.Value is not { } found) return Evidence<ObservedNode>.Unknown("nothing reports focus, or its window is not known");
        var (f, role, states, path, window) = found;
        return Evidence<ObservedNode>.Known(new ObservedNode(0, null, 0, role, states, f.Name, f.Description, f.Bounds,
            Identity(window, f, path), f.NativeRole, f.NativeSubrole, Detail(f), NoProperties));
    }

    /// <summary>The focused element's facts, role and states (read while it is alive), its index path and its window.</summary>
    private static unsafe (AxNodeFacts, RoleResolution, StateResolution, string, WindowId)? Focused()
    {
        using var system = CFRef.Own(AX.AXUIElementCreateSystemWide());
        AX.AXUIElementSetMessagingTimeout(system.Ptr, AxCall.MessagingTimeoutSeconds);
        var focused = AxCall.Copy(system.Ptr, "AXFocusedUIElement");
        if (!focused.IsKnown) return null;
        using var el = focused.Value!;
        int pid;
        if (AX.AXUIElementGetPid(el.Ptr, &pid) != AXError.Success) return null;
        var windowAttr = AxCall.Copy(el.Ptr, "AXWindow");
        if (!windowAttr.IsKnown) return null;
        using var window = windowAttr.Value!;

        // The window's element, one the app lists, and its title make the window id (as ListWindows encodes it).
        using var app = App(pid);
        var windows = Windows(app);
        if (!windows.IsKnown) return null;
        var index = windows.Value!.FindIndex(w => CF.CFEqual(w.Ptr, window.Ptr) != 0);
        foreach (var w in windows.Value) w.Dispose();
        if (index < 0) return null;
        var title = AxCall.CopyText(window.Ptr, "AXTitle");
        var id = EncodeWindow(pid, LibC.ProcessStart(pid), AxElements.Remember(window.Ptr), title.IsKnown ? title.Value : null);

        if (PathTo(window.Ptr, el.Ptr) is not { } path) return null;
        var facts = AxNodeFacts.Read(el, null);
        var role = RoleResolver.Resolve(AccessibilityPlatform.Ax, facts);
        return (facts, role, States(role.Role, facts, Evidence<Rect>.Unknown("not read")), path, id);
    }

    /// <summary>
    /// The index path (<c>0.3.1</c>) of an element in its window: walk up AXParent to the window, finding each element among
    /// its parent's children. Null when the window is not reached.
    /// </summary>
    private static string? PathTo(nint window, nint element)
    {
        var parts = new List<int>();
        var current = CFRef.Retain(element);
        for (var depth = 0; depth < 256; depth++)
        {
            if (CF.CFEqual(current.Ptr, window) != 0)
            {
                current.Dispose();
                parts.Reverse();
                return "0" + string.Concat(parts.Select(p => "." + p.ToString(CultureInfo.InvariantCulture)));
            }
            var parent = AxCall.Copy(current.Ptr, "AXParent");
            if (!parent.IsKnown) { current.Dispose(); return null; }
            var kids = AxNodeFacts.Children(parent.Value!.Ptr);
            var at = kids.IsKnown ? kids.Value!.FindIndex(k => CF.CFEqual(k.Ptr, current.Ptr) != 0) : -1;
            if (kids.IsKnown) foreach (var k in kids.Value!) k.Dispose();
            current.Dispose();
            if (at < 0) { parent.Value.Dispose(); return null; }
            parts.Add(at);
            current = parent.Value;
        }
        current.Dispose();
        return null;
    }
}
