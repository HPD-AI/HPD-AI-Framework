using System.Diagnostics;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Environment.HostProcess.Platforms.MacOS;

// macOS live smoke: the AppKit fixture (fixtures/ax_fixture.swift) through the AX backend, checked
// against FixtureSpec (HPD-Agent.Harness.Computer.LiveSmoke.Shared). Needs the Accessibility permission.
//   hpd-computer-macos-smoke --fixture <hpd-ax-fixture> [--record dump.json]
//   hpd-computer-macos-smoke [--record dump.json] --remote <command that reaches a running helper...>
// --remote drives a fixture that is already running elsewhere (another user's GUI session behind the console, in
// the second-session spike) through the helper the command connects to, found by its window title.
//   hpd-computer-macos-smoke --desktop-app-profile <home> <readable dir>...
// prints the Seatbelt profile the spike confines its apps with: a GUI session, nothing under /Users readable but
// <home> and the readable dirs, writes only to <home> and the per-user temp area, no network.
if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("macOS is required."); return 2; }
return await Main.RunAsync(args);

[SupportedOSPlatform("macos")]
internal static class Main
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? fixture = null, record = null;
        string[]? remote = null;
        for (var i = 0; i < args.Length && remote is null; i++)
            switch (args[i])
            {
                case "--fixture": fixture = args[++i]; break;
                case "--record": record = args[++i]; break;
                case "--remote": remote = args[(i + 1)..]; break;
                case "--desktop-app-profile" when i + 1 < args.Length:
                    Console.Write(DesktopAppProfile(args[i + 1], args[(i + 2)..]));
                    return 0;
                default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
            }
        if (remote is { Length: > 0 }) return await RemoteAsync(remote, record);
        if (fixture is null) { Console.Error.WriteLine("--fixture or --remote <command> is required"); return 2; }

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

    private static string DesktopAppProfile(string home, string[] readable) =>
        new SeatbeltProfileBuilder("hpd-desktop-app")
            .AllowGuiSession()
            .WithNetwork(false)
            .DenyRead("/Users")
            .AllowRead(home)
            .AllowRead(readable)
            .AllowWrite(home)
            .AllowWrite("/private/var/folders") // the per-user temp and cache directories (DARWIN_USER_*_DIR)
            .Build();

    private static async Task<int> RemoteAsync(string[] command, string? record)
    {
        var start = new ProcessStartInfo(command[0]);
        foreach (var a in command[1..]) start.ArgumentList.Add(a);
        await using var desktop = await RemoteDesktop.StartAsync(start, Deadline.After(TimeSpan.FromSeconds(30)));
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
        WindowInfo? window = null;
        for (var until = DateTime.UtcNow.AddSeconds(30); window is null && DateTime.UtcNow < until; await Task.Delay(250))
            window = (await desktop.Accessibility.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows
                .FirstOrDefault(w => w.Title.IsKnown && w.Title.Value == FixtureSpec.WindowTitle);
        if (window is null) { Console.WriteLine("LIVE SMOKE FAILED: the fixture's window never appeared through the helper"); return 1; }
        Console.WriteLine($"  (remote helper: input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {window.ProcessId})");
        return await new SmokeRunner(SmokeOs.MacOS, desktop.Accessibility, window.ProcessId, desktop.Input, desktop.Capture).RunAsync(record);
    }
}
