using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// The macOS window system (window-vocabulary.yaml, <c>macos</c>). Most macOS routes are accessibility routes (AXRaise,
/// the close and zoom buttons, AXMinimized, AXPosition and AXSize) and run as the accessibility layer's actions; this
/// adds app activation (NSRunningApplication) and reads windows back through AX. macOS has no maximized state.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class AppKitWindowSystem : IWindowSystem
{
    private const nuint ActivateIgnoringOtherApps = 1 << 1; // NSApplicationActivateIgnoringOtherApps

    public WindowSystem System => WindowSystem.MacOS;

    public IReadOnlySet<string> Requirements { get; } =
        MacPermissions.Accessibility ? new HashSet<string>(StringComparer.Ordinal) { WindowRequirements.TccAccessibility } : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The spec routes this backend runs; a unit test checks them against the generated ladders.</summary>
    internal static readonly IReadOnlySet<string> Built = new HashSet<string>(StringComparer.Ordinal) { WindowRouteIds.AppkitActivate };

    public async ValueTask<WindowAttempt> RunAsync(string route, WindowId window, WindowRequest request, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (route != WindowRouteIds.AppkitActivate) return WindowAttempt.NotApplicable();
        if (!AxBackend.TryDecodeWindow(window, out var pid, out var start, out _) || LibC.ProcessStart(pid) != start) return WindowAttempt.NotApplicable("the window's process is gone");
        var sent = await AxCall.Run(() =>
        {
            // Activate the app, then raise the window within it (spec operations.activate.macos.appkit_activate).
            var app = ObjC.Send(ObjC.Class("NSRunningApplication"), "runningApplicationWithProcessIdentifier:", pid);
            if (app == 0) return Evidence<bool>.Absent("no running application");
            ObjC.SendNUInt(app, "activateWithOptions:", ActivateIgnoringOtherApps);
            var w = AxBackend.WindowAt(window);
            if (w.IsKnown) { using var el = w.Value!; AX.AXUIElementPerformAction(el.Ptr, CF.Str("AXRaise")); }
            return Evidence<bool>.Known(true);
        }, deadline, cancellationToken).ConfigureAwait(false);
        return sent.IsKnown ? WindowAttempt.Sent("NSRunningApplication activate + AXRaise")
            : sent.IsAbsent ? WindowAttempt.NotApplicable(sent.Reason) : WindowAttempt.Uncertain(sent.Reason);
    }

    public async ValueTask<WindowState> ReadAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (!AxBackend.TryDecodeWindow(window, out var pid, out var start, out _) || LibC.ProcessStart(pid) != start)
            return WindowState.Gone("the window's process is gone");
        var read = await AxCall.Run(() =>
        {
            var w = AxBackend.WindowAt(window);
            if (w.IsAbsent) return Evidence<WindowState>.Known(WindowState.Gone(w.Reason ?? "gone"));
            if (!w.IsKnown) return Evidence<WindowState>.Unknown(w.Reason);
            using var el = w.Value!;
            var f = AxNodeFacts.Read(el, null);
            var minimized = AxCall.CopyText(el.Ptr, "AXMinimized").Map(v => v == "true");
            return Evidence<WindowState>.Known(new WindowState(Evidence.True, minimized, Evidence<bool>.Absent("macOS has no maximized state (the green button zooms)"),
                f.Bounds, Foreground(pid, el)));
        }, deadline, cancellationToken).ConfigureAwait(false);
        if (read.IsKnown) return read.Value!;
        var u = read.Reason ?? "the app did not answer";
        return new WindowState(Evidence<bool>.Unknown(u), Evidence<bool>.Unknown(u), Evidence<bool>.Unknown(u), Evidence<Rect>.Unknown(u), Evidence<bool>.Unknown(u));
    }

    /// <summary>In front: its app is the focused application and the window is that app's focused window.</summary>
    private static unsafe Evidence<bool> Foreground(int pid, CFRef window)
    {
        using var system = CFRef.Own(AX.AXUIElementCreateSystemWide());
        var app = AxCall.Copy(system.Ptr, "AXFocusedApplication");
        if (!app.IsKnown) return Evidence<bool>.Unknown(app.Reason);
        using var focusedApp = app.Value!;
        int focusedPid;
        if (AX.AXUIElementGetPid(focusedApp.Ptr, &focusedPid) != AXError.Success) return Evidence<bool>.Unknown("the focused application's process is unreadable");
        if (focusedPid != pid) return Evidence<bool>.Known(false);
        var focusedWindow = AxCall.Copy(focusedApp.Ptr, "AXFocusedWindow");
        if (!focusedWindow.IsKnown) return focusedWindow.IsAbsent ? Evidence<bool>.Known(false) : Evidence<bool>.Unknown(focusedWindow.Reason);
        using var fw = focusedWindow.Value!;
        return Evidence<bool>.Known(CF.CFEqual(fw.Ptr, window.Ptr) != 0);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
