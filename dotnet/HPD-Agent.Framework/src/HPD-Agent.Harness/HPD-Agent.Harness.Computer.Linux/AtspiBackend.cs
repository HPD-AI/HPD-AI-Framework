using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Tmds.DBus.Protocol;
using AtspiValue = HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings.Value;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>An AT-SPI object resolved live, immediately before acting on it.</summary>
public sealed class AtspiElement : LiveElement
{
    internal AtspiElement(ElementIdentity identity, AtspiNodeFacts facts, RoleResolution role) : base(identity)
    {
        Facts = facts;
        Role = role;
    }

    internal AtspiNodeFacts Facts { get; }
    public RoleResolution Role { get; }
}

/// <summary>
/// The Linux AT-SPI2 accessibility backend. Roles and states come from the generated
/// vocabulary through <see cref="RoleResolver"/> and <see cref="StateResolver"/>;
/// actions follow the generated AT-SPI route ladders and are verified by reading
/// state back. Every call is bounded by the caller's <see cref="Deadline"/>.
/// </summary>
public sealed class AtspiBackend : IAccessibilityBackend
{
    private const string RegistryBus = "org.a11y.atspi.Registry";
    private const string RootPath = "/org/a11y/atspi/accessible/root";
    private static readonly TimeSpan ReadbackWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReadbackPoll = TimeSpan.FromMilliseconds(50);

    private readonly DBusConnection _session;
    private readonly DBusConnection _a11y;
    private readonly DBus _daemon;

    private AtspiBackend(DBusConnection session, DBusConnection a11y)
    {
        _session = session;
        _a11y = a11y;
        _daemon = new DBus(a11y, "org.freedesktop.DBus", "/org/freedesktop/DBus");
    }

    public AccessibilityPlatform Platform => AccessibilityPlatform.Atspi;

