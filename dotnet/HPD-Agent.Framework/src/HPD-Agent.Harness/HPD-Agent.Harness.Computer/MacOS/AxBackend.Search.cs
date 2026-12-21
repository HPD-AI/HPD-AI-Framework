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
        var read = await AxCall.Run(() =>
        {
            var bar = MenuBar(pid);
            if (bar.IsKnown) { using var b = bar.Value!; return Evidence<AxNodeFacts>.Known(AxNodeFacts.Read(b, null)); }
            return bar.IsAbsent ? Evidence<AxNodeFacts>.Absent(bar.Reason) : Evidence<AxNodeFacts>.Unknown(bar.Reason);
        }, deadline, cancellationToken).ConfigureAwait(false);
        if (!read.IsKnown) return read.IsAbsent ? Evidence<ObservedNode>.Absent("the application has no menu bar") : Evidence<ObservedNode>.Unknown(read.Reason);
        var f = read.Value!;
        var role = RoleResolver.Resolve(AccessibilityPlatform.Ax, f);
        return Evidence<ObservedNode>.Known(new ObservedNode(0, null, 0, role, States(role.Role, f, Evidence<Rect>.Unknown("menu bar")), f.Name, f.Description, f.Bounds,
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

    /// <summary>The focused element of the focused application (AXFocusedUIElement on the system-wide element).</summary>
    public async ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        var read = await AxCall.Run(() => Evidence<(AxNodeFacts, string, WindowId)?>.Known(Focused()), deadline, cancellationToken).ConfigureAwait(false);
        if (!read.IsKnown) return Evidence<ObservedNode>.Unknown(read.Reason);
        if (read.Value is not { } found) return Evidence<ObservedNode>.Unknown("nothing reports focus, or its window is not known");
        var (f, path, window) = found;
        var role = RoleResolver.Resolve(AccessibilityPlatform.Ax, f);
        return Evidence<ObservedNode>.Known(new ObservedNode(0, null, 0, role, States(role.Role, f, Evidence<Rect>.Unknown("not read")), f.Name, f.Description, f.Bounds,
            Identity(window, f, path), f.NativeRole, f.NativeSubrole, Detail(f), NoProperties));
    }

    private static unsafe (AxNodeFacts, string, WindowId)? Focused()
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

        // The window's place among the app's windows, and its title, make the window id (as ListWindows encodes it).
        using var app = App(pid);
        var windows = Windows(app);
        if (!windows.IsKnown) return null;
        var index = windows.Value!.FindIndex(w => CF.CFEqual(w.Ptr, window.Ptr) != 0);
        foreach (var w in windows.Value) w.Dispose();
        if (index < 0) return null;
        var title = AxCall.CopyText(window.Ptr, "AXTitle");
        var id = EncodeWindow(pid, LibC.ProcessStart(pid), index, title.IsKnown ? title.Value : null);

        // The index path: walk up AXParent to the window, finding each element among its parent's children.
        var parts = new List<int>();
        var current = CFRef.Retain(el.Ptr);
        for (var depth = 0; depth < 256; depth++)
        {
            if (CF.CFEqual(current.Ptr, window.Ptr) != 0)
            {
                current.Dispose();
                parts.Reverse();
                return (AxNodeFacts.Read(el, null), "0" + string.Concat(parts.Select(p => "." + p.ToString(CultureInfo.InvariantCulture))), id);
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
