using System.Collections.Concurrent;
using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Tmds.DBus.Protocol;
using AtspiValue = HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings.Value;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>An AT-SPI object resolved live, immediately before acting on it.</summary>
internal sealed class AtspiElement : LiveElement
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
internal sealed partial class AtspiBackend : IAccessibilityBackend, IAccessibilityEvents, IAccessibleWindows
{
    private const string RegistryBus = "org.a11y.atspi.Registry";
    private const string RootPath = "/org/a11y/atspi/accessible/root";
    /// <summary>AT-SPI's "no object".</summary>
    private const string NullPath = "/org/a11y/atspi/null";

    private readonly DBusConnection _session;
    private readonly DBusConnection _a11y;
    private readonly DBus _daemon;
    private readonly IWindowFrames? _frames;
    private readonly AtspiPlaces _places;

    private AtspiBackend(DBusConnection session, DBusConnection a11y, IWindowFrames? frames)
    {
        _session = session;
        _a11y = a11y;
        _frames = frames;
        _places = new AtspiPlaces(a11y, frames);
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
    /// <param name="frames">
    /// The display server's view of window frames (<see cref="X11WindowFrames"/>), so move and resize account for a window
    /// manager's decorations. Without it sizes are sent as read, which is exact when nothing decorates the window.
    /// </param>
    public static async Task<AtspiBackend> ConnectAsync(Deadline deadline, CancellationToken cancellationToken = default, IWindowFrames? frames = null)
    {
        var address = DBusAddress.Session ?? throw new InvalidOperationException("No D-Bus session bus (DBUS_SESSION_BUS_ADDRESS is not set).");
        var session = new DBusConnection(address);
        await session.ConnectAsync().AsTask().WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);
        await AtspiCall.Run(async () => { await new Status(session, "org.a11y.Bus", "/org/a11y/bus").SetIsEnabledAsync(true).ConfigureAwait(false); return true; }, deadline, cancellationToken).ConfigureAwait(false);
        var a11yAddress = await AtspiCall.Run(new Bus(session, "org.a11y.Bus", "/org/a11y/bus").GetAddressAsync, deadline, cancellationToken).ConfigureAwait(false);
        if (!a11yAddress.IsKnown) { session.Dispose(); throw new InvalidOperationException($"The AT-SPI bus address is unavailable ({a11yAddress})."); }
        var a11y = new DBusConnection(a11yAddress.Value!);
        await a11y.ConnectAsync().AsTask().WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);
        var backend = new AtspiBackend(session, a11y, frames);
        // AT-SPI cannot be asked what has focus: the events are followed from the start.
        backend._focusTracking = backend.TrackFocusAsync(deadline);
        return backend;
    }

    // ---------------------------------------------------------------- windows

    public async ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        var apps = await AtspiCall.Run(new Accessible(_a11y, RegistryBus, RootPath).GetChildrenAsync, deadline, cancellationToken).ConfigureAwait(false);
        if (!apps.IsKnown) return new WindowInventory([], false, [$"registry: {apps}"]);
        var windows = new List<WindowInfo>();
        var issues = new List<string>();
        var answering = new HashSet<int>();
        var (answered, silent) = (new List<(string Bus, List<WindowInfo> Windows)>(), new List<(string Bus, int Pid)>());
        foreach (var (bus, path) in apps.Value!)
        {
            var pid = await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(bus), deadline, cancellationToken).ConfigureAwait(false);
            var tops = await AnswersAsync(bus, deadline, cancellationToken).ConfigureAwait(false)
                ? await AskAsync(bus, new Accessible(_a11y, bus, path).GetChildrenAsync, deadline, cancellationToken).ConfigureAwait(false) : default;
            if (pid.IsKnown && _silent.ContainsKey(bus)) { silent.Add((bus, (int)pid.Value)); continue; }
            if (!pid.IsKnown || !tops.IsKnown) { issues.Add($"{bus}: pid {pid}, windows {tops}"); continue; }
            answering.Add((int)pid.Value);
            var start = ProcessStart((int)pid.Value);
            // The application's accessible names the app (window-vocabulary.yaml queries.window_app, linux).
            var app = (await AtspiCall.Run(new Accessible(_a11y, bus, path).GetNameAsync, deadline, cancellationToken).ConfigureAwait(false))
                is { IsKnown: true, Value.Length: > 0 } named ? named : Evidence<string>.Absent("the application has no accessible name");
            var from = windows.Count;
            foreach (var (wbus, wpath) in tops.Value!)
            {
                var f = await AtspiNodeFacts.ReadAsync(_places, wbus, wpath, null, deadline, cancellationToken).ConfigureAwait(false);
                windows.Add(new WindowInfo(EncodeWindow((int)pid.Value, start, wbus, wpath), (int)pid.Value, f.Name, f.Bounds,
                    f.States.Map(s => s.Contains("ACTIVE")), app));
            }
            answered.Add((bus, windows[from..]));
        }
        // On the display and not on the accessibility bus: listed all the same, to be captured and given pointer and keys.
        var shown = _frames?.Windows() ?? [];
        Remember(answered, shown);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (bus, pid) in silent)
        {
            windows.AddRange(LastDeclared(bus, shown, kept));
            issues.Add($"{windows.Find(w => w.ProcessId == pid)?.App.ValueOr(null) ?? "an app"} (process {pid}) {Silent}");
        }
        var complete = issues.Count == 0;
        Adopt(shown, windows);
        foreach (var w in Undeclared(shown, answering, windows, issues))
        {
            windows.Add(new WindowInfo(ShownAs(w), w.ProcessId,
                w.Title is { } title ? Evidence<string>.Known(title) : Evidence<string>.Absent("no title"), Evidence<Rect>.Known(w.Bounds),
                Evidence<bool>.Known(w.Active), windows.Find(l => l.ProcessId == w.ProcessId)?.App ?? Evidence<string>.Unknown(NotDeclared)));
            issues.Add($"\"{w.Title}\" (process {w.ProcessId}) {NotDeclared}");
        }
        foreach (var w in Unlisted(shown, answering, windows).Where(w => !kept.Contains(w.Id)))
        {
            // Another window of an app that declared some and is silent now: a crashed one's last words, say.
            if (silent.Exists(s => s.Pid == w.ProcessId))
            {
                windows.Add(OnDisplay(new WindowInfo(ShownAs(w), w.ProcessId, Evidence<string>.Absent("no title"), default, default,
                    windows.Find(l => l.ProcessId == w.ProcessId)?.App ?? Evidence<string>.Unknown(Silent)), w));
                continue;
            }
            windows.Add(new WindowInfo(ShownAs(w), w.ProcessId,
                w.Title is { } title ? Evidence<string>.Known(title) : Evidence<string>.Absent("no title"), Evidence<Rect>.Known(w.Bounds),
                Evidence<bool>.Known(w.Active), Evidence<string>.Unknown(NoAccessibility)));
            issues.Add($"\"{w.Title}\" (process {w.ProcessId}) {NoAccessibility}");
        }
        return new WindowInventory(windows, complete, issues);
    }

    /// <summary>In a window id, the bus of a window only the display server knows; its path is the server's id.</summary>
    private const string DisplayOnly = "display";
    private const string NoAccessibility = "gives no accessibility information, so what is in its window cannot be read; keys work in it, and pointer steps at a point of a capture. An app that is still starting may give it in a moment, one that was started before accessibility was turned on after a restart";

    private const string NotDeclared = "is on the screen, but its app does not tell accessibility about it, so what is in it cannot be read; keys work in it, and pointer steps at a point of a capture";

    // A window keeps the id it was first listed under: one listed from the display while its app was starting is the same
    // window once the app declares it, not a second one that opened while the first closed.
    private readonly ConcurrentDictionary<string, WindowId> _shownAs = new(StringComparer.Ordinal);   // the display's id -> the id listed
    private readonly ConcurrentDictionary<string, WindowId> _declaredAs = new(StringComparer.Ordinal); // the id listed -> what the app declares
    private readonly ConcurrentDictionary<string, WindowId> _firstId = new(StringComparer.Ordinal);    // what the app declares -> the id listed

    private WindowId ShownAs(DisplayWindow w) => _shownAs[w.Id] = new WindowId(FormattableString.Invariant($"atspi|{w.ProcessId}|{ProcessStart(w.ProcessId)}|{DisplayOnly}|{w.Id}"));

    /// <summary>Windows listed from the display alone, which their app now declares, stay the ones they were.</summary>
    private void Adopt(IReadOnlyList<DisplayWindow> shown, List<WindowInfo> windows)
    {
        foreach (var gone in _shownAs.Keys.Where(k => !shown.Any(w => w.Id == k)).ToList()) _shownAs.TryRemove(gone, out _);
        if (_shownAs.IsEmpty) return;
        foreach (var app in shown.GroupBy(w => w.ProcessId).Where(g => g.Any(w => _shownAs.ContainsKey(w.Id))).ToList())
            foreach (var (on, declared) in Pairs([.. app], windows.Where(w => w.ProcessId == app.Key).ToList()))
            {
                if (!_shownAs.TryGetValue(on.Id, out var first) || declared.Id == first || _declaredAs.ContainsKey(first.Value) || _firstId.Values.Contains(declared.Id)) continue;
                _declaredAs[first.Value] = declared.Id;
                _firstId[declared.Id.Value] = first;
                windows[windows.IndexOf(declared)] = declared with { Id = first };
            }
    }

    /// <summary>When a window was first seen that its app, though it answers, does not declare.</summary>
    private readonly Dictionary<string, long> _undeclaredSince = [];

    /// <summary>How long an app has to declare a window that just opened before it is listed without its app's word.</summary>
    private const int DeclareMs = 1000;

    /// <summary>The windows of answering apps that are on the display and missing in what the app declares (some message boxes).</summary>
    private List<DisplayWindow> Undeclared(IReadOnlyList<DisplayWindow> shown, HashSet<int> answering, List<WindowInfo> listed, List<string> issues)
    {
        var missing = shown.Where(w => answering.Contains(w.ProcessId)).GroupBy(w => w.ProcessId)
            .SelectMany(app => UndeclaredOf([.. app], listed.Where(l => l.ProcessId == app.Key).ToList())).ToList();
        var now = System.Environment.TickCount64;
        lock (_undeclaredSince)
        {
            foreach (var gone in _undeclaredSince.Keys.Where(k => !missing.Exists(w => w.Id == k)).ToList()) _undeclaredSince.Remove(gone);
            foreach (var w in missing) _undeclaredSince.TryAdd(w.Id, now);
            foreach (var w in missing.Where(w => now - _undeclaredSince[w.Id] < DeclareMs)) issues.Add($"\"{w.Title}\" (process {w.ProcessId}) has just opened and is not declared by its app yet");
            return missing.Where(w => now - _undeclaredSince[w.Id] >= DeclareMs).ToList();
        }
    }

    /// <summary>What is left of an app's windows on the display once each one it declares has claimed its own: by title, then by place, then any.</summary>
    internal static List<DisplayWindow> UndeclaredOf(List<DisplayWindow> shown, List<WindowInfo> declared)
    {
        Claimed(shown, declared.ToList(), (_, _) => { });
        return shown;
    }

    /// <summary>Which of an app's windows on the display is which one it declares: by title, by place, or because each is the only one left.</summary>
    internal static List<(DisplayWindow Shown, WindowInfo Declared)> Pairs(List<DisplayWindow> shown, List<WindowInfo> declared)
    {
        var pairs = new List<(DisplayWindow, WindowInfo)>();
        Claimed(shown, declared, (w, c) => pairs.Add((w, c)));
        return pairs;
    }

    private static void Claimed(List<DisplayWindow> shown, List<WindowInfo> claims, Action<DisplayWindow, WindowInfo> pair)
    {
        void Claim(Func<DisplayWindow, WindowInfo, bool> same, bool sure = true)
        {
            foreach (var c in claims.ToList())
                if (shown.Find(w => same(w, c)) is { } its)
                {
                    if (sure) pair(its, c);
                    shown.Remove(its);
                    claims.Remove(c);
                }
        }
        Claim((w, c) => c.Title is { IsKnown: true, Value.Length: > 0 } && c.Title.Value == w.Title && c.Bounds.IsKnown && c.Bounds.Value == w.Bounds);
        Claim((w, c) => c.Title is { IsKnown: true, Value.Length: > 0 } && c.Title.Value == w.Title);
        Claim((w, c) => c.Bounds.IsKnown && c.Bounds.Value == w.Bounds);
        Claim((_, _) => true, sure: shown.Count == 1 && claims.Count == 1); // one that says neither: some window is its own, so nothing is listed twice
    }

    private static IEnumerable<DisplayWindow> Unlisted(IReadOnlyList<DisplayWindow> shown, HashSet<int> answering, List<WindowInfo> listed) =>
        shown.Where(w => !answering.Contains(w.ProcessId)
            // The same title under another process id: a sandboxed app, whose id differs inside and outside.
            && !listed.Any(l => l.Title.IsKnown && l.Title.Value is { Length: > 0 } t && t == w.Title)).ToList();

    /// <summary>An app shows its window before it declares it (GTK 4: some 0.7 s): how long a first look waits, and until what age an app is still starting.</summary>
    private const int StartWaitMs = 2500, StartingMs = 10_000;

    private readonly ConcurrentDictionary<string, byte> _waitedFor = new(StringComparer.Ordinal);

    private bool StillStarting(WindowId window, long started) =>
        !_waitedFor.ContainsKey(window.Value) && !_declaredAs.ContainsKey(window.Value)
        && (_frames?.Windows() ?? []).Any(w => _shownAs.TryGetValue(w.Id, out var id) && id == window)
        // The kernel counts a start in hundredths of a second since boot; of a process in a container it says nothing here.
        && (started <= 0 || System.Environment.TickCount64 - (started * 10) < StartingMs);

    /// <summary>A window only the display server knows, as one element: what keys without a target go to.</summary>
    private static ObservedNode DisplayNode(WindowInfo w)
    {
        var none = new HashSet<State>();
        return new ObservedNode(0, null, 0, new RoleResolution(Role.Window, null, true, false, false), new StateResolution(none, new HashSet<State> { State.Secure }, none),
            w.Title, Evidence<string>.Unknown(NoAccessibility), w.Bounds, new ElementIdentity(w.Id, w.Id.Value, new Dictionary<string, string>()), null, null,
            new Dictionary<string, IReadOnlyList<string>>(), NoProperties);
    }

    private readonly ConcurrentDictionary<WindowId, AccessibleWindow> _lastSeen = new();

    /// <inheritdoc />
    /// <remarks>The last facts are kept: a window that just closed, or whose application is busy, is still looked for by them.</remarks>
    public async ValueTask<AccessibleWindow?> ReadWindowAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(window, out var pid, out var start, out var bus, out var path) || ProcessStart(pid) != start) return null;
        if (bus == DisplayOnly)
        {
            var own = (_frames?.Windows() ?? []).Where(w => w.ProcessId == pid).ToList();
            return own.FirstOrDefault(w => w.Id == path) is { } it
                ? _lastSeen[window] = new AccessibleWindow(it.Title, it.Bounds, it.Active, own.Count, own.Count(w => w.Title == it.Title) - 1)
                : _lastSeen.TryGetValue(window, out var gone) ? gone with { Listed = false } : null;
        }
        if (!await AnswersAsync(bus, deadline, cancellationToken).ConfigureAwait(false)) return SilentWindow(window, bus);
        var f = await AtspiNodeFacts.ReadAsync(_places, bus, new ObjectPath(path), null, deadline, cancellationToken).ConfigureAwait(false);
        var tops = await AtspiCall.Run(new Accessible(_a11y, bus, RootPath).GetChildrenAsync, deadline, cancellationToken).ConfigureAwait(false);
        var listed = !tops.IsKnown || tops.Value!.Any(t => t.Item1 == bus && t.Item2.ToString() == path);
        if (f.NativeRole is null || !f.Name.IsKnown || !tops.IsKnown || !listed) return _lastSeen.TryGetValue(window, out var last) ? last with { Listed = listed } : null;
        var twins = 0;
        foreach (var (wbus, wpath) in tops.Value!)
            if ((wbus != bus || wpath.ToString() != path)
                && (await AtspiCall.Run(new Accessible(_a11y, wbus, wpath).GetNameAsync, deadline, cancellationToken).ConfigureAwait(false)) is var name
                && (!name.IsKnown || name.Value == f.Name.Value)) twins++; // a name that cannot be read may be the same
        return _lastSeen[window] = new AccessibleWindow(f.Name.Value, f.Bounds.IsKnown ? f.Bounds.Value : null,
            f.States.IsKnown ? f.States.Value.Contains("ACTIVE") : null, tops.Value!.Length, twins);
    }

    // ---------------------------------------------------------------- tree

    public async ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(window, out var pid, out var start, out var bus, out var path))
            return new ObservedTree(window, [], false, "not an AT-SPI window id");
        if (ProcessStart(pid) != start)
            return new ObservedTree(window, [], false, "the window's process exited or was restarted");
        if (bus == DisplayOnly)
        {
            // Its app may have come up since it was listed.
            var listed = await ListWindowsAsync(deadline, cancellationToken).ConfigureAwait(false);
            if (listed.Windows.Any(w => w.Id == window && w.Silent)) return new ObservedTree(window, [], false, "the application " + Silent);
            // Its first look waits for an app that has only just started; one without accessibility is waited for once.
            for (var clock = System.Diagnostics.Stopwatch.StartNew(); StillStarting(window, start) && clock.ElapsedMilliseconds < StartWaitMs && deadline.Remaining > TimeSpan.FromSeconds(1);)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                await ListWindowsAsync(deadline, cancellationToken).ConfigureAwait(false);
            }
            _waitedFor.TryAdd(window.Value, 0);
            if (!TryDecodeWindow(window, out pid, out start, out bus, out path) || bus == DisplayOnly)
                return new ObservedTree(window, [], false, (_frames?.Windows() ?? []).Any(w => w.Id == path) ? "the application " + NoAccessibility : "the window is gone");
        }

        if (!await AnswersAsync(bus, deadline, cancellationToken).ConfigureAwait(false)) return new ObservedTree(window, [], false, "the application " + Silent);
        if (query is { Flow: true, Root: not null }) return await FlowAsync(await ReadTreeAsync(window, query with { Flow = false }, deadline, cancellationToken).ConfigureAwait(false), query, deadline, cancellationToken).ConfigureAwait(false);

        var nodes = new List<ObservedNode>();
        string? incomplete = null;
        var stack = new Stack<Visit>();
        var last = new Queue<List<Visit>>(); // what closed tabs hold, for the end
        var late = false;
        string? title = null;
        if (query.Root is { } root)
        {
            // A subtree: the walk starts at the root element; a root that is gone is unknown, never an empty subtree.
            if (root.Window != window || !TrySplit(root.NativeId, out var rootBus, out var rootPath))
                return new ObservedTree(window, [], false, TreeQuery.StaleRoot);
            if (!(await AtspiCall.Run(new Accessible(_a11y, rootBus, rootPath).GetRoleAsync, deadline, cancellationToken).ConfigureAwait(false)).IsKnown) return new ObservedTree(window, [], false, TreeQuery.StaleRoot);
            stack.Push(new(rootBus, rootPath, null, 0, null, RecordedParentRole(root), root.Fields.TryGetValue("index_path", out var at) ? at : "r"));
        }
        else
        {
            title = (await AskAsync(bus, new Accessible(_a11y, bus, path).GetNameAsync, deadline, cancellationToken).ConfigureAwait(false)).ValueOr(null);
            if (_silent.ContainsKey(bus)) return new ObservedTree(window, [], false, "the application " + Silent);
            stack.Push(new(bus, path, null, 0, null, null, "0"));
        }
        while (stack.Count > 0 || last.Count > 0)
        {
            if (stack.Count == 0)
            {
                late = true;
                foreach (var next in last.Dequeue()) stack.Push(next);
            }
            if (nodes.Count >= query.MaxNodes) { incomplete = "max_nodes"; break; }
            if (deadline.Expired) { incomplete = "deadline"; break; }
            // The next elements of the document are read together; they are taken in its order.
            var ahead = Math.Min(InFlight, query.MaxNodes - nodes.Count);
            foreach (var next in stack)
            {
                if (ahead-- == 0) break;
                next.Reading ??= VisitAsync(next, window, query, title, deadline, cancellationToken);
            }
            var visit = stack.Pop();
            var (f, node) = await visit.Reading!.ConfigureAwait(false);
            if (!await AnswersAsync(bus, deadline, cancellationToken).ConfigureAwait(false)) return new ObservedTree(window, [], false, "the application " + Silent);
            if (node is null) continue;
            var (role, states, depth, me) = (node.Role, node.States, visit.Depth, nodes.Count);
            nodes.Add(node with { Index = me });
            // A large self-managed container is not walked (lessons ledger E4); its reason says how big it is.
            if (!f.Children.IsKnown)
            {
                var reason = f.Children.Reason ?? "children unreadable";
                incomplete ??= Unwalked(nodes, me, reason.StartsWith("manages_descendants", StringComparison.Ordinal)
                    // INT_MAX is the toolkits' "too many to count" (a spreadsheet's cells), not a count.
                    ? new WalkCut(WalkCut.Virtualized, f.ChildCount is { IsKnown: true, Value: < int.MaxValue and >= 0 } c ? c.Value : null, "the toolkit manages its descendants")
                    : new WalkCut(WalkCut.Unreadable, null, reason));
                continue;
            }
            // A closed menu: its child count, not its items (projection.closed_menus.walk_skip); never the walk's root.
            if (ProjectionRules.WalkSkips(role.Role, states, root: me == 0, parent: nodes[me].Parent is { } up ? nodes[up].Role.Role : null))
            {
                nodes[me] = nodes[me] with { Unwalked = new WalkCut(WalkCut.ClosedMenu, f.Children.Value!.Length, "a menu nobody opened") };
                continue;
            }
            if (f.Children.Value!.Length == 0) continue;
            if (depth + 1 > query.MaxDepth) { incomplete ??= Unwalked(nodes, me, new WalkCut(WalkCut.MaxDepth, f.Children.Value!.Length, "the walk's depth limit")); continue; }
            var around = new TreeShape.Around(visit.Around, role.Role, f.Name.ValueOr(null));
            var held = me > 0 && ProjectionRules.WalksLast(role.Role, states) ? new List<Visit>() : null;
            for (var i = f.Children.Value.Length - 1; i >= 0; i--)
            {
                var child = new Visit(f.Children.Value[i].Bus, f.Children.Value[i].Path, me, depth + 1, around, role.Role, $"{visit.Index}.{i}");
                if (held is null) stack.Push(child);
                else held.Add(child);
            }
            if (held is not null) last.Enqueue(held);
        }
        // The one the limit fell on may have been begun or not; of the others nothing was read.
        foreach (var unread in last)
            if (unread is [{ Parent: { } tab }, ..]) Unwalked(nodes, tab, new WalkCut(WalkCut.ClosedTab, unread.Count, "a tab that is not open"));
        await PlaceAsync(nodes, deadline, cancellationToken).ConfigureAwait(false);
        if (late) nodes = TreeShape.InOrder(nodes);
        return new ObservedTree(window, nodes, incomplete is null, incomplete);
    }

    /// <summary>
    /// Elements of a walk read at the same time. Each is asked: org.a11y.atspi.Cache.GetItems gives all an application has in one
    /// message, but it goes through a list that keeps elements which are gone, and an app crashes on them (GTK 2 on a menu whose
    /// dialog closed, GTK 3 on what a dialog had in it).
    /// </summary>
    private const int InFlight = 16;

    /// <summary>An element of a walk still to be taken, and its read once that has begun.</summary>
    private sealed record Visit(string Bus, ObjectPath Path, int? Parent, int Depth, TreeShape.Around? Around, Role? ParentRole, string Index)
    {
        public Task<(AtspiNodeFacts Facts, ObservedNode? Node)>? Reading { get; set; }
    }

    /// <summary>Reads one element of a walk; a null node is left out of it.</summary>
    private async Task<(AtspiNodeFacts Facts, ObservedNode? Node)> VisitAsync(Visit v, WindowId window, TreeQuery query, string? title, Deadline deadline, CancellationToken ct)
    {
        var f = await AtspiNodeFacts.WalkAsync(_places, v.Bus, v.Path, v.ParentRole, title, query.MaxManagedChildren, deadline, ct).ConfigureAwait(false);
        if (query.Root is null && v.Depth == 1 && await IsDropdownPopupAsync(f, deadline, ct).ConfigureAwait(false)) return (f, null);
        var role = RoleResolver.Resolve(AccessibilityPlatform.Atspi, f);
        var states = StateResolver.Resolve(AccessibilityPlatform.Atspi, role.Role, f);
        if (query.NativeFacts || TreeShape.AsksActions(role.Role, f.Name, f.Description, v.Around)) await f.ReadActionsAsync(_a11y, deadline, ct).ConfigureAwait(false);
        var props = query.Properties is { Count: > 0 } wanted
            ? await ReadPropertiesAsync(f, wanted, states.MayBeSecure, deadline, ct).ConfigureAwait(false)
            : NoProperties;
        return (f, new ObservedNode(0, v.Parent, v.Depth, role, states, f.Name, f.Description, f.Bounds, Identity(window, f, v.Index), f.NativeRole, null, Detail(f, query.NativeFacts), props));
    }

    /// <summary>Puts what an app placed from its parent's corner where it is (<see cref="AtspiPlaces.MovedAsync"/>); nothing is asked where no element looks like that.</summary>
    private async Task PlaceAsync(List<ObservedNode> nodes, Deadline deadline, CancellationToken ct)
    {
        HashSet<int>? holders = null;
        for (var i = 1; i < nodes.Count; i++)
            if (nodes[i] is { Bounds.IsKnown: true, Parent: { } p } n && nodes[p].Bounds.IsKnown && AtspiPlaces.FromCorner(n.Bounds.Value, nodes[p].Bounds.Value)) (holders ??= []).Add(p);
        if (holders is null) return;
        foreach (var p in holders)
        {
            if (!TrySplit(nodes[p].Identity.NativeId, out var bus, out var parent)) continue;
            var around = nodes[p].Bounds.Value;
            // With one of them, all: another may by chance lie over the parent where it is not.
            var held = Enumerable.Range(p + 1, nodes.Count - p - 1).Where(i => nodes[i].Parent == p && nodes[i].Bounds.IsKnown).ToList();
            var tell = held.Find(i => AtspiPlaces.FromCorner(nodes[i].Bounds.Value, around));
            if (await MoveAsync(tell).ConfigureAwait(false))
                foreach (var some in held.Where(i => i != tell).Chunk(InFlight)) await Task.WhenAll(some.Select(MoveAsync)).ConfigureAwait(false);

            async Task<bool> MoveAsync(int i)
            {
                if (!TrySplit(nodes[i].Identity.NativeId, out var b, out var path) || b != bus
                    || await _places.MovedAsync(bus, path, nodes[i].Bounds.Value, parent, around, deadline, ct).ConfigureAwait(false) is not { } place) return false;
                lock (nodes) nodes[i] = nodes[i] with { Bounds = Evidence<Rect>.Known(place) };
                return true;
            }
        }
    }

    /// <summary>Marks a node whose children the walk did not read, and returns the reason for the tree's.</summary>
    private static string Unwalked(List<ObservedNode> nodes, int index, WalkCut cut)
    {
        nodes[index] = nodes[index] with { Unwalked = cut };
        return cut.ToString();
    }

    // ---------------------------------------------------------------- properties

    /// <summary>Secure, or not known not to be, through the generated rules (<see cref="StateResolution.MayBeSecure"/>).</summary>
    private static bool SecureOrUnknown(AtspiNodeFacts f) =>
        StateResolver.Resolve(AccessibilityPlatform.Atspi, RoleResolver.Resolve(AccessibilityPlatform.Atspi, f).Role, f).MayBeSecure;

    /// <summary>
    /// A property's text without the hypertext placeholders: in AT-SPI's Text, U+FFFC stands for an embedded child
    /// (a link, a field, a whole subtree in Chromium and Gecko), which the tree already holds as that child. A value
    /// that is nothing but placeholders is empty. Text reads (Observe text) keep them: their offsets count them.
    /// </summary>
    internal static string WithoutEmbeddedObjects(string text)
    {
        if (!text.Contains('\uFFFC')) return text;
        var parts = text.Split('\uFFFC', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }

    /// <summary>
    /// The whole text of an element, in one call: AT-SPI's end -1 is the end of the text (no other end past it is safe: GTK 3
    /// crashes). An app that answers nothing to it is asked how long the text is.
    /// </summary>
    private async Task<Evidence<string>> WholeTextAsync(AtspiNodeFacts f, Deadline d, CancellationToken ct)
    {
        var text = new Text(_a11y, f.Bus, f.Path);
        var read = await AtspiCall.Run(() => text.GetTextAsync(0, -1), d, ct).ConfigureAwait(false);
        if (read is { IsKnown: true, Value.Length: > 0 }) return read;
        var count = await AtspiCall.Run(text.GetCharacterCountAsync, d, ct).ConfigureAwait(false);
        return !count.IsKnown ? Evidence<string>.Unknown(count.Reason)
            : count.Value <= 0 ? Evidence<string>.Known("")
            : await AtspiCall.Run(() => text.GetTextAsync(0, count.Value), d, ct).ConfigureAwait(false);
    }

    private static readonly IReadOnlyDictionary<Property, Evidence<string>> NoProperties = new Dictionary<Property, Evidence<string>>();

    /// <summary>Native members this backend reads for a property source; a unit test checks the generated sources against it.</summary>
    internal static readonly HashSet<string> HandledMembers = new(StringComparer.Ordinal)
    {
        "Accessible.Name", "Accessible.Description", "Accessible.AccessibleId", "Accessible.HelpText", "Accessible.GetAttributes", "Accessible.GetRelationSet", "Accessible.GetChildren", "Selection.GetSelectedChild",
        "Text.GetText", "Value.CurrentValue", "Value.MinimumValue", "Value.MaximumValue", "Component.GetExtents",
        "Table.NRows", "Table.NColumns", "Hyperlink.GetURI", "bus_process_id", "table_row_of_child", "table_column_of_child",
    };

    public async ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not AtspiElement el) throw new ArgumentException("Not an AT-SPI element.", nameof(element));
        var f = await AtspiNodeFacts.ReadAsync(_places, el.Facts.Bus, el.Facts.Path, el.Facts.ParentRole, deadline, cancellationToken).ConfigureAwait(false);
        if (f.NativeRole is null) return properties.Distinct().ToDictionary(p => p, _ => Evidence<string>.Absent("gone"));
        return await ReadPropertiesAsync(f, properties, SecureOrUnknown(f), deadline, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(AtspiNodeFacts f, IEnumerable<Property> properties, bool secure, Deadline d, CancellationToken ct) =>
        PropertyResolver.ResolveAllAsync(AccessibilityPlatform.Atspi, properties, f, secure, async source =>
        {
            if (source.Members.Any(m => !HandledMembers.Contains(m)))
                return Evidence<string>.Unknown($"source {string.Join("+", source.Members)} not handled by the AT-SPI backend");
            var value = new AtspiValue(_a11y, f.Bus, f.Path);
            switch (source.Members[0])
            {
                case "Accessible.Name":
                    // As a value: only where the name shown comes from elsewhere, or the two would say the same thing.
                    return source.Key == "when_labelled" && f.OwnName.IsKnown && f.Name.IsKnown && f.OwnName.Value == f.Name.Value ? Evidence<string>.Absent("the name is no value") : f.OwnName;
                case "Accessible.GetRelationSet": return await f.RelatedNamesAsync(_a11y, source.Key ?? "", d, ct).ConfigureAwait(false);
                case "Selection.GetSelectedChild":
                {
                    if (!f.Implements("Selection")) return Evidence<string>.Absent("no Selection interface");
                    var chosen = await AtspiCall.Run(() => new Selection(_a11y, f.Bus, f.Path).GetSelectedChildAsync(0), d, ct).ConfigureAwait(false);
                    if (!chosen.IsKnown || chosen.Value.Item2.ToString() == NullPath) return Evidence<string>.Absent("nothing selected");
                    return await AtspiCall.Run(new Accessible(_a11y, chosen.Value.Item1, chosen.Value.Item2).GetNameAsync, d, ct).ConfigureAwait(false);
                }
                case "Accessible.GetChildren": return await SelectedOptionAsync(f, d, ct).ConfigureAwait(false);
                case "Accessible.Description": return f.Description;
                case "Accessible.AccessibleId": return await AtspiCall.Run(new Accessible(_a11y, f.Bus, f.Path).GetAccessibleIdAsync, d, ct).ConfigureAwait(false);
                case "Accessible.HelpText": return await AtspiCall.Run(new Accessible(_a11y, f.Bus, f.Path).GetHelpTextAsync, d, ct).ConfigureAwait(false);
                case "Accessible.GetAttributes":
                {
                    var attributes = await f.AttributesAsync(_a11y, d, ct).ConfigureAwait(false);
                    return attributes.IsKnown
                        ? attributes.Value!.TryGetValue(source.Key ?? "", out var attr) ? Evidence<string>.Known(attr) : Evidence<string>.Absent($"no {source.Key} attribute")
                        : Evidence<string>.Unknown(attributes.Reason);
                }
                case "Text.GetText":
                {
                    var read = await WholeTextAsync(f, d, ct).ConfigureAwait(false);
                    // A dropdown whose text is only the place of its list does not say what is chosen; the next source does.
                    if (f.NativeRole == "COMBO_BOX" && read is { IsKnown: true, Value: { Length: > 0 } raw } && WithoutEmbeddedObjects(raw).Length == 0) return Evidence<string>.Absent("only embedded children");
                    return read.Map(WithoutEmbeddedObjects);
                }
                case "Value.CurrentValue": return (await NumberOfAsync(f, d, ct).ConfigureAwait(false)).Map(PropertyFormat.Number);
                case "Value.MinimumValue":
                {
                    var lo = await AtspiCall.Run(value.GetMinimumValueAsync, d, ct).ConfigureAwait(false);
                    var hi = await AtspiCall.Run(value.GetMaximumValueAsync, d, ct).ConfigureAwait(false);
                    return lo.IsKnown && hi.IsKnown ? Evidence<string>.Known(PropertyFormat.Range(lo.Value, hi.Value)) : Evidence<string>.Unknown("range unreadable");
                }
                case "Component.GetExtents": return f.Bounds.Map(PropertyFormat.Rect);
                case "Table.NRows": return (await AtspiCall.Run(new Table(_a11y, f.Bus, f.Path).GetNRowsAsync, d, ct).ConfigureAwait(false)).Map(n => PropertyFormat.Integer(n));
                case "Table.NColumns": return (await AtspiCall.Run(new Table(_a11y, f.Bus, f.Path).GetNColumnsAsync, d, ct).ConfigureAwait(false)).Map(n => PropertyFormat.Integer(n));
                case "Hyperlink.GetURI": return await AtspiCall.Run(() => new Hyperlink(_a11y, f.Bus, f.Path).GetURIAsync(0), d, ct).ConfigureAwait(false);
                case "table_row_of_child": return await TablePositionAsync(f, row: true, d, ct).ConfigureAwait(false);
                case "table_column_of_child": return await TablePositionAsync(f, row: false, d, ct).ConfigureAwait(false);
                case "bus_process_id": return (await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(f.Bus), d, ct).ConfigureAwait(false)).Map(pid => PropertyFormat.Integer(pid));
                default: return Evidence<string>.Unknown($"{source.Members[0]} not handled");
            }
        });

    private async Task<Evidence<double>> NumberOfAsync(AtspiNodeFacts f, Deadline d, CancellationToken ct) =>
        await AtspiCall.Run(new AtspiValue(_a11y, f.Bus, f.Path).GetCurrentValueAsync, d, ct).ConfigureAwait(false) is var said && said.IsKnown && !PropertyFormat.IsNumber(said.Value)
            ? Evidence<double>.Absent("the app wrote no number") : said;

    /// <summary>
    /// Raw native facts kept for diagnostics, conformance recording and the presentation's rules. A fact that could not be
    /// read has no key (unknown), never an empty list (none).
    /// </summary>
    private static Dictionary<string, IReadOnlyList<string>> Detail(AtspiNodeFacts f, bool all)
    {
        var d = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (f.Actions.IsKnown) d["actions"] = f.Actions.Value!;
        if (all && f.States.IsKnown) d["states"] = [.. f.States.Value.Names];
        if (all && f.Interfaces.IsKnown) d["interfaces"] = [.. f.Interfaces.Value.Names];
        return d;
    }

    private static Role? RecordedParentRole(ElementIdentity identity) =>
        identity.Fields.TryGetValue("parent_role", out var token) && RoleInfo.TryParse(token, out var role) ? role : null;

    private static ElementIdentity Identity(WindowId window, AtspiNodeFacts f, string index)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["index_path"] = index };
        if (f.NativeRole is { } r) fields["role"] = r;
        // The parent's canonical role, so a parent-dependent rule (a tab in a tablist) resolves the same way again.
        if (f.ParentRole is { } pr) fields["parent_role"] = RoleInfo.Token(pr);
        if (f.NameIsStable && f.Name.IsKnown && !string.IsNullOrEmpty(f.Name.Value)) fields["name"] = f.Name.Value!;
        return new ElementIdentity(window, $"{f.Bus}|{f.Path}", fields);
    }

    // ---------------------------------------------------------------- resolve

    public async ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!TryDecodeWindow(identity.Window, out var pid, out var start, out var bus, out _)) return Evidence<LiveElement>.Absent("not an AT-SPI window id");
        if (bus == DisplayOnly) return Evidence<LiveElement>.Absent("the application " + NoAccessibility);
        if (ProcessStart(pid) != start) return Evidence<LiveElement>.Absent("stale: the window's process exited or was restarted");
        var sep = identity.NativeId.IndexOf('|');
        if (sep < 0) return Evidence<LiveElement>.Absent("not an AT-SPI element id");
        if (!await AnswersAsync(bus, deadline, cancellationToken).ConfigureAwait(false)) return Evidence<LiveElement>.Unknown("the application " + Silent);
        var f = await AtspiNodeFacts.ReadAsync(_places, identity.NativeId[..sep], new ObjectPath(identity.NativeId[(sep + 1)..]), RecordedParentRole(identity), deadline, cancellationToken).ConfigureAwait(false);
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
        // Composites (check, uncheck) run in the shared executor, from the generated rule.
        if (ActionReadback.Composite(request.Action) is { } composite)
            return await CompositeAction.RunAsync(composite, el.Role.Role, StateResolver.Resolve(AccessibilityPlatform.Atspi, el.Role.Role, el.Facts), route,
                (step, verify, c) => PerformStepAsync(el, step, verify, deadline, c), cancellationToken).ConfigureAwait(false);
        return await PerformStepAsync(el, request, null, deadline, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One plain action through the generated ladder, verified by its own read-back rule or <paramref name="verify"/>.</summary>
    private async Task<Outcome> PerformStepAsync(AtspiElement el, AccessibleActionRequest request, ReadbackRule? verify, Deadline deadline, CancellationToken cancellationToken)
    {
        var route = $"atspi.{AccessibleActionInfo.Token(request.Action)}";
        var ladder = NativeActionRoutes.All.FirstOrDefault(r => r.Action == request.Action && r.Platform == AccessibilityPlatform.Atspi);
        if (ladder is null || ladder.Steps.Length == 0) return Outcome.Refused(RefusalCode.ActionUnsupported, route);

        // Pressing a dropdown's option means choosing it: the option's own action may only highlight it, and leaves the list open.
        if (ladder.SelectsIn is { } box && el.Facts.Has("SELECTABLE") && await AncestorAsync(el, box, deadline, cancellationToken).ConfigureAwait(false) is { } dropdown)
        {
            var chose = await PerformStepAsync(el, new AccessibleActionRequest(AccessibleAction.Select), verify, deadline, cancellationToken).ConfigureAwait(false);
            return chose.Effect == ActionEffect.Confirmed ? await CloseAfterChoiceAsync(el, dropdown, chose, deadline, cancellationToken).ConfigureAwait(false) : chose;
        }

        var proof = ActionReadback.For(request.Action)?.Proof ?? ReadbackProof.None;
        var stand = await StandInAsync(el, request.Action, ladder, deadline, cancellationToken).ConfigureAwait(false);
        if (request.Action == AccessibleAction.Select && await SelectInPopupAsync(el, deadline, cancellationToken).ConfigureAwait(false) is { } chosen) return chosen;
        var bar = request.Action == AccessibleAction.Scroll ? await ScrollBarAsync(el, request.Value, deadline, cancellationToken).ConfigureAwait(false) : null;
        var before = (await SnapshotAsync(el, el.Facts, proof, stand, bar, deadline, cancellationToken).ConfigureAwait(false)).Value!;
        double? valueBefore = el.Facts.Implements("Value") ? before.Number.ValueOr(double.NaN) : null;
        // A holder can say FOCUSED while the keyboard is elsewhere (physical-vocabulary.yaml text.field_in): it is always asked again.
        var claims = request.Action == AccessibleAction.Focus && TypingRules.FieldHolders.Contains(el.Role.Role);
        // One of several selected is not yet the one selected.
        var among = ladder.Steps.Any(s => s.ClearsSelection && s.AppliesTo(el.Role.Role, el.Facts)) ? await SelectedAmongAsync(el.Facts, deadline, cancellationToken).ConfigureAwait(false) : null;
        if (verify is null && !claims && among is null && Readback.AlreadyDone(request, route, before) is { } done) return done;
        if (bar is not null && Math.Clamp(bar.Value + bar.Page, bar.Minimum, bar.Maximum) == bar.Value)
            return new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, route, [new EvidenceItem("scroll_readback", $"already as far {request.Value} as it goes")]);
        ScrollEdge? edge = null;
        if (request.Action == AccessibleAction.Scroll && bar is null && !el.Facts.Actions.ValueOr([])!.Contains("scroll" + request.Value, StringComparer.OrdinalIgnoreCase))
        {
            edge = await ScrollEdgeAsync(el, request.Value, deadline, cancellationToken).ConfigureAwait(false);
            if (edge is { Path: null })
                return new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, route, [new EvidenceItem("scroll_readback", $"already as far {request.Value} as it goes")]);
        }
        if (Readback.Disabled(request, AccessibilityPlatform.Atspi, el.Role.Role, route, before) is { } disabled) return disabled;
        if (await OpenDialogAsync(el, request.Action, deadline, cancellationToken).ConfigureAwait(false) is { } dialog)
            return Readback.DialogOpen(route, dialog);
        // What a click does too. Whether the app took it does not matter: most act on the pressed element itself.
        if (ladder.FocusFirst == el.Role.Role && el.Facts.Implements("Component"))
            _ = await ActuateAsync(el.Facts.Bus, (c, bus) => new Component(c, bus, el.Facts.Path).GrabFocusAsync(), deadline, cancellationToken).ConfigureAwait(false);

        string? declined = null;
        foreach (var step in ladder.Steps)
        {
            if (step is { Mechanism: "interface", Target: "Action" } && step.AppliesTo(el.Role.Role, el.Facts) && NamedAction(el.Facts, step.Arguments) is { } named
                && (ActRules.ClickInsteadRoles.Contains(el.Role.Role) || ActRules.SpaceInsteadNativeRoles.Contains(el.Facts.NativeRole))
                && await _places.ToolkitAsync(el.Facts.Bus, deadline, cancellationToken).ConfigureAwait(false) is { } toolkit
                && (ActRules.SpaceInsteadNativeRoles.Contains(el.Facts.NativeRole) ? ActRules.SpacesInstead(toolkit, named) : ActRules.ClicksInstead(toolkit, named)))
                return Outcome.Refused(RefusalCode.NeedsClick, route);
            if (step.ClearsSelection && among is { } block)
                _ = await ActuateAsync(block.Bus, (c, bus) => new Selection(c, bus, block.Path).ClearSelectionAsync(), deadline, cancellationToken).ConfigureAwait(false);
            var attempt = await TryStepAsync(el, step, stand, bar, edge, request, valueBefore, deadline, cancellationToken).ConfigureAwait(false);
            if (attempt is null) continue; // this rung does not apply to this element
            var (delivered, how) = attempt.Value;
            var stepRoute = $"{route}:{step.Target}.{how}";
            // The app answered that it has no such call (GTK4 lists focus on elements it does not implement it for): nothing ran.
            // Qt says "no such object" for that too, of an element that is there: it is gone only when it no longer answers a read either.
            if (delivered.IsAbsent && (delivered.Reason != "gone" || (await AtspiNodeFacts.ReadAsync(_places, el.Facts.Bus, el.Facts.Path, el.Facts.ParentRole, deadline, cancellationToken).ConfigureAwait(false)).NativeRole is not null))
            {
                declined ??= $"{how}: {(delivered.Reason == "gone" ? "no such call" : delivered.Reason)}";
                continue;
            }
            if (!delivered.IsKnown)
                return Outcome.Uncertain(stepRoute, delivered.Reason);
            if (!delivered.Value && step.Owner is not null) continue; // the owner declined: nothing changed, the next rung may do it
            if (!delivered.Value)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, stepRoute, [], Hint: "The toolkit reported that the action failed; read the element before retrying.");
            var rule = verify ?? (step.ReadsBack is { } proves ? new ReadbackRule(request.Action, ReadbackProof.StatePresent, [proves], false, null) : null);
            var verified = await Readback.VerifyAsync(request, stepRoute, before,
                async c =>
                {
                    var now = await AtspiNodeFacts.ReadAsync(_places, el.Facts.Bus, el.Facts.Path, el.Facts.ParentRole, deadline, c).ConfigureAwait(false);
                    return now.NativeRole is null ? Evidence<ElementSnapshot>.Absent("gone") : await SnapshotAsync(el, now, proof, stand, bar, deadline, c).ConfigureAwait(false);
                },
                windowGone: null, deadline, cancellationToken, rule).ConfigureAwait(false);
            return edge is { Rounding: true } && verified.Effect == ActionEffect.SuspectedNoop
                ? verified with { Effect = ActionEffect.Confirmed, Evidence = [new EvidenceItem("scroll_readback", $"already as far {request.Value} as it goes")], Hint = null }
                : verified;
        }
        return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"No AT-SPI route for {AccessibleActionInfo.Token(request.Action)} applies to this {el.Facts.NativeRole}{(declined is null ? "" : $" (the app answered {declined})")}.");
    }

    /// <summary>
    /// The name of a dialog that keeps the rest of its app from taking input while it shows, when the element is not in it; null
    /// for none. An accessibility action goes past the toolkit's block and changes what the dialog is asking about. A window that is
    /// such a dialog itself is not held up: an app's questions (one for each unsaved document) can be answered in any order.
    /// </summary>
    private async Task<string?> OpenDialogAsync(AtspiElement el, AccessibleAction action, Deadline d, CancellationToken ct)
    {
        if (action is AccessibleAction.Scroll or AccessibleAction.ScrollIntoView or AccessibleAction.MoveWindow or AccessibleAction.ResizeWindow) return null;
        if (!TryDecodeWindow(el.Identity.Window, out _, out _, out var bus, out var own) || bus == DisplayOnly) return null;
        if (await ModalAsync(bus, d, ct).ConfigureAwait(false) is not { } showing) return null;
        if (showing.Count == 0 || showing.Exists(w => w.Item2.ToString() == own)) return null;
        return (await AtspiCall.Run(new Accessible(_a11y, showing[0].Item1, showing[0].Item2).GetNameAsync, d, ct).ConfigureAwait(false)).ValueOr("");
    }

    /// <summary>The app's dialogs that keep the rest of it from taking input and show now; null when it does not say.</summary>
    private async Task<List<(string, ObjectPath)>?> ModalAsync(string bus, Deadline d, CancellationToken ct)
    {
        var windows = await AtspiCall.Run(new Accessible(_a11y, bus, RootPath).GetChildrenAsync, d, ct).ConfigureAwait(false);
        if (!windows.IsKnown) return null;
        if (windows.Value!.Length < 2) return [];
        var states = await Task.WhenAll(windows.Value.Select(w => AtspiCall.Run(new Accessible(_a11y, w.Item1, w.Item2).GetStateAsync, d, ct))).ConfigureAwait(false);
        return [.. windows.Value.Where((_, i) => states[i].IsKnown && AtspiStates.Of(states[i].Value!) is var s && s.Contains("MODAL") && s.Contains("SHOWING"))];
    }

    /// <summary>The parent, when it has several children selected.</summary>
    private async Task<(string Bus, ObjectPath Path)?> SelectedAmongAsync(AtspiNodeFacts f, Deadline d, CancellationToken ct) =>
        await AtspiCall.Run(new Accessible(_a11y, f.Bus, f.Path).GetParentAsync, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: var parent } && !IsNull(parent)
        && await AtspiCall.Run(new Selection(_a11y, parent.Item1, parent.Item2).GetNSelectedChildrenAsync, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: > 1 } ? parent : null;

    /// <summary>Whether the element's parent has this native state and offers this interface, if one is asked for. False when it cannot be read.</summary>
    private async Task<bool> ParentHasAsync(AtspiNodeFacts f, string state, string? offers, Deadline d, CancellationToken ct)
    {
        var parent = await AtspiCall.Run(new Accessible(_a11y, f.Bus, f.Path).GetParentAsync, d, ct).ConfigureAwait(false);
        if (!parent.IsKnown || IsNull(parent.Value)) return false;
        var p = await AtspiNodeFacts.ReadAsync(_places, parent.Value.Item1, parent.Value.Item2, null, d, ct).ConfigureAwait(false);
        return p.Has(state) && (offers is null || p.Implements(offers));
    }

    /// <summary>The first of these action names the element offers.</summary>
    private static string? NamedAction(AtspiNodeFacts f, IReadOnlyList<string> names) =>
        names.FirstOrDefault(n => f.Actions.ValueOr([])!.Contains(n, StringComparer.OrdinalIgnoreCase));

    /// <summary>Runs one ladder rung. Null: the rung does not apply. Otherwise whether the toolkit accepted it.</summary>
    private async Task<(Evidence<bool> Delivered, string How)?> TryStepAsync(AtspiElement el, ActionStep step, StandIn? stand, ScrollBar? bar, ScrollEdge? edge, AccessibleActionRequest request, double? valueBefore, Deadline d, CancellationToken ct)
    {
        var f = el.Facts;
        if (step.Child is not null)
        {
            // A step on a child must never run on the element itself: here, scrolling through the scroll bar.
            if (bar is null) return null;
            var moved = Math.Clamp(bar.Value + (bar.Measured ? await PageAsync(el.Facts, bar, d, ct).ConfigureAwait(false) : bar.Page), bar.Minimum, bar.Maximum);
            return (await ActuateAsync(bar.Bus, async (c, bus) => { await new AtspiValue(c, bus, bar.Path).SetCurrentValueAsync(moved).ConfigureAwait(false); return true; }, d, ct).ConfigureAwait(false),
                $"scrollbar.CurrentValue={moved.ToString(CultureInfo.InvariantCulture)}");
        }
        if (stand?.Popup is { } dropdown && request.Action == AccessibleAction.Collapse)
            return await PopupOfAsync(dropdown, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: { } popup }
                && await NamedActionAsync(dropdown.Bus, popup, "close", d, ct).ConfigureAwait(false) is { } closed ? (closed, "popup.DoAction(close)") : null;
        if (!step.AppliesTo(el.Role.Role, f)) return null; // role limits and preconditions (spec when:)
        if (step.ParentState is { } state && !await ParentHasAsync(f, state, step.ParentOffers, d, ct).ConfigureAwait(false)) return null;
        switch (step.Mechanism, step.Target)
        {
            case ("interface", "Action") when f.Actions.IsKnown:
            {
                // Arguments list acceptable action names in preference order.
                foreach (var argument in step.Arguments)
                {
                    // A scroll action is named per direction ("down=scrollDown").
                    var name = argument;
                    if (request.Action == AccessibleAction.Scroll)
                    {
                        if (!argument.StartsWith(request.Value + "=", StringComparison.Ordinal)) continue;
                        name = argument[(request.Value!.Length + 1)..];
                    }
                    var index = Array.FindIndex(f.Actions.Value!, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0)
                        return (await ActuateAsync(f.Bus, (c, bus) => new Atspi.Bindings.Action(c, bus, f.Path).DoActionAsync(index), d, ct).ConfigureAwait(false), $"DoAction({name})");
                }
                return null;
            }
            case ("interface", "EditableText") when f.Implements("EditableText") && request.Value is not null:
                return (await ActuateAsync(f.Bus, (c, bus) => new EditableText(c, bus, f.Path).SetTextContentsAsync(request.Value), d, ct).ConfigureAwait(false), "SetTextContents");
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
                var set = await ActuateAsync(f.Bus, async (c, bus) => { await new AtspiValue(c, bus, f.Path).SetCurrentValueAsync(target).ConfigureAwait(false); return true; }, d, ct).ConfigureAwait(false);
                return (set, $"CurrentValue={target.ToString(CultureInfo.InvariantCulture)}");
            }
            case ("interface", "Component") when f.Implements("Component") && step.Call == "SetExtents":
            {
                // Move keeps the size, resize keeps the position (spec move_window / resize_window).
                if (!Readback.TryPair(request.Value, out var a, out var b) || !f.Bounds.IsKnown) return null;
                var r = f.Bounds.Value;
                var (x, y, w, h) = request.Action == AccessibleAction.ResizeWindow ? (r.X, r.Y, a, b) : (a, b, r.Width, r.Height);
                // GetExtents is the frame; GTK places the frame at (x, y) but gives the size to the client area, so the
                // size sent is the frame's minus the decoration (O47). Without a window manager the decoration is none.
                var insets = await FrameInsetsAsync(f, d, ct).ConfigureAwait(false);
                var (cw, ch) = (w - insets.Horizontal, h - insets.Vertical);
                if (cw <= 0 || ch <= 0) return null;
                var shown = insets == FrameInsets.None ? "" : $" frame {(int)w}x{(int)h} less decoration {insets.Horizontal}x{insets.Vertical}";
                return (await AtspiCall.Run(() => SetExtentsAsync(f.Bus, f.Path, (int)x, (int)y, (int)cw, (int)ch), d, ct).ConfigureAwait(false), $"SetExtents({(int)x},{(int)y},{(int)cw},{(int)ch}){shown}");
            }
            case ("interface", "Component") when f.Implements("Component") && step.Call == "GrabFocus":
                return (await ActuateAsync(f.Bus, (c, bus) => new Component(c, bus, f.Path).GrabFocusAsync(), d, ct).ConfigureAwait(false), "GrabFocus");
            case ("interface", "Component") when request.Action == AccessibleAction.Scroll:
                return edge is { Path: { } part }
                    ? (await ActuateAsync(edge.Bus, (c, bus) => new Component(c, bus, part).ScrollToAsync(edge.Edge), d, ct).ConfigureAwait(false), "part.ScrollTo")
                    : null;
            case ("interface", "Component") when f.Implements("Component") && step.Call == "ScrollTo":
                return (await AtspiCall.Run(() => new Component(_a11y, f.Bus, f.Path).ScrollToAsync(0), d, ct).ConfigureAwait(false), "ScrollTo");
            case ("owner_interface", "Selection") when stand is { Index: { } at }:
                return (await ActuateAsync(stand.Bus, (c, bus) => new Selection(c, bus, stand.Path).SelectChildAsync(at), d, ct).ConfigureAwait(false), $"{RoleInfo.Token(step.Owner!.Value)}.SelectChild({at})");
            case ("parent_interface", "Table") when step.Call == "AddRowSelection":
                return await SelectRowAsync(f, step.ParentToolkit, d, ct).ConfigureAwait(false);
            case ("parent_interface", "Selection"):
            {
                var acc = new Accessible(_a11y, f.Bus, f.Path);
                var parent = await AtspiCall.Run(acc.GetParentAsync, d, ct).ConfigureAwait(false);
                var index = await AtspiCall.Run(acc.GetIndexInParentAsync, d, ct).ConfigureAwait(false);
                if (!parent.IsKnown || !index.IsKnown) return null;
                var (pbus, ppath) = parent.Value;
                var pf = await AtspiNodeFacts.ReadAsync(_places, pbus, ppath, null, d, ct).ConfigureAwait(false);
                if (!pf.Implements("Selection")) return null;
                return (await ActuateAsync(pbus, (c, bus) => new Selection(c, bus, ppath).SelectChildAsync(index.Value), d, ct).ConfigureAwait(false), $"Parent.SelectChild({index.Value})");
            }
            default:
                return null; // a rung this backend does not drive
        }
    }

    /// <summary>
    /// Another object that answers for the element's state where the element's own word is wrong or missing: a dropdown's
    /// option is selected when the dropdown says so (the option itself reads SELECTED when merely highlighted), and a
    /// dropdown without an expanded state is expanded while its popup is showing.
    /// </summary>
    /// <param name="Index">The option's index in the owner's selection; null for a dropdown's popup.</param>
    private sealed record StandIn(string Bus, ObjectPath Path, int? Index)
    {
        /// <summary>A dropdown whose popup is a separate element: open while <see cref="Open"/> finds it.</summary>
        public PopupDropdown? Popup { get; init; }
        public Func<Deadline, CancellationToken, Task<Evidence<bool>>>? Open { get; init; }

        public async Task<StateResolution> ApplyAsync(AtspiPlaces places, StateResolution states, Deadline d, CancellationToken ct)
        {
            if (Open is not null)
                return With(states, await Open(d, ct).ConfigureAwait(false), State.Expanded, State.Collapsed);
            if (Index is { } index)
                return With(states, await AtspiCall.Run(() => new Selection(places.Connection, Bus, Path).IsChildSelectedAsync(index), d, ct).ConfigureAwait(false), State.Selected, null);
            var popup = await AtspiNodeFacts.ReadAsync(places, Bus, Path, null, d, ct).ConfigureAwait(false);
            return With(states, popup.States.Map(s => s.Contains("SHOWING")), State.Expanded, State.Collapsed);
        }

        private static StateResolution With(StateResolution states, Evidence<bool> answer, State when, State? otherwise)
        {
            State[] both = otherwise is { } o ? [when, o] : [when];
            var present = states.Present.Except(both).ToHashSet();
            var unknown = states.Unknown.Except(both).ToHashSet();
            if (!answer.IsKnown) unknown.UnionWith(both);
            else if (answer.Value) present.Add(when);
            else if (otherwise is { } other) present.Add(other);
            return states with { Present = present, Unknown = unknown };
        }
    }

    /// <summary>A pressed option closes its dropdown, which choosing alone does not. Only one that is known to be open is asked to close.</summary>
    private async Task<Outcome> CloseAfterChoiceAsync(AtspiElement option, (string Bus, ObjectPath Path) dropdown, Outcome chose, Deadline d, CancellationToken ct)
    {
        var f = await AtspiNodeFacts.ReadAsync(_places, dropdown.Bus, dropdown.Path, null, d, ct).ConfigureAwait(false);
        var role = RoleResolver.Resolve(AccessibilityPlatform.Atspi, f);
        var box = new AtspiElement(option.Identity with { NativeId = $"{dropdown.Bus}|{dropdown.Path}" }, f, role);
        var ladder = NativeActionRoutes.All.First(r => r.Action == AccessibleAction.Collapse && r.Platform == AccessibilityPlatform.Atspi);
        var states = StateResolver.Resolve(AccessibilityPlatform.Atspi, role.Role, f);
        if (await StandInAsync(box, AccessibleAction.Collapse, ladder, d, ct).ConfigureAwait(false) is { } stand) states = await stand.ApplyAsync(_places, states, d, ct).ConfigureAwait(false);
        if (!states.Present.Contains(State.Expanded)) return chose;
        var closed = await PerformStepAsync(box, new AccessibleActionRequest(AccessibleAction.Collapse), null, d, ct).ConfigureAwait(false);
        return chose with
        {
            Delivery = chose.Delivery == Delivery.NotDelivered ? closed.Delivery : chose.Delivery,
            Evidence = closed.Effect == ActionEffect.Confirmed ? [.. chose.Evidence, .. closed.Evidence] : chose.Evidence,
            Hint = closed.Effect == ActionEffect.Confirmed ? chose.Hint : "The option is chosen; its dropdown is still open.",
        };
    }

    /// <summary>The object that answers for this action's state, or null when the element does itself.</summary>
    private async Task<StandIn?> StandInAsync(AtspiElement el, AccessibleAction action, ActionRoute ladder, Deadline d, CancellationToken ct)
    {
        var f = el.Facts;
        if (action is AccessibleAction.Expand or AccessibleAction.Collapse)
        {
            if (await PopupDropdownAsync(f, d, ct).ConfigureAwait(false) is { } dropdown)
                return new(f.Bus, f.Path, null) { Popup = dropdown, Open = async (dl, c) => (await PopupOfAsync(dropdown, dl, c).ConfigureAwait(false)).Map(p => p is not null) };
            if (el.Role.Role != Role.ComboBox || !f.States.IsKnown || f.Has("EXPANDABLE")) return null;
            var children = await AtspiCall.Run(new Accessible(_a11y, f.Bus, f.Path).GetChildrenAsync, d, ct).ConfigureAwait(false);
            return children is { IsKnown: true, Value.Length: > 0 } ? new(children.Value![0].Item1, children.Value[0].Item2, null) : null;
        }
        return ladder.Steps.FirstOrDefault(s => s.Owner is not null)?.Owner is { } owner ? await OwnerAsync(el, owner, d, ct).ConfigureAwait(false) : null;
    }

    /// <summary>The nearest ancestor of a role that selects among its children, with the element's place in it; null when there is none.</summary>
    private async Task<StandIn?> OwnerAsync(AtspiElement el, Role owner, Deadline d, CancellationToken ct)
    {
        var f = el.Facts;
        var index = await AtspiCall.Run(new Accessible(_a11y, f.Bus, f.Path).GetIndexInParentAsync, d, ct).ConfigureAwait(false);
        if (index is not { IsKnown: true, Value: >= 0 } || await AncestorAsync(el, owner, d, ct).ConfigureAwait(false) is not { } at) return null;
        var p = await AtspiNodeFacts.ReadAsync(_places, at.Bus, at.Path, null, d, ct).ConfigureAwait(false);
        return p.Implements("Selection") ? new(at.Bus, at.Path, index.Value) : null;
    }

    /// <summary>The nearest of the three ancestors above an element that has a role; null when none has.</summary>
    private async Task<(string Bus, ObjectPath Path)?> AncestorAsync(AtspiElement el, Role wanted, Deadline d, CancellationToken ct)
    {
        var (bus, path) = (el.Facts.Bus, el.Facts.Path);
        for (var up = 0; up < 3; up++)
        {
            var parent = await AtspiCall.Run(new Accessible(_a11y, bus, path).GetParentAsync, d, ct).ConfigureAwait(false);
            if (!parent.IsKnown || parent.Value.Item2.ToString() == NullPath) return null;
            (bus, path) = parent.Value;
            var p = await AtspiNodeFacts.ReadAsync(_places, bus, path, null, d, ct).ConfigureAwait(false);
            if (RoleResolver.Resolve(AccessibilityPlatform.Atspi, p).Role == wanted) return (bus, path);
        }
        return null;
    }

    /// <summary>The scroll bar that moves an element in one direction. <paramref name="Page"/> is signed: what one page adds to the value.
    /// <paramref name="Measured"/>: the bar may count in other units than pixels, so what a first move does is measured.</summary>
    private sealed record ScrollBar(string Bus, ObjectPath Path, double Value, double Minimum, double Maximum, double Page, bool Vertical, bool Measured = false);

    /// <summary>
    /// The scroll bar of a direction: under the element or the nearest container around it (a GTK list scrolls through the
    /// scroll pane it is in, a Qt scroll area keeps its bars one level down). A page is the bar's own length, less a little to
    /// keep context: toolkits count a scrolled area in pixels. Null when there is none.
    /// </summary>
    private async Task<ScrollBar?> ScrollBarAsync(AtspiElement el, string? direction, Deadline d, CancellationToken ct)
    {
        var vertical = direction is "up" or "down";
        if (!vertical && direction is not ("left" or "right")) return null;
        var (bus, path) = (el.Facts.Bus, el.Facts.Path);
        for (var up = 0; up < 3; up++)
        {
            if (await UnderAsync(bus, path, 0).ConfigureAwait(false) is { } found) return found;
            var parent = await AtspiCall.Run(new Accessible(_a11y, bus, path).GetParentAsync, d, ct).ConfigureAwait(false);
            if (!parent.IsKnown || parent.Value.Item2.ToString() == NullPath) return null;
            (bus, path) = parent.Value;
        }
        return el.Facts.Bounds.IsKnown ? await BesideAsync(el.Facts.Bounds.Value).ConfigureAwait(false) : null;

        // A bar that runs along the element, in containers of its own as thin as it is (LibreOffice Writer: a scroll pane beside the document's).
        async Task<ScrollBar?> BesideAsync(Rect view)
        {
            const int Thin = 40, Deep = 5;
            (bus, path) = (el.Facts.Bus, el.Facts.Path);
            for (var up = 0; up < 5; up++)
            {
                var parent = await AtspiCall.Run(new Accessible(_a11y, bus, path).GetParentAsync, d, ct).ConfigureAwait(false);
                if (!parent.IsKnown || parent.Value.Item2.ToString() == NullPath) return null;
                (bus, path) = parent.Value;
                if (await AlongAsync(bus, path, 0).ConfigureAwait(false) is { } found) return found;
            }
            return null;

            async Task<ScrollBar?> AlongAsync(string b, ObjectPath p, int depth)
            {
                var children = await AtspiCall.Run(new Accessible(_a11y, b, p).GetChildrenAsync, d, ct).ConfigureAwait(false);
                if (children is not { IsKnown: true, Value.Length: <= 16 }) return null;
                foreach (var (cb, cp) in children.Value!)
                {
                    var at = await AtspiCall.Run(() => new Component(_a11y, cb, cp).GetExtentsAsync(0), d, ct).ConfigureAwait(false);
                    if (!at.IsKnown) continue;
                    var (x, y, w, h) = at.Value;
                    if (vertical ? w is < 1 or > Thin || Math.Min(y + h, view.Y + view.Height) - Math.Max(y, view.Y) < view.Height / 2 || x + w < view.X || x > view.X + view.Width + Thin
                        : h is < 1 or > Thin || Math.Min(x + w, view.X + view.Width) - Math.Max(x, view.X) < view.Width / 2 || y + h < view.Y || y > view.Y + view.Height + Thin) continue;
                    if (await BarAsync(cb, cp).ConfigureAwait(false) is { } bar) return bar with { Measured = true };
                    if (depth < Deep && await AlongAsync(cb, cp, depth + 1).ConfigureAwait(false) is { } deeper) return deeper;
                }
                return null;
            }
        }

        async Task<ScrollBar?> UnderAsync(string b, ObjectPath p, int depth)
        {
            // Containers of many children (a list's rows) hold no scroll bar among them.
            var count = await AtspiCall.Run(new Accessible(_a11y, b, p).GetChildCountAsync, d, ct).ConfigureAwait(false);
            if (count is not { IsKnown: true, Value: > 0 and <= 16 }) return null;
            var children = await AtspiCall.Run(new Accessible(_a11y, b, p).GetChildrenAsync, d, ct).ConfigureAwait(false);
            foreach (var (cb, cp) in children.ValueOr([])!)
            {
                var role = await AtspiCall.Run(new Accessible(_a11y, cb, cp).GetRoleAsync, d, ct).ConfigureAwait(false);
                if (!role.IsKnown) continue;
                if (AtspiNumbers.RoleName(role.Value) != "SCROLL_BAR")
                {
                    if (depth == 0 && await UnderAsync(cb, cp, 1).ConfigureAwait(false) is { } deeper) return deeper;
                    continue;
                }
                if (await BarAsync(cb, cp).ConfigureAwait(false) is { } bar) return bar;
            }
            return null;
        }

        async Task<ScrollBar?> BarAsync(string cb, ObjectPath cp)
        {
            var f = await AtspiNodeFacts.ReadAsync(_places, cb, cp, null, d, ct).ConfigureAwait(false);
            if (f.NativeRole != "SCROLL_BAR" || !f.Implements("Value") || !f.Bounds.IsKnown) return null;
            // Qt gives its bars no orientation state: their shape tells.
            var upright = f.Has("VERTICAL") || !f.Has("HORIZONTAL") && f.Bounds.Value.Height >= f.Bounds.Value.Width;
            if (upright != vertical) return null;
            var v = new AtspiValue(_a11y, cb, cp);
            var now = await AtspiCall.Run(v.GetCurrentValueAsync, d, ct).ConfigureAwait(false);
            var min = await AtspiCall.Run(v.GetMinimumValueAsync, d, ct).ConfigureAwait(false);
            var max = await AtspiCall.Run(v.GetMaximumValueAsync, d, ct).ConfigureAwait(false);
            if (!now.IsKnown || !min.IsKnown || !max.IsKnown || max.Value <= min.Value) return null;
            var page = Math.Max(1, (vertical ? f.Bounds.Value.Height : f.Bounds.Value.Width) * 0.9);
            return new(cb, cp, now.Value, min.Value, max.Value, direction is "down" or "right" ? page : -page, vertical);
        }
    }

    /// <summary>
    /// What a page adds to the value of a bar that may not count in pixels: it is moved by as many units as a page has pixels, and
    /// how far a part that is in view went says what a unit is. As many as a page has pixels when nothing tells.
    /// </summary>
    private async Task<double> PageAsync(AtspiNodeFacts f, ScrollBar bar, Deadline d, CancellationToken ct)
    {
        if (!f.Bounds.IsKnown) return bar.Page;
        var view = f.Bounds.Value;
        var children = await AtspiCall.Run(new Accessible(_a11y, f.Bus, f.Path).GetChildrenAsync, d, ct).ConfigureAwait(false);
        if (children is not { IsKnown: true, Value.Length: > 0 and <= 1000 }) return bar.Page;
        async Task<int?> PlaceAsync((string Bus, ObjectPath Path) part) =>
            await AtspiCall.Run(() => new Component(_a11y, part.Bus, part.Path).GetExtentsAsync(0), d, ct).ConfigureAwait(false) is { IsKnown: true, Value: var e } && e.Item3 > 1 && e.Item4 > 1
                && (bar.Vertical ? e.Item2 < view.Y + view.Height && e.Item2 + e.Item4 > view.Y : e.Item1 < view.X + view.Width && e.Item1 + e.Item3 > view.X) ? bar.Vertical ? e.Item2 : e.Item1 : null;
        // The part that stays in view longest: the last one going on, the first one going back.
        foreach (var part in bar.Page > 0 ? children.Value!.Reverse() : children.Value!)
        {
            if (await PlaceAsync(part).ConfigureAwait(false) is not { } before) continue;
            var step = Math.Clamp(bar.Value + bar.Page, bar.Minimum, bar.Maximum) - bar.Value;
            _ = await ActuateAsync(bar.Bus, async (c, bus) => { await new AtspiValue(c, bus, bar.Path).SetCurrentValueAsync(bar.Value + step).ConfigureAwait(false); return true; }, d, ct).ConfigureAwait(false);
            for (var tries = 0; tries < 5; tries++)
            {
                // Out of view: it went as far as a page, or further.
                if (await PlaceAsync(part).ConfigureAwait(false) is not { } after) return bar.Page;
                if (after != before) return Math.Abs(step / (after - before)) is > 1.5 and var units ? bar.Page * units : bar.Page;
                await Task.Delay(Readback.Pause(tries), ct).ConfigureAwait(false);
            }
            return bar.Page;
        }
        return bar.Page;
    }

    /// <summary>Where an element is scrolled to: its scroll bar's value, else where its first child stands.</summary>
    private async Task<Evidence<string>> ScrollPositionAsync(AtspiNodeFacts f, ScrollBar? bar, Deadline d, CancellationToken ct)
    {
        if (bar is not null)
            return (await AtspiCall.Run(new AtspiValue(_a11y, bar.Bus, bar.Path).GetCurrentValueAsync, d, ct).ConfigureAwait(false)).Map(v => v.ToString(CultureInfo.InvariantCulture));
        var child = await AtspiCall.Run(() => new Accessible(_a11y, f.Bus, f.Path).GetChildAtIndexAsync(0), d, ct).ConfigureAwait(false);
        if (!child.IsKnown || child.Value.Item2.ToString() == NullPath) return Evidence<string>.Unknown("no child to tell the scroll position by");
        var at = await AtspiCall.Run(() => new Component(_a11y, child.Value.Item1, child.Value.Item2).GetExtentsAsync(0), d, ct).ConfigureAwait(false);
        // Against the element's own place, or the page scrolling under it would read as this element scrolling. A document moves whole: against its window.
        if (f.NativeRole?.StartsWith("DOCUMENT", StringComparison.Ordinal) == true) return at.Map(e => $"first child at {e.Item1},{e.Item2}");
        var self = await AtspiCall.Run(() => new Component(_a11y, f.Bus, f.Path).GetExtentsAsync(0), d, ct).ConfigureAwait(false);
        return self.IsKnown ? at.Map(e => $"first child at {e.Item1 - self.Value.Item1},{e.Item2 - self.Value.Item2}") : Evidence<string>.Unknown(self.Reason);
    }

    private async Task<FrameInsets> FrameInsetsAsync(AtspiNodeFacts f, Deadline d, CancellationToken ct)
    {
        if (_frames is null || !f.Bounds.IsKnown) return FrameInsets.None;
        var pid = await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(f.Bus), d, ct).ConfigureAwait(false);
        return pid.IsKnown ? _frames.Insets((int)pid.Value, f.Bounds.Value) ?? FrameInsets.None : FrameInsets.None;
    }

    /// <summary>
    /// Component.SetExtents as the implementations take it: <c>(iiii)u</c>, a struct of x, y, width and height,
    /// then the coordinate type. The at-spi2-core interface XML declares flat <c>iiiiu</c>, which the generated
    /// binding follows and GTK's adaptor rejects with InvalidArgs (live AT-SPI run); libatspi sends the struct.
    /// </summary>
    private Task<bool> SetExtentsAsync(string bus, ObjectPath path, int x, int y, int width, int height)
    {
        var writer = _a11y.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: bus, path: path, @interface: "org.a11y.atspi.Component", signature: "(iiii)u", member: "SetExtents");
        writer.WriteStructureStart();
        writer.WriteInt32(x);
        writer.WriteInt32(y);
        writer.WriteInt32(width);
        writer.WriteInt32(height);
        writer.WriteUInt32(0); // ATSPI_COORD_TYPE_SCREEN
        return _a11y.CallMethodAsync(writer.CreateMessage(), static (Message m, object? _) => m.GetBodyReader().ReadBool(), null);
    }

    /// <summary>
    /// The element in canonical terms for <see cref="Readback"/>. The text is read only when the
    /// proof needs it, and never for an element that is (or may be) secure.
    /// </summary>
    private async Task<Evidence<ElementSnapshot>> SnapshotAsync(AtspiElement el, AtspiNodeFacts f, ReadbackProof proof, StandIn? stand, ScrollBar? bar, Deadline d, CancellationToken ct)
    {
        var states = StateResolver.Resolve(AccessibilityPlatform.Atspi, el.Role.Role, f);
        if (stand is not null) states = await stand.ApplyAsync(_places, states, d, ct).ConfigureAwait(false);
        var secure = states.MayBeSecure;
        var number = f.Implements("Value")
            ? await NumberOfAsync(f, d, ct).ConfigureAwait(false)
            : Evidence<double>.Absent("no Value interface");
        var text = Evidence<string>.Unknown("not read");
        if (proof == ReadbackProof.ValueEquals && !secure && f.Implements("Text"))
        {
            text = await WholeTextAsync(f, d, ct).ConfigureAwait(false);
        }
        return Evidence<ElementSnapshot>.Known(new ElementSnapshot(states, text, number, proof == ReadbackProof.ScrollPositionChanges ? await ScrollPositionAsync(f, bar, d, ct).ConfigureAwait(false) : Evidence<string>.Absent("not asked"), secure) { Bounds = f.Bounds });
    }

    // ---------------------------------------------------------------- identity helpers

    private WindowId EncodeWindow(int pid, long start, string bus, ObjectPath path)
    {
        var id = string.Join('|', "atspi", pid.ToString(CultureInfo.InvariantCulture), start.ToString(CultureInfo.InvariantCulture), bus, path.ToString());
        return _firstId.TryGetValue(id, out var first) ? first : new(id);
    }

    private bool TryDecodeWindow(WindowId id, out int pid, out long start, out string bus, out string path)
    {
        pid = 0; start = 0; bus = path = "";
        var p = (_declaredAs.TryGetValue(id.Value, out var declared) ? declared : id).Value.Split('|');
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
        if (ProcessFiles.Folder(pid) is not { } process) return -1;
        try
        {
            var stat = File.ReadAllText($"{process}/stat");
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
        foreach (var kept in _kept.Values)
        {
            DBusConnection[] all;
            lock (kept) all = [.. kept];
            foreach (var c in all) c.Dispose();
        }
        _a11y.Dispose();
        _session.Dispose();
        return ValueTask.CompletedTask;
    }
}
