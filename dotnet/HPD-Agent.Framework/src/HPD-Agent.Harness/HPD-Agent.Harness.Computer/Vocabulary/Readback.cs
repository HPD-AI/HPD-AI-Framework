using System.Globalization;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// What a backend read from one element for read-back, in canonical terms. Backends fill it
/// from a fresh native read; <see cref="Readback"/> compares two of them.
/// </summary>
/// <param name="States">Canonical states, hooks applied.</param>
/// <param name="Text">The text value (Value pattern, Text interface). Never read for a secure field.</param>
/// <param name="Number">The numeric value (RangeValue, Value interface).</param>
/// <param name="ScrollPosition">An opaque, comparable scroll position (for example "v=40,h=0").</param>
/// <param name="Secure">A secure field: its value is never read back or echoed.</param>
internal sealed record ElementSnapshot(StateResolution States, Evidence<string> Text, Evidence<double> Number, Evidence<string> ScrollPosition, bool Secure)
{
    /// <summary>The element's bounds, for <see cref="ReadbackProof.BoundsMatch"/>.</summary>
    public Evidence<Rect> Bounds { get; init; } = Evidence<Rect>.Unknown("not read");

    /// <summary>A snapshot of states only; value facts unread.</summary>
    public static ElementSnapshot OfStates(StateResolution states, bool secure = false) =>
        new(states, Evidence<string>.Unknown("not read"), Evidence<double>.Unknown("not read"), Evidence<string>.Unknown("not read"), secure);
}

/// <summary>
/// Applies the generated <see cref="ActionReadback"/> rules: one verifier for every backend.
/// An action is <see cref="ActionEffect.Confirmed"/> only with a read-back item as evidence
/// (lessons ledger C2, C3); unchanged after the read-back window is a suspected no-op;
/// unreadable is unverifiable, never a guess.
/// </summary>
internal static class Readback
{
    /// <summary>How long the element is re-read after an action before the effect is judged absent.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(1);

    /// <summary>Delay before the next re-read: most effects show within a few ms, and one that does not is not asked for often.</summary>
    /// <param name="tries">How often it was re-read already.</param>
    public static TimeSpan Pause(int tries) => TimeSpan.FromMilliseconds(tries < 4 ? 5 << tries : 50);

    /// <summary>
    /// Whether the time to wait has passed and the element was read a few times in it. A busy computer can stop this program
    /// for longer than the whole window: time alone would then judge an effect absent after a single look.
    /// </summary>
    /// <param name="until">When the time to wait ends.</param>
    /// <param name="tries">How often it was re-read already.</param>
    public static bool Over(DateTimeOffset until, int tries) => tries >= 4 && DateTimeOffset.UtcNow >= until;

    /// <summary>Waits until something is so; false when it is not once the time is over (<see cref="Over"/>).</summary>
    public static async Task<bool> UntilAsync(Func<Task<bool>> done, TimeSpan within, Deadline deadline, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(done);
        var tries = 0;
        for (var until = DateTimeOffset.UtcNow + within; ; await Task.Delay(Pause(tries++), ct).ConfigureAwait(false))
        {
            if (await done().ConfigureAwait(false)) return true;
            if (Over(until, tries) || deadline.Expired) return false;
        }
    }

    /// <summary>
    /// Whether the element is "on" for a flip rule: true when any listed state is present, null when
    /// none is present but one is unknown, false otherwise.
    /// </summary>
    public static bool? IsOn(StateResolution states, IReadOnlyList<State> on)
    {
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(on);
        if (on.Any(states.Present.Contains)) return true;
        if (on.Any(states.Unknown.Contains)) return null;
        return false;
    }

    /// <summary>The states that make an element "on" for check/uncheck: those of the toggle read-back.</summary>
    public static IReadOnlyList<State> OnStates => ActionReadback.For(AccessibleAction.Toggle)?.States ?? [State.Checked];

