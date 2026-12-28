using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Dropdowns whose own element is hidden behind a button drawn in its place (physical-vocabulary.yaml <c>act.choices</c>):
/// the hidden one has the name and nothing else, the button opens the list and has no name, and what is chosen shows only in
/// the field beside it, or nowhere until the list is open.
/// </summary>
internal static class StandIns
{
    /// <param name="Button">The button that opens the list.</param>
    /// <param name="Dropdown">The hidden dropdown it stands for.</param>
    /// <param name="Field">The field beside the button that shows the choice; null when nothing does.</param>
    public sealed record StandIn(ObservedNode Button, ObservedNode Dropdown, ObservedNode? Field);

    /// <summary>The stand-ins of a tree: a hidden dropdown with exactly one button beside it that is not hidden.</summary>
    public static IReadOnlyList<StandIn> Of(IReadOnlyList<ObservedNode> nodes)
    {
        List<StandIn>? found = null;
        foreach (var dropdown in nodes)
        {
            if (dropdown.Role.Role != Role.ComboBox || dropdown.Parent is not { } parent || !Hidden(dropdown)) continue;
            var beside = nodes.Where(n => n.Parent == parent && !Hidden(n)).ToList();
            if (beside.Where(n => n.Role.Role == Role.Button).ToList() is not [var button]) continue;
            (found ??= []).Add(new(button, dropdown, beside.FirstOrDefault(n => n.Role.Role == Role.TextBox)));
        }
        return found ?? [];
    }

    /// <summary>The stand-in an element belongs to, whichever of its parts it is; null for any other element.</summary>
    public static async Task<StandIn?> ForAsync(IAccessibilityBackend a11y, ObservedNode node, Deadline deadline, CancellationToken ct)
    {
        if (node.Role.Role is not (Role.Button or Role.TextBox) && !(node.Role.Role == Role.ComboBox && Hidden(node))) return null;
        var tree = await a11y.ReadTreeAsync(node.Identity.Window, new TreeQuery(), deadline, ct).ConfigureAwait(false);
        return Of(tree.Nodes).FirstOrDefault(s => new[] { s.Button, s.Dropdown, s.Field }.Any(p => p?.Identity.Key == node.Identity.Key));
    }

    private static bool Hidden(ObservedNode n) => n.States.Present.Contains(State.Hidden);
}
