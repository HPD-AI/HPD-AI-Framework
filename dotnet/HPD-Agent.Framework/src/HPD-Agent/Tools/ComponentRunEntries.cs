namespace HPD.Agent;

/// <summary>
/// Layers the run entries a harness or a middleware receives, wherever runs are stacked (a run over a run, a sub-agent's shared and
/// exact configuration, descendant defaults, a workflow's step over its workflow). Two entries for the same component are combined by the
/// component's own settings rules, so a later entry changes only the members it sets and a reset it carries clears what came before.
/// Nothing here names a component: each is found by the identity its entry carries, in the generated registry.
/// </summary>
/// <remarks>
/// An entry whose component the registry does not know, or names ambiguously, is kept as it is, beside the other. The agent that
/// finally captures the run knows its own components and refuses what it cannot place, with the path of the entry.
/// </remarks>
internal static class ComponentRunEntries
{
    /// <summary>Appends <paramref name="higher"/> to <paramref name="lower"/>, combining entries that name the same harness.</summary>
    internal static List<HarnessRunOverride> Compose(IEnumerable<HarnessRunOverride> lower, IEnumerable<HarnessRunOverride> higher) =>
        Compose(lower, higher, HarnessContract, static value => value.Capture());

    /// <summary>Appends <paramref name="higher"/> to <paramref name="lower"/>, combining entries that name the same middleware.</summary>
    internal static List<MiddlewareRunOverride> Compose(IEnumerable<MiddlewareRunOverride> lower, IEnumerable<MiddlewareRunOverride> higher) =>
        Compose(lower, higher, MiddlewareContract, static value => value.Capture());

    private static List<T> Compose<T>(IEnumerable<T> lower, IEnumerable<T> higher, Func<string, ConfigContract?> contractFor, Func<T, T> capture)
        where T : RunOverride, new()
    {
        var result = lower.Select(capture).ToList();
        foreach (var entry in higher)
        {
            var index = result.FindIndex(existing => string.Equals(existing.Name, entry.Name, StringComparison.Ordinal));
            var contract = index < 0 ? null : contractFor(entry.Name);
            if (contract is null)
            {
                result.Add(capture(entry));
                continue;
            }
            result[index] = Combine(contract, result[index], entry);
        }
        return result;
    }

    private static T Combine<T>(ConfigContract contract, T lower, T higher) where T : RunOverride, new()
    {
        // The paths only name the entries in an error; the agent that captures the run reports the final ones.
        var low = contract.ReadPatch(lower.Config, lower.Resets, lower.Name + ".config", lower.Name + ".resets");
        var high = contract.ReadPatch(higher.Config, higher.Resets, higher.Name + ".config", higher.Name + ".resets");
        var (config, resets) = contract.WritePatch(contract.Compose(low, high, higher.Name + ".config", higher.Name + ".resets"));
        return new T { Name = lower.Name, Config = config, Resets = resets, SourceLocations = higher.SourceLocations ?? lower.SourceLocations };
    }

    private static ConfigContract? HarnessContract(string name)
    {
        var matches = AgentGeneratedRegistry.Snapshot().ToolHarnesses
            .Where(factory => factory.ActivationIdentity == name || factory.Name == name).ToArray();
        return matches.Length == 1 ? ComposedHarnessConfigurationContract.For(matches[0]) : null;
    }

    private static ConfigContract? MiddlewareContract(string name)
    {
        var matches = AgentGeneratedRegistry.Snapshot().Middlewares.Where(factory => factory.Config?.Identity == name).ToArray();
        return matches.Length == 1 ? matches[0].Config!.Contract : null;
    }
}
