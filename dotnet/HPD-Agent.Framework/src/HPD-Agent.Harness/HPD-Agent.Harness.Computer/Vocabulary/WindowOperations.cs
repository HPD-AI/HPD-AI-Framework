using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Runs one window operation over the generated ladder (<see cref="WindowCatalog.Ladder"/>): accessibility routes as the
/// accessibility layer's action on the window's root element, the others through the session's <see cref="IWindowSystem"/>;
/// every route that sent something is read back until its proof holds or the operation's budget
/// (<see cref="WindowTiming"/>) runs out (window-vocabulary.yaml rules.readback). An activation the OS declined falls to
/// the next rung, then ends as foreground_denied; nothing is retried blindly, and close never destroys.
/// </summary>
internal static class WindowOperations
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    public static async ValueTask<Outcome> RunAsync(
        WindowSystem system, IWindowSystem? windows, IAccessibilityBackend? a11y, WindowId window, WindowRequest request,
        Effect allowed, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var subject = request.Operation;
        var token = WindowCatalog.Token(subject);
        var route = $"window.{token}";
        if (!IsOperation(subject)) return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"{token} is not a window operation.");
        if (subject == WindowSubject.MoveResize && request.Placement is null)
            return Outcome.Refused(RefusalCode.ActionUnsupported, route, "move_resize needs a placement (x, y, width, height).");
        var effects = WindowCatalog.Effects(subject);
        if ((effects & ~allowed) != 0) return Outcome.Refused(RefusalCode.PolicyDenied, route, $"{token} needs {effects}; allowed: {allowed}.");

        var before = windows is null ? null : await windows.ReadAsync(window, deadline, ct).ConfigureAwait(false);
        if (before is not null && before.Exists.IsKnown && !before.Exists.Value)
            return Outcome.Refused(RefusalCode.StaleElement, route, "The window is gone.");
        if (before is not null && Holds(system, subject, request, before) is { } already && subject != WindowSubject.Close)
            return new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, route, [new("readback", $"already so: {already}")]);

        ElementIdentity? root = null;
        WindowState? lastAfter = null;
        var sentAny = false;
        string? lastSent = null;
        foreach (var rung in WindowCatalog.Ladder(subject, system))
        {
            if (rung.Unsupported != UnsupportedCause.None && sentAny) break; // something was sent: its read-back decides, not this rung
            if (rung.Unsupported != UnsupportedCause.None)
                return Outcome.Refused(Unsupported(system, rung.Unsupported), route,
                    rung.Unsupported == UnsupportedCause.Compositor ? "This compositor offers no protocol for it; nothing sent." : "This window system has no such operation here; nothing sent.");
            if (rung.Route is null || rung.PhysicalRoute is not null) continue; // a physical-input fallback is the caller's choice, not ours
            if (windows is not null && rung.Requires.Any(r => !windows.Requirements.Contains(r))) continue;
            var rungRoute = $"{route}:{rung.Route}";

            if (rung.Accessibility)
            {
                if (a11y is null) continue;
                root ??= await RootAsync(a11y, window, deadline, ct).ConfigureAwait(false);
                if (root is null) return Outcome.Refused(RefusalCode.StaleElement, rungRoute, "The window's root element could not be found again.");
                var done = await AccessibilityRungAsync(a11y, root, request, deadline, ct).ConfigureAwait(false);
                if (done.Refusal == RefusalCode.ActionUnsupported) continue; // the element offers no such route: next rung
                if (done.Delivery is Delivery.NotDelivered or Delivery.DeliveryUncertain || windows is null)
                    return done with { Route = $"{rungRoute}/{done.Route}" };
                sentAny = true;
                lastSent = rungRoute;
            }
            else
            {
                if (windows is null) continue;
                var attempt = await windows.RunAsync(rung.Route, window, request, deadline, ct).ConfigureAwait(false);
                switch (attempt.Kind)
                {
                    case WindowAttemptKind.NotApplicable: continue;
                    case WindowAttemptKind.Refused: return Outcome.Refused(attempt.Refusal ?? RefusalCode.ActionUnsupported, rungRoute, attempt.Detail);
                    case WindowAttemptKind.Uncertain: return Outcome.Uncertain(rungRoute, attempt.Detail);
                }
                sentAny = true;
                lastSent = rungRoute + (attempt.Detail is null ? "" : $" ({attempt.Detail})");
            }

            var (proven, after) = await ReadBackAsync(system, windows!, window, request, deadline, ct).ConfigureAwait(false);
            if (proven is not null) return new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, lastSent!, [new("readback", proven)]);
            // An operation that can be repeated safely falls to the next rung: an activation the OS declined (the foreground
            // lock), or a placement the accessibility route made in other coordinates (UIA's Transform sets the window
            // rect, invisible borders included). A close is never sent twice.
            if (subject != WindowSubject.Close) { lastAfter = after; continue; }
            return Unproven(subject, lastSent!, after);
        }
        if (subject == WindowSubject.Activate && sentAny)
            return new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, lastSent!, [], RefusalCode.ForegroundDenied, RefusalInfo.Meaning(RefusalCode.ForegroundDenied));
        if (sentAny) return Unproven(subject, lastSent!, lastAfter);
        return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"No {system} route for {token} applies to this window; nothing sent.");
    }

    private static bool IsOperation(WindowSubject s) => WindowCatalog.Kind(s) == WindowSubjectKind.Operation;

    private static RefusalCode Unsupported(WindowSystem system, UnsupportedCause cause) => cause switch
    {
        UnsupportedCause.Compositor => RefusalCode.CompositorUnsupported,
        _ when system == WindowSystem.LinuxX11 => RefusalCode.NoWindowManager, // the X11 "os" rungs are the ones without a window manager
        _ => RefusalCode.ActionUnsupported,
    };

    /// <summary>The window's root element: the first node of its accessibility walk (window-vocabulary.yaml rules.window_identity).</summary>
    private static async Task<ElementIdentity?> RootAsync(IAccessibilityBackend a11y, WindowId window, Deadline deadline, CancellationToken ct)
    {
        var tree = await a11y.ReadTreeAsync(window, new TreeQuery(MaxNodes: 1, MaxDepth: 0), deadline, ct).ConfigureAwait(false);
        return tree.Nodes.Count > 0 ? tree.Nodes[0].Identity : null;
    }

    /// <summary>The operation's accessibility actions (generated from rules.accessibility_action), in order, on the root element.</summary>
    private static async Task<Outcome> AccessibilityRungAsync(IAccessibilityBackend a11y, ElementIdentity root, WindowRequest request, Deadline deadline, CancellationToken ct)
    {
        var live = await a11y.ResolveAsync(root, deadline, ct).ConfigureAwait(false);
        if (!live.IsKnown) return Outcome.Refused(RefusalCode.StaleElement, "accessibility", live.Reason);
        Outcome? last = null;
        foreach (var action in WindowCatalog.AccessibilityActions(request.Operation))
        {
            var value = (action, request.Placement) switch
            {
                (AccessibleAction.MoveWindow, { } p) => Pair(p.X, p.Y),
                (AccessibleAction.ResizeWindow, { } p) => Pair(p.Width, p.Height),
                _ => null,
            };
            last = await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(action, value), deadline, ct).ConfigureAwait(false);
            if (last.Delivery is Delivery.NotDelivered or Delivery.DeliveryUncertain && last.Effect != ActionEffect.Confirmed) return last;
        }
        return last ?? Outcome.Refused(RefusalCode.ActionUnsupported, "accessibility", "The operation names no accessibility action.");
    }

    private static string Pair(double a, double b) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Round(a)},{Math.Round(b)}");

    private static async Task<(string? Proven, WindowState? After)> ReadBackAsync(WindowSystem system, IWindowSystem windows, WindowId window, WindowRequest request, Deadline deadline, CancellationToken ct)
    {
        var budget = TimeSpan.FromMilliseconds(request.Operation switch
        {
            WindowSubject.Activate => WindowTiming.ActivateMs,
            WindowSubject.Close => WindowTiming.CloseMs,
            _ => WindowTiming.StateChangeMs,
        });
        var until = DateTimeOffset.UtcNow + (budget < deadline.Remaining ? budget : deadline.Remaining);
        WindowState? state = null;
        for (var tries = 0; ; tries++)
        {
            state = await windows.ReadAsync(window, deadline, ct).ConfigureAwait(false);
            if (Holds(system, request.Operation, request, state) is { } proven) return (proven, state);
            if (Readback.Over(until, tries) || deadline.Expired) return (null, state);
            await Task.Delay(Poll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The proof of the operation's read-back, when it holds (generated from window-vocabulary.yaml operations.*.readback).</summary>
    internal static string? Holds(WindowSystem system, WindowSubject subject, WindowRequest request, WindowState s)
    {
        if (WindowCatalog.Readback(subject) is not { } rb) return null;
        return rb.Proof switch
        {
            // In front and not minimized: Windows keeps a minimized window as the foreground window.
            WindowProof.ForegroundIsTarget => s.Foreground.IsTrue() && !s.Minimized.IsTrue() ? "the window is in front" : null,
            WindowProof.WindowGone => s.Exists.IsKnown && !s.Exists.Value ? "the window is gone" : null,
            WindowProof.StatePresent => rb.States.All(n => StateOf(s, n).IsTrue()) ? string.Join(", ", rb.States).ToLowerInvariant() : null,
            WindowProof.StateAbsent => rb.States.All(n => StateOf(s, n).IsFalse()) ? "not " + string.Join(" nor ", rb.States).ToLowerInvariant() : null,
            WindowProof.Placement when request.Placement is { } want && s.Frame.IsKnown && Near(s.Frame.Value, want, WindowCatalog.PlacementTolerance(system))
                => string.Create(CultureInfo.InvariantCulture, $"frame {s.Frame.Value.X:0},{s.Frame.Value.Y:0} {s.Frame.Value.Width:0}x{s.Frame.Value.Height:0}"),
            _ => null,
        };
    }

    private static Evidence<bool> StateOf(WindowState s, WindowStateName name) => name switch
    {
        WindowStateName.Minimized => s.Minimized,
        WindowStateName.Maximized => s.Maximized,
        _ => Evidence<bool>.Unknown($"no {name} state"),
    };

    private static bool Near(Rect got, Rect want, double tolerance) =>
        Math.Abs(got.X - want.X) <= tolerance && Math.Abs(got.Y - want.Y) <= tolerance
        && Math.Abs(got.Width - want.Width) <= tolerance && Math.Abs(got.Height - want.Height) <= tolerance;

    private static Outcome Unproven(WindowSubject subject, string route, WindowState? after)
    {
        var hint = subject switch
        {
            WindowSubject.Close => "The window is still listed: the app may be asking to save (look for a dialog), or it refused. Observe before retrying.",
            WindowSubject.MoveResize => $"The window manager placed it elsewhere ({after?.Frame}); observe before retrying.",
            _ => $"The window did not report the new state ({after?.Minimized}, {after?.Maximized}); observe before retrying.",
        };
        return new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, route, [], Hint: hint);
    }
}
