using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;

// Linux live smoke: the GTK 3 fixture through the AT-SPI backend, checked against FixtureSpec
// (HPD-Agent.Harness.Computer.LiveSmoke.Shared). Run it through run-live.sh.
//   hpd-computer-linux-smoke --fixture <gtk_fixture.py> [--python python3] [--record dump.json]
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
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--fixture": fixture = args[++i]; break;
        case "--record": record = args[++i]; break;
        case "--python": python = args[++i]; break;
        case "--wayland": wayland = true; break;
        case "--remote": remote = args[++i]; break;
        case "--sandbox": sandbox = args[++i]; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
if (fixture is null) { Console.Error.WriteLine("--fixture is required"); return 2; }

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
            ? await new WaylandSmoke(desktop.Accessibility, app, desktop.Input, desktop.Capture).RunAsync()
            : await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, app, desktop.Input, desktop.Capture).RunAsync(record);
    }
    if (remote is not null)
    {
        // The same checks through the stdio bridge: the backends run in hpd-computer-helper, a separate process.
        await using var desktop = await HPD.Agent.ToolHarness.Computer.Remote.RemoteDesktop.StartAsync(
            new ProcessStartInfo(remote), Deadline.After(TimeSpan.FromSeconds(20)));
        Console.WriteLine($"  (remote: accessibility {desktop.Accessibility?.Platform}, input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}])");
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
        return wayland
            ? await new WaylandSmoke(desktop.Accessibility, app, desktop.Input, desktop.Capture).RunAsync()
            : await new SmokeRunner(SmokeOs.Linux, desktop.Accessibility, app, desktop.Input, desktop.Capture).RunAsync(record);
    }
    await using var backend = await AtspiBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
    if (wayland)
    {
        await using var wcapture = WaylandCaptureBackend.TryOpen();
        await using var winput = WaylandInputBackend.TryOpen(wcapture?.Ledger);
        return await new WaylandSmoke(backend, app, winput, wcapture).RunAsync();
    }
    await using var capture = X11CaptureBackend.TryOpen();
    await using var input = X11InputBackend.TryOpen(capture?.Ledger);
    return await new SmokeRunner(SmokeOs.Linux, backend, app, input, capture).RunAsync(record);
}
finally
{
    try { app.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
}
