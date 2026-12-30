using HPD.Agent.Sandbox;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// The helper ends and a new one takes its place: every ref the model held still names the same live element, and an
/// element seen again gets the ref it had. Null when it all holds.
/// </summary>
internal static class RestartCheck
{
    public static async Task<string?> RunAsync(ComputerDesktops desktops, ISandboxSession sandbox, ComputerBindingOptions options, int pid)
    {
        static Deadline D() => Deadline.After(TimeSpan.FromSeconds(15));
        var first = await desktops.GetSessionAsync(sandbox, options);
        var window = (await first.Desktop.Accessibility!.ListWindowsAsync(D())).Windows.First(w => w.ProcessId == pid).Id;
        var w1 = first.Refs.Window(window);
        var held = (await first.Desktop.Accessibility.ReadTreeAsync(window, new TreeQuery(), D())).Nodes
            .Select(n => (Ref: first.Refs.Element(n.Identity), n.Identity.NativeId)).ToList();
        if (held.Count < 10) return $"restart: only {held.Count} elements before it";

        await first.Desktop.DisposeAsync(); // the helper's process ends
        var second = await desktops.GetSessionAsync(sandbox, options);
        if (ReferenceEquals(first.Desktop, second.Desktop)) return "restart: the ended helper was handed out again";
        if (!second.Refs.TryWindow(w1, out var again) || again != window) return $"restart: {w1} no longer names the window";
        foreach (var (reference, native) in held)
        {
            if (second.Refs.LookUp(reference, out var identity) != RefLookup.Found || identity.NativeId != native) return $"restart: {reference} no longer names {native}";
            var live = await second.Desktop.Accessibility!.ResolveAsync(identity, D());
            if (!live.IsKnown || live.Value!.Identity.NativeId != native) return $"restart: {reference} ({native}) resolves to {(live.IsKnown ? live.Value!.Identity.NativeId : live.Reason)}";
        }
        var known = held.ToDictionary(h => h.NativeId, h => h.Ref);
        foreach (var n in (await second.Desktop.Accessibility!.ReadTreeAsync(window, new TreeQuery(), D())).Nodes)
            if (known.TryGetValue(n.Identity.NativeId, out var had) && second.Refs.Element(n.Identity) != had) return $"restart: {had} was given another ref";
        Console.WriteLine($"  ok   restart: {held.Count} refs still name the same elements through a new helper");
        return null;
    }
}
