using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.Sandbox;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Sandbox;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A Windows desktop unit: a Host Process unit whose processes share a desktop of their own that is never shown.
/// The fixture runs in the AppContainer sandbox on it; the helper, unconfined, on the same desktop
/// (<see cref="SandboxDesktop.HostHelperIsolation(HPD.Agent.Sandbox.ISandboxSession)"/>). Nothing appears on the user's desktop.
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal static partial class HostDesktop
{
    public static async Task<int> RunAsync(string helper, string fixture, string? record)
    {
        var request = new SandboxSessionRequest { Isolation = ProcessIsolationPolicy.Default }
            .WithHostDesktop(new HostDesktopOptions(
                HelperPath: helper,
                Apps: [new HostDesktopApp("fixture", [fixture])],
                ReadablePaths: [Path.GetDirectoryName(Path.GetFullPath(fixture))!]));
        await using var sandbox = new EnvironmentSandboxMiddleware(new HostProcessProviderModule(), request,
            serviceDiagnostics: line => Console.Error.WriteLine($"  | {line}"));
        await sandbox.InitializeAsync();
        var session = sandbox.Session!;
        foreach (var service in session.Services!.Services)
            Console.Error.WriteLine($"  (service {service.Name}: {service.State})");
        await using var desktop = await SandboxComputer.StartAsync(session.Execution,
            new SandboxComputerOptions(helper, Diagnostics: line => Console.Error.Write(line), Isolation: SandboxDesktop.HostHelperIsolation(session)),
            Deadline.After(TimeSpan.FromSeconds(20)));
        if (desktop.Accessibility is null) { Console.WriteLine("LIVE SMOKE FAILED: the helper offers no accessibility backend"); return 1; }

        // The fixture's window, found on the unit's desktop by its title.
        WindowInfo? window = null;
        for (var until = DateTime.UtcNow.AddSeconds(30); window is null && DateTime.UtcNow < until; await Task.Delay(250))
            window = (await desktop.Accessibility.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows
                .FirstOrDefault(w => w.Title.IsKnown && w.Title.Value == FixtureSpec.WindowTitle);
        if (window is null) { Console.WriteLine("LIVE SMOKE FAILED: the fixture's window never appeared on the unit's desktop"); return 1; }
        Console.WriteLine($"  (windows desktop unit: input [{string.Join(", ", desktop.Input?.AvailableRoutes.Select(r => r.Id) ?? [])}], capture [{string.Join(", ", desktop.Capture?.AvailableRoutes.Select(r => r.Id) ?? [])}], fixture pid {window.ProcessId})");

        // Isolation: the window is not on the user's desktop, and the fixture runs in an AppContainer.
        var onUserDesktop = FindWindowW(null, FixtureSpec.WindowTitle) != 0;
        Console.WriteLine($"  {(onUserDesktop ? "FAIL" : "ok  ")} the fixture's window is not on the user's desktop");
        var appContainer = IsAppContainer(window.ProcessId);
        Console.WriteLine($"  {(appContainer == true ? "ok  " : "FAIL")} the fixture runs in an AppContainer [{(appContainer is null ? "unknown" : appContainer.Value ? "yes" : "no")}]");
        if (onUserDesktop || appContainer != true) { Console.WriteLine("LIVE SMOKE FAILED: the Windows desktop unit is not isolated"); return 1; }

        return await new SmokeRunner(SmokeOs.Windows, desktop.Accessibility, window.ProcessId, desktop.Input, desktop.Capture, hiddenDesktop: true).RunAsync(record);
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
