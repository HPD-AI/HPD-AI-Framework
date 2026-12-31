using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Environment.HostProcess;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A macOS host desktop: the GUI session of an agent account logged in behind the console
/// (<see cref="LocalEnvironment"/>). The fixture starts with the desktop, by the account's
/// session launcher under Seatbelt; the helper, unconfined, in the same session. Nothing appears on the console.
/// The account must already be set up: logged in, its launcher installed, the helper's permissions approved.
/// </summary>
[SupportedOSPlatform("macos")]
internal static partial class HostDesktop
{
    public static async Task<int> RunAsync(string helper, string fixture, string account, string? outside, string? record)
    {
        // A client is not confined here, an app is: what an app may do is asked of apps.
        static IReadOnlyList<string> Sh(string script) => ["/bin/sh", "-c", script];
        await using var live = await LiveDesktop.OpenAsync(new LocalEnvironment
        {
            Desktops =
            {
                [LiveDesktop.Name] = new()
                {
                    Account = account,
                    Apps =
                    [
                        new(OpenCheck.App, [Path.GetFullPath(fixture)]) { StartWithDesktop = true },
                        new("who", Sh("id -un")),
                        new("own", Sh($"cat '{Path.GetFullPath(fixture)}' > /dev/null")),
                        new("outside", Sh($"cat '{outside}'")),
                    ],
                    ReadablePaths = [Path.GetDirectoryName(Path.GetFullPath(fixture))!],
                },
            },
        }, helper, TimeSpan.FromSeconds(30));
        var desktop = await live.HelperAsync();
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }

        var window = await LiveDesktop.WindowAsync(desktop.Accessibility, TimeSpan.FromSeconds(60));
        if (window is null) { Console.WriteLine("LIVE SMOKE FAILED: the fixture's window never appeared in the agent account's session"); return 1; }
        Console.WriteLine($"  (macOS host desktop: input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {window.ProcessId})");

        // Isolation: the app is the agent account's, in the Seatbelt sandbox; another app is the account's
        // and reads its own files, not a file outside them that any local account may read.
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}"); if (!ok) failures++; }
        var owner = Run("/bin/ps", "-o", "user=", "-p", window.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)).Trim();
        Check(owner == account, $"the fixture runs as the agent account [{owner}]");
        var confined = sandbox_check(window.ProcessId, 0, 0);
        Check(confined == 1, $"the fixture runs under Seatbelt [sandbox_check = {confined}]");
        var (whoExit, who) = await live.AppAsync("who");
        Check(whoExit == 0 && who == account, $"an app runs as the agent account [{who}]");
        var (ownExit, _) = await live.AppAsync("own");
        Check(ownExit == 0, "it reads the app's own files (control)");
        if (outside is not null)
        {
            var (outsideExit, _) = await live.AppAsync("outside");
            Check(outsideExit != 0, $"it cannot read {outside}, which any local account may read [exit {outsideExit}]");
        }
        if (failures > 0) { Console.WriteLine("LIVE SMOKE FAILED: the macOS host desktop is not isolated"); return 1; }

        return await new SmokeRunner(SmokeOs.MacOS, desktop.Accessibility, window.ProcessId, desktop.Input, desktop.Capture, windows: desktop.Windows).RunAsync(record);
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
