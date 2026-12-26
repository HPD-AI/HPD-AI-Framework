using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// Runs the generated composite actions (check, uncheck) the same way on every OS. When the element is
/// already in the asked-for state, nothing is sent. Otherwise the steps run in order, each verified as
/// "on" flipping (<see cref="Readback.OnStates"/>); the next step runs only when the previous one was
/// refused as not applicable or read back unchanged. A radio button uses its own steps, or is refused.
/// </summary>
internal static class CompositeAction
{
    private static readonly HashSet<Role> CanBeOn = [.. Enum.GetValues<AccessibilityPlatform>().SelectMany(p => NativeStateRules.For(p)).Where(r => Readback.OnStates.Contains(r.State)).SelectMany(r => r.AppliesTo)];

    /// <param name="perform">Performs one plain step and verifies it with the given read-back rule.</param>
    public static async Task<Outcome> RunAsync(
        CompositeRule rule,
        Role role,
        StateResolution states,
        string route,
        Func<AccessibleActionRequest, ReadbackRule, CancellationToken, Task<Outcome>> perform,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(perform);
        // What is never on is not "already off".
        if (!rule.WantOn && !CanBeOn.Contains(role))
            return Outcome.Refused(RefusalCode.ActionUnsupported, route, $"A {RoleInfo.Token(role)} is nothing that is checked.");
        if (Readback.IsOn(states, Readback.OnStates) is { } now && now == rule.WantOn)
            return new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, route, [new("state_readback", rule.WantOn ? "already checked" : "already unchecked")]);

        var steps = role == Role.Radio ? rule.RadioSteps : rule.Steps;
        if (steps is null)
            return Outcome.Refused(RefusalCode.ActionUnsupported, route, "A radio button is unchecked by checking another one.");

        // "On" flipping from the state read above proves the asked-for state.
        var verify = new ReadbackRule(rule.Action, ReadbackProof.StateFlips, Readback.OnStates, SecureUnverifiable: false, Note: null);
        var tried = new List<string>();
        Outcome? last = null;
        foreach (var step in steps)
        {
            var outcome = await perform(new AccessibleActionRequest(step), verify, cancellationToken).ConfigureAwait(false);
            tried.Add(outcome.Route);
            last = outcome;
            var notApplicable = outcome.Effect == ActionEffect.Refused && outcome.Refusal == RefusalCode.ActionUnsupported;
            if (notApplicable || outcome.Effect == ActionEffect.SuspectedNoop) continue;
            break;
        }
        return (last ?? Outcome.Refused(RefusalCode.ActionUnsupported, route)) with { Route = route + "/" + string.Join("+", tried) };
    }
}
