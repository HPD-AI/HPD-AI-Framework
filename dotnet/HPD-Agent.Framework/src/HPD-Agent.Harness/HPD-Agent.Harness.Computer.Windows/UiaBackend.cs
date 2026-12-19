using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>A UIA element resolved live, immediately before acting on it.</summary>
[SupportedOSPlatform("windows10.0")]
public sealed class UiaElement : LiveElement
{
    internal UiaElement(ElementIdentity identity, IUIAutomationElement element, UiaNodeFacts facts, RoleResolution role, nint hwnd) : base(identity)
    {
        Element = element;
        Facts = facts;
        Role = role;
        Window = hwnd;
    }

    internal IUIAutomationElement Element { get; }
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
public sealed class UiaBackend : IAccessibilityBackend
{
    private static readonly TimeSpan ReadbackWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReadbackPoll = TimeSpan.FromMilliseconds(50);

    // LegacyIAccessibleState bits (oleacc STATE_SYSTEM_*), used by the spec's hand-written hooks.
    private const int StateSystemPressed = (int)global::Windows.Win32.UI.Controls.COMBOBOXINFO_BUTTON_STATE.STATE_SYSTEM_PRESSED;
    private const int StateSystemBusy = 0x00000800;
    private const int StateSystemHasPopup = 0x40000000;

    private readonly IUIAutomation2 _automation;
    private readonly IUIAutomationTreeWalker _walker;
    private readonly IUIAutomationCacheRequest _cache;

    private UiaBackend(IUIAutomation2 automation)
    {
        _automation = automation;
        _walker = automation.get_ControlViewWalker();
        _cache = UiaProperties.CreateCacheRequest(automation);
    }

    public AccessibilityPlatform Platform => AccessibilityPlatform.Uia;

    public BackendCapabilities Capabilities { get; } = new(
        NativeActionRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Uia && r.Steps.Length > 0).Select(r => r.Action)
            .Concat([AccessibleAction.Check, AccessibleAction.Uncheck]).ToHashSet(),
        new HashSet<string> { "read back after every action", "process generation checked before every action", "AutoSetFocus off" });

    /// <summary>
    /// Creates the UIA client. Pattern calls do not move focus (AutoSetFocus off; agent-desktop
    /// A31) and a hung provider fails after two seconds instead of thirty.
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
        var tops = await UiaCall.Run(() =>
        {
            var root = _automation.GetRootElement();
            var list = new List<(UiaNodeFacts Facts, nint Hwnd)>();
            for (var w = _walker.GetFirstChildElementBuildCache(root, _cache); w is not null; w = _walker.GetNextSiblingElementBuildCache(w, _cache))
                list.Add((UiaNodeFacts.FromCache(w, null), Hwnd(w)));
            return list;
        }, deadline, cancellationToken).ConfigureAwait(false);
        if (!tops.IsKnown) return new WindowInventory([], false, [$"desktop: {tops}"]);

