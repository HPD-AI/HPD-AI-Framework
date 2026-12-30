using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The window layer's shared executor over the generated ladder, against a fake window system.</summary>
public class WindowOperationsTests
{
    private static readonly WindowId W = new("w1");

    /// <summary>A window and the routes that work on it; every route run is recorded.</summary>
    internal sealed class FakeWindows(WindowSystem system, params string[] requirements) : IWindowSystem
    {
        public WindowSystem System { get; } = system;
        public IReadOnlySet<string> Requirements { get; } = requirements.ToHashSet(StringComparer.Ordinal);
        public List<string> Ran { get; } = [];
        public HashSet<string> Working { get; } = new(StringComparer.Ordinal);
        public string? UncertainRoute { get; set; }
        public bool Minimized, Maximized, Foreground, Exists = true;
        public Rect Frame = new(0, 0, 100, 100);

        public ValueTask<WindowAttempt> RunAsync(string route, WindowId window, WindowRequest request, Deadline deadline, CancellationToken ct = default)
        {
            Ran.Add(route);
            if (route == UncertainRoute) return new(WindowAttempt.Uncertain("timeout"));
            if (!Working.Contains(route)) return new(WindowAttempt.Sent("ignored"));
            switch (request.Operation)
            {
                case WindowSubject.Activate: Foreground = true; Minimized = false; break;
                case WindowSubject.Minimize: Minimized = true; break;
                case WindowSubject.Maximize: Maximized = true; break;
                case WindowSubject.Restore: Minimized = Maximized = false; break;
                case WindowSubject.Close: Exists = false; break;
                case WindowSubject.MoveResize: Frame = request.Placement!.Value with { X = request.Placement.Value.X + 1 }; break;
            }
            return new(WindowAttempt.Sent());
        }

        public ValueTask<WindowState> ReadAsync(WindowId window, Deadline deadline, CancellationToken ct = default) =>
            new(Exists
                ? new WindowState(Evidence.True, Evidence<bool>.Known(Minimized), Evidence<bool>.Known(Maximized), Evidence<Rect>.Known(Frame), Evidence<bool>.Known(Foreground))
                : WindowState.Gone("closed"));

        public string Clipboard = "";
        public bool ClipboardIgnoresWrites;

        public ValueTask<ClipboardRead> ReadClipboardAsync(string route, Deadline deadline, CancellationToken ct = default)
        {
            Ran.Add(route);
            return new(new ClipboardRead(WindowAttempt.Sent(), Evidence<string>.Known(Clipboard), Evidence<long>.Absent()));
        }

