using System.Collections.Concurrent;
using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

// Apps built on Chromium give out their page only once an automation client has looked, and a moment later: the first look
// at such a window would show its toolbars and no page. The first read of each process waits until a page has something in it.
internal sealed partial class UiaBackend
{
    /// <summary>The longest wait for a page: a window without one never shows any.</summary>
    private static readonly TimeSpan LongestForPage = TimeSpan.FromSeconds(4);

    private readonly ConcurrentDictionary<(int Pid, long Start), Lazy<Task>> _pages = new();

    private Task PageAsync(int pid, long start, nint hwnd, Deadline deadline, CancellationToken ct)
    {
        // Asked per process, by the first window that is of the engine: the engine turns everything on at once.
        if (_pages.TryGetValue((pid, start), out var known)) return Wait(known.Value);
        if (!ClassOf(hwnd).StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)) return Task.CompletedTask;
        return Wait(_pages.GetOrAdd((pid, start), _ => new Lazy<Task>(() => Task.Run(() => ReadyAsync(hwnd)))).Value);

        Task Wait(Task ready) => ready.IsCompleted ? Task.CompletedTask
            : ready.WaitAsync(deadline.Expired ? TimeSpan.Zero : deadline.Remaining / 2, ct).ContinueWith(static t => _ = t.Exception, ct, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private async Task ReadyAsync(nint hwnd)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < LongestForPage; await Task.Delay(100).ConfigureAwait(false))
        {
            var built = await UiaCall.Run(() => HasPage(hwnd), Deadline.After(LongestForPage), CancellationToken.None).ConfigureAwait(false);
            if (built.IsTrue()) return;
        }
    }

    /// <summary>Whether the window shows a page that has something in it (an empty one is not built yet).</summary>
    private bool HasPage(nint hwnd)
    {
        var window = _automation.ElementFromHandleBuildCache(new HWND(hwnd), _cache);
        for (var queue = new Queue<(IUIAutomationElement, int)>([(window, 0)]); queue.Count > 0;)
        {
            var (el, depth) = queue.Dequeue();
            if (UiaNodeFacts.FromCache(el, null).NativeRole == "Document")
            {
                if (_walker.GetFirstChildElementBuildCache(el, _cache) is not null) return true;
                continue;
            }
            if (depth < 14) foreach (var child in Children(el, 200)) queue.Enqueue((child, depth + 1));
        }
        return false;
    }

    private static unsafe string ClassOf(nint hwnd)
    {
        var buffer = stackalloc char[256];
        return new string(buffer, 0, Math.Max(0, PInvoke.GetClassName(new HWND(hwnd), buffer, 256)));
    }
}
