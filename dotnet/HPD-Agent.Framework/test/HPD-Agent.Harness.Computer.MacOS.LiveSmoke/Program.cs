using System.Diagnostics;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Environment.HostProcess.Sessions;

// macOS live smoke: the AppKit fixture (fixtures/ax_fixture.swift) through the AX backend, checked
// against FixtureSpec (HPD-Agent.Harness.Computer.LiveSmoke.Shared). Needs the Accessibility permission.
//   hpd-computer-macos-smoke --fixture <hpd-ax-fixture> [--record dump.json]
//   hpd-computer-macos-smoke [--record dump.json] --remote <command that reaches a running helper...>
// --remote drives a fixture that is already running elsewhere (another user's GUI session behind the console, in
// the second-session spike) through the helper the command connects to, found by its window title.
//   hpd-computer-macos-smoke --host-desktop <helper> --account <name> --fixture <fixture> [--outside <file>] [--record dump.json]
// drives the fixture on a macOS host desktop (SandboxDesktop.WithMacHostDesktop): an agent account's GUI session behind
// the console, the fixture under Seatbelt; --outside names a file the unit's processes must not be able to read.
//   hpd-computer-macos-smoke --session-launcher-plist <launcher> <account home> <allowed uid> [<log>]
// prints the account's session launcher LaunchAgent (HPD.Environment.HostProcess.Sessions.SessionLauncher).
if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("macOS is required."); return 2; }
return await Main.RunAsync(args);

[SupportedOSPlatform("macos")]
internal static class Main
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? fixture = null, record = null, hostHelper = null, account = null, outside = null;
        string[]? remote = null;
        for (var i = 0; i < args.Length && remote is null; i++)
            switch (args[i])
            {
                case "--fixture": fixture = args[++i]; break;
                case "--record": record = args[++i]; break;
                case "--host-desktop": hostHelper = args[++i]; break;
                case "--account": account = args[++i]; break;
                case "--outside": outside = args[++i]; break;
                case "--remote": remote = args[(i + 1)..]; break;
                case "--session-launcher-plist" when i + 3 < args.Length:
                    Console.Write(SessionLauncher.LaunchAgentPlist(args[i + 1], args[i + 2],
                        [int.Parse(args[i + 3], System.Globalization.CultureInfo.InvariantCulture)], i + 4 < args.Length ? args[i + 4] : null));
                    return 0;
                default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
            }
        if (remote is { Length: > 0 }) return await RemoteAsync(remote, record);
        if (hostHelper is not null)
        {
            if (fixture is null || account is null) { Console.Error.WriteLine("--host-desktop needs --fixture and --account"); return 2; }
            return await HostDesktop.RunAsync(hostHelper, fixture, account, outside, record);
        }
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
