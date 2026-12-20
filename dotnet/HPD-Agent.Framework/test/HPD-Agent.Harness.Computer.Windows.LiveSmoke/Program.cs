using System.Diagnostics;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Windows;

// Windows live smoke: the WinForms fixture through the UI Automation backend, checked against
// FixtureSpec (HPD-Agent.Harness.Computer.LiveSmoke.Shared).
//   hpd-computer-windows-smoke --fixture <hpd-uia-fixture.exe> [--record dump.json]
if (!OperatingSystem.IsWindowsVersionAtLeast(10)) { Console.Error.WriteLine("Windows 10 or later is required."); return 2; }
return await Main.RunAsync(args);

[SupportedOSPlatform("windows10.0")]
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
            await using var backend = await UiaBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
            IWindowsCaptureRung[] rungs = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? [new HPD.Agent.ToolHarness.Computer.Windows.GraphicsCapture.GraphicsCaptureRung()] : [];
            await using var capture = new Win32CaptureBackend(rungs: rungs);
            await using var input = new Win32InputBackend(capture.Ledger);
            return await new SmokeRunner(SmokeOs.Windows, backend, app.Id, input, capture).RunAsync(record);
        }
        finally
        {
            try { app.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }
}
