using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Sandbox;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A macOS host desktop: the GUI session of an agent account logged in behind the console
/// (<see cref="SandboxDesktop.WithMacHostDesktop"/>). The fixture is the unit's service, started by the account's
/// session launcher under Seatbelt; the helper, unconfined, in the same session. Nothing appears on the console.
/// The account must already be set up: logged in, its launcher installed, the helper's permissions approved.
/// </summary>
[SupportedOSPlatform("macos")]
internal static partial class HostDesktop
{
    public static async Task<int> RunAsync(string helper, string fixture, string account, string? outside, string? record)
    {
        var request = new SandboxSessionRequest
        {
            Isolation = ProcessIsolationPolicy.Default with
            {
                Mode = ProcessIsolationMode.Isolated,
                Violations = ProcessViolationPolicy.Default with { Action = ProcessViolationAction.ObserveOnly },
            },
        }.WithHostDesktop(new HostDesktopOptions(
            Apps: [new HostDesktopApp("fixture", [fixture])],
            ReadablePaths: [Path.GetDirectoryName(Path.GetFullPath(fixture))!],
            Account: account));
        await using var sandbox = new EnvironmentSandboxMiddleware(new HostProcessProviderModule(), request,
            serviceDiagnostics: line => Console.Error.WriteLine($"  | {line}"));
        await sandbox.InitializeAsync();
        var session = sandbox.Session!;
        foreach (var service in session.Services!.Services)
            Console.Error.WriteLine($"  (service {service.Name}: {service.State})");
        await using var desktop = await SandboxComputer.StartAsync(session.Execution,
            new SandboxComputerOptions(helper, Diagnostics: line => Console.Error.Write(line), Isolation: SandboxDesktop.ClientIsolation(session)),
            Deadline.After(TimeSpan.FromSeconds(30)));
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }

        WindowInfo? window = null;
        for (var until = DateTime.UtcNow.AddSeconds(60); window is null && DateTime.UtcNow < until; await Task.Delay(250))
            window = (await desktop.Accessibility.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows
                .FirstOrDefault(w => w.Title.IsKnown && w.Title.Value == FixtureSpec.WindowTitle);
        if (window is null) { Console.WriteLine("LIVE SMOKE FAILED: the fixture's window never appeared in the agent account's session"); return 1; }
        Console.WriteLine($"  (macOS host desktop: input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {window.ProcessId})");

        // Isolation: the app is the agent account's, in the Seatbelt sandbox; a process of the unit is the account's
        // and reads its own files, not a file outside them that any local account may read.
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}"); if (!ok) failures++; }
        var owner = Run("/bin/ps", "-o", "user=", "-p", window.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)).Trim();
        Check(owner == account, $"the fixture runs as the agent account [{owner}]");
        var confined = sandbox_check(window.ProcessId, 0, 0);
        Check(confined == 1, $"the fixture runs under Seatbelt [sandbox_check = {confined}]");
        var (whoExit, who) = await ShAsync(session, "id -un");
        Check(whoExit == 0 && who == account, $"a process of the unit runs as the agent account [{who}]");
        var (ownExit, _) = await ShAsync(session, $"cat '{fixture}' > /dev/null");
        Check(ownExit == 0, "it reads the app's own files (control)");
        if (outside is not null)
        {
            var (outsideExit, _) = await ShAsync(session, $"cat '{outside}'");
            Check(outsideExit != 0, $"it cannot read {outside}, which any local account may read [exit {outsideExit}]");
        }
        if (failures > 0) { Console.WriteLine("LIVE SMOKE FAILED: the macOS host desktop is not isolated"); return 1; }

        return await new SmokeRunner(SmokeOs.MacOS, desktop.Accessibility, window.ProcessId, desktop.Input, desktop.Capture, windows: desktop.Windows).RunAsync(record);
    }

    private static async Task<(int? Exit, string Output)> ShAsync(ISandboxSession session, string script)
    {
        var result = await session.Execution.EnvironmentRuntime!.RunProcessAsync(new ProcessInvocationSpec
        {
            Target = session.Execution.ExecutionTarget,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script] },
            Isolation = session.Execution.Isolation,
        });
        return (result.ExitCode, Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim());
    }

    private static string Run(string file, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true })!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    [LibraryImport("/usr/lib/libSystem.B.dylib")]
    private static partial int sandbox_check(int pid, nint operation, int type);
}
