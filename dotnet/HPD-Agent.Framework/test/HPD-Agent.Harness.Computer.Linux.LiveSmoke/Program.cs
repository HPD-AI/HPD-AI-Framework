using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;

// Linux live smoke: the GTK 3 fixture through the AT-SPI backend, checked against FixtureSpec
// (HPD-Agent.Harness.Computer.LiveSmoke.Shared). Run it through run-live.sh.
//   hpd-computer-linux-smoke --fixture <gtk_fixture.py> [--python python3] [--record dump.json]
string? fixture = null, record = null, python = "python3";
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--fixture": fixture = args[++i]; break;
        case "--record": record = args[++i]; break;
        case "--python": python = args[++i]; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
if (fixture is null) { Console.Error.WriteLine("--fixture is required"); return 2; }

using var app = Process.Start(new ProcessStartInfo(python, [fixture]) { UseShellExecute = false })!;
try
{
    await using var backend = await AtspiBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
    await using var capture = X11CaptureBackend.TryOpen();
    await using var input = X11InputBackend.TryOpen(capture?.Ledger);
    return await new SmokeRunner(SmokeOs.Linux, backend, app, input, capture).RunAsync(record);
}
finally
{
    try { app.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
}
