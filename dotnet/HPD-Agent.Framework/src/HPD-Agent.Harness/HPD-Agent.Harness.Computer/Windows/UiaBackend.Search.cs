using System.Globalization;
using System.Runtime.InteropServices.Marshalling;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

// Search (FindAllBuildCache), the focused element (GetFocusedElement), the menu bar, subtree roots and the app name
// (accessibility-vocabulary.yaml search, menus, tree; window-vocabulary.yaml queries.focused_element, queries.window_app).
internal sealed partial class UiaBackend
{
    public async ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        if (!TryDecodeWindow(window, out var pid, out var start, out var hwnd))
            return new SearchResult(window, [], 0, false, "not a UIA window id", "native");
        if (ProcessStart(pid) != start)
            return new SearchResult(window, [], 0, false, "the window's process exited or was restarted", "native");

        await PageAsync(pid, start, hwnd, deadline, cancellationToken).ConfigureAwait(false);
        var found = await UiaCall.Run(() =>
        {
            var scope = search.Root is { } root ? RootElement(window, hwnd, root) : _automation.ElementFromHandleBuildCache(new HWND(hwnd), _cache);
            if (scope is null) return null;
            // Control types as property conditions, within the control view; names, states and roles that depend on more
            // than the control type are matched on the results (spec search.native.uia).
            var condition = _automation.get_ControlViewCondition();
            var types = (search.Roles ?? new HashSet<Role>())
                .SelectMany(r => NativeRoleRules.Uia.Where(rule => rule.Role == r).Select(rule => rule.NativeRole))
                .Distinct(StringComparer.Ordinal)
                .Select(ControlTypeId).OfType<int>().ToList();
            if (search.Roles is { Count: > 0 } && types.Count == 0) return [];
            if (types.Count > 0)
            {
                IUIAutomationCondition? any = null;
                foreach (var t in types)
                {
                    var one = _automation.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_ControlTypePropertyId, ComVariant.Create(t));
                    any = any is null ? one : _automation.CreateOrCondition(any, one);
                }
                condition = _automation.CreateAndCondition(condition, any!);
            }
            var array = scope.FindAllBuildCache(TreeScope.TreeScope_Descendants, condition, _cache);
            var list = new List<IUIAutomationElement>();
            var count = array?.get_Length() ?? 0;
            for (var i = 0; i < count && list.Count <= search.MaxNodes; i++) list.Add(array!.GetElement(i));
            return list;
        }, deadline, cancellationToken).ConfigureAwait(false);
        if (found.IsKnown && found.Value is null) return new SearchResult(window, [], 0, false, TreeQuery.StaleRoot, "native");
        if (!found.IsKnown) return await ElementSearchRunner.WalkAsync(this, window, search, deadline, cancellationToken).ConfigureAwait(false);

        var nodes = new List<ObservedNode>();
        var elements = new Dictionary<ElementIdentity, (IUIAutomationElement El, UiaNodeFacts Facts)>(ReferenceEqualityComparer.Instance);
        string? incomplete = found.Value!.Count > search.MaxNodes ? "max_nodes" : null;
        foreach (var el in found.Value.Take(search.MaxNodes))
        {
            if (deadline.Expired) { incomplete = "deadline"; break; }
            var f = UiaNodeFacts.FromCache(el, null);
            // Only the matches that are kept pay for their properties and an index path.
            var node = await NodeAsync(window, hwnd, el, f, null, needPath: false, deadline, cancellationToken).ConfigureAwait(false);
            if (node is null || !ElementSearchRunner.Matches(node, search)) continue;
            nodes.Add(node);
            elements[node.Identity] = (el, f);
        }
        var result = ElementSearchRunner.Select(window, nodes, search, incomplete is null, incomplete, "native");
        var withPaths = new List<ObservedNode>(result.Matches.Count);
        // For a few matches it is quicker to count each one's place.
        var places = result.Matches.Count > 4 ? await PlacesAsync(window, hwnd, deadline, cancellationToken).ConfigureAwait(false) : [];
        foreach (var kept in result.Matches)
        {
            var (el, f) = elements[kept.Identity];
            var m = search.Properties is { Count: > 0 } wanted ? kept with { Properties = await ReadPropertiesAsync(el, f, wanted, deadline, cancellationToken).ConfigureAwait(false) } : kept;
            var path = f.RuntimeId is { IsKnown: true, Value: { } id } && places.TryGetValue(id, out var place) && place is not null
                ? Evidence<string?>.Known(place) : await UiaCall.Run(() => IndexPathOf(hwnd, el), deadline, cancellationToken).ConfigureAwait(false);
            withPaths.Add(path is { IsKnown: true, Value: { } p } ? m with { Identity = WithPath(m.Identity, p) } : m);
        }
        return result with { Matches = withPaths };
    }

    public async ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        var read = await UiaCall.Run(() => _automation.GetFocusedElementBuildCache(_cache), deadline, cancellationToken).ConfigureAwait(false);
        if (!read.IsKnown || read.Value is null) return Evidence<ObservedNode>.Unknown(read.IsKnown ? "nothing has focus" : read.Reason);
        var el = read.Value;
        var top = await UiaCall.Run(() => TopLevel(el), deadline, cancellationToken).ConfigureAwait(false);
        if (!top.IsKnown || top.Value == 0) return Evidence<ObservedNode>.Unknown("the focused element's window is not known");
        var f = UiaNodeFacts.FromCache(el, null);
        var pid = f.Number("ProcessId");
        if (!pid.IsKnown) return Evidence<ObservedNode>.Unknown("the focused element has no process id");
        var window = EncodeWindow((int)pid.Value, ProcessStart((int)pid.Value), top.Value);
        var node = await NodeAsync(window, top.Value, el, f, null, needPath: true, deadline, cancellationToken).ConfigureAwait(false);
        return node is null ? Evidence<ObservedNode>.Unknown("the focused element could not be placed in its window") : Evidence<ObservedNode>.Known(node);
    }

    public async ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default)
    {
        // A MenuBar control in the window (spec menus.bar.uia); the system menu bar of a classic window is one too.
        var found = await FindAsync(window, new ElementSearch(Roles: new HashSet<Role> { Role.MenuBar }, Limit: 8), deadline, cancellationToken).ConfigureAwait(false);
        // Skip the title bar's system menu (AutomationId "SystemMenuBar"): it is not the app's menu.
        var bar = found.Matches.FirstOrDefault(n => !(n.Identity.Fields.TryGetValue("automation_id", out var id) && id == "SystemMenuBar"));
        if (bar is not null) return Evidence<ObservedNode>.Known(bar with { Index = 0 });
        return found.Complete ? Evidence<ObservedNode>.Absent("the window has no menu bar") : Evidence<ObservedNode>.Unknown(found.IncompleteReason);
    }

    // ---------------------------------------------------------------- helpers

    private async Task<ObservedNode?> NodeAsync(WindowId window, nint hwnd, IUIAutomationElement el, UiaNodeFacts f, IReadOnlySet<Property>? properties, bool needPath, Deadline d, CancellationToken ct)
    {
        if (f.NativeRole is null) return null;
        var role = RoleOf(f);
        var states = States(role.Role, f);
        var props = properties is { Count: > 0 } wanted ? await ReadPropertiesAsync(el, f, wanted, d, ct).ConfigureAwait(false) : NoProperties;
        var identity = Identity(window, f, "");
        if (needPath)
        {
            var path = await UiaCall.Run(() => IndexPathOf(hwnd, el), d, ct).ConfigureAwait(false);
            if (path is not { IsKnown: true, Value: { } p }) return null;
            identity = WithPath(identity, p);
        }
        return new ObservedNode(0, null, 0, role, states, f.Name, f.Description, f.Bounds, identity, f.NativeRole, null, Detail(f, all: false), props);
    }

    private static ElementIdentity WithPath(ElementIdentity identity, string path) =>
        identity with { Fields = new Dictionary<string, string>(identity.Fields, StringComparer.Ordinal) { ["index_path"] = path } };

    /// <summary>The element a tree or search starts at: the root's own element, or null when it is gone.</summary>
    private IUIAutomationElement? RootElement(WindowId window, nint hwnd, ElementIdentity root) =>
        root.Window == window ? Locate(hwnd, root) : null;

    private IUIAutomationElement? FindByRuntimeId(nint hwnd, string runtimeId)
    {
        if (runtimeId.Length == 0) return null;
        var window = _automation.ElementFromHandle(new HWND(hwnd));
        var all = window.FindAllBuildCache(TreeScope.TreeScope_Descendants, _automation.get_ControlViewCondition(), _idOnly);
        var n = all?.get_Length() ?? 0;
        for (var i = 0; i < n; i++)
        {
            var e = all!.GetElement(i);
            if (UiaNodeFacts.CachedRuntimeId(e) is { IsKnown: true } id && id.Value == runtimeId) return e.BuildUpdatedCache(_cache);
        }
        return null;
    }

    /// <summary>
    /// The control-view index path (<c>0.3.1</c>) from the window to the element, which <see cref="ResolveAsync"/> follows
    /// back: walk up to the window, counting previous siblings at each level. Null when the element is not in the window.
    /// </summary>
    private string? IndexPathOf(nint hwnd, IUIAutomationElement el)
    {
        var window = _automation.ElementFromHandle(new HWND(hwnd));
        var parts = new List<string>();
        var current = el;
        for (var depth = 0; depth < 256; depth++)
        {
            if (_automation.CompareElements(current, window)) { parts.Reverse(); return "0" + string.Concat(parts); }
            if (depth == 0 && el.GetCurrentPattern(UIA_PATTERN_ID.UIA_GridItemPatternId) is IUIAutomationGridItemPattern cell
                && _walker.GetParentElement(el) is { } table && _walker.GetFirstChildElement(table) is null)
            {
                parts.Add(CellStep(cell.get_CurrentRow(), cell.get_CurrentColumn()));
                current = table;
                continue;
            }
            var index = 0;
            for (var s = _walker.GetPreviousSiblingElement(current); s is not null; s = _walker.GetPreviousSiblingElement(s)) index++;
            parts.Add("." + index.ToString(CultureInfo.InvariantCulture));
            current = _walker.GetParentElement(current);
            if (current is null) return null;
        }
        return null;
    }

    /// <summary>The top-level window handle an element is in (GetAncestor GA_ROOT of its nearest window handle).</summary>
    private unsafe nint TopLevel(IUIAutomationElement el)
    {
        for (var e = el; e is not null; e = _walker.GetParentElement(e))
        {
            var h = (nint)e.get_CurrentNativeWindowHandle().Value;
            if (h != 0) return (nint)PInvoke.GetAncestor(new HWND(h), global::Windows.Win32.UI.WindowsAndMessaging.GET_ANCESTOR_FLAGS.GA_ROOT).Value;
        }
        return 0;
    }

    private static int? ControlTypeId(string name) =>
        Enum.TryParse<UIA_CONTROLTYPE_ID>("UIA_" + name + "ControlTypeId", out var id) ? (int)id : null;

    /// <summary>The process image's file name without extension: the app name on Windows (spec queries.window_app.windows).</summary>
    internal static unsafe Evidence<string> ProcessName(int pid)
    {
        var h = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h.IsNull) return Evidence<string>.Unknown("the process cannot be opened");
        try
        {
            var buffer = stackalloc char[1024];
            var size = 1024u;
            if (!PInvoke.QueryFullProcessImageName(h, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, new PWSTR(buffer), &size))
                return Evidence<string>.Unknown("the process image name cannot be read");
            var path = new string(buffer, 0, (int)size);
            return Evidence<string>.Known(Path.GetFileNameWithoutExtension(path));
        }
        finally
        {
            PInvoke.CloseHandle(h);
        }
    }
}
