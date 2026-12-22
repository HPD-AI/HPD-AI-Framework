using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

// Search (Collection.GetMatches), the focused element and the menu bar (accessibility-vocabulary.yaml search, menus;
// window-vocabulary.yaml queries.focused_element).
public sealed partial class AtspiBackend
{
    // AtspiCollectionMatchType and AtspiCollectionSortOrder (at-spi2-core atspi-constants.h).
    private const int MatchAll = 1, MatchAny = 2;
    private const uint SortCanonical = 1;

    private static readonly Dictionary<string, uint> RoleNumbers = Numbers(AtspiNumbers.RoleName);
    private static readonly Dictionary<string, uint> StateNumbers = Numbers(AtspiNumbers.StateName);

    private static Dictionary<string, uint> Numbers(Func<uint, string?> name)
    {
        var map = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (uint i = 0; i < 256; i++)
            if (name(i) is { } n) map.TryAdd(n, i);
        return map;
    }

    public async ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        if (!TryDecodeWindow(window, out var pid, out var start, out var bus, out var path))
            return new SearchResult(window, [], 0, false, "not an AT-SPI window id", "native");
        if (ProcessStart(pid) != start)
            return new SearchResult(window, [], 0, false, "the window's process exited or was restarted", "native");
        var (scopeBus, scopePath) = (bus, new ObjectPath(path));
        if (search.Root is { } root)
        {
            if (root.Window != window || !TrySplit(root.NativeId, out scopeBus, out scopePath))
                return new SearchResult(window, [], 0, false, TreeQuery.StaleRoot, "native");
        }
        var scope = await AtspiNodeFacts.ReadAsync(_a11y, scopeBus, scopePath, null, children: false, deadline, cancellationToken).ConfigureAwait(false);
        if (scope.NativeRole is null) return new SearchResult(window, [], 0, false, TreeQuery.StaleRoot, "native");
        // Toolkits without Collection are walked (spec search.native.atspi.gate).
        if (!scope.Implements("Collection")) return await ElementSearchRunner.WalkAsync(this, window, search, deadline, cancellationToken).ConfigureAwait(false);

        var roles = (search.Roles ?? new HashSet<Role>())
            .SelectMany(r => NativeRoleRules.Atspi.Where(rule => rule.Role == r).Select(rule => rule.NativeRole))
            .Select(n => RoleNumbers.TryGetValue(n, out var v) ? (uint?)v : null).OfType<uint>().Distinct().ToArray();
        if (search.Roles is { Count: > 0 } && roles.Length == 0) return new SearchResult(window, [], 0, true, null, "native"); // no native role maps to them
        var found = await GetMatchesAsync(scopeBus, scopePath, roles, [], deadline, cancellationToken).ConfigureAwait(false);
        if (!found.IsKnown)
            return await ElementSearchRunner.WalkAsync(this, window, search, deadline, cancellationToken).ConfigureAwait(false);

