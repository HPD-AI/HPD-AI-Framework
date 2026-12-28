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
// Census: a real app's walk saved as a tree capture (see Census).
if (args is ["--census", var censusApp, var censusToolkit, var censusOut, .. var censusRest])
{
    var withWm = censusRest.FirstOrDefault() == "--openbox";
    var command = censusRest.SkipWhile(a => a != "--").Skip(1).ToArray();
    if (command.Length == 0) { Console.Error.WriteLine("--census <app> <toolkit> <out-dir> [--openbox] -- <command...>"); return 2; }
    return await Census.RunAsync(censusApp, censusToolkit, censusOut, command, withWm);
}
string? fixture = null, record = null, python = "python3";
var wayland = false;
string? remote = null;
string? sandbox = null;
string? container = null;
string? hostDesktop = null;
var windowManager = true;
var openbox = false;
string? web = null;
string[]? saveProbe = null;
var qt = false;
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
        case "--openbox": openbox = true; break;
        case "--web": web = args[++i]; break;
        case "--save-probe": saveProbe = [.. args.Skip(i + 1).TakeWhile(a => a != "--fixture")]; i += saveProbe.Length; break;
        case "--qt": qt = true; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
if (container is not null)
{
    // Through HPD Environment, all the way: a Docker Containers unit built from the desktop image, the display, buses,
    // window manager and fixture as its services, and the helper as a sidecar started through the session's process
    // binding. The host needs a container engine and nothing else.
    await using var unit = await ContainerDesktop.StartAsync(container, windowManager, line => Console.Error.Write(line));
    // Through the computer harness's resource, with no helper named: in a container it is the image's copy.
    await using var computer = ComputerBinding.For(unit.Session);
    var desktop = await computer.GetAsync();
    Console.WriteLine($"  (container unit: accessibility {desktop.Accessibility?.Platform}, input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {unit.FixtureProcessId})");
    if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
    if (await ObserveCheck.RunAsync(desktop.Accessibility) is { } observeFailure) { Console.WriteLine($"LIVE SMOKE FAILED: {observeFailure}"); return 1; }
    return await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, unit.FixtureProcessId, desktop.Input, desktop.Capture, windows: desktop.Windows).RunAsync(record);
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
    // Through the computer harness's resource, with no helper named: found through HPD_COMPUTER_HELPER, and its directory,
    // which the unit's view does not list, readable by the helper alone.
    System.Environment.SetEnvironmentVariable(HPD.Agent.ToolHarness.Computer.Sandbox.HelperLocator.EnvironmentVariable, Path.GetFullPath(hostDesktop));
    await using var computer = ComputerBinding.For(unit.Session);
    var desktop = await computer.GetAsync();
    Console.WriteLine($"  (host desktop unit: accessibility {desktop.Accessibility?.Platform}, input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {unit.FixtureProcessId})");
    if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
    if (await ObserveCheck.RunAsync(desktop.Accessibility) is { } observeFailure) { Console.WriteLine($"LIVE SMOKE FAILED: {observeFailure}"); return 1; }
    if (await computer.RestartAsync(unit.FixtureProcessId) is { } restartFailure) { Console.WriteLine($"LIVE SMOKE FAILED: {restartFailure}"); return 1; }
    desktop = await computer.GetAsync();
    if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the new helper offers no accessibility backend"); return 1; }
    var code = await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, unit.FixtureProcessId, desktop.Input, desktop.Capture, windows: desktop.Windows).RunAsync(record);
    var open = await OpenCheck.RunAsync(unit.Session, desktop.Accessibility, [python, Path.GetFullPath(fixture)]);
    return code != 0 ? code : open;
}

