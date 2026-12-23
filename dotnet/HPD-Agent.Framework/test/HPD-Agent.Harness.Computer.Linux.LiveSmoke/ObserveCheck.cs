using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// The Observe tool's own code over the helper, against the fixture: the window gets a ref, its tree is an outline of
/// refs that names the fixture's button, find returns it, and a live read resolves it again. Null when it all holds.
/// </summary>
internal static class ObserveCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y)
    {
        var refs = new ObserveState();
        var options = new ObserveOptions(TimeSpan.FromSeconds(15));
        // The fixture is a service of the unit: its window may not be up yet when the helper answers.
        ObserveResult windows;
        WindowView? window;
        var until = DateTime.UtcNow.AddSeconds(30);
        do
        {
            windows = await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), options, default);
            window = windows.Windows?.FirstOrDefault(w => w.Title == FixtureSpec.WindowTitle);
            if (window is null) await Task.Delay(250);
        } while (window is null && DateTime.UtcNow < until);
        if (window is null) return $"observe windows: no '{FixtureSpec.WindowTitle}' ({windows.Error?.Message ?? string.Join(", ", windows.Windows?.Select(w => w.Title) ?? [])})";
        Console.WriteLine($"  ok   observe windows: {window.Ref} \"{window.Title}\"");

        var tree = await ComputerObserver.RunAsync(a11y, refs, new ObserveTree(window.Ref), options, default);
        if (tree.Tree is not { } t || !t.Outline.Contains("button \"Fixture button\"", StringComparison.Ordinal))
            return $"observe tree: the outline does not name the fixture button ({tree.Error?.Message ?? tree.Tree?.Outline[..Math.Min(400, tree.Tree.Outline.Length)]})";
        Console.WriteLine($"  ok   observe tree: walked {t.Walked}, shown {t.Shown}, folded {t.Folded}, omitted {t.Omitted}, complete {t.Complete}");

        var find = await ComputerObserver.RunAsync(a11y, refs, new ObserveFind(window.Ref, Role: "button", Name: "Fixture button"), options, default);
        if (find.Matches is not [var button, ..]) return $"observe find: no match ({find.Error?.Message})";
        if (!t.Elements.Any(e => e.Ref == button.Ref)) return $"observe find: {button.Ref} is not the ref the tree gave the button";
        Console.WriteLine($"  ok   observe find: {button.Ref} (same ref as the tree), {find.Total} match(es)");

        var read = await ComputerObserver.RunAsync(a11y, refs, new ObserveRead([button.Ref], ["name"]), options, default);
        if (read.Read is not [{ Properties: [{ Kind: "known", Value: "Fixture button" }] }]) return $"observe read: {read.Error?.Message ?? string.Join(", ", read.Read?.FirstOrDefault()?.Properties?.Select(p => $"{p.Name}={p.Kind}:{p.Value}") ?? [])}";
        Console.WriteLine($"  ok   observe read: {button.Ref} resolved live, name known");

        var narrowed = await ComputerObserver.RunAsync(a11y, refs, new ObserveTree(window.Ref, Query: "Fixture button"), options, default);
        if (narrowed.Tree is not { } n || !n.Elements.Any(e => e.Ref == button.Ref) || n.Shown >= t.Shown)
            return $"observe tree query: expected a smaller tree with {button.Ref} ({narrowed.Error?.Message ?? $"{narrowed.Tree?.Shown} of {t.Shown}"})";
        Console.WriteLine($"  ok   observe tree query: {n.Shown} elements (of {t.Shown}), {button.Ref} with its ancestors");

        var changes = await ComputerObserver.RunAsync(a11y, refs, new ObserveTree(window.Ref, Changes: true), options, default);
        if (changes.Tree?.Changes is not { Baseline: "used" } c) return $"observe tree changes: no baseline used ({changes.Error?.Message ?? changes.Tree?.Changes?.Baseline})";
        Console.WriteLine($"  ok   observe tree changes: {c.Added.Count} added, {c.Changed.Count} changed, {c.Removed.Count} removed (removals: {c.Removals}), {changes.Tree.Outline.Length} chars");
        return null;
    }
}
