using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// Apps built on a browser engine give out their page only once an assistive client asks, and then take seconds to build it.
/// Asked for each process as soon as the app is seen, and again while no page shows (an app that has just started can miss
/// it), so the page is usually there when its window is first read; a read that comes sooner waits. Other apps are never asked: AppKit apps change how they behave for the rest of their run.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class WebContent
{
    /// <summary>The engine turns everything on this long after it was asked, and starts counting again when asked again.</summary>
    private static readonly TimeSpan Settles = TimeSpan.FromMilliseconds(2200);

    /// <summary>When it is asked again: later than it settles, or it would start counting anew each time.</summary>
    private static readonly TimeSpan Again = TimeSpan.FromMilliseconds(3000);

    /// <summary>The longest wait for a page: a window without one never shows any.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(9);

    private static readonly ConcurrentDictionary<(int Pid, long Start), Lazy<Task>> Asked = new();

    /// <summary>Asks the app, unless it was asked before. The task ends when its page can be read, or no longer is worth waiting for.</summary>
    public static Task Ask(int pid, long start) => Asked.GetOrAdd((pid, start), static k => new Lazy<Task>(() => Task.Run(() => AskAsync(k.Pid)))).Value;

    private static async Task AskAsync(int pid)
    {
        using var app = AxBackend.App(pid);
        var settles = TimeSpan.Zero;
        var attribute = "AXManualAccessibility";
        if (AxCall.Settable(app.Ptr, attribute) is { IsKnown: true, Value: true }) Set(app, attribute);
        else if (HasRenderer(pid))
        {
            attribute = "AXEnhancedUserInterface";
            if (AxCall.CopyText(app.Ptr, attribute) is not { IsKnown: true, Value: "true" })
            {
                // The answer is not looked at: the engine says "not implemented" and does it.
                Set(app, attribute);
                settles = Settles;
            }
        }
        else return;

        var clock = Stopwatch.StartNew();
        var next = Again;
        while (clock.Elapsed < settles || (clock.Elapsed < Longest && !HasPage(app)))
        {
            if (clock.Elapsed >= next && next < Longest) { Set(app, attribute); next += Again; }
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    private static void Set(CFRef app, string attribute) => AX.AXUIElementSetAttributeValue(app.Ptr, CF.Str(attribute), CF.True);

    /// <summary>
    /// Whether the app carries the engine's renderer process ("... Helper (Renderer).app"), which every browser and app of
    /// that engine does: beside its other helpers, or inside the engine's framework. No list of app names.
    /// </summary>
    private static bool HasRenderer(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainModule?.FileName is { } path && HasRenderer(path);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
    }

    internal static bool HasRenderer(string executable)
    {
        var at = executable.LastIndexOf(".app/Contents/MacOS/", StringComparison.Ordinal);
        if (at < 0) return false;
        var frameworks = Path.Combine(executable[..(at + ".app".Length)], "Contents", "Frameworks");
        const string renderer = "* Helper (Renderer).app";
        try
        {
            if (!Directory.Exists(frameworks)) return false;
            if (Directory.EnumerateDirectories(frameworks, renderer).Any()) return true;
            foreach (var framework in Directory.EnumerateDirectories(frameworks, "*.framework"))
                if (Path.Combine(framework, "Versions") is var versions && Directory.Exists(versions))
                    foreach (var version in Directory.EnumerateDirectories(versions))
                        if (Path.Combine(version, "Helpers") is var helpers && Directory.Exists(helpers) && Directory.EnumerateDirectories(helpers, renderer).Any()) return true;
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether a window shows a page that has something in it (an empty one is not built yet).</summary>
    private static bool HasPage(CFRef app)
    {
        var windows = AxBackend.Windows(app);
        if (!windows.IsKnown) return false;
        var queue = new Queue<(CFRef, int)>(windows.Value!.Select(w => (w, 0)));
        for (var visited = 0; queue.Count > 0 && visited < MostVisited; visited++)
        {
            var (e, depth) = queue.Dequeue();
            var role = AxCall.CopyText(e.Ptr, "AXRole");
            var kids = AxNodeFacts.Children(e.Ptr);
            if (role is { IsKnown: true, Value: "AXWebArea" }) { if (kids is { IsKnown: true, Value.Count: > 0 }) return true; continue; }
            if (depth < 14 && kids.IsKnown) foreach (var k in kids.Value!) queue.Enqueue((k, depth + 1));
        }
        return false;
    }

    private const int MostVisited = 400;
}