    public BackendCapabilities Capabilities { get; } = new(
        NativeActionRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Atspi && r.Steps.Length > 0).Select(r => r.Action)
            .Concat([AccessibleAction.Check, AccessibleAction.Uncheck]).ToHashSet(),
        new HashSet<string> { "state readback after every action", "process generation checked before every action" });

    /// <summary>
    /// Connects to the session's accessibility bus. Turns session accessibility on the way a
    /// screen reader does (IsEnabled; never ScreenReaderEnabled, which starts Orca on GNOME).
    /// </summary>
    public static async Task<AtspiBackend> ConnectAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        var address = DBusAddress.Session ?? throw new InvalidOperationException("No D-Bus session bus (DBUS_SESSION_BUS_ADDRESS is not set).");
        var session = new DBusConnection(address);
        await session.ConnectAsync().AsTask().WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);
        await AtspiCall.Run(async () => { await new Status(session, "org.a11y.Bus", "/org/a11y/bus").SetIsEnabledAsync(true).ConfigureAwait(false); return true; }, deadline, cancellationToken).ConfigureAwait(false);
        var a11yAddress = await AtspiCall.Run(new Bus(session, "org.a11y.Bus", "/org/a11y/bus").GetAddressAsync, deadline, cancellationToken).ConfigureAwait(false);
        if (!a11yAddress.IsKnown) { session.Dispose(); throw new InvalidOperationException($"The AT-SPI bus address is unavailable ({a11yAddress})."); }
        var a11y = new DBusConnection(a11yAddress.Value!);
        await a11y.ConnectAsync().AsTask().WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);
        return new AtspiBackend(session, a11y);
    }

    // ---------------------------------------------------------------- windows

    public async ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        var apps = await AtspiCall.Run(new Accessible(_a11y, RegistryBus, RootPath).GetChildrenAsync, deadline, cancellationToken).ConfigureAwait(false);
        if (!apps.IsKnown) return new WindowInventory([], false, [$"registry: {apps}"]);
        var windows = new List<WindowInfo>();
        var issues = new List<string>();
        foreach (var (bus, path) in apps.Value!)
        {
            var pid = await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(bus), deadline, cancellationToken).ConfigureAwait(false);
            var tops = await AtspiCall.Run(new Accessible(_a11y, bus, path).GetChildrenAsync, deadline, cancellationToken).ConfigureAwait(false);
            if (!pid.IsKnown || !tops.IsKnown) { issues.Add($"{bus}: pid {pid}, windows {tops}"); continue; }
            var start = ProcessStart((int)pid.Value);
            foreach (var (wbus, wpath) in tops.Value!)
            {
                var f = await AtspiNodeFacts.ReadAsync(_a11y, wbus, wpath, null, children: false, deadline, cancellationToken).ConfigureAwait(false);
                windows.Add(new WindowInfo(EncodeWindow((int)pid.Value, start, wbus, wpath), (int)pid.Value, f.Name, f.Bounds,
                    f.States.Map(s => s.Contains("ACTIVE"))));
            }
        }
        return new WindowInventory(windows, issues.Count == 0, issues);
    }

    // ---------------------------------------------------------------- tree

    public async ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(window, out var pid, out var start, out var bus, out var path))
            return new ObservedTree(window, [], false, "not an AT-SPI window id");
        if (ProcessStart(pid) != start)
            return new ObservedTree(window, [], false, "the window's process exited or was restarted");

        var nodes = new List<ObservedNode>();
        string? incomplete = null;
        var stack = new Stack<(string Bus, ObjectPath Path, int? Parent, int Depth, Role? ParentRole, string Index)>();
        stack.Push((bus, new ObjectPath(path), null, 0, null, "0"));
        while (stack.Count > 0)
        {
            if (nodes.Count >= query.MaxNodes) { incomplete = "max_nodes"; break; }
            if (deadline.Expired) { incomplete = "deadline"; break; }
            var (b, p, parent, depth, parentRole, index) = stack.Pop();
            var f = await AtspiNodeFacts.ReadAsync(_a11y, b, p, parentRole, children: true, deadline, cancellationToken, query.MaxManagedChildren).ConfigureAwait(false);
            var role = RoleResolver.Resolve(AccessibilityPlatform.Atspi, f);
            var states = StateResolver.Resolve(AccessibilityPlatform.Atspi, role.Role, f);
            var me = nodes.Count;
            nodes.Add(new ObservedNode(me, parent, depth, role, states, f.Name, f.Description, f.Bounds, Identity(window, f, index), f.NativeRole, null, Detail(f)));
            // A large self-managed container is not walked (lessons ledger E4); its reason says how big it is.
            if (!f.Children.IsKnown) { incomplete ??= f.Children.Reason ?? "children unreadable"; continue; }
            if (f.Children.Value!.Length == 0) continue;
            if (depth + 1 > query.MaxDepth) { incomplete ??= "max_depth"; continue; }
            for (var i = f.Children.Value.Length - 1; i >= 0; i--)
                stack.Push((f.Children.Value[i].Bus, f.Children.Value[i].Path, me, depth + 1, role.Role, $"{index}.{i}"));
        }
        return new ObservedTree(window, nodes, incomplete is null, incomplete);
    }

    /// <summary>Raw native facts kept for diagnostics and conformance recording.</summary>
    private static Dictionary<string, IReadOnlyList<string>> Detail(AtspiNodeFacts f) => new(StringComparer.Ordinal)
    {
        ["states"] = f.States.IsKnown ? f.States.Value!.Order(StringComparer.Ordinal).ToArray() : [],
        ["interfaces"] = f.Interfaces.IsKnown ? f.Interfaces.Value!.Order(StringComparer.Ordinal).ToArray() : [],
        ["actions"] = f.Actions.IsKnown ? f.Actions.Value! : [],
    };

    private static ElementIdentity Identity(WindowId window, AtspiNodeFacts f, string index)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["index_path"] = index };
        if (f.NativeRole is { } r) fields["role"] = r;
        if (f.Name.IsKnown && !string.IsNullOrEmpty(f.Name.Value)) fields["name"] = f.Name.Value!;
        if (f.AccessibleId.IsKnown && !string.IsNullOrEmpty(f.AccessibleId.Value)) fields["accessible_id"] = f.AccessibleId.Value!;
        return new ElementIdentity(window, $"{f.Bus}|{f.Path}", fields);
    }

    // ---------------------------------------------------------------- resolve

    public async ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(identity.Window, out var pid, out var start, out _, out _)) return Evidence<LiveElement>.Absent("not an AT-SPI window id");
        if (ProcessStart(pid) != start) return Evidence<LiveElement>.Absent("stale: the window's process exited or was restarted");
        var sep = identity.NativeId.IndexOf('|');
        if (sep < 0) return Evidence<LiveElement>.Absent("not an AT-SPI element id");
        var f = await AtspiNodeFacts.ReadAsync(_a11y, identity.NativeId[..sep], new ObjectPath(identity.NativeId[(sep + 1)..]), null, children: false, deadline, cancellationToken).ConfigureAwait(false);
        if (f.NativeRole is null)
            return f.Name.IsAbsent ? Evidence<LiveElement>.Absent("stale: the element is gone") : Evidence<LiveElement>.Unknown("the element did not answer");
        if (identity.Fields.TryGetValue("role", out var role) && role != f.NativeRole)
            return Evidence<LiveElement>.Absent($"stale: role changed from {role} to {f.NativeRole}");
        // Names are stable labels for controls; values never identify an element (lessons ledger E3).
        if (identity.Fields.TryGetValue("name", out var name) && f.Name.IsKnown && name != f.Name.Value)
            return Evidence<LiveElement>.Absent("stale: name changed");
        var resolved = RoleResolver.Resolve(AccessibilityPlatform.Atspi, f);
        return Evidence<LiveElement>.Known(new AtspiElement(identity, f, resolved));
    }

    // ---------------------------------------------------------------- actions

    public async ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not AtspiElement el) throw new ArgumentException("Not an AT-SPI element.", nameof(element));
        var route = $"atspi.{AccessibleActionInfo.Token(request.Action)}";

        if (request.Action is AccessibleAction.Check or AccessibleAction.Uncheck)
        {
            // Composite: read, act only if needed, verify (spec actions.check).
            var want = request.Action == AccessibleAction.Check;
            if (IsOn(el.Facts) == want)
                return new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, route, [new("state_readback", want ? "already checked" : "already unchecked")]);
            var toggled = await PerformAsync(el, new AccessibleActionRequest(AccessibleAction.Toggle), deadline, cancellationToken).ConfigureAwait(false);
            return toggled with { Route = route + "/" + toggled.Route };
        }

        // Spec actions.expand/collapse: the `activate` rung means Enter on anything but an expandable element.
        if (request.Action is AccessibleAction.Expand or AccessibleAction.Collapse && !el.Facts.Has("EXPANDABLE"))
            return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"This {el.Facts.NativeRole} is not expandable.");

        var ladder = NativeActionRoutes.All.FirstOrDefault(r => r.Action == request.Action && r.Platform == AccessibilityPlatform.Atspi);
        if (ladder is null || ladder.Steps.Length == 0) return Outcome.Refused(RefusalCode.ActionUnsupported, route);

        var before = el.Facts;
        double? valueBefore = el.Facts.Implements("Value")
            ? (await AtspiCall.Run(new AtspiValue(_a11y, el.Facts.Bus, el.Facts.Path).GetCurrentValueAsync, deadline, cancellationToken).ConfigureAwait(false)).ValueOr(double.NaN)
            : null;

        foreach (var step in ladder.Steps)
        {
            var attempt = await TryStepAsync(el, step, request, valueBefore, deadline, cancellationToken).ConfigureAwait(false);
            if (attempt is null) continue; // this rung does not apply to this element
            var (delivered, how) = attempt.Value;
            var stepRoute = $"{route}:{step.Target}.{how}";
            if (!delivered.IsKnown)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, stepRoute, [], Hint: $"The call did not complete ({delivered.Reason}); read the element before retrying.");
            if (!delivered.Value)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, stepRoute, [], Hint: "The toolkit reported that the action failed; read the element before retrying.");
            return await VerifyAsync(el, request, before, valueBefore, stepRoute, deadline, cancellationToken).ConfigureAwait(false);
        }
        return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"No AT-SPI route for {AccessibleActionInfo.Token(request.Action)} applies to this {el.Facts.NativeRole}.");
    }

    /// <summary>Runs one ladder rung. Null: the rung does not apply. Otherwise whether the toolkit accepted it.</summary>
    private async Task<(Evidence<bool> Delivered, string How)?> TryStepAsync(AtspiElement el, ActionStep step, AccessibleActionRequest request, double? valueBefore, Deadline d, CancellationToken ct)
    {
        var f = el.Facts;
        switch (step.Mechanism, step.Target)
        {
            case ("interface", "Action") when f.Actions.IsKnown:
            {
                // Arguments list acceptable action names in preference order.
                foreach (var name in step.Arguments)
                {
                    var index = Array.IndexOf(f.Actions.Value!, name);
                    if (index >= 0)
                        return (await AtspiCall.Run(() => new Atspi.Bindings.Action(_a11y, f.Bus, f.Path).DoActionAsync(index), d, ct).ConfigureAwait(false), $"DoAction({name})");
                }
                return null;
            }
            case ("interface", "EditableText") when f.Implements("EditableText") && request.Value is not null:
                return (await AtspiCall.Run(() => new EditableText(_a11y, f.Bus, f.Path).SetTextContentsAsync(request.Value), d, ct).ConfigureAwait(false), "SetTextContents");
            case ("interface", "Value") when f.Implements("Value"):
            {
                var v = new AtspiValue(_a11y, f.Bus, f.Path);
                double target;
                if (request.Action is AccessibleAction.Increment or AccessibleAction.Decrement)
                {
                    var step1 = await AtspiCall.Run(v.GetMinimumIncrementAsync, d, ct).ConfigureAwait(false);
                    if (valueBefore is not { } cur || double.IsNaN(cur) || !step1.IsKnown) return (Evidence<bool>.Unknown("value unreadable"), "CurrentValue");
                    var inc = step1.Value > 0 ? step1.Value : 1;
                    target = request.Action == AccessibleAction.Increment ? cur + inc : cur - inc;
                }
                else if (!double.TryParse(request.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out target)) return null;
                var set = await AtspiCall.Run(async () => { await v.SetCurrentValueAsync(target).ConfigureAwait(false); return true; }, d, ct).ConfigureAwait(false);
                return (set, $"CurrentValue={target.ToString(CultureInfo.InvariantCulture)}");
            }
            case ("interface", "Component") when f.Implements("Component") && step.Call == "GrabFocus":
                return (await AtspiCall.Run(new Component(_a11y, f.Bus, f.Path).GrabFocusAsync, d, ct).ConfigureAwait(false), "GrabFocus");
            case ("interface", "Component") when f.Implements("Component") && step.Call == "ScrollTo":
                return (await AtspiCall.Run(() => new Component(_a11y, f.Bus, f.Path).ScrollToAsync(0), d, ct).ConfigureAwait(false), "ScrollTo");
            case ("parent_interface", "Selection"):
            {
                var acc = new Accessible(_a11y, f.Bus, f.Path);
                var parent = await AtspiCall.Run(acc.GetParentAsync, d, ct).ConfigureAwait(false);
                var index = await AtspiCall.Run(acc.GetIndexInParentAsync, d, ct).ConfigureAwait(false);
                if (!parent.IsKnown || !index.IsKnown) return null;
                var (pbus, ppath) = parent.Value;
                var pf = await AtspiNodeFacts.ReadAsync(_a11y, pbus, ppath, null, children: false, d, ct).ConfigureAwait(false);
                if (!pf.Implements("Selection")) return null;
                return (await AtspiCall.Run(() => new Selection(_a11y, pbus, ppath).SelectChildAsync(index.Value), d, ct).ConfigureAwait(false), $"Parent.SelectChild({index.Value})");
            }
            default:
                return null; // rungs this backend does not drive yet (e.g. scroll through a child scrollbar)
        }
    }

    /// <summary>Reads the element back until the requested effect shows, or the window closes.</summary>
    private async Task<Outcome> VerifyAsync(AtspiElement el, AccessibleActionRequest request, AtspiNodeFacts before, double? valueBefore, string route, Deadline deadline, CancellationToken ct)
    {
        var secure = el.Facts.NativeRole == "PASSWORD_TEXT";
        Func<AtspiNodeFacts, Task<EvidenceItem?>>? check = request.Action switch
        {
            AccessibleAction.Toggle => f => Task.FromResult(IsOn(f) is { } now && IsOn(before) is { } was && now != was ? new EvidenceItem("state_readback", $"{(was ? "on" : "off")} -> {(now ? "on" : "off")}") : null),
            AccessibleAction.Expand => f => Task.FromResult(f.Has("EXPANDED") ? new EvidenceItem("state_readback", "expanded") : null),
            AccessibleAction.Collapse => f => Task.FromResult(!f.Has("EXPANDED") && f.States.IsKnown ? new EvidenceItem("state_readback", "collapsed") : null),
            AccessibleAction.Select => f => Task.FromResult(f.Has("SELECTED") ? new EvidenceItem("state_readback", "selected") : null),
            AccessibleAction.Focus => f => Task.FromResult(f.Has("FOCUSED") ? new EvidenceItem("state_readback", "focused") : null),
            AccessibleAction.SetValue when secure => null, // never read back or echo a secure value
            AccessibleAction.SetValue => f => ValueMatchesAsync(f, request.Value!, deadline, ct),
            AccessibleAction.Increment or AccessibleAction.Decrement => async f =>
            {
                var now = await AtspiCall.Run(new AtspiValue(_a11y, f.Bus, f.Path).GetCurrentValueAsync, deadline, ct).ConfigureAwait(false);
                if (!now.IsKnown || valueBefore is not { } was || double.IsNaN(was)) return null;
                var moved = request.Action == AccessibleAction.Increment ? now.Value > was : now.Value < was;
                return moved ? new EvidenceItem("value_readback", $"{was.ToString(CultureInfo.InvariantCulture)} -> {now.Value.ToString(CultureInfo.InvariantCulture)}") : null;
            },
            _ => null, // press, show_menu, scroll_into_view: no generic read-back proves the effect
        };
        if (check is null)
            return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [],
                Hint: secure ? "Secure field: the value is never read back." : "Delivered; nothing on the element proves the effect. Observe the window to check.");

        var until = DateTimeOffset.UtcNow + ReadbackWindow;
        while (true)
        {
            var now = await AtspiNodeFacts.ReadAsync(_a11y, el.Facts.Bus, el.Facts.Path, null, children: false, deadline, ct).ConfigureAwait(false);
            if (now.NativeRole is null)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [new("element", "gone after the action")]);
            if (await check(now).ConfigureAwait(false) is { } proof)
                return new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, route, [proof]);
            if (DateTimeOffset.UtcNow >= until || deadline.Expired)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, route, [new("state_readback", "unchanged")],
                    Hint: "The readable state did not change; observe before retrying.");
            await Task.Delay(ReadbackPoll, ct).ConfigureAwait(false);
        }
    }

    private async Task<EvidenceItem?> ValueMatchesAsync(AtspiNodeFacts f, string expected, Deadline d, CancellationToken ct)
    {
        if (f.Implements("Text"))
        {
            var text = new Text(_a11y, f.Bus, f.Path);
            var count = await AtspiCall.Run(text.GetCharacterCountAsync, d, ct).ConfigureAwait(false);
            if (!count.IsKnown) return null;
            var got = await AtspiCall.Run(() => text.GetTextAsync(0, count.Value), d, ct).ConfigureAwait(false);
            return got.IsKnown && got.Value == expected ? new EvidenceItem("value_readback", $"text equals the requested {expected.Length} characters") : null;
        }
        if (f.Implements("Value") && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var want))
        {
            var now = await AtspiCall.Run(new AtspiValue(_a11y, f.Bus, f.Path).GetCurrentValueAsync, d, ct).ConfigureAwait(false);
            return now.IsKnown && Math.Abs(now.Value - want) < 1e-9 ? new EvidenceItem("value_readback", $"value {now.Value.ToString(CultureInfo.InvariantCulture)}") : null;
        }
        return null;
    }

    /// <summary>Checked or pressed, from one read; null when the state set was not read.</summary>
    private static bool? IsOn(AtspiNodeFacts f) => f.States.IsKnown ? f.Has("CHECKED") || f.Has("PRESSED") : null;

    // ---------------------------------------------------------------- identity helpers

    private static WindowId EncodeWindow(int pid, long start, string bus, ObjectPath path) =>
        new(string.Join('|', "atspi", pid.ToString(CultureInfo.InvariantCulture), start.ToString(CultureInfo.InvariantCulture), bus, path.ToString()));

    private static bool TryDecodeWindow(WindowId id, out int pid, out long start, out string bus, out string path)
    {
        pid = 0; start = 0; bus = path = "";
        var p = id.Value.Split('|');
        return p.Length == 5 && p[0] == "atspi"
            && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)
            && long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out start)
            && (bus = p[3]).Length > 0 && (path = p[4]).Length > 0;
    }

    /// <summary>
    /// The process start time (/proc/pid/stat field 22). A pid alone can be reused; pid plus
    /// start time is the process generation that corroborates a window's identity.
    /// </summary>
    internal static long ProcessStart(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return long.Parse(fields[19], CultureInfo.InvariantCulture); // field 22 overall; 3rd after the command
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        {
            return -1;
        }
    }

    public ValueTask DisposeAsync()
    {
        _a11y.Dispose();
        _session.Dispose();
        return ValueTask.CompletedTask;
    }
}
