using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// The census (TreeDistillation.Proposal.md section 6): every captured real-app window replayed through Observe tree, raw
/// and distilled. The size table goes to the test log; the invariants hold on every capture: what holds a state is shown
/// or sits inside an omission, distillation never adds ambiguity, and every omission's next read runs.
/// </summary>
public sealed class TreeCensusTests(ITestOutputHelper output)
{
    private static IEnumerable<string> Files() =>
        Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Trees"), "*.tree.json").Order(StringComparer.Ordinal).Select(f => Path.GetFileName(f)!);

    public static TheoryData<string> Captures()
    {
        var data = new TheoryData<string>();
        foreach (var f in Files()) data.Add(f);
        return data;
    }

    private static async Task<(ObserveState State, CaptureBackend Desk, string Window)> OpenAsync(string file)
    {
        var (header, tree) = TreeCapture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Trees", file));
        var desk = new CaptureBackend(tree, header.Platform);
        var state = new ObserveState();
        await ComputerObserver.RunAsync(desk, state, new ObserveWindows(), new ObserveOptions(TimeSpan.FromSeconds(30)), default);
        return (state, desk, state.Refs.Window(tree.Window));
    }

    private static readonly ObserveOptions Unbudgeted = new(TimeSpan.FromSeconds(30), OutlineMaxChars: int.MaxValue);
    private static readonly ObserveOptions Default = new(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task Size_table()
    {
        output.WriteLine($"{"capture",-34} {"walked",7} {"raw lines",9} {"raw chars",9} | {"lines",6} {"chars",6} {"folded",6} {"omitted",7} {"trimmed",7} {"saved",5}");
        foreach (var file in Files())
        {
            // Separate sessions: a raw read gives the model every ref, and a run keeps what the model was given lately.
            var (rawState, rawDesk, rw) = await OpenAsync(file);
            var raw = (await ComputerObserver.RunAsync(rawDesk, rawState, new ObserveTree(rw, Fold: false), Unbudgeted, default)).Tree!;
            var (state, desk, w) = await OpenAsync(file);
            var distilled = (await ComputerObserver.RunAsync(desk, state, new ObserveTree(w), Default, default)).Tree!;
            // HPD_CENSUS_DUMP=<dir> writes each distilled outline there, to read what a model would see.
            if (System.Environment.GetEnvironmentVariable("HPD_CENSUS_DUMP") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                await File.WriteAllTextAsync(Path.Combine(dump, file.Replace(".tree.json", ".outline.txt", StringComparison.Ordinal)), distilled.Outline);
            }
            output.WriteLine($"{file,-34} {raw.Walked,7} {raw.Shown,9} {raw.Outline.Length,9} | {distilled.Shown,6} {distilled.Outline.Length,6} {distilled.Folded,6} {distilled.Omitted,7} " +
                             $"{(distilled.Truncated ? "yes" : "no"),7} {100 - 100 * distilled.Outline.Length / Math.Max(1, raw.Outline.Length),4}%");
        }
    }

    /// <summary>What tells a browser is the page in its window, not its name: of the captured apps only the browsers have one.</summary>
    [Theory]
    [MemberData(nameof(Captures))]
    public void Only_a_window_with_a_web_page_keeps_its_fields_from_an_end_of_edit_key(string file)
    {
        var nodes = TreeCapture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Trees", file)).Tree.Nodes.Select(Today).ToList();
        var browser = file.Contains("chromium", StringComparison.Ordinal) || file.Contains("gecko", StringComparison.Ordinal) || file.Contains("webkit", StringComparison.Ordinal);
        Commits.ByWebPage(nodes, 0).Should().Be(browser);

        // The Windows captures are older than the rule for their page: the role is told again from the facts saved with it.
        static ObservedNode Today(ObservedNode n)
        {
            if (n.NativeRole != "Document") return n;
            var facts = new FakeFacts(n.NativeRole).With([.. n.NativeDetail["patterns"]]);
            foreach (var (name, read) in n.NativeDetail)
                if (name.StartsWith("property.", StringComparison.Ordinal) && read[0] == "known") facts.WithValue(name["property.".Length..], read[1]);
            return n with { Role = RoleResolver.Resolve(AccessibilityPlatform.Uia, facts) };
        }
    }

    [Theory]
    [MemberData(nameof(Captures))]
    public async Task What_holds_a_state_is_shown_or_inside_an_omission(string file)
    {
        var (state, desk, w) = await OpenAsync(file);
        var tree = (await ComputerObserver.RunAsync(desk, state, new ObserveTree(w), Default, default)).Tree!;
        var shown = tree.Elements.Select(e => e.Ref).ToHashSet();
        var nodes = desk.Tree.Nodes;
        var omittedUnder = tree.Omissions.Select(o => o.At).ToHashSet();
        foreach (var n in nodes.Where(n => n.States.Present.Any(TreeShape.OwnState)))
        {
            var reference = state.Refs.Preview(n.Identity);
            if (shown.Contains(reference)) continue;
            // Not shown: some shown ancestor carries an omission that stands for it (a run, a trim, a closed menu, a depth cut).
            var covered = false;
            for (var p = n.Parent; p is { } k && !covered; p = nodes[k].Parent)
                covered = omittedUnder.Contains(state.Refs.Preview(nodes[k].Identity));
            covered.Should().BeTrue($"{RoleInfo.Token(n.Role.Role)} \"{n.Name.ValueOr("")}\" [{string.Join(",", n.States.Present)}] is neither shown nor inside an omission");
        }
    }

    [Theory]
    [MemberData(nameof(Captures))]
    public async Task Distillation_never_adds_ambiguity(string file)
    {
        var (rawState, rawDesk, rw) = await OpenAsync(file);
        var raw = (await ComputerObserver.RunAsync(rawDesk, rawState, new ObserveTree(rw, Fold: false), Unbudgeted, default)).Tree!;
        var (state, desk, w) = await OpenAsync(file);
        var distilled = (await ComputerObserver.RunAsync(desk, state, new ObserveTree(w), Unbudgeted, default)).Tree!;
        // Two shown targets are ambiguous when role, name and the names of their shown ancestors all match: nothing in the
        // outline tells them apart. Folding drops only unnamed wrappers, so it may not add any.
        static int Ambiguous(TreeView t)
        {
            var byRef = t.Elements.ToDictionary(e => e.Ref);
            string Path(ElementView e)
            {
                var names = new List<string>();
                for (var p = e.Parent; p is not null && byRef.TryGetValue(p, out var pe); p = pe.Parent)
                    if (pe.Name is { } n) names.Add(n);
                return string.Join(" < ", names);
            }
            return t.Elements.Where(e => e.Name is not null).GroupBy(e => (e.Role, e.Name, Path(e))).Where(g => g.Count() > 1).Sum(g => g.Count());
        }
        Ambiguous(distilled).Should().BeLessThanOrEqualTo(Ambiguous(raw), "a fold or summary must not make same-named targets harder to tell apart");
    }

    [Theory]
    [MemberData(nameof(Captures))]
    public async Task Every_omission_names_a_read_that_runs(string file)
    {
        var (state, desk, w) = await OpenAsync(file);
        var tree = (await ComputerObserver.RunAsync(desk, state, new ObserveTree(w), Default, default)).Tree!;
        foreach (var o in tree.Omissions)
        {
            o.Next.Should().NotBeNull();
            if (o.Next is ObserveTable) continue; // a capture holds no table cells
            var next = await ComputerObserver.RunAsync(desk, state, o.Next, Default, default);
            next.Ok.Should().BeTrue($"{o.Kind} at {o.At}: {next.Error?.Message}");
        }
    }

    [Theory]
    [MemberData(nameof(Captures))]
    public async Task Reading_again_with_nothing_done_or_with_folding_flipped_changes_nothing(string file)
    {
        var (state, desk, w) = await OpenAsync(file);
        await ComputerObserver.RunAsync(desk, state, new ObserveTree(w), Default, default);
        var again = (await ComputerObserver.RunAsync(desk, state, new ObserveTree(w, Changes: true), Default, default)).Tree!.Changes!;
        var flipped = (await ComputerObserver.RunAsync(desk, state, new ObserveTree(w, Changes: true, Fold: false), Default, default)).Tree!.Changes!;
        foreach (var c in new[] { again, flipped })
        {
            c.Baseline.Should().Be("used");
            (c.Added.Count + c.Changed.Count + c.Removed.Count).Should().Be(0, "a spurious change would send a model chasing nothing");
        }
    }

    /// <summary>
    /// The outline a model sees is an interface: each capture's default read is pinned. A change to it is a deliberate
    /// golden update (HPD_UPDATE_GOLDENS=1 rewrites them into the source tree), reviewed with the rule change behind it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Captures))]
    public async Task The_default_outline_matches_its_golden(string file)
    {
        var (state, desk, w) = await OpenAsync(file);
        var outline = (await ComputerObserver.RunAsync(desk, state, new ObserveTree(w), Default, default)).Tree!.Outline;
        var name = file.Replace(".tree.json", ".outline.golden.txt", StringComparison.Ordinal);
        if (System.Environment.GetEnvironmentVariable("HPD_UPDATE_GOLDENS") == "1")
        {
            var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "Trees", name));
            await File.WriteAllTextAsync(source, outline);
            return;
        }
        var golden = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Trees", name);
        File.Exists(golden).Should().BeTrue($"{name} is missing: run the tests once with HPD_UPDATE_GOLDENS=1 and review it");
        outline.Should().Be(await File.ReadAllTextAsync(golden), "the outline changed: if the rule change is intended, update the golden and review the diff");
    }

    /// <summary>The defaults' decision rule (proposal section 6): a default read of 90% of the captured windows needs no budget trim.</summary>
    [Fact]
    public async Task The_character_budget_leaves_nine_in_ten_captured_windows_untrimmed()
    {
        var files = Files().ToList();
        var trimmed = 0;
        foreach (var file in files)
        {
            var (state, desk, w) = await OpenAsync(file);
            if ((await ComputerObserver.RunAsync(desk, state, new ObserveTree(w), Default, default)).Tree!.Truncated) trimmed++;
        }
        (files.Count - trimmed).Should().BeGreaterThanOrEqualTo((int)Math.Ceiling(files.Count * 0.9), $"{trimmed} of {files.Count} default reads needed the budget");
    }

    [Theory]
    [MemberData(nameof(Captures))]
    public async Task The_default_read_fits_its_budget_and_rows_match_lines(string file)
    {
        var (state, desk, w) = await OpenAsync(file);
        var tree = (await ComputerObserver.RunAsync(desk, state, new ObserveTree(w), Default, default)).Tree!;
        tree.Elements.Should().HaveCount(tree.Shown);
        tree.Outline.Split('\n').Count(l => l.TrimStart().StartsWith('e')).Should().Be(tree.Shown);
        tree.Elements.Select(e => e.Ref).Should().OnlyHaveUniqueItems();
    }
}
