using System.Diagnostics;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Windows;

// Windows live smoke: the WinForms fixture through the UI Automation backend, checked against
// FixtureSpec (HPD-Agent.Harness.Computer.LiveSmoke.Shared).
//   hpd-computer-windows-smoke --fixture <hpd-uia-fixture.exe> [--record dump.json]
//   hpd-computer-windows-smoke --host-desktop <hpd-computer-helper.exe> --fixture <hpd-uia-fixture.exe>
//                              (a Windows desktop of its own: the fixture sandboxed on a desktop that is never shown)
//   hpd-computer-windows-smoke --session-account <account> --host-desktop <installed helper> --fixture <staged fixture>
//                              (a Windows agent session: the account's own Remote Desktop session, Windows Server)
if (!OperatingSystem.IsWindowsVersionAtLeast(10)) { Console.Error.WriteLine("Windows 10 or later is required."); return 2; }
return await Main.RunAsync(args);

[SupportedOSPlatform("windows10.0")]
internal static class Main
{
    private static int Fail(string message) { Console.Error.WriteLine(message); return 2; }

    public static async Task<int> RunAsync(string[] args)
    {
        // Census: a real app's walk saved as a tree capture (CensusRun).
        //   hpd-computer-windows-smoke --census <app> <toolkit> <out-dir> -- <command...>
        if (args is ["--census", var censusApp, var toolkit, var outDir, "--", .. var command] && command.Length > 0)
        {
            await using var censusBackend = await UiaBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
            return await CensusRun.RunAsync(censusBackend, "windows census, CI runner desktop", censusApp, toolkit, outDir, command);
        }
        // What a real editor shows and writes around a save (SaveProbe).
        if (args is ["--save-probe", .. var editor] && editor.Length > 0)
        {
            await using var a11y = await UiaBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
            await using var screen = new Win32CaptureBackend();
            await using var keys = new Win32InputBackend(screen.Ledger);
            await using var system = new Win32WindowSystem();
            return await SaveProbe.RunAsync(a11y, keys, system, screen, editor, WindowsDocuments.Create(HPD.Agent.ToolHarness.Computer.Vocabulary.DocumentScope.FromEnvironment())) == 0 ? 0 : 1;
        }
        // A web page in a real browser (WebCheck).
        if (args is ["--web", var browser])
        {
            await using var a11y = await UiaBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
            await using var screen = new Win32CaptureBackend();
            await using var keys = new Win32InputBackend(screen.Ledger);
            await using var system = new Win32WindowSystem();
            var failed = await WebCheck.RunAsync(a11y, keys, system, screen, browser, Path.Combine(AppContext.BaseDirectory, "fixtures", "web_fixture.html"));
            Console.WriteLine(failed is null ? "APP SMOKE OK" : $"APP SMOKE FAILED: {failed}");
            return failed is null ? 0 : 1;
        }
        // What Windows does its own way: line breaks, questions, long texts, ranges, held keys (ActsCheck). A spreadsheet (CalcCheck).
        if (args is ["--acts" or "--calc", var program])
        {
            await using var a11y = await UiaBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
            await using var screen = new Win32CaptureBackend();
            await using var keys = new Win32InputBackend(screen.Ledger);
            await using var system = new Win32WindowSystem();
            var failed = args[0] == "--calc"
                ? await CalcCheck.RunAsync(a11y, keys, system, screen, program)
                : await ActsCheck.RunAsync(a11y, keys, system, screen, program);
            Console.WriteLine(failed is null ? "APP SMOKE OK" : $"APP SMOKE FAILED: {failed}");
            return failed is null ? 0 : 1;
        }
        // What the calls cost, as a table (SpeedCheck).
        //   hpd-computer-windows-smoke --speed <hpd-uia-fixture.exe> <chrome.exe> [<soffice.exe>]
        if (args is ["--speed", var speedFixture, var speedBrowser, .. var office])
        {
            await using var a11y = await UiaBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
            await using var screen = new Win32CaptureBackend();
            await using var keys = new Win32InputBackend(screen.Ledger);
            var failed = await SpeedCheck.RunAsync(a11y, keys, speedFixture, speedBrowser, office.FirstOrDefault());
            Console.WriteLine(failed is null ? "SPEED DONE" : $"SPEED FAILED: {failed}");
            return failed is null ? 0 : 1;
        }
        // How fast text may be sent, app by app (PaceCheck).
        if (args is ["--pace", var paceFixture, var paceBrowser, .. var editors])
        {
            await using var a11y = await UiaBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
            await using var screen = new Win32CaptureBackend();
            await using var keys = new Win32InputBackend(screen.Ledger);
            await using var system = new Win32WindowSystem();
            var failed = await PaceCheck.RunAsync(a11y, keys, system, screen, paceFixture, paceBrowser, editors);
            Console.WriteLine(failed is null ? "PACE DONE" : $"PACE FAILED: {failed}");
            return failed is null ? 0 : 1;
        }
        string? fixture = null, record = null, hostDesktop = null, sessionAccount = null;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--fixture": fixture = args[++i]; break;
                case "--record": record = args[++i]; break;
                case "--host-desktop": hostDesktop = args[++i]; break;
                case "--session-account": sessionAccount = args[++i]; break;
                default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
            }
        if (fixture is null) { Console.Error.WriteLine("--fixture is required"); return 2; }
        if (sessionAccount is not null)
            return hostDesktop is null
                ? Fail("--session-account needs --host-desktop <the installed helper>")
                : await SessionDesktop.RunAsync(sessionAccount, hostDesktop, fixture, record);
        if (hostDesktop is not null) return await HostDesktop.RunAsync(hostDesktop, fixture, record);

        using var app = Process.Start(new ProcessStartInfo(fixture) { UseShellExecute = false })!;
        try
        {
            await using var backend = await UiaBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
            IWindowsCaptureRung[] rungs = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? [new HPD.Agent.ToolHarness.Computer.Windows.GraphicsCapture.GraphicsCaptureRung()] : [];
            await using var capture = new Win32CaptureBackend(rungs: rungs);
            await using var input = new Win32InputBackend(capture.Ledger);
            await using var windows = new Win32WindowSystem();
            return await new SmokeRunner(SmokeOs.Windows, backend, app.Id, input, capture, windows: windows, anotherApp: () => new Win32WindowSystem(), cover: r => CoverWindow.Start(SmokeOs.Windows, r)).RunAsync(record);
        }
        finally
        {
            try { app.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }
}