        // Names, states and the roles that depend on more than the native role are matched here (spec: the match rule takes no names).
        var nodes = new List<ObservedNode>();
        string? incomplete = null;
        foreach (var (b, p) in found.Value!)
        {
            if (nodes.Count >= search.MaxNodes) { incomplete = "max_nodes"; break; }
            if (deadline.Expired) { incomplete = "deadline"; break; }
            if (await NodeAsync(window, b, p, null, "", search.Properties, deadline, cancellationToken).ConfigureAwait(false) is { } node) nodes.Add(node);
        }
        return ElementSearchRunner.Select(window, nodes, search, incomplete is null, incomplete, "native");
    }

    /// <summary>Collection.GetMatches with roles matched as any-of and states as all-of; null when the call fails.</summary>
    private async Task<Evidence<(string, ObjectPath)[]>> GetMatchesAsync(string bus, ObjectPath path, uint[] roles, string[] states, Deadline d, CancellationToken ct)
    {
        var stateNumbers = states.Select(s => StateNumbers.TryGetValue(s, out var v) ? (uint?)v : null).OfType<uint>().ToArray();
        var rule = (Bits(stateNumbers), MatchAll, new Dictionary<string, string>(), MatchAll, Bits(roles), roles.Length > 0 ? MatchAny : MatchAll, Array.Empty<string>(), MatchAll, false);
        return await AtspiCall.Run(() => new Collection(_a11y, bus, path).GetMatchesAsync(rule, SortCanonical, 0, true), d, ct).ConfigureAwait(false);
    }

    /// <summary>A bit set as AT-SPI encodes it: bit N of the set is bit N%32 of integer N/32.</summary>
    private static int[] Bits(uint[] values)
    {
        var bits = new int[Math.Max(2, values.Length == 0 ? 0 : (int)(values.Max() / 32) + 1)];
        foreach (var v in values) bits[v / 32] |= 1 << (int)(v % 32);
        return bits;
    }

    /// <summary>One element as an observed node, or null when it is gone.</summary>
    private async Task<ObservedNode?> NodeAsync(WindowId window, string bus, ObjectPath path, Role? parentRole, string index, IReadOnlySet<Property>? properties, Deadline d, CancellationToken ct)
    {
        var f = await AtspiNodeFacts.ReadAsync(_a11y, bus, path, parentRole, children: false, d, ct).ConfigureAwait(false);
        if (f.NativeRole is null) return null;
        var role = RoleResolver.Resolve(AccessibilityPlatform.Atspi, f);
        var states = StateResolver.Resolve(AccessibilityPlatform.Atspi, role.Role, f);
        var props = properties is { Count: > 0 } wanted ? await ReadPropertiesAsync(f, wanted, d, ct).ConfigureAwait(false) : NoProperties;
        return new ObservedNode(0, null, 0, role, states, f.Name, f.Description, f.Bounds, Identity(window, f, index), f.NativeRole, null, Detail(f), props);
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
    private (string Bus, string Path)? _lastFocused;

    /// <summary>
    /// The focused element. AT-SPI has no "what has focus" query (window-vocabulary.yaml queries.focused_element): the last
    /// element a focus event named is kept from the first call on, and checked against its FOCUSED state before it is returned;
    /// with nothing tracked the active window is searched for the FOCUSED state.
    /// </summary>
    public async ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken cancellationToken = default)
    {
        Task tracking;
        lock (_focusGate) tracking = _focusTracking ??= TrackFocusAsync(deadline);
        await tracking.WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);

        (string Bus, string Path)? tracked;
        lock (_focusGate) tracked = _lastFocused;
        if (tracked is { } t && await FocusedNodeAsync(t.Bus, new ObjectPath(t.Path), deadline, cancellationToken).ConfigureAwait(false) is { } node)
            return Evidence<ObservedNode>.Known(node);

        var windows = await ListWindowsAsync(deadline, cancellationToken).ConfigureAwait(false);
        var active = windows.Windows.Where(w => w.Focused.IsTrue()).ToList();
        if (active.Count == 0)
            return Evidence<ObservedNode>.Unknown(windows.Complete ? "no window is active" : "no window is known to be active (an app did not answer)");
        foreach (var w in active)
        {
            if (!TryDecodeWindow(w.Id, out _, out _, out var bus, out var path)) continue;
            var found = await GetMatchesAsync(bus, new ObjectPath(path), [], ["FOCUSED"], deadline, cancellationToken).ConfigureAwait(false);
            if (found is { IsKnown: true, Value.Length: > 0 })
            {
                var (b, p) = found.Value[0];
                if (await NodeAsync(w.Id, b, p, null, "", null, deadline, cancellationToken).ConfigureAwait(false) is { } hit)
                    return Evidence<ObservedNode>.Known(hit);
            }
            // Toolkits without Collection are walked. A Qt tab bar's current tab says FOCUSED whatever holds the keyboard: anything else goes first.
            var walked = await ElementSearchRunner.WalkAsync(this, w.Id, new ElementSearch(States: new HashSet<State> { State.Focused }), deadline, cancellationToken).ConfigureAwait(false);
            if ((walked.Matches.FirstOrDefault(m => m.Role.Role != Role.Tab) ?? walked.Matches.FirstOrDefault()) is { } focused)
                return Evidence<ObservedNode>.Known(focused);
        }
        return Evidence<ObservedNode>.Unknown("nothing in the active window reports focus");
    }

    /// <summary>The element as a node in its window, when it still reports FOCUSED.</summary>
    private async Task<ObservedNode?> FocusedNodeAsync(string bus, ObjectPath path, Deadline d, CancellationToken ct)
    {
        var f = await AtspiNodeFacts.ReadAsync(_a11y, bus, path, null, children: false, d, ct).ConfigureAwait(false);
        if (f.NativeRole is null || !f.Has("FOCUSED")) return null;
        var window = await WindowOfAsync(bus, path, d, ct).ConfigureAwait(false);
        return window is { } w ? await NodeAsync(w, bus, path, null, "", null, d, ct).ConfigureAwait(false) : null;
    }

    /// <summary>The top-level window an element is in: its ancestor whose parent is the application.</summary>
    private async Task<WindowId?> WindowOfAsync(string bus, ObjectPath path, Deadline d, CancellationToken ct)
    {
        var pid = await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(bus), d, ct).ConfigureAwait(false);
        if (!pid.IsKnown) return null;
        var current = path;
        for (var i = 0; i < 64; i++)
        {
            var parent = await AtspiCall.Run(new Accessible(_a11y, bus, current).GetParentAsync, d, ct).ConfigureAwait(false);
            if (!parent.IsKnown) return null;
            var (_, parentPath) = parent.Value;
            if (parentPath.ToString() == RootPath)
                return EncodeWindow((int)pid.Value, ProcessStart((int)pid.Value), bus, current);
            if (parentPath.ToString() is "/" or "/org/a11y/atspi/null") return null;
            current = parentPath;
        }
        return null;
    }

    // Registers for focus events once, and keeps the last element that gained focus.
    private async Task TrackFocusAsync(Deadline deadline)
    {
        try
        {
            var registry = new Registry(_a11y, RegistryBus, RegistryPath);
            await AtspiCall.Run(async () => { await registry.RegisterEventAsync("object:state-changed:focused", [], "").ConfigureAwait(false); return true; }, deadline, default).ConfigureAwait(false);
            var rule = new MatchRule { Type = MessageType.Signal, Interface = "org.a11y.atspi.Event.Object", Member = "StateChanged", Arg0 = "focused" };
            _ = await _a11y.AddMatchAsync(rule,
                static (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    r.ReadString();          // detail: "focused"
                    var gained = r.ReadInt32(); // detail1: 1 gained, 0 lost
                    return (Sender: m.SenderAsString ?? "", Path: m.PathAsString ?? "", Gained: gained == 1);
                },
                (Notification<(string Sender, string Path, bool Gained)> n) =>
                {
                    if (!n.HasValue || !n.Value.Gained || n.Value.Sender.Length == 0) return;
                    lock (_focusGate) _lastFocused = (n.Value.Sender, n.Value.Path);
                },
                emitOnCapturedContext: false, ObserverFlags.None).AsTask().WaitAsync(deadline.Remaining).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or DBusErrorReplyException or DBusConnectionClosedException or OperationCanceledException)
        {
            // Without tracking the search answers; a later call does not retry the registration.
        }
    }
}
