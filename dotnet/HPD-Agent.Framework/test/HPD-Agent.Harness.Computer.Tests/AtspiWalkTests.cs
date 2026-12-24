using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>What a walk leaves unread, and what it takes from an app's one answer about everything it has.</summary>
public sealed class AtspiWalkTests
{
    public static TheoryData<string> Captures() => [.. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Trees"), "*.tree.json").Select(f => Path.GetFileName(f)!)];

    /// <summary>The model is shown the same outline with only the actions a walk reads as with every action.</summary>
    [Theory]
    [MemberData(nameof(Captures))]
    public async Task Actions_a_walk_leaves_unread_change_nothing_shown(string file)
    {
        var (header, tree) = TreeCapture.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Trees", file));
        var key = ProjectionRules.Ubiquitous(header.Platform).Detail;
        var around = new TreeShape.Around[tree.Nodes.Count];
        var lean = tree.Nodes.Select((n, i) =>
        {
            var up = n.Parent is { } p ? around[p] : null;
            around[i] = new(up, n.Role.Role, n.Name.ValueOr(null));
            return TreeShape.AsksActions(n.Role.Role, n.Name, n.Description, up)
                ? n with { NativeDetail = n.NativeDetail.Where(d => d.Key == key).ToDictionary(d => d.Key, d => d.Value) }
                : n with { NativeDetail = new Dictionary<string, IReadOnlyList<string>>() };
        }).ToList();
        (await OutlineAsync(tree with { Nodes = lean }, header.Platform)).Should().Be(await OutlineAsync(tree, header.Platform));
    }

    private static async Task<string> OutlineAsync(ObservedTree tree, AccessibilityPlatform platform)
    {
        var (state, desk) = (new ObserveState(), new CaptureBackend(tree, platform));
        var options = new ObserveOptions(TimeSpan.FromSeconds(30), OutlineMaxChars: int.MaxValue);
        await ComputerObserver.RunAsync(desk, state, new ObserveWindows(), options, default);
        return (await ComputerObserver.RunAsync(desk, state, new ObserveTree(state.Refs.Window(tree.Window)), options, default)).Tree!.Outline;
    }

    private static string?[]? ChildrenOf(int count, params (string Path, string Parent, int Index)[] children)
    {
        AtspiItem Item(string path, string parent, int index, int n) => new(path, parent, index, n, default, "", 0, "", default);
        var all = children.Select(c => Item(c.Path, c.Parent, c.Index, 0)).Append(Item("/top", "", -1, count)).ToDictionary(i => i.Path);
        foreach (var item in all.Values) item.ClaimIn(all);
        return all["/top"].Children;
    }

    [Fact]
    public void Children_are_known_only_when_every_place_is_held_by_one_entry()
    {
        ChildrenOf(2, ("/b", "/top", 1), ("/a", "/top", 0)).Should().Equal("/a", "/b");
        ChildrenOf(0).Should().BeEmpty();
        ChildrenOf(3, ("/a", "/top", 0), ("/b", "/top", 1)).Should().BeNull("one is missing");
        ChildrenOf(2, ("/a", "/top", 0), ("/b", "/top", 0)).Should().BeNull("two claim one place");
        ChildrenOf(2, ("/a", "/top", 0), ("/b", "/top", -1)).Should().BeNull("one has no place");
        ChildrenOf(1, ("/a", "/top", 0), ("/b", "/top", 7)).Should().BeNull("there are more than it says");
        ChildrenOf(-1, ("/a", "/top", 0)).Should().BeNull("the toolkit does not say how many");
    }

    [Fact]
    public void States_and_interfaces_answer_by_name()
    {
        var states = AtspiStates.Of([1u << 1, 1u << 0]);
        states.Names.Should().HaveCount(2);
        states.Names.Should().OnlyContain(n => states.Contains(n));
        states.Contains("no such state").Should().BeFalse();
        var interfaces = AtspiInterfaces.Of(["org.a11y.atspi.Text", "org.a11y.atspi.Accessible", "org.example.Other"]);
        interfaces.Names.Should().Equal("Accessible", "Text");
        default(AtspiInterfaces).With("org.a11y.atspi.Accessible"u8).With("org.a11y.atspi.Text"u8).Should().Be(interfaces);
    }
}
