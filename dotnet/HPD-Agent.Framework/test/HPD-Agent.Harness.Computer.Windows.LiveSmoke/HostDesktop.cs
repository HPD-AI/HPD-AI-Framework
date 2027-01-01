using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Environment.HostProcess;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A Windows desktop that is never shown. The fixture runs in the AppContainer sandbox on it; the helper, unconfined, on the same desktop.
/// Nothing appears on the user's desktop.
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal static partial class HostDesktop
{
    public static async Task<int> RunAsync(string helper, string fixture, string? record)
    {
        await using var live = await LiveDesktop.OpenAsync(new LocalEnvironment
        {
            Desktops =
            {
                [LiveDesktop.Name] = new()
                {
                    Apps = [new(OpenCheck.App, [Path.GetFullPath(fixture)]) { StartWithDesktop = true }],
                    ReadablePaths = [Path.GetDirectoryName(Path.GetFullPath(fixture))!],
                },
            },
        }, helper);
        var desktop = await live.HelperAsync();
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }

        // The fixture's window, found on the unit's desktop by its title.
        var window = await LiveDesktop.WindowAsync(desktop.Accessibility, TimeSpan.FromSeconds(30));
        if (window is null)
        {
            var seen = await desktop.Accessibility.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)));
            Console.WriteLine($"  the helper's UI Automation lists {seen.Windows.Count} window(s): {string.Join(", ", seen.Windows.Select(w => $"\"{w.Title.ValueOr("?")}\" pid {w.ProcessId}"))}; complete {seen.Complete} {string.Join("; ", seen.Issues)}");
            Console.WriteLine($"  the desktop is {(await live.Desktop.IsRunningAsync() ? "running" : "ended")}");
            Console.WriteLine("LIVE SMOKE FAILED: the fixture's window never appeared on the unit's desktop");
            return 1;
        }
        Console.WriteLine($"  (windows desktop unit: input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {window.ProcessId})");

        // The helper carries Windows.Graphics.Capture (published for win-*): where this machine supports it, the helper
        // offers it ahead of GDI. Which route a capture then takes on a desktop that is never shown is reported, not
        // required: the rung answers for itself and GDI is next.
        var wgcHere = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && new HPD.Agent.ToolHarness.Computer.Windows.GraphicsCapture.GraphicsCaptureRung().Available;
        var wgcOffered = desktop.Capture?.AvailableRoutes.Any(r => r.Id == "win_wgc") == true;
        Console.WriteLine($"  {(wgcOffered || !wgcHere ? "ok  " : "FAIL")} the helper offers Windows.Graphics.Capture where it is supported [supported: {(wgcHere ? "yes" : "no")}, offered: {(wgcOffered ? "yes" : "no")}]");
        if (wgcHere && !wgcOffered) { Console.WriteLine("LIVE SMOKE FAILED: the helper was built without Windows.Graphics.Capture"); return 1; }
        if (desktop.Capture is not null)
        {
            var shot = await desktop.Capture.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, window.Id), TimeSpan.Zero, Deadline.After(TimeSpan.FromSeconds(10)));
            Console.WriteLine($"  (a window capture through the helper: {(shot.Ok ? $"route {shot.Image!.Route}, {shot.Image!.Width}x{shot.Image!.Height}" : shot.ToString())})");
        }

        // Isolation: the window is not on the user's desktop, and the fixture runs in an AppContainer.
        var onUserDesktop = FindWindowW(null, FixtureSpec.WindowTitle) != 0;
        Console.WriteLine($"  {(onUserDesktop ? "FAIL" : "ok  ")} the fixture's window is not on the user's desktop");
        var appContainer = IsAppContainer(window.ProcessId);
        Console.WriteLine($"  {(appContainer == true ? "ok  " : "FAIL")} the fixture runs in an AppContainer [{(appContainer is null ? "unknown" : appContainer.Value ? "yes" : "no")}]");
        if (onUserDesktop || appContainer != true) { Console.WriteLine("LIVE SMOKE FAILED: the Windows desktop unit is not isolated"); return 1; }

        var code = await new SmokeRunner(SmokeOs.Windows, desktop.Accessibility, window.ProcessId, desktop.Input, desktop.Capture, hiddenDesktop: true, windows: desktop.Windows).RunAsync(record);
        var open = await OpenCheck.RunAsync(live, desktop.Accessibility);
        return code != 0 ? code : open;
    }

    private static bool? IsAppContainer(int pid)
    {
        var process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)pid);
        if (process == 0) return null;
        try
        {
            if (!OpenProcessToken(process, 0x0008 /* TOKEN_QUERY */, out var token)) return null;
            try
            {
                return GetTokenInformation(token, 29 /* TokenIsAppContainer */, out uint value, sizeof(uint), out _) ? value != 0 : null;
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string? className, string windowName);

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint token, int infoClass, out uint value, int length, out int returned);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
