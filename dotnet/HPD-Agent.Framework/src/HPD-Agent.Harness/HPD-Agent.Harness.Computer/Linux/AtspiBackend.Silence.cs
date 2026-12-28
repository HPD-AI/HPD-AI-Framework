using System.Collections.Concurrent;
using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Apps that stop answering: frozen, crashed with a window left on the screen, or busy for long. Each call to one lasts until
/// its limit, and a batch makes dozens. After the first silence such an app is asked once in a while and briefly; its windows
/// stay the ones they were, as the display shows them, and are marked.
/// </summary>
internal sealed partial class AtspiBackend
{
    private const string Silent = "has stopped answering, so what is in its windows cannot be read";

    /// <summary>How long an app that was silent is waited for, and how long its silence is then taken to last.</summary>
    private static readonly TimeSpan Brief = TimeSpan.FromMilliseconds(500);
    private const int AskAgainMs = 1000;

    private readonly ConcurrentDictionary<string, long> _silent = new(StringComparer.Ordinal);  // bus -> when it was last asked in vain
    // What an app declared when it last answered, each with the display's id for it where that is known.
    private readonly ConcurrentDictionary<string, List<(WindowInfo Window, string? Shown)>> _declared = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, long> _answered = new(StringComparer.Ordinal);  // bus -> AtspiCall.Timeouts when it last answered

    /// <summary>
    /// Whether the app answers, as far as is known. It is asked only when it was silent, or when a call to some app was not
    /// answered since: then briefly, as one wait has already been spent.
    /// </summary>
    private async Task<bool> AnswersAsync(string bus, Deadline d, CancellationToken ct)
    {
        if (_silent.TryGetValue(bus, out var asked)) { if (System.Environment.TickCount64 - asked < AskAgainMs) return false; }
        else if (_answered.GetOrAdd(bus, AtspiCall.Timeouts) == AtspiCall.Timeouts) return true;
        await AskAsync(bus, new Accessible(_a11y, bus, RootPath).GetRoleAsync, d, ct, brief: true).ConfigureAwait(false);
        return !_silent.ContainsKey(bus);
    }

    /// <summary>One call to an app that also finds out whether it answers. An error is an answer.</summary>
    private async Task<Evidence<T>> AskAsync<T>(string bus, Func<Task<T>> call, Deadline d, CancellationToken ct, bool brief = false)
    {
        brief |= _silent.ContainsKey(bus);
        var timeouts = AtspiCall.Timeouts;
        // What is cut off by the caller's own limit says nothing of the app.
        var limit = brief ? Brief : AtspiCall.PerCall;
        var whole = d.Remaining >= limit;
        var answer = await AtspiCall.Run(call, whole && brief ? Deadline.After(Brief) : d, ct).ConfigureAwait(false);
        if (answer is { IsUnknown: true, Reason: AtspiCall.TimedOut }) { if (whole) _silent[bus] = System.Environment.TickCount64; }
        else { _silent.TryRemove(bus, out _); _answered[bus] = timeouts; }
        return answer;
    }

    /// <summary>Keeps what the answering apps declare, for when one of them no longer does.</summary>
    private void Remember(IReadOnlyList<(string Bus, List<WindowInfo> Windows)> answered, IReadOnlyList<DisplayWindow> shown)
    {
        foreach (var (bus, windows) in answered)
        {
            var on = windows.Count == 0 ? [] : Pairs(shown.Where(w => w.ProcessId == windows[0].ProcessId).ToList(), windows.ToList());
            _declared[bus] = windows.ConvertAll(w => (w, on.Find(p => p.Declared.Id == w.Id).Shown?.Id));
        }
    }

    /// <summary>A silent app's windows: those it declared last that are still on the display, as the display shows them now.</summary>
    /// <param name="kept">The display's ids of the windows returned.</param>
    private List<WindowInfo> LastDeclared(string bus, IReadOnlyList<DisplayWindow> shown, HashSet<string> kept)
    {
        var windows = new List<WindowInfo>();
        foreach (var (window, id) in _declared.GetValueOrDefault(bus) ?? [])
        {
            if (_frames is null) windows.Add(window with { Focused = Evidence<bool>.Unknown("the app does not answer"), Silent = true });
            else if (id is not null && shown.FirstOrDefault(s => s.Id == id) is { } now && kept.Add(id)) windows.Add(OnDisplay(window, now));
        }
        return windows;
    }

    private static WindowInfo OnDisplay(WindowInfo window, DisplayWindow now) => window with
    {
        Title = now.Title is { } title ? Evidence<string>.Known(title) : window.Title,
        Bounds = Evidence<Rect>.Known(now.Bounds), Focused = Evidence<bool>.Known(now.Active), Silent = true,
    };

    /// <summary>A window of a silent app by what the display says of it.</summary>
    private AccessibleWindow? SilentWindow(WindowId window, string bus)
    {
        var shown = _frames?.Windows() ?? [];
        var id = (_declared.GetValueOrDefault(bus) ?? []).Find(d => d.Window.Id == window).Shown;
        if (id is not null && shown.FirstOrDefault(w => w.Id == id) is { } now)
        {
            var own = shown.Where(w => w.ProcessId == now.ProcessId).ToList();
            return new AccessibleWindow(now.Title, now.Bounds, now.Active, own.Count, own.Count(w => w.Title == now.Title) - 1);
        }
        return _lastSeen.TryGetValue(window, out var last) ? id is null ? last : last with { Listed = false } : null;
    }
}
