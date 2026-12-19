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
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--fixture": fixture = args[++i]; break;
        case "--record": record = args[++i]; break;
        case "--python": python = args[++i]; break;
        case "--wayland": wayland = true; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
if (fixture is null) { Console.Error.WriteLine("--fixture is required"); return 2; }

using var app = Process.Start(new ProcessStartInfo(python, [fixture]) { UseShellExecute = false })!;
try
{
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
