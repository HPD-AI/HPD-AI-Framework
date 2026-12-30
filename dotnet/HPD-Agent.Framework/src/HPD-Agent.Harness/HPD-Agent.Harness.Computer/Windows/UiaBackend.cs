using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>A UIA element resolved live, immediately before acting on it.</summary>
[SupportedOSPlatform("windows10.0")]
internal sealed class UiaElement : LiveElement
{
    internal UiaElement(ElementIdentity identity, IUIAutomationElement element, UiaNodeFacts facts, RoleResolution role, nint hwnd) : base(identity)
    {
        Element = element;
        Facts = facts;
        Role = role;
        Window = hwnd;
    }

    internal IUIAutomationElement Element { get; }
    /// <summary>The same element made from its older interface, once that turned out to say more (<see cref="UiaBackend"/> tables).</summary>
    internal IUIAutomationElement? Bridged { get; set; }
    internal UiaNodeFacts Facts { get; }
    internal nint Window { get; }
    public RoleResolution Role { get; }
}

/// <summary>
/// The Windows UI Automation backend. Roles and states come from the generated vocabulary
/// through <see cref="RoleResolver"/> and <see cref="StateResolver"/>; actions follow the
/// generated UIA route ladders and are verified by reading the element back. Every element
/// is read through one cache request (one cross-process round trip), and every call is
/// bounded by the caller's <see cref="Deadline"/> and by UIA's own timeouts.
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal sealed partial class UiaBackend : IAccessibilityBackend, IAccessibilityEvents
{


    private readonly IUIAutomation2 _automation;
    private readonly IUIAutomationTreeWalker _walker;
    private readonly IUIAutomationCacheRequest _cache;
    private readonly IUIAutomationCacheRequest _idOnly;

    private UiaBackend(IUIAutomation2 automation)
    {
        _automation = automation;
        _walker = automation.get_ControlViewWalker();
        _cache = UiaProperties.CreateCacheRequest(automation);
        _withChildren = UiaProperties.CreateCacheRequest(automation, TreeScope.TreeScope_Element | TreeScope.TreeScope_Children);
        _below = UiaProperties.CreateCacheRequest(automation, TreeScope.TreeScope_Subtree);
        IUIAutomationCacheRequest Only(TreeScope scope, params UIA_PROPERTY_ID[] ids)
        {
            var request = automation.CreateCacheRequest();
            foreach (var id in ids) request.AddProperty(id);
            request.put_TreeScope(scope);
            return request;
        }
        _idOnly = Only(TreeScope.TreeScope_Element, UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId);
        _idsBelow = Only(TreeScope.TreeScope_Subtree, UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId);
        _values = Only(TreeScope.TreeScope_Element, UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId, UIA_PROPERTY_ID.UIA_ValueValuePropertyId);
        IUIAutomationCondition Says(UIA_PROPERTY_ID id, bool value) => automation.CreatePropertyCondition(id, ComVariant.Create(value));
        _hasOpenValue = automation.CreateAndCondition(automation.get_ControlViewCondition(),
            automation.CreateAndCondition(Says(UIA_PROPERTY_ID.UIA_IsPasswordPropertyId, false), Says(UIA_PROPERTY_ID.UIA_IsValuePatternAvailablePropertyId, true)));
    }

    public AccessibilityPlatform Platform => AccessibilityPlatform.Uia;

    public BackendCapabilities Capabilities { get; } = new(
        NativeActionRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Uia && r.Steps.Length > 0).Select(r => r.Action)
            .Concat([AccessibleAction.Check, AccessibleAction.Uncheck]).ToHashSet(),
        new HashSet<string> { "read back after every action", "process generation checked before every action", "AutoSetFocus off" });

    /// <summary>
    /// Creates the UIA client. Pattern calls do not move focus (AutoSetFocus off)
    /// and a hung provider fails after two seconds instead of thirty.
    /// </summary>
    public static async Task<UiaBackend> ConnectAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException("The UI Automation backend needs Windows 10 or later.");
        var created = await UiaCall.Run(() =>
        {
            var a = CUIAutomation8.CreateInstance<IUIAutomation2>();
            a.put_AutoSetFocus(false);
            a.put_ConnectionTimeout(2000);
            a.put_TransactionTimeout(2000);
            return new UiaBackend(a);
        }, deadline, cancellationToken).ConfigureAwait(false);
        return created.IsKnown ? created.Value! : throw new InvalidOperationException($"UI Automation is unavailable ({created}).");
    }

    // ---------------------------------------------------------------- windows

    public async ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        // From the window manager, not from UI Automation: that asks every app, and one that does not answer (a button's call
        // that waits for its dialog holds up the app's accessibility) would hide every window, the dialog included.
        var tops = await UiaCall.Run(TopWindows, deadline, cancellationToken).ConfigureAwait(false);
        if (!tops.IsKnown) return new WindowInventory([], false, [$"desktop: {tops}"]);
        nint foreground; unsafe { foreground = (nint)PInvoke.GetForegroundWindow().Value; }
        var windows = new List<WindowInfo>();
        foreach (var (hwnd, pid, title, bounds) in tops.Value!)
            windows.Add(new WindowInfo(EncodeWindow(pid, ProcessStart(pid), hwnd), pid, Evidence<string>.Known(title), bounds, Evidence<bool>.Known(hwnd == foreground), ProcessName(pid),
                PInvoke.IsHungAppWindow(new HWND(hwnd))));
        return new WindowInventory(windows, true, []);
    }

    /// <summary>
    /// The windows on the desktop, front to back. One that another window owns is a window of its own when it has a title bar,
    /// as a dialog does: it has the focus, and input is sent to it. A tooltip or drop-down has none.
    /// </summary>
    private static unsafe List<(nint Hwnd, int Pid, string Title, Evidence<Rect> Bounds)> TopWindows()
    {
        const int Limit = 5000; // the order can change while it is read
        var found = new List<(nint, int, string, Evidence<Rect>)>();
        var had = new HashSet<nint>();
        var seen = 0;
        var text = new char[1024];
        for (var w = PInvoke.GetTopWindow(default); !w.IsNull && seen < Limit; w = PInvoke.GetWindow(w, GET_WINDOW_CMD.GW_HWNDNEXT), seen++)
        {
            if (!PInvoke.IsWindowVisible(w) || !had.Add((nint)w.Value)) continue;
            if (!PInvoke.GetWindow(w, GET_WINDOW_CMD.GW_OWNER).IsNull && Win32InputBackend.ClassOf(w) != "#32768" // a menu
                && ((uint)PInvoke.GetWindowLong(w, WINDOW_LONG_PTR_INDEX.GWL_STYLE) & (uint)WINDOW_STYLE.WS_CAPTION) != (uint)WINDOW_STYLE.WS_CAPTION) continue;
            // An app from the store that is suspended, or a window on another virtual desktop, is visible and yet not shown.
            int cloaked = 0;
            if (PInvoke.DwmGetWindowAttribute(w, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(int)).Succeeded && cloaked != 0) continue;
            uint pid;
            if (PInvoke.GetWindowThreadProcessId(w, &pid) == 0) continue; // it closed since
            int n;
            fixed (char* p = text) n = PInvoke.GetWindowText(w, p, text.Length);
            var bounds = !PInvoke.GetWindowRect(w, out var r) ? Evidence<Rect>.Unknown("the window rect is unreadable")
                : r.right <= r.left || r.bottom <= r.top ? Evidence<Rect>.Absent("empty bounds")
                : Evidence<Rect>.Known(new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top));
            found.Add(((nint)w.Value, (int)pid, new string(text, 0, Math.Max(0, n)), bounds));
        }
        return found;
    }

    // ---------------------------------------------------------------- tree

    public async ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(window, out var pid, out var start, out var hwnd))
            return new ObservedTree(window, [], false, "not a UIA window id");
        if (ProcessStart(pid) != start)
            return new ObservedTree(window, [], false, "the window's process exited or was restarted");

        await PageAsync(pid, start, hwnd, deadline, cancellationToken).ConfigureAwait(false);

        // A subtree starts at the root's index path; a root that is gone is unknown, never an empty subtree.
        var rootRead = await UiaCall.Run(() => query.Root is { } r ? RootElement(window, hwnd, r) : _automation.ElementFromHandleBuildCache(new HWND(hwnd), _cache), deadline, cancellationToken).ConfigureAwait(false);
        if (query.Root is not null && (rootRead.IsAbsent || rootRead is { IsKnown: true, Value: null })) return new ObservedTree(window, [], false, TreeQuery.StaleRoot);
        if (!rootRead.IsKnown) return new ObservedTree(window, [], false, $"window: {rootRead}");
        var rootIndex = query.Root is { } q && q.Fields.TryGetValue("index_path", out var ri) ? ri : "0";
        Role? rootParentRole = query.Root is { } qr && qr.Fields.TryGetValue("parent_role", out var prt) && RoleInfo.TryParse(prt, out var prr) ? prr : null;

        var whole = await AtOnceAsync(window, rootRead.Value!, query, deadline, cancellationToken).ConfigureAwait(false);
        var values = whole is not null && query.Properties?.Contains(Property.Value) == true
            ? (await UiaCall.Run(() => ValuesBelow(whole), deadline, cancellationToken).ConfigureAwait(false)).Value : null;

        var nodes = new List<ObservedNode>();
        string? incomplete = null;
        var (fits, deepest) = (true, 0);
        var stack = new Stack<(IUIAutomationElement El, int? Parent, int Depth, Role? ParentRole, string Index)>();
        stack.Push((whole ?? rootRead.Value!, null, 0, rootParentRole, rootIndex));
        while (stack.Count > 0)
        {
            if (nodes.Count >= query.MaxNodes) { incomplete = "max_nodes"; fits = false; break; }
            if (deadline.Expired) { incomplete = "deadline"; fits = false; break; }
            var (el, parent, depth, parentRole, index) = stack.Pop();
            var f = UiaNodeFacts.FromCache(el, parentRole);
            var role = RoleOf(f);
            var states = States(role.Role, f);
            var me = nodes.Count;
            var props = query.Properties is { Count: > 0 } wanted
                ? await ReadPropertiesAsync(el, f, wanted, deadline, cancellationToken, values).ConfigureAwait(false)
                : NoProperties;
            nodes.Add(new ObservedNode(me, parent, depth, role, states, f.Name, f.Description, f.Bounds, Identity(window, f, index), f.NativeRole, null, Detail(f, query.NativeFacts), props));

            deepest = Math.Max(deepest, depth);
            if (depth + 1 > query.MaxDepth) { fits = false; incomplete ??= Unwalked(nodes, me, new WalkCut(WalkCut.MaxDepth, null, "the walk's depth limit")); continue; }
            // A virtualizing container lists only realized items: what is missing is unknown, not absent (lessons ledger E4).
            var virtualized = !Virtualization.Detect(AccessibilityPlatform.Uia, role.Role, f).IsFalse();
            // Read one past the limit to tell "exactly at the limit" from "more"; never overflow (int.MaxValue + 1 read nothing).
            var limit = virtualized ? query.MaxManagedChildren : query.MaxNodes;
            var listsAll = !virtualized && Array.IndexOf(VirtualizationInfo.Collections, role.Role) < 0 && !f.Is("FrameworkId", "VCL");
            var kids = await ChildrenAsync(el, whole is not null, listsAll, ChildReadLimit(limit), deadline, cancellationToken).ConfigureAwait(false);
            fits &= kids.IsKnown && kids.Value!.Count <= limit && !MayHoldMore(role.Role, f, kids.Value.Count);
            if (!kids.IsKnown) { incomplete ??= Unwalked(nodes, me, new WalkCut(WalkCut.Unreadable, null, $"children unreadable ({kids})")); continue; }
            // A closed menu: its child count, not its items (projection.closed_menus.walk_skip); never the walk's root.
            if (ProjectionRules.WalkSkips(role.Role, states, root: me == 0, parent: nodes[me].Parent is { } up ? nodes[up].Role.Role : null))
            {
                nodes[me] = nodes[me] with { Unwalked = new WalkCut(WalkCut.ClosedMenu, kids.Value!.Count, "a menu nobody opened") };
                continue;
            }
            if (virtualized) incomplete ??= Unwalked(nodes, me, new WalkCut(WalkCut.Virtualized, null,
                kids.Value!.Count > limit ? $"more than {limit} realized items" : "only realized items are listed"));
            var children = kids.Value!.Count > limit ? kids.Value.GetRange(0, limit) : kids.Value;
            for (var i = children.Count - 1; i >= 0; i--)
                stack.Push((children[i], me, depth + 1, role.Role, $"{index}.{i.ToString(CultureInfo.InvariantCulture)}"));
        }
        if (query.Root is null && !(_extents.TryGetValue(window, out var last) && last == TooMuch))
        {
            if (fits) _extents[window] = (nodes.Count, deepest);
            else _extents.TryRemove(window, out _);
        }
        return new ObservedTree(window, nodes, incomplete is null, incomplete);
    }

    /// <summary>Marks a node whose children the walk did not all read, and returns the reason for the tree's.</summary>
    private static string Unwalked(List<ObservedNode> nodes, int index, WalkCut cut)
    {
        nodes[index] = nodes[index] with { Unwalked = cut };
        return cut.ToString();
    }

    internal static int ChildReadLimit(int limit) => limit >= int.MaxValue - 1 ? int.MaxValue : Math.Max(limit, 0) + 1;

    private List<IUIAutomationElement> Children(IUIAutomationElement el, int max)
    {
        var list = new List<IUIAutomationElement>();
        for (var c = _walker.GetFirstChildElementBuildCache(el, _cache); c is not null && list.Count < max; c = _walker.GetNextSiblingElementBuildCache(c, _cache))
            list.Add(c);
        return list;
    }

    /// <summary>
    /// The role from the generated rules. UI Automation does not say whether an edit control takes several lines; the
    /// control's own window style does (spec textbox.uia).
    /// </summary>
    private static RoleResolution RoleOf(UiaNodeFacts f)
    {
        const int EsMultiline = 0x0004;
        var role = RoleResolver.Resolve(AccessibilityPlatform.Uia, f);
        if (role is not { Role: Role.TextBox, Variant: null } || f.Number("NativeWindowHandle") is not { IsKnown: true, Value: not 0 } handle) return role;
        var hwnd = new HWND((nint)(long)handle.Value);
        return Win32InputBackend.ClassOf(hwnd).Contains("EDIT", StringComparison.OrdinalIgnoreCase)
            && (PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE) & EsMultiline) != 0 ? role with { Variant = "multiline" } : role;
    }

    /// <summary>States from the generated UIA rules; the spec has no hand-written UIA hooks.</summary>
    private static StateResolution States(Role role, UiaNodeFacts f) => StateResolver.Resolve(AccessibilityPlatform.Uia, role, f);

    /// <summary>Secure, or not known not to be, through the generated rules (<see cref="StateResolution.MayBeSecure"/>).</summary>
    private static bool SecureOrUnknown(UiaNodeFacts f) => States(RoleOf(f).Role, f).MayBeSecure;

    /// <summary>
    /// Raw native facts kept for diagnostics, conformance recording and the presentation's rules. A fact that could not be
    /// read has no key (unknown), never an empty list (none). Values of secure fields are never read.
    /// </summary>
    private static Dictionary<string, IReadOnlyList<string>> Detail(UiaNodeFacts f, bool all)
    {
        var d = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (f.Patterns.IsKnown) d["patterns"] = f.Patterns.Value!.Order(StringComparer.Ordinal).ToArray();
        if (!all) return d;
        foreach (var (name, e) in f.Properties)
            d["property." + name] = [e.IsKnown ? "known" : e.IsAbsent ? "absent" : "unknown", e.Value ?? e.Reason ?? ""];
        return d;
    }

    private static ElementIdentity Identity(WindowId window, UiaNodeFacts f, string index)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["index_path"] = index };
        if (f.NativeRole is { } r) fields["role"] = r;
        // The parent's canonical role, so a parent-dependent rule (a tab in a tablist) resolves the same way again.
        if (f.ParentRole is { } pr) fields["parent_role"] = RoleInfo.Token(pr);
        if (f.Name is { IsKnown: true, Value.Length: > 0 } n) fields["name"] = n.Value!;
        if (f.AutomationId is { IsKnown: true, Value.Length: > 0 } a) fields["automation_id"] = a.Value!;
        // The control's own window, for input routes that post to it (not used to match the element again).
        if (f.Number("NativeWindowHandle") is { IsKnown: true } h && h.Value != 0)
            fields["native_window"] = ((long)h.Value).ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        return new ElementIdentity(window, f.RuntimeId.IsKnown ? f.RuntimeId.Value! : "", fields);
    }

    // ---------------------------------------------------------------- properties

    private static readonly IReadOnlyDictionary<Property, Evidence<string>> NoProperties = new Dictionary<Property, Evidence<string>>();

    public async ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not UiaElement el) throw new ArgumentException("Not a UIA element.", nameof(element));
        var fresh = await UiaCall.Run(() => UiaNodeFacts.FromCache(el.Element.BuildUpdatedCache(_cache), null), deadline, cancellationToken).ConfigureAwait(false);
        if (!fresh.IsKnown) return properties.Distinct().ToDictionary(p => p, _ => fresh.IsAbsent ? Evidence<string>.Absent(fresh.Reason) : Evidence<string>.Unknown(fresh.Reason));
        return await ReadPropertiesAsync(el.Element, fresh.Value!, properties, deadline, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Members this backend reads for a property source; a unit test checks the generated sources against it.</summary>
    internal static bool Handles(PropertySource s) =>
        s.Kind == PropertySourceKind.Property && (s.Decode is null or "heading_level") && s.Members.All(m => UiaProperties.NotCached.Contains(m) || UiaProperties.Read.Any(r => r.Name == m));

    private ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(IUIAutomationElement el, UiaNodeFacts f, IEnumerable<Property> properties, Deadline deadline, CancellationToken ct, Dictionary<string, Evidence<string>>? values = null) =>
        PropertyResolver.ResolveAllAsync(AccessibilityPlatform.Uia, properties, f, SecureOrUnknown(f), async source =>
        {
            if (!Handles(source)) return Evidence<string>.Unknown($"source {string.Join("+", source.Members)} not handled by the UIA backend");
            var member = source.Members[0];
            if (source.Members.Count == 2) // a range: two numbers
            {
                var lo = f.Number(source.Members[0]);
                var hi = f.Number(source.Members[1]);
                return lo.IsKnown && hi.IsKnown ? Evidence<string>.Known(PropertyFormat.Range(lo.Value, hi.Value)) : Evidence<string>.Unknown("range unreadable");
            }
            if (member == "BoundingRectangle") return f.Bounds.Map(PropertyFormat.Rect);
            if (member == "ValueValue") // never cached with the rest; the resolver has already refused a secure element
            {
                // One read with the window; a text that may be cut is asked for by itself.
                if (values is not null && f.RuntimeId is { IsKnown: true, Value: { } id } && values.TryGetValue(id, out var held) && !(held.Value?.Length >= ValueCap)) return held;
                var got = await UiaCall.Run(() => LiveValue(el, f), deadline, ct).ConfigureAwait(false);
                return got.IsKnown ? got.Value : got.IsAbsent ? Evidence<string>.Absent(got.Reason) : Evidence<string>.Unknown(got.Reason);
            }
            var e = f.Prop(member);
            if (source.Decode == "heading_level" && e.IsKnown)
                return e.Value!.StartsWith("HeadingLevel", StringComparison.Ordinal) && int.TryParse(e.Value.AsSpan("HeadingLevel".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? Evidence<string>.Known(PropertyFormat.Integer(n))
                    : Evidence<string>.Absent("not a heading");
            return e;
        });

    // ---------------------------------------------------------------- resolve

    public async ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(identity.Window, out var pid, out var start, out var hwnd)) return Evidence<LiveElement>.Absent("not a UIA window id");
        if (ProcessStart(pid) != start) return Evidence<LiveElement>.Absent("stale: the window's process exited or was restarted");
        if (PInvoke.IsHungAppWindow(new HWND(hwnd))) return Evidence<LiveElement>.Unknown("the window is not responding");

        var found = await UiaCall.Run(() => Locate(hwnd, identity), deadline, cancellationToken).ConfigureAwait(false);
        if (found.IsAbsent) return Evidence<LiveElement>.Absent(found.Reason == "gone" ? "stale: the element is gone" : found.Reason);
        if (!found.IsKnown) return Evidence<LiveElement>.Unknown(found.Reason);
        if (found.Value is not { } el) return Evidence<LiveElement>.Absent("stale: the element is gone");
        var f = UiaNodeFacts.FromCache(el, identity.Fields.TryGetValue("parent_role", out var pr) && RoleInfo.TryParse(pr, out var parentRole) ? parentRole : null);
        if (identity.Fields.TryGetValue("role", out var role) && role != f.NativeRole)
            return Evidence<LiveElement>.Absent($"stale: role changed from {role} to {f.NativeRole}");
        // Names are stable labels for controls; values never identify an element (lessons ledger E3).
        if (identity.Fields.TryGetValue("name", out var name) && f.Name.IsKnown && name != f.Name.Value)
            return Evidence<LiveElement>.Absent("stale: name changed");
        if (identity.Fields.TryGetValue("automation_id", out var aid) && f.AutomationId.IsKnown && aid != f.AutomationId.Value)
            return Evidence<LiveElement>.Absent("stale: automation id changed");
        return Evidence<LiveElement>.Known(new UiaElement(identity, el, f, RoleOf(f), hwnd));
    }

    /// <summary>
    /// The element an identity names (accessibility-vocabulary.yaml resolution): the one with its runtime id, at its place or
    /// wherever it moved to. When no element has that id, the application removed or rebuilt it, and what is now at its place
    /// is accepted only when the identity says nothing else had its role and label (the caller compares them).
    /// </summary>
    private IUIAutomationElement? Locate(nint hwnd, ElementIdentity identity)
    {
        var path = identity.Fields.GetValueOrDefault("index_path");
        var at = path is null ? null : Walk(hwnd, path);
        if (identity.NativeId.Length == 0) return at;
        if (at is not null && UiaNodeFacts.CachedRuntimeId(at) is { IsKnown: true } id && id.Value == identity.NativeId) return at;
        return FindByRuntimeId(hwnd, identity.NativeId) ?? (identity.Fields.ContainsKey(ElementIdentity.Unique) || path == "0" || path!.Contains('c', StringComparison.Ordinal) ? at : null);
    }

    /// <summary>Follows an index path (<c>0.3.1</c>) from the window; null when a step no longer exists.</summary>
    private IUIAutomationElement? Walk(nint hwnd, string path)
    {
        IUIAutomationElement? el = _automation.ElementFromHandle(new HWND(hwnd));
        foreach (var part in path.Split('.').Skip(1))
        {
            if (part.StartsWith('c'))
            {
                if ((el = CellAt(el, part)) is null) return null;
                continue;
            }
            var i = int.Parse(part, CultureInfo.InvariantCulture);
            el = _walker.GetFirstChildElement(el);
            for (var k = 0; k < i && el is not null; k++) el = _walker.GetNextSiblingElement(el);
            if (el is null) return null;
        }
        return el!.BuildUpdatedCache(_cache);
    }

    // ---------------------------------------------------------------- actions

    public async ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not UiaElement el) throw new ArgumentException("Not a UIA element.", nameof(element));
        var route = $"uia.{AccessibleActionInfo.Token(request.Action)}";

        // Composites (check, uncheck) run in the shared executor, from the generated rule: a radio button
        // tries toggle, then select, then press (WinForms' Select does nothing; its default action clicks).
        if (ActionReadback.Composite(request.Action) is { } composite)
            return await CompositeAction.RunAsync(composite, el.Role.Role, States(el.Role.Role, el.Facts), route,
                (step, verify, c) => PerformStepAsync(el, step, verify, deadline, c), cancellationToken).ConfigureAwait(false);
        return await PerformStepAsync(el, request, null, deadline, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One plain action through the generated ladder, verified by its own read-back rule or <paramref name="verify"/>.</summary>
    private async Task<Outcome> PerformStepAsync(UiaElement el, AccessibleActionRequest request, ReadbackRule? verify, Deadline deadline, CancellationToken cancellationToken)
    {
        var route = $"uia.{AccessibleActionInfo.Token(request.Action)}";
        var ladder = NativeActionRoutes.All.FirstOrDefault(r => r.Action == request.Action && r.Platform == AccessibilityPlatform.Uia);
        if (ladder is null || ladder.Steps.Length == 0) return Outcome.Refused(RefusalCode.ActionUnsupported, route);
        if (PInvoke.IsHungAppWindow(new HWND(el.Window)))
            return Outcome.Refused(RefusalCode.InputBusy, route, "The window is not responding; nothing was sent.");

        if (request.Action is not (AccessibleAction.Scroll or AccessibleAction.ScrollIntoView or AccessibleAction.MoveWindow or AccessibleAction.ResizeWindow)
            && Win32InputBackend.DialogOver(el.Window) is { } dialog) return Readback.DialogOpen(route, dialog);

        var before = Snapshot(el, el.Facts, ActionReadback.For(request.Action)?.Proof ?? ReadbackProof.None).Value!;
        if (verify is null && Readback.AlreadyDone(request, route, before) is { } done) return done;
        if (Readback.Disabled(request, AccessibilityPlatform.Uia, el.Role.Role, route, before) is { } disabled) return disabled;
        // The call says it is done and the older interface repeats the new text, while the sheet keeps the old (live Windows run).
        if (request.Action == AccessibleAction.SetValue
            && await UiaCall.Run(() => IsBridgedCell(el.Element, el.Facts), deadline, cancellationToken).ConfigureAwait(false) is { IsKnown: true, Value: true })
            return Outcome.Refused(RefusalCode.ActionUnsupported, route, "This spreadsheet's cells cannot be set directly; nothing was sent. Type into the cell with mode replace, then press enter.");
        foreach (var step in ladder.Steps)
        {
            var rung = Rung(el, step, request);
            if (rung is null) continue; // this rung does not apply to this element
            var (how, act) = rung.Value;
            var stepRoute = $"{route}:{step.Target}.{how}";
            var delivered = await DeliverAsync(el.Window, act, deadline, cancellationToken).ConfigureAwait(false);
            if (delivered.IsAbsent && delivered.Reason is "not supported" or "invalid operation" or "not enabled")
                return Outcome.Refused(RefusalCode.ActionUnsupported, stepRoute, $"The provider refused the call ({delivered.Reason}); nothing changed.");
            if (!delivered.IsKnown)
                return Outcome.Uncertain(stepRoute, delivered.Reason);
            var proven = await VerifyAsync(el, request, stepRoute, before, deadline, cancellationToken, verify).ConfigureAwait(false);
            return ladder.SelectsIn is { } box && el.Facts.Has("SelectionItem") ? await CloseAfterChoiceAsync(el, box, proven, deadline, cancellationToken).ConfigureAwait(false) : proven;
        }
        return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"No UIA route for {AccessibleActionInfo.Token(request.Action)} applies to this {el.Facts.NativeRole}.");
    }

    /// <summary>The list an option was chosen in is closed, as a click on the option does.</summary>
    private async Task<Outcome> CloseAfterChoiceAsync(UiaElement option, Role box, Outcome chose, Deadline deadline, CancellationToken ct)
    {
        var found = await UiaCall.Run(() =>
        {
            var e = _walker.GetParentElementBuildCache(option.Element, _cache);
            for (var up = 0; e is not null && up < 6; up++, e = _walker.GetParentElementBuildCache(e, _cache))
                if (UiaNodeFacts.FromCache(e, null) is var f && RoleOf(f) is var role && role.Role == box)
                    return new UiaElement(option.Identity, e, f, role, option.Window);
            return null;
        }, deadline, ct).ConfigureAwait(false);
        if (found is not { IsKnown: true, Value: { } dropdown } || !States(dropdown.Role.Role, dropdown.Facts).Present.Contains(State.Expanded)) return chose;
        var closed = await PerformStepAsync(dropdown, new AccessibleActionRequest(AccessibleAction.Collapse), null, deadline, ct).ConfigureAwait(false);
        return closed.Effect == ActionEffect.Confirmed ? chose : chose with { Hint = "The option is chosen; its dropdown is still open." };
    }

    /// <summary>The call for one ladder rung on this element, or null when the rung does not apply.</summary>
    private (string How, Action Act)? Rung(UiaElement el, ActionStep step, AccessibleActionRequest request)
    {
        var f = el.Facts;
        var e = el.Element;
        if (step.Child is not null) return null; // a step on a child must never run on the element itself
        if (!step.AppliesTo(el.Role.Role, f)) return null; // role limits and preconditions (spec when:)
        if (step.Mechanism == "element_call" && step.Target == "SetFocus") return ("SetFocus", e.SetFocus);
        // An element method that is not a pattern (spec actions.show_menu.uia: IUIAutomationElement3.ShowContextMenu, Windows 8+).
        if (step.Mechanism == "method" && step.Target == "IUIAutomationElement3.ShowContextMenu")
            return e is IUIAutomationElement3 e3 ? ("ShowContextMenu", e3.ShowContextMenu) : null;
        if (step.Mechanism == "win32" && step.Target == "SetWindowPos")
        {
            // Placement without activation (spec move_window / resize_window): flags come from the spec.
            if (!Readback.TryPair(request.Value, out var a, out var b)) return null;
            if (f.Number("NativeWindowHandle") is not { IsKnown: true } handle || handle.Value == 0) return null;
            SET_WINDOW_POS_FLAGS flags = 0;
            foreach (var name in step.Arguments)
                if (Enum.TryParse<SET_WINDOW_POS_FLAGS>(name, out var flag)) flags |= flag;
                else return null; // a flag the metadata does not know: do not guess
            var hwnd = new HWND((nint)(long)handle.Value);
            var (x, y, cx, cy) = step.Call == "resize" ? (0, 0, (int)a, (int)b) : ((int)a, (int)b, 0, 0);
            return ($"SetWindowPos({step.Call} {(int)a},{(int)b})", () =>
            {
                if (!PInvoke.SetWindowPos(hwnd, default, x, y, cx, cy, flags)) throw new COMException("SetWindowPos failed.", unchecked((int)0x80004005));
            });
        }
        if (step.Mechanism != "pattern" || !f.Has(step.Target)) return null;

        switch (step.Target, step.Call)
        {
            case ("Invoke", "Invoke"):
                // Windows Forms runs the handler inside the call. When that asks a question, the call returns, and the app's
                // accessibility answers again, only once it is answered. The same click as a message does not wait.
                if (f.Is("FrameworkId", "WinForm") && FormsClick(e, f) is { } click)
                    return (click.How, () => { if (!click.Send()) Pattern<IUIAutomationInvokePattern>(e, UIA_PATTERN_ID.UIA_InvokePatternId).Invoke(); });
                return ("Invoke", () => Pattern<IUIAutomationInvokePattern>(e, UIA_PATTERN_ID.UIA_InvokePatternId).Invoke());
            case ("Toggle", "Toggle"):
                return ("Toggle", () => Pattern<IUIAutomationTogglePattern>(e, UIA_PATTERN_ID.UIA_TogglePatternId).Toggle());
            case ("ExpandCollapse", "Expand"):
                return ("Expand", () => Pattern<IUIAutomationExpandCollapsePattern>(e, UIA_PATTERN_ID.UIA_ExpandCollapsePatternId).Expand());
            case ("ExpandCollapse", "Collapse"):
                return ("Collapse", () => Pattern<IUIAutomationExpandCollapsePattern>(e, UIA_PATTERN_ID.UIA_ExpandCollapsePatternId).Collapse());
            case ("SelectionItem", "Select"):
                return ("Select", () => Pattern<IUIAutomationSelectionItemPattern>(e, UIA_PATTERN_ID.UIA_SelectionItemPatternId).Select());
            case ("SelectionItem", "AddToSelection"):
                return ("AddToSelection", () => Pattern<IUIAutomationSelectionItemPattern>(e, UIA_PATTERN_ID.UIA_SelectionItemPatternId).AddToSelection());
            case ("Value", "SetValue") when request.Value is not null:
                return ("SetValue", () => SetValue(Pattern<IUIAutomationValuePattern>(e, UIA_PATTERN_ID.UIA_ValuePatternId), request.Value));
            case ("RangeValue", "SetValue"):
            {
                if (request.Action is AccessibleAction.Increment or AccessibleAction.Decrement)
                {
                    var current = f.Number("RangeValueValue");
                    var small = f.Number("RangeValueSmallChange");
                    if (!current.IsKnown) return null;
                    var inc = small.IsKnown && small.Value > 0 ? small.Value : 1;
                    var target = request.Action == AccessibleAction.Increment ? current.Value + inc : current.Value - inc;
                    return ($"SetValue({target.ToString(CultureInfo.InvariantCulture)})", () => Pattern<IUIAutomationRangeValuePattern>(e, UIA_PATTERN_ID.UIA_RangeValuePatternId).SetValue(target));
                }
                if (!double.TryParse(request.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return null;
                return ($"SetValue({v.ToString(CultureInfo.InvariantCulture)})", () => Pattern<IUIAutomationRangeValuePattern>(e, UIA_PATTERN_ID.UIA_RangeValuePatternId).SetValue(v));
            }
            case ("LegacyIAccessible", "DoDefaultAction"):
                return ("DoDefaultAction", () => Pattern<IUIAutomationLegacyIAccessiblePattern>(e, UIA_PATTERN_ID.UIA_LegacyIAccessiblePatternId).DoDefaultAction());
            case ("LegacyIAccessible", "Select"):
                return ("Select", () => Pattern<IUIAutomationLegacyIAccessiblePattern>(e, UIA_PATTERN_ID.UIA_LegacyIAccessiblePatternId).Select(3)); // SELFLAG_TAKEFOCUS | SELFLAG_TAKESELECTION
            case ("LegacyIAccessible", "SetValue") when request.Value is not null:
                return ("SetValue", () => LegacySetValue(Pattern<IUIAutomationLegacyIAccessiblePattern>(e, UIA_PATTERN_ID.UIA_LegacyIAccessiblePatternId), request.Value));
            case ("Scroll", "Scroll") when ScrollAmounts(request.Value) is { } amounts:
                return ($"Scroll({request.Value})", () => Pattern<IUIAutomationScrollPattern>(e, UIA_PATTERN_ID.UIA_ScrollPatternId).Scroll(amounts.H, amounts.V));
            case ("Scroll", "SetScrollPercent") when double.TryParse(request.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent):
                return ($"SetScrollPercent({percent.ToString(CultureInfo.InvariantCulture)})", () => Pattern<IUIAutomationScrollPattern>(e, UIA_PATTERN_ID.UIA_ScrollPatternId).SetScrollPercent(-1, percent)); // -1 = UIA_ScrollPatternNoScroll
            case ("VirtualizedItem", "Realize"):
                return ("Realize", () => Pattern<IUIAutomationVirtualizedItemPattern>(e, UIA_PATTERN_ID.UIA_VirtualizedItemPatternId).Realize());
            case ("ScrollItem", "ScrollIntoView"):
                return ("ScrollIntoView", () => Pattern<IUIAutomationScrollItemPattern>(e, UIA_PATTERN_ID.UIA_ScrollItemPatternId).ScrollIntoView());
            case ("Transform", "Move") when Readback.TryPair(request.Value, out var mx, out var my):
                return ($"Move({mx},{my})", () => Pattern<IUIAutomationTransformPattern>(e, UIA_PATTERN_ID.UIA_TransformPatternId).Move(mx, my));
            case ("Transform", "Resize") when Readback.TryPair(request.Value, out var rw, out var rh):
                return ($"Resize({rw},{rh})", () => Pattern<IUIAutomationTransformPattern>(e, UIA_PATTERN_ID.UIA_TransformPatternId).Resize(rw, rh));
            case ("Window", "SetWindowVisualState") when step.Arguments.FirstOrDefault() is { } visual && Enum.TryParse<WindowVisualState>("WindowVisualState_" + visual, out var state):
                return ($"SetWindowVisualState({visual})", () => Pattern<IUIAutomationWindowPattern>(e, UIA_PATTERN_ID.UIA_WindowPatternId).SetWindowVisualState(state));
            case ("Window", "Close"):
                return ("Close", () => Pattern<IUIAutomationWindowPattern>(e, UIA_PATTERN_ID.UIA_WindowPatternId).Close());
            default:
                return null;
        }
    }

    /// <summary>A click on a Windows Forms button, or on an item of its tool bars and menus, as messages. Null for anything else.</summary>
    private (string How, Func<bool> Send)? FormsClick(IUIAutomationElement e, UiaNodeFacts f)
    {
        if (f.Number("NativeWindowHandle") is { IsKnown: true, Value: not 0 } own)
        {
            var button = new HWND((nint)(long)own.Value);
            return Win32InputBackend.ClassOf(button).Contains(".BUTTON.", StringComparison.OrdinalIgnoreCase) ? ("BM_CLICK", () => PInvoke.PostMessage(button, PInvoke.BM_CLICK, 0, 0)) : null;
        }
        if (f.NativeRole is not ("Button" or "MenuItem" or "SplitButton") || f.Is("IsOffscreen", "true") || f.Bounds is not { IsKnown: true, Value: { } at }) return null;
        return ("click message", () =>
        {
            for (var up = _walker.GetParentElement(e); up is not null; up = _walker.GetParentElement(up))
                if (up.get_CurrentNativeWindowHandle() is { IsNull: false } bar)
                {
                    if (!PInvoke.GetWindowRect(bar, out var r) || (UIA_CONTROLTYPE_ID)up.get_CurrentControlType() is not (UIA_CONTROLTYPE_ID.UIA_ToolBarControlTypeId or UIA_CONTROLTYPE_ID.UIA_MenuBarControlTypeId
                        or UIA_CONTROLTYPE_ID.UIA_MenuControlTypeId or UIA_CONTROLTYPE_ID.UIA_StatusBarControlTypeId)) return false;
                    var p = new System.Drawing.Point((int)(at.X + at.Width / 2), (int)(at.Y + at.Height / 2));
                    if (p.X < r.left || p.X >= r.right || p.Y < r.top || p.Y >= r.bottom) return false;
                    PInvoke.ScreenToClient(bar, ref p);
                    var where = (nint)((p.Y << 16) | (p.X & 0xFFFF));
                    return PInvoke.PostMessage(bar, PInvoke.WM_MOUSEMOVE, 0, where) && PInvoke.PostMessage(bar, PInvoke.WM_LBUTTONDOWN, 1, where) && PInvoke.PostMessage(bar, PInvoke.WM_LBUTTONUP, 0, where);
                }
            return false;
        });
    }

    private static T Pattern<T>(IUIAutomationElement e, UIA_PATTERN_ID id) where T : class =>
        e.GetCurrentPattern(id) as T ?? throw new COMException("Pattern not available.", unchecked((int)PInvoke.UIA_E_NOTSUPPORTED));

    private static unsafe void SetValue(IUIAutomationValuePattern pattern, string value)
    {
        var bstr = Marshal.StringToBSTR(value);
        try { pattern.SetValue(new BSTR(bstr)); }
        finally { Marshal.FreeBSTR(bstr); }
    }

    private static unsafe void LegacySetValue(IUIAutomationLegacyIAccessiblePattern pattern, string value)
    {
        fixed (char* p = value) pattern.SetValue(p);
    }

    /// <summary>Scroll direction tokens: up, down, left, right (a page), or with a <c>line-</c> prefix (a line).</summary>
    private static (ScrollAmount H, ScrollAmount V)? ScrollAmounts(string? value) => value switch
    {
        "up" => (ScrollAmount.ScrollAmount_NoAmount, ScrollAmount.ScrollAmount_LargeDecrement),
        "down" => (ScrollAmount.ScrollAmount_NoAmount, ScrollAmount.ScrollAmount_LargeIncrement),
        "left" => (ScrollAmount.ScrollAmount_LargeDecrement, ScrollAmount.ScrollAmount_NoAmount),
        "right" => (ScrollAmount.ScrollAmount_LargeIncrement, ScrollAmount.ScrollAmount_NoAmount),
        "line-up" => (ScrollAmount.ScrollAmount_NoAmount, ScrollAmount.ScrollAmount_SmallDecrement),
        "line-down" => (ScrollAmount.ScrollAmount_NoAmount, ScrollAmount.ScrollAmount_SmallIncrement),
        "line-left" => (ScrollAmount.ScrollAmount_SmallDecrement, ScrollAmount.ScrollAmount_NoAmount),
        "line-right" => (ScrollAmount.ScrollAmount_SmallIncrement, ScrollAmount.ScrollAmount_NoAmount),
        _ => null,
    };

    /// <summary>The shared read-back (spec <c>actions.*.readback</c>) over fresh UIA reads of this element.</summary>
    private Task<Outcome> VerifyAsync(UiaElement el, AccessibleActionRequest request, string route, ElementSnapshot before, Deadline deadline, CancellationToken ct, ReadbackRule? verify = null)
    {
        var proof = ActionReadback.For(request.Action)?.Proof ?? ReadbackProof.None;
        return Readback.VerifyAsync(request, route, before,
            async c =>
            {
                var facts = await UiaCall.Run(() => UiaNodeFacts.FromCache(el.Element.BuildUpdatedCache(_cache), null), deadline, c).ConfigureAwait(false);
                if (!facts.IsKnown) return facts.IsAbsent ? Evidence<ElementSnapshot>.Absent(facts.Reason) : Evidence<ElementSnapshot>.Unknown(facts.Reason);
                return proof == ReadbackProof.ValueEquals && !SecureOrUnknown(facts.Value!) && facts.Value!.Has("Value")
                    ? await SnapshotWithValueAsync(el, facts.Value, deadline, c).ConfigureAwait(false)
                    : Snapshot(el, facts.Value!, proof);
            },
            async c =>
            {
                var inv = await ListWindowsAsync(deadline, c).ConfigureAwait(false);
                if (!inv.Complete) return Evidence<bool>.Unknown("the window listing was incomplete");
                return Evidence<bool>.Known(inv.Windows.All(w => !TryDecodeWindow(w.Id, out _, out _, out var h) || h != el.Window));
            },
            deadline, ct, verify);
    }

    /// <summary>
    /// The element in canonical terms for <see cref="Readback"/>, from one cached read. The text value
    /// is not part of the cache (it is never read for a secure field); see <see cref="SnapshotWithValueAsync"/>.
    /// </summary>
    private static Evidence<ElementSnapshot> Snapshot(UiaElement el, UiaNodeFacts f, ReadbackProof proof)
    {
        var scroll = f.Has("Scroll")
            ? f.Prop("ScrollVerticalScrollPercent") is { IsKnown: true } v && f.Prop("ScrollHorizontalScrollPercent") is { IsKnown: true } h
                ? Evidence<string>.Known($"v={v.Value},h={h.Value}") : Evidence<string>.Unknown("scroll percent unreadable")
            : Evidence<string>.Absent("no Scroll pattern");
        var number = f.Has("RangeValue") ? f.Number("RangeValueValue") : Evidence<double>.Absent("no RangeValue pattern");
        var text = proof == ReadbackProof.ValueEquals ? Evidence<string>.Unknown("not read") : Evidence<string>.Absent("not needed");
        var states = States(el.Role.Role, f);
        return Evidence<ElementSnapshot>.Known(new ElementSnapshot(states, text, number, scroll, states.MayBeSecure) { Bounds = f.Bounds });
    }

    private async Task<Evidence<ElementSnapshot>> SnapshotWithValueAsync(UiaElement el, UiaNodeFacts f, Deadline d, CancellationToken ct)
    {
        var got = await UiaCall.Run(() => LiveValue(el.Element, f), d, ct).ConfigureAwait(false);
        var text = got.IsKnown ? got.Value : got.IsAbsent ? Evidence<string>.Absent(got.Reason) : Evidence<string>.Unknown(got.Reason);
        return Evidence<ElementSnapshot>.Known(Snapshot(el, f, ReadbackProof.ValueEquals).Value! with { Text = text });
    }

    /// <summary>UIA gives a native edit control's value up to this many UTF-16 units and does not say that it stopped (spec native_edit_read).</summary>
    private const int ValueCap = 4096;

    /// <summary>The element's value now, whole: a native edit control is asked for its text itself once the value may be cut.</summary>
    private static Evidence<string> LiveValue(IUIAutomationElement e, UiaNodeFacts? facts = null)
    {
        if (BridgedText(e, facts) is { } text) return Evidence<string>.Known(text);
        var v = e.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_ValueValuePropertyId);
        Evidence<string> value;
        try { value = UiaProperties.Render("ValueValue", ref v); }
        finally { v.Dispose(); }
        if (!value.IsKnown || value.Value!.Length < ValueCap) return value;
        var hwnd = e.get_CurrentNativeWindowHandle();
        if (hwnd.IsNull || !Win32InputBackend.ClassOf(hwnd).Contains("EDIT", StringComparison.OrdinalIgnoreCase)) return value;
        return EditText(hwnd) is { } whole ? Evidence<string>.Known(whole) : Evidence<string>.Unknown($"the control's text beyond {ValueCap} characters did not answer");
    }

    private static unsafe string? EditText(HWND edit)
    {
        nuint length, copied;
        const SEND_MESSAGE_TIMEOUT_FLAGS Flags = SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG;
        if (PInvoke.SendMessageTimeout(edit, PInvoke.WM_GETTEXTLENGTH, 0, 0, Flags, 1000, &length) == 0) return null;
        var buffer = new char[(int)length + 1];
        fixed (char* p = buffer)
            return PInvoke.SendMessageTimeout(edit, PInvoke.WM_GETTEXT, (nuint)buffer.Length, (nint)p, Flags, 1000, &copied) == 0 ? null : new string(p, 0, Math.Min((int)copied, (int)length));
    }

    /// <summary>
    /// Runs an action's call. One that opens a dialog may not return until the dialog is answered: the app did act once its
    /// window stops taking input, so that ends the wait too.
    /// </summary>
    private static async Task<Evidence<bool>> DeliverAsync(nint window, Action act, Deadline deadline, CancellationToken ct)
    {
        var root = PInvoke.GetAncestor(new HWND(window), GET_ANCESTOR_FLAGS.GA_ROOT);
        var took = PInvoke.IsWindowEnabled(root);
        var call = UiaCall.Run(() => { act(); return true; }, deadline, ct);
        while (took && await Task.WhenAny(call, Task.Delay(50, ct)).ConfigureAwait(false) != call)
            if (!PInvoke.IsWindowEnabled(root) && PInvoke.IsWindow(root)) return Evidence<bool>.Known(true);
        return await call.ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- identity helpers

    private static unsafe nint Hwnd(IUIAutomationElement e) => (nint)e.get_CachedNativeWindowHandle().Value;

    private static WindowId EncodeWindow(int pid, long start, nint hwnd) =>
        new(string.Join('|', "uia", pid.ToString(CultureInfo.InvariantCulture), start.ToString(CultureInfo.InvariantCulture), ((long)hwnd).ToString("X", CultureInfo.InvariantCulture)));

    internal static bool TryDecodeWindow(WindowId id, out int pid, out long start, out nint hwnd)
    {
        pid = 0; start = 0; hwnd = 0;
        var p = id.Value.Split('|');
        if (p.Length != 4 || p[0] != "uia"
            || !int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)
            || !long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out start)
            || !long.TryParse(p[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h)) return false;
        hwnd = (nint)h;
        return hwnd != 0;
    }

    /// <summary>
    /// The process creation time. A pid alone can be reused; pid plus creation time is the
    /// process generation that corroborates a window's identity. -1 when it cannot be read.
    /// </summary>
    internal static unsafe long ProcessStart(int pid)
    {
        var h = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h.IsNull) return -1;
        try
        {
            System.Runtime.InteropServices.ComTypes.FILETIME created, exited, kernel, user;
            if (!PInvoke.GetProcessTimes(h, &created, &exited, &kernel, &user)) return -1;
            return ((long)(uint)created.dwHighDateTime << 32) | (uint)created.dwLowDateTime;
        }
        finally
        {
            PInvoke.CloseHandle(h);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
