using System.Collections.Concurrent;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Looks at the desktop while the model thinks, for one conversation: when a window came, windows that are gone again by the
/// time anyone asks, and (with <see cref="DesktopAwareness.Full"/>) the windows it has read, read again once their app is quiet,
/// so that the note about them costs no time later. It ends before a computer tool runs: it never competes with input.
/// </summary>
internal sealed class DesktopWatch : IAsyncDisposable
{
    private static readonly TimeSpan ListGap = TimeSpan.FromMilliseconds(500);
    private readonly CancellationTokenSource _stop = new(EventInfo.WatchLimit);
    private readonly ConcurrentDictionary<WindowId, Sight> _sights = new();
    private readonly ConcurrentDictionary<WindowId, (ObservedTree Tree, DateTimeOffset At)> _ready = new();
    private readonly Task _run;

    private DesktopWatch(IAccessibilityBackend a11y, ObserveState state, DesktopAwareness level, ObserveOptions options) =>
        _run = Task.Run(() => RunAsync(a11y, state, level, options, _stop.Token));

    public static DesktopWatch Start(IAccessibilityBackend a11y, ObserveState state, DesktopAwareness level, ObserveOptions options) => new(a11y, state, level, options);

    /// <summary>A window the conversation was not told of, as it was seen.</summary>
    /// <param name="Said">The first words in it, when it is of an app the conversation works in.</param>
    internal sealed record Sight(WindowInfo Window, DateTimeOffset At, string? Said = null);

    public IReadOnlyCollection<Sight> Sights => [.. _sights.Values];

    public DateTimeOffset? FirstSeen(WindowId window) => _sights.TryGetValue(window, out var sight) ? sight.At : null;

    /// <summary>The window as read while watching, when it was.</summary>
    public (ObservedTree Tree, DateTimeOffset At)? Ready(WindowId window) => _ready.TryGetValue(window, out var read) ? read : null;

    private async Task RunAsync(IAccessibilityBackend a11y, ObserveState state, DesktopAwareness level, ObserveOptions options, CancellationToken ct)
    {
        try
        {
            if (await state.Picture.FeedAsync(ct).ConfigureAwait(false) is not { } feed || state.Told.Open is null) return;
            var (listed, heard) = (DateTimeOffset.MinValue, -1L);
            while (true)
            {
                var before = feed.Count;
                if (before != heard && DateTimeOffset.UtcNow - listed >= ListGap)
                {
                    (heard, listed) = (before, DateTimeOffset.UtcNow);
                    await LookAsync(a11y, state, options, ct).ConfigureAwait(false);
                }
                await feed.NextAsync(EventInfo.SettleQuiet, ct).ConfigureAwait(false);
                if (level == DesktopAwareness.Full && feed.Count == before) await ReadAsync(a11y, state, options, ct).ConfigureAwait(false);
                else await Task.Delay(50, ct).ConfigureAwait(false); // an app that never stops talking is not answered each time
            }
        }
        catch (OperationCanceledException) { /* a tool runs, or the model answered */ }
        catch (Exception) { /* the helper went: the next call says so */ }
    }

    private async Task LookAsync(IAccessibilityBackend a11y, ObserveState state, ObserveOptions options, CancellationToken ct)
    {
        var told = state.Told.Open!;
        foreach (var w in (await a11y.ListWindowsAsync(Deadline.After(options.Timeout), ct).ConfigureAwait(false)).Windows)
        {
            if (told.ContainsKey(w.Id) || !_sights.TryAdd(w.Id, new Sight(w, DateTimeOffset.UtcNow)) || !DesktopNotes.WorksIn(state, w)) continue;
            // Read at once: it may be gone before anyone asks.
            var tree = await ComputerObserver.ReadTreeAsync(a11y, w.Id, 100, Deadline.After(options.Timeout), ct).ConfigureAwait(false);
            var words = tree.Nodes.Where(n => n.Depth > 0 && n.Name.IsKnown && !string.IsNullOrWhiteSpace(n.Name.Value)).Select(n => n.Name.Value!.Trim()).Distinct().Take(8);
            _sights[w.Id] = _sights[w.Id] with { Said = ComputerObserver.Clip(string.Join(" | ", words)) };
        }
    }

    private async Task ReadAsync(IAccessibilityBackend a11y, ObserveState state, ObserveOptions options, CancellationToken ct)
    {
        foreach (var (id, w) in state.Told.Open!)
        {
            if (!DesktopNotes.IsDue(state, w, Ready(id)?.At)) continue;
            var at = DateTimeOffset.UtcNow;
            _ready[id] = (await ComputerObserver.ReadTreeAsync(a11y, id, options.WalkMaxNodes, Deadline.After(options.Timeout), ct).ConfigureAwait(false), at);
        }
    }

    /// <summary>Ends the watch; what it saw stays.</summary>
    public async ValueTask StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _run.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stop.Dispose();
    }
}