        nint foreground; unsafe { foreground = (nint)PInvoke.GetForegroundWindow().Value; }
        var windows = new List<WindowInfo>();
        var issues = new List<string>();
        foreach (var (f, hwnd) in tops.Value!)
        {
            var pid = f.Number("ProcessId");
            if (hwnd == 0 || !pid.IsKnown) { issues.Add($"top-level element without a window handle or process id ({f.Name})"); continue; }
            var start = ProcessStart((int)pid.Value);
            windows.Add(new WindowInfo(EncodeWindow((int)pid.Value, start, hwnd), (int)pid.Value, f.Name, f.Bounds, Evidence<bool>.Known(hwnd == foreground)));
        }
        return new WindowInventory(windows, issues.Count == 0, issues);
    }

    // ---------------------------------------------------------------- tree

    public async ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(window, out var pid, out var start, out var hwnd))
            return new ObservedTree(window, [], false, "not a UIA window id");
        if (ProcessStart(pid) != start)
            return new ObservedTree(window, [], false, "the window's process exited or was restarted");

        var rootRead = await UiaCall.Run(() => _automation.ElementFromHandleBuildCache(new HWND(hwnd), _cache), deadline, cancellationToken).ConfigureAwait(false);
        if (!rootRead.IsKnown) return new ObservedTree(window, [], false, $"window: {rootRead}");

        var nodes = new List<ObservedNode>();
        string? incomplete = null;
        var stack = new Stack<(IUIAutomationElement El, int? Parent, int Depth, Role? ParentRole, string Index)>();
        stack.Push((rootRead.Value!, null, 0, null, "0"));
        while (stack.Count > 0)
        {
            if (nodes.Count >= query.MaxNodes) { incomplete = "max_nodes"; break; }
            if (deadline.Expired) { incomplete = "deadline"; break; }
            var (el, parent, depth, parentRole, index) = stack.Pop();
            var f = UiaNodeFacts.FromCache(el, parentRole);
            var role = RoleResolver.Resolve(AccessibilityPlatform.Uia, f);
            var states = States(role.Role, f);
            var me = nodes.Count;
            nodes.Add(new ObservedNode(me, parent, depth, role, states, f.Name, f.Description, f.Bounds, Identity(window, f, index), f.NativeRole, null, Detail(f)));

            if (depth + 1 > query.MaxDepth) { incomplete ??= "max_depth"; continue; }
            // A virtualizing container lists only realized items: what is missing is unknown, not absent (lessons ledger E4).
            var virtualized = f.Has("ItemContainer");
            // Read one past the limit to tell "exactly at the limit" from "more"; never overflow (int.MaxValue + 1 read nothing).
            var limit = virtualized ? query.MaxManagedChildren : query.MaxNodes;
            var kids = await UiaCall.Run(() => Children(el, ChildReadLimit(limit)), deadline, cancellationToken).ConfigureAwait(false);
            if (!kids.IsKnown) { incomplete ??= $"children unreadable ({kids})"; continue; }
            if (virtualized) incomplete ??= kids.Value!.Count > limit ? $"virtualized: more than {limit} realized items" : "virtualized: only realized items are listed";
            var children = kids.Value!.Count > limit ? kids.Value.GetRange(0, limit) : kids.Value;
            for (var i = children.Count - 1; i >= 0; i--)
                stack.Push((children[i], me, depth + 1, role.Role, $"{index}.{i.ToString(CultureInfo.InvariantCulture)}"));
        }
        return new ObservedTree(window, nodes, incomplete is null, incomplete);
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
    /// States whose UIA rule carries a hand-written hook. Read from the rules themselves: the
    /// resolver lists a hook only for rules without conditions, and the checked/pressed rules have
    /// conditions (first Windows run: radio B was selected but not reported checked).
    /// </summary>
    private static readonly HashSet<State> HookedStates = NativeStateRules.Uia.Where(r => r.Hook is not null).Select(r => r.State).ToHashSet();

    /// <summary>Generated rules first, then the spec's hand-written hooks for this platform.</summary>
    private static StateResolution States(Role role, UiaNodeFacts f)
    {
        var resolved = StateResolver.Resolve(AccessibilityPlatform.Uia, role, f);
        var s = resolved with { Hooks = new HashSet<State>(resolved.Hooks.Concat(HookedStates)) };
        var present = new HashSet<State>(s.Present);
        // states.checked uia hook: a radio button reports selection, not toggle state.
        if (role == Role.Radio && s.Hooks.Contains(State.Checked) && f.Is("SelectionItemIsSelected", "true")) present.Add(State.Checked);
        if (f.Number("LegacyIAccessibleState") is { IsKnown: true } legacy)
        {
            var bits = (int)legacy.Value;
            if (role == Role.Button && s.Hooks.Contains(State.Pressed) && (bits & StateSystemPressed) != 0) present.Add(State.Pressed);
            if (s.Hooks.Contains(State.Busy) && (bits & StateSystemBusy) != 0) present.Add(State.Busy);
            if (s.Hooks.Contains(State.HasPopup) && (bits & StateSystemHasPopup) != 0) present.Add(State.HasPopup);
        }
        var unknown = new HashSet<State>(s.Unknown);
        unknown.ExceptWith(present);
        return new StateResolution(present, unknown, s.Hooks);
    }

    /// <summary>Raw native facts kept for diagnostics and conformance recording. Values of secure fields are never read.</summary>
    private static Dictionary<string, IReadOnlyList<string>> Detail(UiaNodeFacts f)
    {
        var d = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["patterns"] = f.Patterns.IsKnown ? f.Patterns.Value!.Order(StringComparer.Ordinal).ToArray() : [],
        };
        foreach (var (name, e) in f.Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
            d["property." + name] = [e.IsKnown ? "known" : e.IsAbsent ? "absent" : "unknown", e.Value ?? e.Reason ?? ""];
        return d;
    }

    private static ElementIdentity Identity(WindowId window, UiaNodeFacts f, string index)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["index_path"] = index };
        if (f.NativeRole is { } r) fields["role"] = r;
        if (f.Name is { IsKnown: true, Value.Length: > 0 } n) fields["name"] = n.Value!;
        if (f.AutomationId is { IsKnown: true, Value.Length: > 0 } a) fields["automation_id"] = a.Value!;
        return new ElementIdentity(window, f.RuntimeId.IsKnown ? f.RuntimeId.Value! : "", fields);
    }

    // ---------------------------------------------------------------- resolve

    public async ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(identity.Window, out var pid, out var start, out var hwnd)) return Evidence<LiveElement>.Absent("not a UIA window id");
        if (ProcessStart(pid) != start) return Evidence<LiveElement>.Absent("stale: the window's process exited or was restarted");
        if (PInvoke.IsHungAppWindow(new HWND(hwnd))) return Evidence<LiveElement>.Unknown("the window is not responding");
        if (!identity.Fields.TryGetValue("index_path", out var path)) return Evidence<LiveElement>.Absent("no index path");

        var found = await UiaCall.Run(() => Walk(hwnd, path), deadline, cancellationToken).ConfigureAwait(false);
        if (found.IsAbsent) return Evidence<LiveElement>.Absent(found.Reason == "gone" ? "stale: the element is gone" : found.Reason);
        if (!found.IsKnown) return Evidence<LiveElement>.Unknown(found.Reason);
        if (found.Value is not { } el) return Evidence<LiveElement>.Absent("stale: the element is gone");
        var f = UiaNodeFacts.FromCache(el, null);
        if (identity.Fields.TryGetValue("role", out var role) && role != f.NativeRole)
            return Evidence<LiveElement>.Absent($"stale: role changed from {role} to {f.NativeRole}");
        // Names are stable labels for controls; values never identify an element (lessons ledger E3).
        if (identity.Fields.TryGetValue("name", out var name) && f.Name.IsKnown && name != f.Name.Value)
            return Evidence<LiveElement>.Absent("stale: name changed");
        if (identity.Fields.TryGetValue("automation_id", out var aid) && f.AutomationId.IsKnown && aid != f.AutomationId.Value)
            return Evidence<LiveElement>.Absent("stale: automation id changed");
        // A different runtime id is a re-created element: accept it only when it carries a label that matched.
        if (identity.NativeId.Length > 0 && f.RuntimeId.IsKnown && f.RuntimeId.Value != identity.NativeId
            && !identity.Fields.ContainsKey("name") && !identity.Fields.ContainsKey("automation_id"))
            return Evidence<LiveElement>.Absent("stale: the element was re-created and has no label to confirm it");
        return Evidence<LiveElement>.Known(new UiaElement(identity, el, f, RoleResolver.Resolve(AccessibilityPlatform.Uia, f), hwnd));
    }

    /// <summary>Follows an index path (<c>0.3.1</c>) from the window; null when a step no longer exists.</summary>
    private IUIAutomationElement? Walk(nint hwnd, string path)
    {
        IUIAutomationElement? el = _automation.ElementFromHandle(new HWND(hwnd));
        foreach (var part in path.Split('.').Skip(1))
        {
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

        if (request.Action is AccessibleAction.Check or AccessibleAction.Uncheck)
        {
            // Composite: read, act only if needed, verify (spec actions.check).
            var want = request.Action == AccessibleAction.Check;
            if (IsOn(el.Facts) is { } now && now == want)
                return new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, route, [new("state_readback", want ? "already checked" : "already unchecked")]);
            // A radio button is checked by selecting it and cannot be unchecked on its own.
            if (el.Role.Role == Role.Radio && !el.Facts.Has("Toggle"))
            {
                if (!want) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "A radio button is unchecked by checking another one.");
                var selected = await PerformAsync(el, new AccessibleActionRequest(AccessibleAction.Select), deadline, cancellationToken).ConfigureAwait(false);
                if (selected.Effect != ActionEffect.SuspectedNoop) return selected with { Route = route + "/" + selected.Route };
                // WinForms advertises SelectionItem on a radio button but its Select does nothing; its
                // default action clicks. Pressing a radio button can only check it, so one press, verified, is safe.
                var invoke = Rung(el, new ActionStep("pattern", "Invoke", "Invoke", [], false), new AccessibleActionRequest(AccessibleAction.Press));
                if (invoke is null) return selected with { Route = route + "/" + selected.Route };
                var pressRoute = $"{route}/{selected.Route}+Invoke.Invoke";
                var pressed = await UiaCall.Run(() => { invoke.Value.Act(); return true; }, deadline, cancellationToken).ConfigureAwait(false);
                if (!pressed.IsKnown)
                    return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, pressRoute, [], Hint: $"The press did not complete ({pressed.Reason}); read the element before retrying.");
                return await VerifyAsync(el, new AccessibleActionRequest(AccessibleAction.Select), pressRoute, deadline, cancellationToken).ConfigureAwait(false);
            }
            var toggled = await PerformAsync(el, new AccessibleActionRequest(AccessibleAction.Toggle), deadline, cancellationToken).ConfigureAwait(false);
            return toggled with { Route = route + "/" + toggled.Route };
        }

        var ladder = NativeActionRoutes.All.FirstOrDefault(r => r.Action == request.Action && r.Platform == AccessibilityPlatform.Uia);
        if (ladder is null || ladder.Steps.Length == 0) return Outcome.Refused(RefusalCode.ActionUnsupported, route);
        if (PInvoke.IsHungAppWindow(new HWND(el.Window)))
            return Outcome.Refused(RefusalCode.InputBusy, route, "The window is not responding; nothing was sent.");

        foreach (var step in ladder.Steps)
        {
            var rung = Rung(el, step, request);
            if (rung is null) continue; // this rung does not apply to this element
            var (how, act) = rung.Value;
            var stepRoute = $"{route}:{step.Target}.{how}";
            var delivered = await UiaCall.Run(() => { act(); return true; }, deadline, cancellationToken).ConfigureAwait(false);
            if (delivered.IsAbsent && delivered.Reason is "not supported" or "invalid operation" or "not enabled")
                return Outcome.Refused(RefusalCode.ActionUnsupported, stepRoute, $"The provider refused the call ({delivered.Reason}); nothing changed.");
            if (!delivered.IsKnown)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, stepRoute, [], Hint: $"The call did not complete ({delivered.Reason}); read the element before retrying.");
            return await VerifyAsync(el, request, stepRoute, deadline, cancellationToken).ConfigureAwait(false);
        }
        return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"No UIA route for {AccessibleActionInfo.Token(request.Action)} applies to this {el.Facts.NativeRole}.");
    }

    /// <summary>The call for one ladder rung on this element, or null when the rung does not apply.</summary>
    private (string How, Action Act)? Rung(UiaElement el, ActionStep step, AccessibleActionRequest request)
    {
        var f = el.Facts;
        var e = el.Element;
        if (step.Mechanism == "element_call" && step.Target == "SetFocus") return ("SetFocus", e.SetFocus);
        if (step.Mechanism != "pattern" || !f.Has(step.Target)) return null;

        switch (step.Target, step.Call)
        {
            case ("Invoke", "Invoke"):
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
            case ("Value", "SetValue") when request.Value is not null && !f.Is("ValueIsReadOnly", "true"):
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
            case ("LegacyIAccessible", "SetValue") when request.Value is not null:
                return ("SetValue", () => LegacySetValue(Pattern<IUIAutomationLegacyIAccessiblePattern>(e, UIA_PATTERN_ID.UIA_LegacyIAccessiblePatternId), request.Value));
            case ("Scroll", "Scroll") when ScrollAmounts(request.Value) is { } amounts:
                return ($"Scroll({request.Value})", () => Pattern<IUIAutomationScrollPattern>(e, UIA_PATTERN_ID.UIA_ScrollPatternId).Scroll(amounts.H, amounts.V));
            case ("Scroll", "SetScrollPercent") when double.TryParse(request.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent):
                return ($"SetScrollPercent({percent.ToString(CultureInfo.InvariantCulture)})", () => Pattern<IUIAutomationScrollPattern>(e, UIA_PATTERN_ID.UIA_ScrollPatternId).SetScrollPercent(-1, percent)); // -1 = UIA_ScrollPatternNoScroll
            case ("ScrollItem", "ScrollIntoView"):
                return ("ScrollIntoView", () => Pattern<IUIAutomationScrollItemPattern>(e, UIA_PATTERN_ID.UIA_ScrollItemPatternId).ScrollIntoView());
            case ("Window", "Close"):
                return ("Close", () => Pattern<IUIAutomationWindowPattern>(e, UIA_PATTERN_ID.UIA_WindowPatternId).Close());
            default:
                return null;
        }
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

    /// <summary>Reads the element back until the requested effect shows, or the element is gone.</summary>
    private async Task<Outcome> VerifyAsync(UiaElement el, AccessibleActionRequest request, string route, Deadline deadline, CancellationToken ct)
    {
        var before = el.Facts;
        var secure = before.IsPassword;
        if (request.Action == AccessibleAction.CloseWindow) return await VerifyClosedAsync(el, route, deadline, ct).ConfigureAwait(false);

        Func<UiaNodeFacts, Task<EvidenceItem?>>? check = request.Action switch
        {
            AccessibleAction.Toggle => f => Done(IsOn(f) is { } now && IsOn(before) is { } was && now != was ? new("state_readback", $"{(was ? "on" : "off")} -> {(now ? "on" : "off")}") : null),
            AccessibleAction.Expand => f => Done(f.Is("ExpandCollapseExpandCollapseState", "Expanded") ? new("state_readback", "expanded") : null),
            AccessibleAction.Collapse => f => Done(f.Is("ExpandCollapseExpandCollapseState", "Collapsed") ? new("state_readback", "collapsed") : null),
            AccessibleAction.Select => f => Done(f.Is("SelectionItemIsSelected", "true") ? new("state_readback", "selected") : null),
            AccessibleAction.Focus => f => Done(f.Is("HasKeyboardFocus", "true") ? new("state_readback", "focused") : null),
            AccessibleAction.ScrollIntoView => f => Done(f.Is("IsOffscreen", "false") ? new("state_readback", "on screen") : null),
            AccessibleAction.SetValue when secure => null, // never read back or echo a secure value
            AccessibleAction.SetValue => f => ValueMatchesAsync(el, f, request.Value!, deadline, ct),
            AccessibleAction.Increment or AccessibleAction.Decrement => f =>
            {
                var was = before.Number("RangeValueValue");
                var now = f.Number("RangeValueValue");
                if (!was.IsKnown || !now.IsKnown) return Done(null);
                var moved = request.Action == AccessibleAction.Increment ? now.Value > was.Value : now.Value < was.Value;
                return Done(moved ? new("value_readback", $"{was.Value.ToString(CultureInfo.InvariantCulture)} -> {now.Value.ToString(CultureInfo.InvariantCulture)}") : null);
            },
            AccessibleAction.Scroll => f => Done(
                f.Prop("ScrollVerticalScrollPercent").Value != before.Prop("ScrollVerticalScrollPercent").Value
                || f.Prop("ScrollHorizontalScrollPercent").Value != before.Prop("ScrollHorizontalScrollPercent").Value
                    ? new("scroll_readback", $"vertical {before.Prop("ScrollVerticalScrollPercent").Value} -> {f.Prop("ScrollVerticalScrollPercent").Value}") : null),
            _ => null, // press, show_menu: no generic read-back proves the effect
        };
        if (check is null)
            return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [],
                Hint: secure ? "Secure field: the value is never read back." : "Delivered; nothing on the element proves the effect. Observe the window to check.");

        var until = DateTimeOffset.UtcNow + ReadbackWindow;
        while (true)
        {
            var now = await UiaCall.Run(() => UiaNodeFacts.FromCache(el.Element.BuildUpdatedCache(_cache), null), deadline, ct).ConfigureAwait(false);
            if (now.IsAbsent && now.Reason == "gone")
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [new("element", "gone after the action")]);
            if (now.IsKnown && await check(now.Value!).ConfigureAwait(false) is { } proof)
                return new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, route, [proof]);
            if (DateTimeOffset.UtcNow >= until || deadline.Expired)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, route, [new("state_readback", now.IsKnown ? "unchanged" : now.ToString())],
                    Hint: "The readable state did not change; observe before retrying.");
            await Task.Delay(ReadbackPoll, ct).ConfigureAwait(false);
        }
    }

    private static Task<EvidenceItem?> Done(EvidenceItem? item) => Task.FromResult(item);

    private async Task<EvidenceItem?> ValueMatchesAsync(UiaElement el, UiaNodeFacts f, string expected, Deadline d, CancellationToken ct)
    {
        if (f.Has("Value"))
        {
            var got = await UiaCall.Run(() =>
            {
                var v = el.Element.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_ValueValuePropertyId);
                try { return UiaProperties.Render("ValueValue", ref v); }
                finally { v.Dispose(); }
            }, d, ct).ConfigureAwait(false);
            return got is { IsKnown: true, Value.IsKnown: true } && got.Value.Value == expected
                ? new EvidenceItem("value_readback", $"value equals the requested {expected.Length} characters") : null;
        }
        if (f.Has("RangeValue") && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var want) && f.Number("RangeValueValue") is { IsKnown: true } now)
            return Math.Abs(now.Value - want) < 1e-9 ? new EvidenceItem("value_readback", $"value {now.Value.ToString(CultureInfo.InvariantCulture)}") : null;
        return null;
    }

    /// <summary>spec actions.close_window: the window is absent from a complete window listing.</summary>
    private async Task<Outcome> VerifyClosedAsync(UiaElement el, string route, Deadline deadline, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + ReadbackWindow;
        while (true)
        {
            var inv = await ListWindowsAsync(deadline, ct).ConfigureAwait(false);
            if (inv.Complete && inv.Windows.All(w => !TryDecodeWindow(w.Id, out _, out _, out var h) || h != el.Window))
                return new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, route, [new("window_listing", "window absent from a complete listing")]);
            if (DateTimeOffset.UtcNow >= until || deadline.Expired)
                return new Outcome(Delivery.DeliveredUnverified, inv.Complete ? ActionEffect.SuspectedNoop : ActionEffect.Unverifiable, route, [],
                    Hint: inv.Complete ? "The window is still listed (it may be asking to save)." : "The window listing was incomplete.");
            await Task.Delay(ReadbackPoll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Checked or pressed from one read; for a radio button, selected. Null when not readable.</summary>
    private static bool? IsOn(UiaNodeFacts f)
    {
        if (f.Prop("ToggleToggleState") is { IsKnown: true } t) return t.Value == "On";
        if (f.Prop("SelectionItemIsSelected") is { IsKnown: true } s) return s.Value == "true";
        return null;
    }

    // ---------------------------------------------------------------- identity helpers

    private static unsafe nint Hwnd(IUIAutomationElement e) => (nint)e.get_CachedNativeWindowHandle().Value;

    private static WindowId EncodeWindow(int pid, long start, nint hwnd) =>
        new(string.Join('|', "uia", pid.ToString(CultureInfo.InvariantCulture), start.ToString(CultureInfo.InvariantCulture), ((long)hwnd).ToString("X", CultureInfo.InvariantCulture)));

    private static bool TryDecodeWindow(WindowId id, out int pid, out long start, out nint hwnd)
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
