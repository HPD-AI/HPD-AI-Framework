using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// Capture on macOS through the <c>screencapture</c> tool (spec route <c>mac_screencapture_cli</c>;
/// ScreenCaptureKit is the first rung still to build). A window is captured by its window-server number, found by
/// owner pid and frame; it needs the Screen Recording permission (refused as permission_missing without it).
/// Pixels are Retina backing pixels; native bounds are global points, the input coordinate space. A window capture
/// checks the window's frame before and after; a change discards the bytes. Captures are registered in <see cref="Ledger"/>.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class AxCaptureBackend : ICaptureBackend
{
    public AxCaptureBackend(CaptureLedger? ledger = null) => Ledger = ledger ?? new CaptureLedger();

    public CaptureLedger Ledger { get; }

    public IReadOnlyList<InputRoute> AvailableRoutes { get; } = InputRouteCatalog.All
        .Where(r => (r.Id == InputRouteIds.MacSck && SckAvailable) || (r.Id == InputRouteIds.MacScreencaptureCli && File.Exists("/usr/sbin/screencapture"))).ToList();

    public async ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (AvailableRoutes.Count == 0) return CaptureShot.Refused(RefusalCode.CaptureUnavailable, "no screencapture tool");
        if (CG.CGPreflightScreenCaptureAccess() == 0) return CaptureShot.Refused(RefusalCode.PermissionMissing, "Screen Recording is not granted");
        string[] args;
        Rect bounds;
        uint windowNumber = 0;
        switch (target.Kind)
        {
            case CaptureTargetKind.Window:
                if (target.Window is null || !AxBackend.TryDecodeWindow(target.Window.Value, out var pid, out _, out _)) return CaptureShot.Refused(RefusalCode.StaleWindow, "needs an AX window id");
                if (Frame(target.Window.Value) is not { } frame) return CaptureShot.Refused(RefusalCode.StaleWindow, "the window is gone");
                bounds = frame;
                if (WindowNumber(pid, frame) is not { } number) return Minimized(target.Window.Value) ? CaptureShot.Refused(RefusalCode.WindowMinimized) : CaptureShot.Refused(RefusalCode.CaptureUnavailable, "the window is not on screen (another Space, or hidden)");
                windowNumber = number;
                args = ["-x", "-o", "-t", "png", "-l", number.ToString(CultureInfo.InvariantCulture)];
                break;
            case CaptureTargetKind.Region when target.Region is { } r:
                bounds = r;
                args = ["-x", "-t", "png", "-R", string.Join(',', new[] { r.X, r.Y, r.Width, r.Height }.Select(v => v.ToString(CultureInfo.InvariantCulture)))];
                break;
            default:
                var d = CG.CGDisplayBounds(CG.CGMainDisplayID());
                bounds = new Rect(d.X, d.Y, d.Width, d.Height);
                args = ["-x", "-m", "-t", "png"];
                break;
        }
        // A window goes to ScreenCaptureKit first; the rung that answers the probe serves the whole settle.
        var route = InputRouteIds.MacScreencaptureCli;
        string? sckWhy = null;
        if (windowNumber != 0)
        {
            var probe = Sck(windowNumber, bounds);
            if (probe.IsKnown) route = InputRouteIds.MacSck;
            else sckWhy = probe.Reason;
        }
        var wn = windowNumber;
        var frameNow = bounds;
        var settled = await CaptureCore.SettleAsync(() => route == InputRouteIds.MacSck ? Sck(wn, frameNow) : Shoot(args, deadline), settle, deadline, cancellationToken).ConfigureAwait(false);
        if (!settled.IsKnown && sckWhy is not null) settled = Evidence<(RawFrame, bool)>.Unknown($"{settled.Reason} (mac_sck: {sckWhy})");
        if (!settled.IsKnown && windowNumber != 0) settled = Evidence<(RawFrame, bool)>.Unknown($"{settled.Reason} (window {windowNumber.ToString(CultureInfo.InvariantCulture)}, frame {bounds})");
        if (!settled.IsKnown) return CaptureCore.NoFrame(settled);
        if (windowNumber != 0 && Frame(target.Window!.Value) is var after && after != bounds)
            return CaptureShot.Refused(RefusalCode.IdentityChanged, "the window moved or resized during the capture; bytes discarded");
        return CaptureCore.Finish(Ledger, settled.Value, bounds, target.Window, route: route, crop: target.Crop);
    }

    /// <summary>Whether the window is minimized (AXMinimized), to tell a minimized window from one off screen.</summary>
    private static bool Minimized(WindowId id)
    {
        var w = AxBackend.WindowAt(id);
        if (!w.IsKnown) return false;
        using var window = w.Value!;
        return AxCall.CopyText(window.Ptr, "AXMinimized") is { IsKnown: true, Value: "true" or "1" };
    }

    /// <summary>One screencapture run into a temporary file, decoded.</summary>
    private static Evidence<RawFrame> Shoot(string[] args, Deadline deadline)
    {
        var file = Path.Combine(Path.GetTempPath(), $"hpd-capture-{Guid.NewGuid():N}.png");
        try
        {
            var psi = new ProcessStartInfo("/usr/sbin/screencapture") { UseShellExecute = false, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add(file);
            using var p = Process.Start(psi)!;
            var budget = deadline.Remaining < TimeSpan.FromSeconds(10) ? deadline.Remaining : TimeSpan.FromSeconds(10);
            if (!p.WaitForExit(budget)) { try { p.Kill(); } catch (InvalidOperationException) { } return Evidence<RawFrame>.Unknown("screencapture timed out"); }
            if (p.ExitCode != 0 || !File.Exists(file)) return Evidence<RawFrame>.Unknown($"screencapture exited {p.ExitCode}: {p.StandardError.ReadToEnd().Trim()}");
            return CaptureCore.DecodePng(File.ReadAllBytes(file));
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    /// <summary>The AX window's frame in global points.</summary>
    internal static Rect? Frame(WindowId id)
    {
        var w = AxBackend.WindowAt(id);
        if (!w.IsKnown) return null;
        using var el = w.Value!;
        var f = AxNodeFacts.Read(el, null);
        return f.Bounds.IsKnown ? f.Bounds.Value : null;
    }

    /// <summary>The window-server number of the pid's normal-layer window with this frame (kCGWindowBounds is in global points too).</summary>
    internal static uint? WindowNumber(int pid, Rect frame)
    {
        var info = CG.CGWindowListCopyWindowInfo(CG.OnScreenOnly | CG.ExcludeDesktopElements, 0);
        if (info == 0) return null;
        try
        {
            var n = CF.CFArrayGetCount(info);
            for (nint i = 0; i < n; i++)
            {
                var dict = CF.CFArrayGetValueAtIndex(info, i);
                if (Number(dict, "kCGWindowOwnerPID") != pid || Number(dict, "kCGWindowLayer") != 0) continue;
                if (Frame(dict) is not { } r) continue;
                if (Math.Abs(r.X - frame.X) <= 1 && Math.Abs(r.Y - frame.Y) <= 1 && Math.Abs(r.Width - frame.Width) <= 1 && Math.Abs(r.Height - frame.Height) <= 1)
                    return (uint?)Number(dict, "kCGWindowNumber");
            }
            return null;
        }
        finally { CF.CFRelease(info); }
    }

    /// <summary>A window list entry's frame.</summary>
    internal static Rect? Frame(nint dict) =>
        CF.CFDictionaryGetValue(dict, CF.Str("kCGWindowBounds")) is var b && b != 0
            ? new Rect(Number(b, "X") ?? -1, Number(b, "Y") ?? -1, Number(b, "Width") ?? -1, Number(b, "Height") ?? -1)
            : null;

    private static double? Number(nint dict, string key)
    {
        var v = AxCall.Render(CF.CFDictionaryGetValue(dict, CF.Str(key)));
        return v.IsKnown && double.TryParse(v.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