// An EWMH window manager on the smoke's own display, for the window layer's managed routes.
using var wm = openbox ? Process.Start(new ProcessStartInfo("openbox", ["--sm-disable"]) { UseShellExecute = false }) : null;
if (wm is not null) await Task.Delay(1500);
if (web is not null || qt || saveProbe is not null)
{
    var fixtures = Path.GetDirectoryName(Path.GetFullPath(fixture))!;
    using var appFrames = X11WindowFrames.TryOpen();
    await using var appBackend = await AtspiBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)), frames: appFrames);
    await using var appCapture = X11CaptureBackend.TryOpen(appBackend);
    await using var appInput = X11InputBackend.TryOpen(appCapture?.Ledger, appBackend);
    await using var appWindows = X11WindowSystem.TryOpen(appBackend);
    if (saveProbe is not null)
    {
        var wrong = await SaveProbe.RunAsync(appBackend, appInput, appWindows, appCapture, saveProbe, HPD.Agent.ToolHarness.Computer.Linux.LinuxDocuments.Create(), idle: 10);
        try { wm?.Kill(); } catch (InvalidOperationException) { }
        return wrong == 0 ? 0 : 1;
    }
    var failed = web is not null
        ? await WebCheck.RunAsync(appBackend, appInput, appWindows, appCapture, web, Path.Combine(AppContext.BaseDirectory, "fixtures", "web_fixture.html"))
        : await QtCheck.RunAsync(appBackend, appInput, appWindows, appCapture, python, Path.Combine(fixtures, "qt_fixture.py"));
    try { wm?.Kill(); } catch (InvalidOperationException) { }
    Console.WriteLine(failed is null ? "APP SMOKE OK" : $"APP SMOKE FAILED: {failed}");
    return failed is null ? 0 : 1;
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
            ? await new WaylandSmoke(desktop.Accessibility, app.Id, desktop.Input, desktop.Capture, desktop.Windows).RunAsync()
            : await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, app.Id, desktop.Input, desktop.Capture, windows: desktop.Windows, anotherApp: () => X11WindowSystem.TryOpen()).RunAsync(record);
    }
    if (remote is not null)
    {
        // The same checks through the stdio bridge: the backends run in hpd-computer-helper, a separate process.
        await using var desktop = await HPD.Agent.ToolHarness.Computer.Remote.RemoteDesktop.StartAsync(
            new ProcessStartInfo(remote), Deadline.After(TimeSpan.FromSeconds(20)));
        Console.WriteLine($"  (remote: accessibility {desktop.Accessibility?.Platform}, input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}])");
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
        return wayland
            ? await new WaylandSmoke(desktop.Accessibility, app.Id, desktop.Input, desktop.Capture, desktop.Windows).RunAsync()
            : await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, app.Id, desktop.Input, desktop.Capture, windows: desktop.Windows, anotherApp: () => X11WindowSystem.TryOpen()).RunAsync(record);
    }
    if (wayland)
    {
        await using var wbackend = await AtspiBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
        await using var wcapture = WaylandCaptureBackend.TryOpen(wbackend);
        await using var winput = WaylandInputBackend.TryOpen(wcapture?.Ledger, wbackend);
        await using var wwindows = WaylandWindowSystem.TryOpen(wbackend);
        if (winput is not null && wcapture is not null
            && await WindowsCheck.RunAsync(wbackend, winput, wcapture, python, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fixture))!, "gtk_windows.py"), placed: false) is { } failure)
        {
            Console.WriteLine($"LIVE SMOKE FAILED: {failure}");
            return 1;
        }
        return await new WaylandSmoke(wbackend, app.Id, winput, wcapture, wwindows).RunAsync();
    }
    using var frames = X11WindowFrames.TryOpen();
    await using var backend = await AtspiBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)), frames: frames);
    await using var capture = X11CaptureBackend.TryOpen(backend);
    await using var input = X11InputBackend.TryOpen(capture?.Ledger, backend);
    await using var windows = X11WindowSystem.TryOpen(backend);
    if (await ToolkitCheck.RunAsync(backend, input, windows, capture, python, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fixture))!, "gtk_dialog.py")) is { } toolkitFailure)
    {
        Console.WriteLine($"LIVE SMOKE FAILED: {toolkitFailure}");
        return 1;
    }
    if (await ToolkitCheck.LateAsync(backend, input, windows, python, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fixture))!, "late_accessibility.py")) is { } lateFailure)
    {
        Console.WriteLine($"LIVE SMOKE FAILED: {lateFailure}");
        return 1;
    }
    if (input is not null && capture is not null
        && await WindowsCheck.RunAsync(backend, input, capture, python, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fixture))!, "gtk_windows.py")) is { } windowsFailure)
    {
        Console.WriteLine($"LIVE SMOKE FAILED: {windowsFailure}");
        return 1;
    }
    if (await SilentCheck.RunAsync(backend, python, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fixture))!, "gtk_windows.py")) is { } silentFailure)
    {
        Console.WriteLine($"LIVE SMOKE FAILED: {silentFailure}");
        return 1;
    }
    return await new SmokeRunner(SmokeOs.Linux, backend, app.Id, input, capture, windows: windows, anotherApp: () => X11WindowSystem.TryOpen(), 
        // Without a window manager raising a window puts it over everything, so nothing stays on top of it.
        cover: openbox ? r => CoverWindow.Start(SmokeOs.Linux, r, python) : null).RunAsync(record);
}
finally
{
    try { app.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    try { wm?.Kill(); } catch (InvalidOperationException) { }
}

/// <summary>The computer harness's resource as an agent built with the harness holds it, over a sandbox session the smoke made itself.</summary>
internal sealed class ComputerBinding(HPD.Agent.Sandbox.ISandboxSession session) : IAsyncDisposable
{
    private readonly HPD.Agent.ToolHarness.Computer.ComputerDesktops _desktops = new();

    public static ComputerBinding For(HPD.Agent.Sandbox.ISandboxSession session) => new(session);

    private static readonly HPD.Agent.ToolHarness.Computer.ComputerBindingOptions Options = new(StartTimeout: TimeSpan.FromSeconds(20), Diagnostics: line => Console.Error.Write(line));

    public Task<HPD.Agent.ToolHarness.Computer.Remote.RemoteDesktop> GetAsync() => _desktops.GetAsync(session, Options);

    public Task<string?> RestartAsync(int pid) => RestartCheck.RunAsync(_desktops, session, Options, pid);

    public ValueTask DisposeAsync() => _desktops.DisposeAsync(); // stops the helper
}
