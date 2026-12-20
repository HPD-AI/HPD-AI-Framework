using HPD.Agent.Sandbox.Desktop;
using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;

// Linux live smoke: the GTK 3 fixture through the AT-SPI backend, checked against FixtureSpec
// (HPD-Agent.Harness.Computer.LiveSmoke.Shared). Run it through run-live.sh.
//   hpd-computer-linux-smoke --fixture <gtk_fixture.py> [--python python3] [--record dump.json]
//   hpd-computer-linux-smoke --container <image>   (the desktop, fixture and helper all in a sandbox unit)
//   hpd-computer-linux-smoke --host-desktop <helper> --fixture <gtk_fixture.py>   (the same in a Host Process unit)
if (args is ["--wayland-globals"])
{
    using var w = HPD.Agent.ToolHarness.Computer.Linux.Wayland.WaylandClient.Connect();
    if (w is null) { Console.WriteLine("no compositor"); return 1; }
    foreach (var g in w.Globals) Console.WriteLine($"{g.Interface} v{g.Version}");
    return 0;
}
string? fixture = null, record = null, python = "python3";
var wayland = false;
string? remote = null;
string? sandbox = null;
string? container = null;
string? hostDesktop = null;
var windowManager = true;
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--fixture": fixture = args[++i]; break;
        case "--record": record = args[++i]; break;
        case "--python": python = args[++i]; break;
        case "--wayland": wayland = true; break;
        case "--remote": remote = args[++i]; break;
        case "--sandbox": sandbox = args[++i]; break;
        case "--container": container = args[++i]; break;
        case "--host-desktop": hostDesktop = args[++i]; break;
        case "--no-window-manager": windowManager = false; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
if (container is not null)
{
    // Through HPD Environment, all the way: a Docker Containers unit built from the desktop image, the display, buses,
    // window manager and fixture as its services, and the helper as a sidecar started through the session's process
    // binding. The host needs a container engine and nothing else.
    await using var unit = await ContainerDesktop.StartAsync(container, windowManager, line => Console.Error.Write(line));
    // Through the computer binding, with no helper named: in a container it is the image's copy.
    await using var computer = ComputerBinding.For(unit.Session);
    var desktop = await computer.Binding.GetAsync();
    Console.WriteLine($"  (container unit: accessibility {desktop.Accessibility?.Platform}, input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {unit.FixtureProcessId})");
    if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
    return await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, unit.FixtureProcessId, desktop.Input, desktop.Capture).RunAsync(record);
}
if (fixture is null) { Console.Error.WriteLine("--fixture is required"); return 2; }
if (hostDesktop is not null)
{
    // A Host Process unit under its OS sandbox: the desktop and fixture as its service, the helper as a sidecar. The
    // host needs Xvfb, D-Bus and AT-SPI installed, and nothing on its own display.
    await using var unit = await HostDesktop.StartAsync(hostDesktop, fixture, python, windowManager);
    var isolation = await unit.CheckIsolationAsync();
    foreach (var (ok, what) in isolation) Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
    if (isolation.Any(check => !check.Ok)) { Console.WriteLine("LIVE SMOKE FAILED: the host desktop unit can see the host"); return 1; }
    // Through the computer binding, with no helper named: found through HPD_COMPUTER_HELPER, and its directory,
    // which the unit's view does not list, readable by the helper alone.
    System.Environment.SetEnvironmentVariable(HPD.Agent.ToolHarness.Computer.Sandbox.HelperLocator.EnvironmentVariable, Path.GetFullPath(hostDesktop));
    await using var computer = ComputerBinding.For(unit.Session);
    var desktop = await computer.Binding.GetAsync();
    Console.WriteLine($"  (host desktop unit: accessibility {desktop.Accessibility?.Platform}, input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {unit.FixtureProcessId})");
    if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
    return await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, unit.FixtureProcessId, desktop.Input, desktop.Capture).RunAsync(record);
}

