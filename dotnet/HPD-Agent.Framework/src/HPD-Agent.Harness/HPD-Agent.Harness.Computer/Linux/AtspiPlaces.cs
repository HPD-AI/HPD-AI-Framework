using System.Collections.Concurrent;
using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>The coordinates to ask an application for (ATSPI_COORD_TYPE_*), and what to add to make them screen coordinates.</summary>
internal readonly record struct AtspiSpace(uint Coordinates, double X, double Y)
{
    public static readonly AtspiSpace Screen = new(0, 0, 0);

    public Rect ToScreen((int X, int Y, int Width, int Height) e) => new(e.X + X, e.Y + Y, e.Width, e.Height);
}

/// <summary>
/// Where an application's elements are on the screen. Asked for screen coordinates, GTK 4 answers 0,0 for every element; asked
/// for coordinates in the window it answers right, and the display server knows where the window is. What an app draws itself in
/// one of its widgets can be placed from that widget's corner instead of the screen's (LibreOffice's import preview): there too
/// the coordinates in the window are right, and the widget, which knows both, tells where the window is.
/// </summary>
internal sealed class AtspiPlaces(DBusConnection connection, IWindowFrames? frames)
{
    private const string RootPath = "/org/a11y/atspi/accessible/root";
    /// <summary>How long a window is taken to stand where it stood: a walk reads hundreds of elements.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromMilliseconds(100);

    // Bus names are never used again, so what is known of one holds.
    private readonly ConcurrentDictionary<string, (string Name, bool InWindow, int Pid)> _apps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, (long At, IReadOnlyList<WindowOrigin> Origins)> _origins = new();
    /// <summary>Elements placed from their parent's corner, by the element that holds them and is placed right.</summary>
    private readonly ConcurrentDictionary<(string Bus, string Path), string> _heldBy = new();
    private readonly ConcurrentDictionary<(string Bus, string Path), (long At, AtspiSpace? Space)> _holders = new();
    /// <summary>How many such elements are remembered; a walk finds again those that are forgotten.</summary>
    private const int MostHeld = 20_000;
    private readonly DBus _daemon = new(connection, "org.freedesktop.DBus", "/org/freedesktop/DBus");

    public DBusConnection Connection => connection;

    /// <summary>The application's toolkit by its own name ("Qt", "GTK", "Gecko"); empty when it does not say.</summary>
    public async Task<string> ToolkitAsync(string bus, Deadline d, CancellationToken ct) => (await AppAsync(bus, d, ct).ConfigureAwait(false)).Name;

    /// <summary>How to ask this element where it is; null when nothing tells where its window is.</summary>
    /// <param name="window">The title of its window; looked up through its parents when null.</param>
    public async Task<AtspiSpace?> SpaceAsync(string bus, ObjectPath path, string? window, Deadline d, CancellationToken ct)
    {
        var app = await AppAsync(bus, d, ct).ConfigureAwait(false);
        if (!app.InWindow) return _heldBy.TryGetValue((bus, path.ToString()), out var holder) ? await HolderSpaceAsync(bus, holder, d, ct).ConfigureAwait(false) : AtspiSpace.Screen;
        if (frames is null) return null;
        if (!_origins.TryGetValue(app.Pid, out var seen) || System.Environment.TickCount64 - seen.At > Fresh.TotalMilliseconds)
            _origins[app.Pid] = seen = (System.Environment.TickCount64, frames.Origins(app.Pid));
        var origins = seen.Origins;
        if (origins.Count > 1)
        {
            var title = window ?? await WindowTitleAsync(bus, path, d, ct).ConfigureAwait(false);
            origins = [.. origins.Where(o => o.Title == title)];
        }
        return origins is [var only] ? new AtspiSpace(1, only.X, only.Y) : null;
    }

    /// <summary>The element's rectangle on the screen.</summary>
    public async Task<Evidence<Rect>> BoundsAsync(string bus, ObjectPath path, string? window, Deadline d, CancellationToken ct)
    {
        if (await SpaceAsync(bus, path, window, d, ct).ConfigureAwait(false) is not { } space) return Evidence<Rect>.Unknown("the app does not say where on the screen its elements are");
        var extents = await AtspiCall.Run(() => new Component(connection, bus, path).GetExtentsAsync(space.Coordinates), d, ct).ConfigureAwait(false);
        // What is not drawn is placed at the smallest number there is.
        return extents is { IsKnown: true, Value: (int.MinValue, _, _, _) or (_, int.MinValue, _, _) } ? Evidence<Rect>.Absent("not on the screen") : extents.Map(space.ToScreen);
    }

