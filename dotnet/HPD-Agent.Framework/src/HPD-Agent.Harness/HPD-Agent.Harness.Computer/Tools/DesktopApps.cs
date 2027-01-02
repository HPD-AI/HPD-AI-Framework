using HPD.Agent;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// The window layer's open (route desktop_service): starts one of the desktop's apps, which knows its command, and
/// reads back that a window of it appeared. Only an app the host declared is started, by its name (refusal app_not_declared).
/// </summary>
internal static class DesktopApps
{
    public sealed record Opened(Outcome Outcome, WindowInfo? Window, IProcessInvocationHandle? Process);

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    /// <param name="start">Starts an app by its declared name (<see cref="IOpenDesktop.StartAppAsync"/>).</param>
    /// <param name="declared">The names of the apps this agent may open.</param>
    public static async Task<Opened> OpenAsync(
        Func<string, CancellationToken, ValueTask<IProcessInvocationHandle>> start, IAccessibilityBackend a11y,
        IReadOnlyList<string> declared, string name, Effect allowed, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(a11y);
        ArgumentNullException.ThrowIfNull(declared);
        var route = $"window.open:{WindowRouteIds.DesktopService}";
        var effects = WindowCatalog.Effects(WindowSubject.Open);
        if ((effects & ~allowed) != 0) return new(Outcome.Refused(RefusalCode.PolicyDenied, route, $"open needs {effects}; allowed: {allowed}"), null, null);
        var app = declared.FirstOrDefault(a => string.Equals(a, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (app is null)
            return new(Outcome.Refused(RefusalCode.AppNotDeclared, route,
                declared.Count == 0 ? "The host declared no apps to open." : "Declared apps: " + string.Join(", ", declared) + "."), null, null);

        var before = (await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows.Select(w => w.Id).ToHashSet();
        IProcessInvocationHandle process;
        try { process = await start(app, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new(Outcome.Refused(RefusalCode.ActionUnsupported, route, $"{app} could not be started ({e.Message})."), null, null);
        }

        // The read-back (window_appears): a window that was not listed before. A process id is not used: inside a unit's
        // PID namespace the started process and the window's owner have different numbers.
        var budget = TimeSpan.FromMilliseconds(WindowTiming.OpenMs);
        var until = DateTimeOffset.UtcNow + (budget < deadline.Remaining ? budget : deadline.Remaining);
        var ended = process.WaitAsync(CancellationToken.None).AsTask();
        while (true)
        {
            if (ended is { IsCompletedSuccessfully: true, Result: { CompletionKind: ProcessCompletionKind.FailedToStart } failed })
            {
                await process.DisposeAsync().ConfigureAwait(false);
                return new(Outcome.Refused(RefusalCode.ActionUnsupported, route, $"{app} could not be started ({HelperProcess.WhyNotStarted(failed)})."), null, null);
            }

            var now = await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
            if (now.Windows.FirstOrDefault(w => !before.Contains(w.Id)) is { } window)
                return new(new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, route,
                    [new("readback", $"window \"{window.Title.ValueOr("")}\" of {window.App.ValueOr(app)} appeared")]), window, process);
            if (DateTimeOffset.UtcNow >= until) break;
            await Task.Delay(Poll, ct).ConfigureAwait(false);
        }
        return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [],
            Hint: $"{app} started but showed no window within {budget.TotalSeconds:0} s; observe the windows before opening it again."), null, process);
    }
}