    /// <summary>
    /// For an action proven by a state being present (expand, collapse, select, focus): when the state is
    /// already present, the action is confirmed without sending anything. Idempotent like check, and it keeps
    /// a toggling route (a disclosure triangle's AXPress) from undoing the state it was asked for.
    /// </summary>
    public static Outcome? AlreadyDone(AccessibleActionRequest request, string route, ElementSnapshot before)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(before);
        if (ActionReadback.For(request.Action) is not { Proof: ReadbackProof.StatePresent or ReadbackProof.StateAbsent } rule) return null;
        var present = rule.Proof == ReadbackProof.StatePresent;
        // Already so only on positive evidence for every listed state: absent means known absent, never unknown.
        var done = rule.States.All(st => present ? before.States.Present.Contains(st) : !before.States.Present.Contains(st) && !before.States.Unknown.Contains(st));
        return done
            ? new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, route,
                [new("state_readback", $"already {string.Join(" and ", rule.States.Select(st => (present ? "" : "not ") + StateInfo.Token(st)))}")])
            : null;
    }

    /// <summary>Why nothing is sent: a dialog of the app is open, which takes a person's input from the rest of it.</summary>
    internal static Outcome DialogOpen(string route, string dialog) => Outcome.Refused(RefusalCode.DialogOpen, route,
        $"The app waits for an answer in its dialog{(dialog.Length > 0 ? $" \"{dialog}\"" : "")}: a person could not do this now. Answer or close that dialog first. Nothing sent.");

    /// <summary>
    /// Why nothing is sent: the element is disabled and the action refuses that (spec <c>disabled: refuse</c>). Toolkits
    /// accept a press on a disabled button and do nothing, so the state is asked first; an unreadable state refuses nothing.
    /// </summary>
    public static Outcome? Disabled(AccessibleActionRequest request, AccessibilityPlatform platform, Role role, string route, ElementSnapshot before)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(before);
        return before.States.Present.Contains(State.Disabled) && ActionReadback.RefusesDisabled(request.Action, platform, role)
            ? Outcome.Refused(RefusalCode.ElementDisabled, route)
            : null;
    }

    /// <summary>
    /// One comparison. Known: proven (the item is the evidence). Absent: not (yet) shown.
    /// Unknown: the needed facts could not be read.
    /// </summary>
    public static Evidence<EvidenceItem> Evaluate(ReadbackRule rule, ElementSnapshot before, ElementSnapshot after, string? requested)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        switch (rule.Proof)
        {
            case ReadbackProof.StateFlips:
            {
                var was = IsOn(before.States, rule.States);
                var now = IsOn(after.States, rule.States);
                if (was is null || now is null) return Evidence<EvidenceItem>.Unknown("state unreadable");
                return now != was
                    ? Proven("state_readback", $"{(was.Value ? "on" : "off")} -> {(now.Value ? "on" : "off")}")
                    : Evidence<EvidenceItem>.Absent("unchanged");
            }
            case ReadbackProof.StatePresent:
            {
                // Every listed state must hold.
                if (rule.States.FirstOrDefault(s => !after.States.Present.Contains(s)) is var missing && rule.States.All(s => after.States.Present.Contains(s)))
                    return Proven("state_readback", string.Join(" and ", rule.States.Select(StateInfo.Token)));
                return after.States.Unknown.Contains(missing) ? Evidence<EvidenceItem>.Unknown($"{StateInfo.Token(missing)} unreadable") : Evidence<EvidenceItem>.Absent("unchanged");
            }
            case ReadbackProof.StateAbsent:
            {
                // Every listed state must be known absent.
                if (rule.States.Any(s => after.States.Present.Contains(s)))
                    return Evidence<EvidenceItem>.Absent($"still {string.Join(" and ", rule.States.Where(s => after.States.Present.Contains(s)).Select(StateInfo.Token))}");
                if (rule.States.FirstOrDefault(s => after.States.Unknown.Contains(s)) is var unknown && after.States.Unknown.Contains(unknown))
                    return Evidence<EvidenceItem>.Unknown($"{StateInfo.Token(unknown)} unreadable");
                return Proven("state_readback", string.Join(" and ", rule.States.Select(s => "not " + StateInfo.Token(s))));
            }
            case ReadbackProof.ValueEquals:
            {
                if (requested is null) return Evidence<EvidenceItem>.Unknown("no requested value");
                if (after.Secure) return Evidence<EvidenceItem>.Unknown("secure field: never read back");
                if (double.TryParse(requested, NumberStyles.Float, CultureInfo.InvariantCulture, out var want) && after.Number.IsKnown)
                    return Math.Abs(after.Number.Value - want) < 1e-9
                        ? Proven("value_readback", $"value {after.Number.Value.ToString(CultureInfo.InvariantCulture)}")
                        : Evidence<EvidenceItem>.Absent("value differs");
                if (after.Text.IsKnown)
                    return after.Text.Value == requested
                        ? Proven("value_readback", $"value equals the requested {requested.Length} characters")
                        : Evidence<EvidenceItem>.Absent($"value differs: it holds {after.Text.Value.Length} characters, \"{after.Text.Value[..Math.Min(40, after.Text.Value.Length)]}\"");
                return Evidence<EvidenceItem>.Unknown("value unreadable");
            }
            case ReadbackProof.ValueIncreases or ReadbackProof.ValueDecreases:
            {
                if (!before.Number.IsKnown || !after.Number.IsKnown) return Evidence<EvidenceItem>.Unknown("value unreadable");
                var moved = rule.Proof == ReadbackProof.ValueIncreases ? after.Number.Value > before.Number.Value : after.Number.Value < before.Number.Value;
                return moved
                    ? Proven("value_readback", $"{before.Number.Value.ToString(CultureInfo.InvariantCulture)} -> {after.Number.Value.ToString(CultureInfo.InvariantCulture)}")
                    : Evidence<EvidenceItem>.Absent("unchanged");
            }
            case ReadbackProof.ScrollPositionChanges:
            {
                if (!before.ScrollPosition.IsKnown || !after.ScrollPosition.IsKnown) return Evidence<EvidenceItem>.Unknown("scroll position unreadable");
                return after.ScrollPosition.Value != before.ScrollPosition.Value
                    ? Proven("scroll_readback", $"{before.ScrollPosition.Value} -> {after.ScrollPosition.Value}")
                    : Evidence<EvidenceItem>.Absent("unchanged (possibly at a boundary)");
            }
            case ReadbackProof.BoundsMatch:
            {
                if (!TryPair(requested, out var a, out var b)) return Evidence<EvidenceItem>.Unknown("the request is not 'a,b'");
                if (!after.Bounds.IsKnown) return Evidence<EvidenceItem>.Unknown(after.Bounds.Reason ?? "bounds unreadable");
                var r = after.Bounds.Value;
                var (x, y) = rule.Part == "size" ? (r.Width, r.Height) : (r.X, r.Y);
                return Math.Abs(x - a) <= rule.Tolerance && Math.Abs(y - b) <= rule.Tolerance
                    ? Proven("bounds_readback", $"{rule.Part} {PropertyFormat.Number(x)},{PropertyFormat.Number(y)}")
                    : Evidence<EvidenceItem>.Absent($"{rule.Part} is {PropertyFormat.Number(x)},{PropertyFormat.Number(y)}");
            }
            default:
                return Evidence<EvidenceItem>.Unknown("no element read-back proves this action");
        }
    }

    /// <summary>
    /// Re-reads until the rule shows the effect, the read-back window ends, or the deadline expires.
    /// </summary>
    /// <param name="read">A fresh snapshot of the element. Absent("gone") when it no longer exists.</param>
    /// <param name="windowGone">For <see cref="ReadbackProof.WindowAbsent"/>: true when a complete window listing lacks the window; Unknown when the listing is incomplete.</param>
    /// <param name="rule">Overrides the action's generated rule (a composite step).</param>
    public static async Task<Outcome> VerifyAsync(
        AccessibleActionRequest request,
        string route,
        ElementSnapshot before,
        Func<CancellationToken, Task<Evidence<ElementSnapshot>>> read,
        Func<CancellationToken, Task<Evidence<bool>>>? windowGone,
        Deadline deadline,
        CancellationToken cancellationToken = default,
        ReadbackRule? rule = null,
        TimeSpan? window = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(read);
        // A composite step is verified by the composite's rule, not the step action's own (CompositeAction).
        rule ??= ActionReadback.For(request.Action);
        if (rule is null || rule.Proof == ReadbackProof.None || (rule.Proof == ReadbackProof.WindowAbsent && windowGone is null))
            return Unverifiable(route, rule?.Note ?? "Delivered; nothing on the element proves the effect. Observe the window to check.");
        if (rule.Proof == ReadbackProof.ValueEquals && rule.SecureUnverifiable && before.Secure)
            return Unverifiable(route, "Secure field: the value is never read back.");

        var until = DateTimeOffset.UtcNow + (window ?? Window);
        Evidence<EvidenceItem> last;
        var tries = 0;
        while (true)
        {
            if (rule.Proof == ReadbackProof.WindowAbsent)
            {
                var gone = await windowGone!(cancellationToken).ConfigureAwait(false);
                last = gone.IsKnown
                    ? gone.Value ? Proven("window_listing", "window absent from a complete listing") : Evidence<EvidenceItem>.Absent("the window is still listed (it may be asking to save)")
                    : Evidence<EvidenceItem>.Unknown(gone.Reason ?? "the window listing was incomplete");
            }
            else
            {
                var now = await read(cancellationToken).ConfigureAwait(false);
                if (now.IsAbsent && now.Reason == "gone")
                    return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [new("element", "gone after the action")]);
                last = now.IsKnown ? Evaluate(rule, before, now.Value!, request.Value) : Evidence<EvidenceItem>.Unknown(now.Reason ?? "element unreadable");
            }
            if (last.IsKnown) return new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, route, [last.Value!]);
            if (Over(until, tries) || deadline.Expired) break;
            await Task.Delay(Pause(tries++), cancellationToken).ConfigureAwait(false);
        }
        return last.IsAbsent
            ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, route, [new("readback", last.Reason ?? "unchanged")],
                Hint: "The readable state did not change; observe before retrying.")
            : Unverifiable(route, $"The effect could not be read back ({last.Reason}); observe before retrying.") with { Evidence = [new("readback", last.Reason ?? "unreadable")] };
    }

    /// <summary>"a,b" as two invariant numbers (window positions and sizes).</summary>
    public static bool TryPair(string? text, out double a, out double b)
    {
        a = b = 0;
        var parts = text?.Split(',');
        return parts is { Length: 2 }
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out a)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out b);
    }

    private static Evidence<EvidenceItem> Proven(string kind, string detail) => Evidence<EvidenceItem>.Known(new EvidenceItem(kind, detail));

    private static Outcome Unverifiable(string route, string hint) =>
        new(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: hint);
}