using var app = Process.Start(new ProcessStartInfo(python, [fixture]) { UseShellExecute = false })!;
try
{
    if (sandbox is not null)
    {
        // Through HPD Environment: the helper is a sidecar process in an execution unit, started through the
        // RuntimeProcessExecutionBinding the Agent's sandbox publishes (as the Coding harness starts language servers).
        await using var session = await SandboxSession.CreateAsync();
        await using var desktop = await HPD.Agent.ToolHarness.Computer.Sandbox.SandboxComputer.StartAsync(session.Binding,
            new HPD.Agent.ToolHarness.Computer.Sandbox.SandboxComputerOptions(sandbox, SandboxSession.DesktopEnvironment(), line => Console.Error.Write(line)),
            Deadline.After(TimeSpan.FromSeconds(20)));
        Console.WriteLine($"  (sandbox unit: accessibility {desktop.Accessibility?.Platform}, input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}])");
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
        return wayland
            ? await new WaylandSmoke(desktop.Accessibility, app.Id, desktop.Input, desktop.Capture).RunAsync()
            : await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, app.Id, desktop.Input, desktop.Capture).RunAsync(record);
    }
    if (remote is not null)
    {
        // The same checks through the stdio bridge: the backends run in hpd-computer-helper, a separate process.
        await using var desktop = await HPD.Agent.ToolHarness.Computer.Remote.RemoteDesktop.StartAsync(
            new ProcessStartInfo(remote), Deadline.After(TimeSpan.FromSeconds(20)));
        Console.WriteLine($"  (remote: accessibility {desktop.Accessibility?.Platform}, input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}])");
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
        return wayland
            ? await new WaylandSmoke(desktop.Accessibility, app.Id, desktop.Input, desktop.Capture).RunAsync()
            : await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, app.Id, desktop.Input, desktop.Capture).RunAsync(record);
    }
    if (wayland)
    {
        await using var wbackend = await AtspiBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
        await using var wcapture = WaylandCaptureBackend.TryOpen();
        await using var winput = WaylandInputBackend.TryOpen(wcapture?.Ledger);
        return await new WaylandSmoke(wbackend, app.Id, winput, wcapture).RunAsync();
    }
    await using var capture = X11CaptureBackend.TryOpen();
    await using var input = X11InputBackend.TryOpen(capture?.Ledger);
    await using var backend = await AtspiBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)), frames: capture);
    return await new SmokeRunner(SmokeOs.Linux, backend, app.Id, input, capture).RunAsync(record);
}
finally
{
    try { app.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
}

/// <summary>The computer binding as an agent run would publish it, over a sandbox session the smoke made itself.</summary>
internal sealed class ComputerBinding : IAsyncDisposable
{
    private readonly HPD.Agent.ToolHarness.Computer.Sandbox.SandboxComputerMiddleware _middleware;

    private ComputerBinding(HPD.Agent.ToolHarness.Computer.Sandbox.SandboxComputerMiddleware middleware, HPD.Agent.ToolHarness.Computer.Sandbox.RuntimeComputerBinding binding)
    {
        _middleware = middleware;
        Binding = binding;
    }

    public HPD.Agent.ToolHarness.Computer.Sandbox.RuntimeComputerBinding Binding { get; }

    public static ComputerBinding For(HPD.Agent.Sandbox.ISandboxSession session)
    {
        var middleware = new HPD.Agent.ToolHarness.Computer.Sandbox.SandboxComputerMiddleware(
            new HPD.Agent.ToolHarness.Computer.Sandbox.ComputerBindingOptions(StartTimeout: TimeSpan.FromSeconds(20), Diagnostics: line => Console.Error.Write(line)));
        var registry = new Registry();
        registry.Set(session);
        return new ComputerBinding(middleware, middleware.Publish(registry));
    }

    public ValueTask DisposeAsync() => _middleware.DisposeAsync(); // stops the helper

    private sealed class Registry : HPD.Agent.Middleware.IRuntimeCapabilityRegistry
    {
        private readonly Dictionary<Type, object> _items = [];
        public bool IsSealed => false;
        public void Set<T>(T capability) where T : notnull => _items[typeof(T)] = capability;
        public bool TryGet<T>(out T capability) where T : notnull
        {
            var found = _items.TryGetValue(typeof(T), out var value);
            capability = found ? (T)value! : default!;
            return found;
        }
        public T GetRequired<T>() where T : notnull => TryGet<T>(out var c) ? c : throw new InvalidOperationException(typeof(T).Name);
        public void Seal() { }
    }
}

