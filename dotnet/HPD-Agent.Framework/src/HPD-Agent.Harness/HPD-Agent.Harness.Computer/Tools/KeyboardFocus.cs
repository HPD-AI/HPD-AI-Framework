using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>Whether what is typed into a window lands in one of its elements.</summary>
internal static class KeyboardFocus
{
    /// <summary>
    /// Whether the element, or something in it, is shown to have its window's keyboard. This holds for a window behind others
    /// too, whose keyboard is not the desktop's.
    /// </summary>
    public static async Task<bool> ProvenAsync(IAccessibilityBackend a11y, IInputBackend? input, ElementIdentity id, Deadline deadline)
    {
        if (input is null) return false;
        var reaches = await input.ReachesAsync(id, deadline, CancellationToken.None).ConfigureAwait(false);
        if (reaches.IsKnown) return reaches.Value;
        return (await a11y.ReadTreeAsync(id.Window, new TreeQuery(Root: id), deadline, CancellationToken.None).ConfigureAwait(false))
            .Nodes.Any(n => n.States.Present.Contains(State.Focused));
    }

    /// <summary>Whether <paramref name="inner"/> is under <paramref name="outer"/>. False when it cannot be shown.</summary>
    public static async Task<bool> HoldsAsync(IAccessibilityBackend a11y, ElementIdentity outer, ElementIdentity inner, Deadline deadline) =>
        outer.Window == inner.Window
        && (await a11y.ReadTreeAsync(outer.Window, new TreeQuery(Root: outer), deadline, CancellationToken.None).ConfigureAwait(false)).Nodes.Any(n => n.Identity.Key == inner.Key);
}