    /// <summary>Where the window is by an element that says where it is both on the screen and in the window; null when it does not.</summary>
    private async Task<AtspiSpace?> HolderSpaceAsync(string bus, string holder, Deadline d, CancellationToken ct)
    {
        if (_holders.TryGetValue((bus, holder), out var seen) && System.Environment.TickCount64 - seen.At <= Fresh.TotalMilliseconds) return seen.Space;
        var component = new Component(connection, bus, new ObjectPath(holder));
        var inWindow = AtspiCall.Run(() => component.GetExtentsAsync(1), d, ct);
        var onScreen = await AtspiCall.Run(() => component.GetExtentsAsync(0), d, ct).ConfigureAwait(false);
        AtspiSpace? space = await inWindow.ConfigureAwait(false) is { IsKnown: true, Value: var w } && onScreen.IsKnown
            ? new AtspiSpace(1, onScreen.Value.Item1 - w.Item1, onScreen.Value.Item2 - w.Item2) : null;
        if (_holders.Count > MostHeld) _holders.Clear();
        _holders[(bus, holder)] = (System.Environment.TickCount64, space);
        return space;
    }

    /// <summary>
    /// Whether an element's place reads as one from its parent's corner: it is outside the parent, and would be in it from there.
    /// Something scrolled out of view can look the same, so the app is asked (<see cref="MovedAsync"/>).
    /// </summary>
    internal static bool FromCorner(Rect at, Rect parent)
    {
        static bool In(double x, double y, double w, double h, Rect p) => x >= p.X && y >= p.Y && x + w <= p.X + p.Width && y + h <= p.Y + p.Height;
        return at is { Width: > 0, Height: > 0 }
            && (at.X + at.Width <= parent.X || at.Y + at.Height <= parent.Y || at.X >= parent.X + parent.Width || at.Y >= parent.Y + parent.Height)
            && In(at.X + parent.X, at.Y + parent.Y, at.Width, at.Height, parent);
    }

    /// <summary>
    /// The right place of an element that is placed from its parent's corner, and from now on it is asked for that way; null when
    /// its place in the window agrees with the one it gave.
    /// </summary>
    public async Task<Rect?> MovedAsync(string bus, ObjectPath path, Rect at, ObjectPath parent, Rect parentAt, Deadline d, CancellationToken ct)
    {
        var key = (bus, path.ToString());
        if (_heldBy.ContainsKey(key) || (await AppAsync(bus, d, ct).ConfigureAwait(false)).InWindow) return null;
        var holder = _heldBy.TryGetValue((bus, parent.ToString()), out var higher) ? higher : parent.ToString();
        if (await HolderSpaceAsync(bus, holder, d, ct).ConfigureAwait(false) is not { } space) return null;
        var extents = await AtspiCall.Run(() => new Component(connection, bus, path).GetExtentsAsync(space.Coordinates), d, ct).ConfigureAwait(false);
        if (!extents.IsKnown || space.ToScreen(extents.Value) is var place && (place.X != at.X + parentAt.X || place.Y != at.Y + parentAt.Y)) return null;
        if (_heldBy.Count > MostHeld) _heldBy.Clear();
        _heldBy[key] = holder;
        return space.ToScreen(extents.Value);
    }

    private async Task<(string Name, bool InWindow, int Pid)> AppAsync(string bus, Deadline d, CancellationToken ct)
    {
        if (_apps.TryGetValue(bus, out var known)) return known;
        var application = new Application(connection, bus, new ObjectPath(RootPath));
        var name = await AtspiCall.Run(application.GetToolkitNameAsync, d, ct).ConfigureAwait(false);
        if (!name.IsKnown) return ("", false, 0);
        var app = (Name: name.Value ?? "", InWindow: false, Pid: 0);
        if (string.Equals(app.Name, "GTK", StringComparison.OrdinalIgnoreCase))
        {
            var version = await AtspiCall.Run(application.GetVersionAsync, d, ct).ConfigureAwait(false);
            var pid = await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(bus), d, ct).ConfigureAwait(false);
            if (!version.IsKnown || !pid.IsKnown) return app;
            app = app with { InWindow = int.TryParse(version.Value!.Split('.')[0], out var major) && major >= 4, Pid = (int)pid.Value };
        }
        return _apps[bus] = app;
    }

    private async Task<string?> WindowTitleAsync(string bus, ObjectPath path, Deadline d, CancellationToken ct)
    {
        for (var depth = 0; depth < 128; depth++)
        {
            var parent = await AtspiCall.Run(new Accessible(connection, bus, path).GetParentAsync, d, ct).ConfigureAwait(false);
            if (!parent.IsKnown || parent.Value.Item1 != bus) return null;
            if (parent.Value.Item2.ToString() == RootPath) return (await AtspiCall.Run(new Accessible(connection, bus, path).GetNameAsync, d, ct).ConfigureAwait(false)).ValueOr(null);
            path = parent.Value.Item2;
        }
        return null;
    }
}
