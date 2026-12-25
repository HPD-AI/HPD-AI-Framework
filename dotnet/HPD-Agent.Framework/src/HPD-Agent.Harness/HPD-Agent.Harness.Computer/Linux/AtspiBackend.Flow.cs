using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

// A document's text past what is on the screen (accessibility-vocabulary.yaml text.flow).
public sealed partial class AtspiBackend
{
    /// <summary>
    /// The tree of a document that hands out only what is on the screen, with the whole text in it: from any part on the
    /// screen the links go back to the first one, then on to the last. Parts the links leave out (a header) come after them.
    /// </summary>
    private async Task<ObservedTree> FlowAsync(ObservedTree seen, TreeQuery query, Deadline d, CancellationToken ct)
    {
        if (seen.Nodes.Count == 0 || !TrySplit(seen.Nodes[0].Identity.NativeId, out var bus, out var path)) return seen;
        var states = (await AtspiCall.Run(new Accessible(_a11y, bus, path).GetStateAsync, d, ct).ConfigureAwait(false)).Map(AtspiStates.Of);
        if (states.IsKnown && !states.Value.Contains("MANAGES_DESCENDANTS")) return seen; // it handed out all it has

        var shown = seen.Nodes.Skip(1).Where(n => TextFlowRules.Roles.Contains(n.Role.Role)).ToList();
        (string Bus, ObjectPath Path)? from = null;
        foreach (var n in shown)
            if (TrySplit(n.Identity.NativeId, out var b, out var p)
                && (await LinkedAsync(b, p, TextFlowRules.AtspiOn, d, ct).ConfigureAwait(false) ?? await LinkedAsync(b, p, TextFlowRules.AtspiBack, d, ct).ConfigureAwait(false)) is not null)
            {
                from = (b, p);
                break;
            }
        if (from is not { } start) return seen with { Complete = false, IncompleteReason = seen.IncompleteReason ?? "the app gives only what is in view" };

        var met = new HashSet<string>(StringComparer.Ordinal) { $"{start.Bus}|{start.Path}" };
        var parts = new LinkedList<(string Bus, ObjectPath Path)>([start]);
        string? cut = null;
        foreach (var relation in (string[])[TextFlowRules.AtspiBack, TextFlowRules.AtspiOn])
            for (var at = start; await LinkedAsync(at.Bus, at.Path, relation, d, ct).ConfigureAwait(false) is { } next && met.Add($"{next.Bus}|{next.Path}"); at = next)
            {
                if (parts.Count >= TextFlowRules.MaxParts) { cut = "max_nodes"; break; }
                if (d.Expired) { cut = "deadline"; break; }
                if (relation == TextFlowRules.AtspiBack) parts.AddFirst(next); else parts.AddLast(next);
            }

        var nodes = new List<ObservedNode>(parts.Count + 1) { seen.Nodes[0] };
        var number = 0;
        foreach (var some in parts.Chunk(InFlight))
        {
            var read = await Task.WhenAll(some.Select(p => VisitAsync(new Visit(p.Bus, p.Path, 0, 1, null, seen.Nodes[0].Role.Role, $"flow.{number++}"), seen.Window, query, null, null, d, ct))).ConfigureAwait(false);
            foreach (var (_, node) in read)
                if (node is not null) nodes.Add(node with { Index = nodes.Count });
        }
        foreach (var n in shown.Where(n => !met.Contains(n.Identity.NativeId))) nodes.Add(n with { Index = nodes.Count, Parent = 0, Depth = 1 });
        return new ObservedTree(seen.Window, nodes, cut is null, cut);
    }

    /// <summary>The first element this one has the relation to.</summary>
    private async Task<(string Bus, ObjectPath Path)?> LinkedAsync(string bus, ObjectPath path, string relation, Deadline d, CancellationToken ct)
    {
        var set = await AtspiCall.Run(new Accessible(_a11y, bus, path).GetRelationSetAsync, d, ct).ConfigureAwait(false);
        if (!set.IsKnown) return null;
        var number = AtspiNumbers.Relation(relation);
        foreach (var (kind, targets) in set.Value!)
            if (kind == number && targets.Length > 0 && !IsNull(targets[0])) return (targets[0].Item1, targets[0].Item2);
        return null;
    }
}
