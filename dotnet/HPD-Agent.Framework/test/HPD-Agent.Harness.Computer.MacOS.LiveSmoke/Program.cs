using System.Diagnostics;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Environment.Runtime;

// macOS live smoke: the AppKit fixture (fixtures/ax_fixture.swift) through the AX backend, checked
// against FixtureSpec (HPD-Agent.Harness.Computer.LiveSmoke.Shared). Needs the Accessibility permission.
//   hpd-computer-macos-smoke --fixture <hpd-ax-fixture> [--record dump.json]
//   hpd-computer-macos-smoke [--record dump.json] --remote <command that reaches a running helper...>
// --remote drives a fixture that is already running elsewhere (another user's GUI session behind the console, in
// the second-session spike) through the helper the command connects to, found by its window title.
//   hpd-computer-macos-smoke --host-desktop <helper> --account <name> --fixture <fixture> [--outside <file>] [--record dump.json]
// drives the fixture on a macOS desktop of LocalEnvironment: an agent account's GUI session behind
// the console, the fixture under Seatbelt; --outside names a file the desktop's apps must not be able to read.
if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("macOS is required."); return 2; }
return await Main.RunAsync(args);

[SupportedOSPlatform("macos")]
internal static class Main
{
    public static async Task<int> RunAsync(string[] args)
    {
        // Census: a real app's walk saved as a tree capture (CensusRun).
        //   hpd-computer-macos-smoke --census <app> <toolkit> <out-dir> -- <command...>
        if (args is ["--census", var censusApp, var toolkit, var outDir, "--", .. var command] && command.Length > 0)
        {
            await using var censusBackend = AxBackend.Connect();
            return await CensusRun.RunAsync(censusBackend, "macos census, CI runner console session", censusApp, toolkit, outDir, command);
        }
        string? scroll = null, acts = null;
        var web = new List<string>();
        // What a real editor shows and writes around a save (SaveProbe).
        if (args is ["--save-probe", .. var editor] && editor.Length > 0)
        {
            await using var a11y = AxBackend.Connect();
            await using var screen = new AxCaptureBackend();
            await using var keys = new AxInputBackend(screen.Ledger);
            await using var system = new AppKitWindowSystem();
            return await SaveProbe.RunAsync(a11y, keys, system, screen, editor, new MacDocuments(HPD.Agent.ToolHarness.Computer.Vocabulary.DocumentScope.Home()), DocumentFacts.Of) == 0 ? 0 : 1;
        }
        // What the calls cost, as a table, and whether a batch says what single reads say (SpeedCheck).
        //   hpd-computer-macos-smoke --speed <hpd-ax-fixture> <browser>
        if (args is ["--speed", var speedFixture, var speedBrowser])
        {
            await using var a11y = AxBackend.Connect();
            await using var screen = new AxCaptureBackend();
            await using var keys = new AxInputBackend(screen.Ledger);
            var failed = await SpeedCheck.RunAsync(a11y, keys, speedFixture, speedBrowser);
            Console.WriteLine(failed is null ? "SPEED DONE" : $"SPEED FAILED: {failed}");
            return failed is null ? 0 : 1;
        }
        string? fixture = null, record = null, hostHelper = null, account = null, outside = null;
        string[]? remote = null;
        for (var i = 0; i < args.Length && remote is null; i++)
            switch (args[i])
            {
                case "--fixture": fixture = args[++i]; break;
                case "--record": record = args[++i]; break;
                case "--host-desktop": hostHelper = args[++i]; break;
                case "--scroll": scroll = args[++i]; break;
                case "--acts": acts = args[++i]; break;
                case "--web": web.Add(args[++i]); break;
                case "--account": account = args[++i]; break;
                case "--outside": outside = args[++i]; break;
                case "--remote": remote = args[(i + 1)..]; break;
                default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
            }
        if (remote is { Length: > 0 }) return await RemoteAsync(remote, record);
        if (hostHelper is not null)
        {
            if (fixture is null || account is null) { Console.Error.WriteLine("--host-desktop needs --fixture and --account"); return 2; }
            return await HostDesktop.RunAsync(hostHelper, fixture, account, outside, record);
        }
        if (scroll is not null || acts is not null || web.Count > 0)
        {
            // Apps used through the tools' own code, as an agent would.
            await using var a11y = AxBackend.Connect();
            await using var screen = new AxCaptureBackend();
            await using var keys = new AxInputBackend(screen.Ledger);
            await using var system = new AppKitWindowSystem();
            var failed = new List<string>();
            if (scroll is not null && await ScrollCheck.RunAsync(a11y, keys, system, screen, scroll) is { } s) failed.Add(s);
            if (acts is not null && await ActsCheck.RunAsync(a11y, keys, system, screen, acts, "com.apple.keylayout.French") is { } a) failed.Add(a);
            foreach (var browser in web)
            {
                Console.WriteLine($"  -- {Path.GetFileName(browser)}");
                if (await WebCheck.RunAsync(a11y, keys, system, screen, browser, Path.Combine(AppContext.BaseDirectory, "fixtures", "web_fixture.html")) is { } w) failed.Add($"{Path.GetFileName(browser)} {w}");
            }
            Console.WriteLine(failed.Count == 0 ? "APP SMOKE OK" : $"APP SMOKE FAILED: {string.Join(" | ", failed)}");
            return failed.Count == 0 ? 0 : 1;
        }
        if (fixture is null) { Console.Error.WriteLine("--fixture or --remote <command> is required"); return 2; }

        using var app = Process.Start(new ProcessStartInfo(fixture) { UseShellExecute = false })!;
        try
        {
            await using var backend = AxBackend.Connect();
            await using var capture = new AxCaptureBackend();
            await using var input = new AxInputBackend(capture.Ledger);
            await using var windows = new AppKitWindowSystem();
            return await new SmokeRunner(SmokeOs.MacOS, backend, app.Id, input, capture, windows: windows, anotherApp: () => new AppKitWindowSystem(), cover: r => CoverWindow.Start(SmokeOs.MacOS, r),
                menuWatch: () => $"{AxBackend.MenuWindows(app.Id)} menu windows").RunAsync(record);
        }
        finally
        {
            try { app.KillTree(); } catch (InvalidOperationException) { }
        }
    }

    private static async Task<int> RemoteAsync(string[] command, string? record)
    {
        var start = new ProcessStartInfo(command[0]);
        start.Environment[HPD.Agent.ToolHarness.Computer.Vocabulary.DocumentScope.Variable] =
            HPD.Agent.ToolHarness.Computer.Vocabulary.DocumentScope.Write(HPD.Agent.ToolHarness.Computer.Vocabulary.DocumentScope.Home().Directories);
        foreach (var a in command[1..]) start.ArgumentList.Add(a);
        await using var desktop = await RemoteDesktop.StartAsync(start, Deadline.After(TimeSpan.FromSeconds(30)));
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }
        WindowInfo? window = null;
        for (var until = DateTime.UtcNow.AddSeconds(30); window is null && DateTime.UtcNow < until; await Task.Delay(250))
            window = (await desktop.Accessibility.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows
                .FirstOrDefault(w => w.Title.IsKnown && w.Title.Value == FixtureSpec.WindowTitle);
        if (window is null) { Console.WriteLine("LIVE SMOKE FAILED: the fixture's window never appeared through the helper"); return 1; }
        Console.WriteLine($"  (remote helper: input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {window.ProcessId})");
        return await new SmokeRunner(SmokeOs.MacOS, desktop.Accessibility, window.ProcessId, desktop.Input, desktop.Capture, windows: desktop.Windows).RunAsync(record);
    }
}
