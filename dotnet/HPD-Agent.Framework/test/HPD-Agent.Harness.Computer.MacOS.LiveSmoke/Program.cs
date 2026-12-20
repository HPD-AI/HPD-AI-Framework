using System.Diagnostics;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.MacOS;

// macOS live smoke: the AppKit fixture (fixtures/ax_fixture.swift) through the AX backend, checked
// against FixtureSpec (HPD-Agent.Harness.Computer.LiveSmoke.Shared). Needs the Accessibility permission.
//   hpd-computer-macos-smoke --fixture <hpd-ax-fixture> [--record dump.json]
if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("macOS is required."); return 2; }
return await Main.RunAsync(args);

[SupportedOSPlatform("macos")]
internal static class Main
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? fixture = null, record = null;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--fixture": fixture = args[++i]; break;
                case "--record": record = args[++i]; break;
                default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
            }
        if (fixture is null) { Console.Error.WriteLine("--fixture is required"); return 2; }

        using var app = Process.Start(new ProcessStartInfo(fixture) { UseShellExecute = false })!;
        try
        {
            await using var backend = AxBackend.Connect();
            await using var capture = new AxCaptureBackend();
            await using var input = new AxInputBackend(capture.Ledger);
            return await new SmokeRunner(SmokeOs.MacOS, backend, app.Id, input, capture).RunAsync(record);
        }
        finally
        {
            try { app.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }
}