        public ValueTask<WindowAttempt> WriteClipboardAsync(string route, string text, Deadline deadline, CancellationToken ct = default)
        {
            Ran.Add(route);
            if (!ClipboardIgnoresWrites) Clipboard = text;
            return new(WindowAttempt.Sent());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static Deadline D => Deadline.After(TimeSpan.FromSeconds(10));

    private static ValueTask<Outcome> Run(FakeWindows w, WindowRequest request, Effect allowed = Effect.FocusSteal) =>
        WindowOperations.RunAsync(w.System, w, null, W, request, allowed, D);

    [Fact]
    public async Task A_window_system_route_is_read_back_and_verified()
    {
        var w = new FakeWindows(WindowSystem.Windows);
        w.Working.Add("win32_show_minimize");
        var o = await Run(w, new WindowRequest(WindowSubject.Minimize));
        (o.Delivery, o.Effect).Should().Be((Delivery.DeliveredVerified, ActionEffect.Confirmed));
        o.Route.Should().Be("window.minimize:win32_show_minimize");
        w.Ran.Should().Equal(["win32_show_minimize"], "the accessibility rung needs an accessibility backend");
    }

    [Fact]
    public async Task A_declined_activation_falls_to_the_next_rung()
    {
        var w = new FakeWindows(WindowSystem.Windows);
        w.Working.Add("win32_attach_input");
        var o = await Run(w, new WindowRequest(WindowSubject.Activate));
        o.Effect.Should().Be(ActionEffect.Confirmed);
        w.Ran.Should().Equal(["win32_foreground", "win32_attach_input"]);
    }

    [Fact]
    public async Task An_activation_no_rung_proves_is_foreground_denied()
    {
        var w = new FakeWindows(WindowSystem.Windows);
        var o = await Run(w, new WindowRequest(WindowSubject.Activate));
        (o.Delivery, o.Effect, o.Refusal).Should().Be((Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, RefusalCode.ForegroundDenied));
    }

    [Fact]
    public async Task What_is_already_so_sends_nothing()
    {
        var w = new FakeWindows(WindowSystem.Windows) { Minimized = true };
        var o = await Run(w, new WindowRequest(WindowSubject.Minimize));
        (o.Delivery, o.Effect).Should().Be((Delivery.NotDelivered, ActionEffect.Confirmed));
        w.Ran.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_a_window_manager_x11_has_no_minimized_state()
    {
        var w = new FakeWindows(WindowSystem.LinuxX11);
        var o = await Run(w, new WindowRequest(WindowSubject.Minimize));
        o.Refusal.Should().Be(RefusalCode.NoWindowManager);
        w.Ran.Should().BeEmpty("icccm_iconify needs an EWMH window manager");

        var managed = new FakeWindows(WindowSystem.LinuxX11, "ewmh_window_manager");
        managed.Working.Add("icccm_iconify");
        (await Run(managed, new WindowRequest(WindowSubject.Minimize))).Effect.Should().Be(ActionEffect.Confirmed);
    }

    [Fact]
    public async Task Wayland_cannot_place_another_clients_window_and_gnome_cannot_activate()
    {
        var w = new FakeWindows(WindowSystem.LinuxWayland);
        (await Run(w, new WindowRequest(WindowSubject.MoveResize, new Rect(1, 2, 3, 4)))).Refusal.Should().Be(RefusalCode.ActionUnsupported);
        (await Run(w, new WindowRequest(WindowSubject.Activate))).Refusal.Should().Be(RefusalCode.CompositorUnsupported);
    }

    [Fact]
    public async Task A_sent_request_the_compositor_ignores_is_unproven_not_refused()
    {
        // sway takes set_minimized and does nothing (a tiling compositor): something was sent, so no refusal.
        var w = new FakeWindows(WindowSystem.LinuxWayland, "wlr_foreign_toplevel");
        var o = await Run(w, new WindowRequest(WindowSubject.Minimize));
        (o.Delivery, o.Effect, o.Refusal).Should().Be((Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, (RefusalCode?)null));
        w.Ran.Should().Equal(["wlr_minimize"]);
    }

    [Fact]
    public async Task An_unproven_placement_falls_to_the_next_rung()
    {
        var w = new FakeWindows(WindowSystem.LinuxX11, "ewmh_window_manager");
        w.Working.Add("x11_configure");
        var o = await Run(w, new WindowRequest(WindowSubject.MoveResize, new Rect(10, 10, 300, 200)));
        o.Effect.Should().Be(ActionEffect.Confirmed);
        w.Ran.Should().Equal(["ewmh_moveresize", "x11_configure"]);
    }

    [Fact]
    public async Task A_minimized_foreground_window_is_not_activated_yet()
    {
        var w = new FakeWindows(WindowSystem.Windows) { Foreground = true, Minimized = true };
        w.Working.Add("win32_foreground");
        var o = await Run(w, new WindowRequest(WindowSubject.Activate));
        o.Delivery.Should().NotBe(Delivery.NotDelivered, "Windows keeps a minimized window in the foreground; activating it still has work to do");
    }

    [Fact]
    public async Task A_clipboard_write_is_verified_by_reading_it_back()
    {
        var w = new FakeWindows(WindowSystem.LinuxX11, "own_window");
        var o = await ClipboardOperations.WriteAsync(WindowSystem.LinuxX11, w, "héllo ✓", Effect.ClipboardWrite, D);
        (o.Delivery, o.Effect).Should().Be((Delivery.DeliveredVerified, ActionEffect.Confirmed));
        w.Ran.Should().Equal(["x11_selection_own", "x11_selection_read"]);
        (await ClipboardOperations.ReadAsync(WindowSystem.LinuxX11, w, Effect.ClipboardRead, D)).Text.Value.Should().Be("héllo ✓");
    }

    [Fact]
    public async Task Reading_the_clipboard_needs_the_policy_to_allow_it()
    {
        var w = new FakeWindows(WindowSystem.LinuxX11, "own_window");
        (await ClipboardOperations.ReadAsync(WindowSystem.LinuxX11, w, Effect.None, D)).Refusal.Should().Be(RefusalCode.PolicyDenied);
        w.Ran.Should().BeEmpty();
    }

    [Fact]
    public async Task A_windows_unit_sharing_the_users_window_station_refuses_the_clipboard()
    {
        var w = new FakeWindows(WindowSystem.Windows, "own_window"); // no window_station_private
        var o = await ClipboardOperations.WriteAsync(WindowSystem.Windows, w, "x", Effect.ClipboardWrite, D);
        o.Refusal.Should().Be(RefusalCode.ClipboardShared);
        w.Ran.Should().BeEmpty("nothing reaches the user's clipboard");
    }

    [Fact]
    public async Task A_write_another_app_replaced_is_not_confirmed()
    {
        var w = new FakeWindows(WindowSystem.MacOS) { ClipboardIgnoresWrites = true, Clipboard = "theirs" };
        var o = await ClipboardOperations.WriteAsync(WindowSystem.MacOS, w, "mine", Effect.ClipboardWrite, D);
        (o.Delivery, o.Effect).Should().Be((Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop));
    }

    [Fact]
    public async Task Effects_the_policy_does_not_allow_are_refused_before_anything_is_sent()
    {
        var w = new FakeWindows(WindowSystem.Windows);
        (await Run(w, new WindowRequest(WindowSubject.Activate), Effect.None)).Refusal.Should().Be(RefusalCode.PolicyDenied);
        w.Ran.Should().BeEmpty();
    }

    [Fact]
    public async Task A_route_that_did_not_finish_is_uncertain_and_not_retried()
    {
        var w = new FakeWindows(WindowSystem.Windows) { UncertainRoute = "win32_wm_close" };
        var o = await Run(w, new WindowRequest(WindowSubject.Close));
        (o.Delivery, o.Refusal, o.Retry).Should().Be((Delivery.DeliveryUncertain, RefusalCode.DeliveryUncertain, RetrySafety.Unsafe));
        w.Ran.Should().Equal(["win32_wm_close"]);
    }

    [Fact]
    public async Task Placement_is_verified_within_the_spec_tolerance()
    {
        var w = new FakeWindows(WindowSystem.Windows);
        w.Working.Add("win32_set_window_pos");
        var o = await Run(w, new WindowRequest(WindowSubject.MoveResize, new Rect(100, 50, 640, 480)));
        o.Effect.Should().Be(ActionEffect.Confirmed, "1 px off is inside the 8 px Windows tolerance");
    }

    [Fact]
    public async Task A_close_the_app_holds_back_is_unverified_with_a_hint_and_not_closed_twice()
    {
        var w = new FakeWindows(WindowSystem.Windows);
        var o = await Run(w, new WindowRequest(WindowSubject.Close));
        (o.Delivery, o.Effect).Should().Be((Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop));
        o.Hint.Should().Contain("save");
        w.Ran.Should().Equal(["win32_wm_close"]);
    }

    [Fact]
    public async Task The_window_system_crosses_the_wire()
    {
        var w = new FakeWindows(WindowSystem.LinuxX11, "ewmh_window_manager");
        w.Working.Add("icccm_iconify");
        var toServer = new System.IO.Pipelines.Pipe();
        var toClient = new System.IO.Pipelines.Pipe();
        var server = Task.Run(() => new Remote.RemoteDesktopServer(null, null, null, w).RunAsync(toServer.Reader.AsStream(), toClient.Writer.AsStream()));
        await using var desktop = await Remote.RemoteDesktop.ConnectAsync(toClient.Reader.AsStream(), toServer.Writer.AsStream(), D);
        desktop.Windows!.System.Should().Be(WindowSystem.LinuxX11);
        desktop.Windows.Requirements.Should().Contain("ewmh_window_manager");
        var o = await WindowOperations.RunAsync(WindowSystem.LinuxX11, desktop.Windows, null, W, new WindowRequest(WindowSubject.Minimize), Effect.None, D);
        o.Effect.Should().Be(ActionEffect.Confirmed);
        (await desktop.Windows.ReadAsync(W, D)).Frame.Value.Should().Be(new Rect(0, 0, 100, 100));
        await toServer.Writer.CompleteAsync();
        await server;
    }
}

/// <summary>Every window-system route the spec names is built by its backend or listed as not built, and nothing else is.</summary>
public class WindowRouteCoverageTests
{
    public static IEnumerable<object[]> Systems => new TheoryData<WindowSystem> { WindowSystem.Windows, WindowSystem.LinuxX11, WindowSystem.LinuxWayland, WindowSystem.MacOS };

    private static (IReadOnlySet<string> Built, IReadOnlyDictionary<string, string> NotBuilt) Of(WindowSystem system) => system switch
    {
#pragma warning disable CA1416 // static route tables, read on any OS
        WindowSystem.Windows => (Windows.Win32WindowSystem.Built, new Dictionary<string, string>()),
        WindowSystem.MacOS => (MacOS.AppKitWindowSystem.Built, new Dictionary<string, string>()),
#pragma warning restore CA1416
        WindowSystem.LinuxX11 => (Linux.X11WindowSystem.Built, new Dictionary<string, string>()),
        _ => (Linux.WaylandWindowSystem.Built, Linux.WaylandWindowSystem.NotBuilt),
    };

    [Theory]
    [MemberData(nameof(Systems))]
    internal void Every_operation_route_is_built_or_declared_not_built(WindowSystem system)
    {
        var (built, notBuilt) = Of(system);
        var spec = WindowCatalog.All
            .Where(r => r.System == system && WindowCatalog.Kind(r.Subject) is WindowSubjectKind.Operation or WindowSubjectKind.Clipboard && r.Subject != WindowSubject.Open)
            .Where(r => !r.Accessibility && r.PhysicalRoute is null && r.Unsupported == UnsupportedCause.None)
            .Select(r => r.Route!).ToHashSet(StringComparer.Ordinal);
        spec.Except(built).Except(notBuilt.Keys).Should().BeEmpty("a spec route must be built or declared not built");
        built.Except(spec).Should().BeEmpty("a backend must not run a route the spec does not name");
    }
}

/// <summary>open: only a declared app starts, and a new window proves it.</summary>
public class DesktopAppsTests
{
    private sealed class FakeProcess : HPD.Environment.Contracts.IProcessInvocationHandle
    {
        public HPD.Environment.Contracts.TargetHandle<HPD.Environment.Contracts.ProcessInvocation> Handle => throw new NotSupportedException();
        public HPD.Environment.Contracts.ResourceRef<HPD.Environment.Contracts.ProcessInvocation>? Resource => null;
        public HPD.Environment.Contracts.ProcessInvocationSpec Spec => throw new NotSupportedException();
        public ValueTask WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) => default;
        public ValueTask CloseStdinAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask SignalAsync(HPD.Environment.Contracts.ProcessSignal signal, CancellationToken cancellationToken = default) => default;
        public ValueTask StopAsync(HPD.Environment.Contracts.ProcessStopRequest request, CancellationToken cancellationToken = default) => default;
        public ValueTask ResizeTerminalAsync(HPD.Environment.Contracts.TerminalSpec size, CancellationToken cancellationToken = default) => default;
        public ValueTask<HPD.Environment.Contracts.ProcessInvocationResult> WaitAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<HPD.Environment.Contracts.ProcessOutputChunk> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
        public ValueTask DisposeAsync() => default;
    }

    /// <summary>A desktop whose window list grows when an app starts.</summary>
    private sealed class Windows : IAccessibilityBackend
    {
        public List<WindowInfo> Listed { get; } = [Window("w0", "Existing")];
        public static WindowInfo Window(string id, string title) =>
            new(new WindowId(id), 1, Evidence<string>.Known(title), Evidence<Rect>.Unknown(), Evidence.True, Evidence<string>.Known("app"));
        public AccessibilityPlatform Platform => AccessibilityPlatform.Atspi;
        public BackendCapabilities Capabilities { get; } = new(new HashSet<AccessibleAction>(), new HashSet<string>());
        public ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken ct = default) => new(new WindowInventory([.. Listed], true, []));
        public ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Absent());

        public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => default;
    }

    private static readonly DesktopApp[] Declared = [new("Editor", ["/usr/bin/gedit"])];
    private static Deadline D => Deadline.After(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task A_declared_app_opens_and_its_new_window_proves_it()
    {
        var desk = new Windows();
        IReadOnlyList<string>? started = null;
        var opened = await DesktopApps.OpenAsync((cmd, _) => { started = cmd; desk.Listed.Add(Windows.Window("w1", "Untitled")); return new(new FakeProcess()); },
            desk, Declared, "editor", Effect.FocusSteal, D);
        started.Should().Equal("/usr/bin/gedit");
        (opened.Outcome.Delivery, opened.Outcome.Effect).Should().Be((Delivery.DeliveredVerified, ActionEffect.Confirmed));
        opened.Window!.Id.Value.Should().Be("w1");
        opened.Process.Should().NotBeNull();
    }

    [Fact]
    public async Task An_undeclared_app_is_refused_and_nothing_starts()
    {
        var started = false;
        var opened = await DesktopApps.OpenAsync((_, _) => { started = true; return new(new FakeProcess()); }, new Windows(), Declared, "bash", Effect.FocusSteal, D);
        opened.Outcome.Refusal.Should().Be(RefusalCode.AppNotDeclared);
        opened.Outcome.Hint.Should().Contain("Editor");
        started.Should().BeFalse();
    }

    [Fact]
    public async Task Open_takes_the_foreground_so_the_policy_must_allow_it()
    {
        (await DesktopApps.OpenAsync((_, _) => new(new FakeProcess()), new Windows(), Declared, "Editor", Effect.None, D)).Outcome.Refusal.Should().Be(RefusalCode.PolicyDenied);
    }
}
