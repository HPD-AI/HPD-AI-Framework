using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>What a walk leaves unread, and how the states and interfaces it reads are told apart.</summary>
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

    [Theory]
    [InlineData(27, 0, true)] // in a table at 635,678 of 663 by 168, from the table's corner
    [InlineData(662, 678, false)] // the same cell, from the screen's
    [InlineData(662, 560, false)] // scrolled out above it
    [InlineData(662, 900, false)] // and below it
    [InlineData(640, 0, false)] // from its corner it would not fit in it either
    public void A_place_from_the_parents_corner_is_told_from_one_on_the_screen(double x, double y, bool from) =>
        AtspiPlaces.FromCorner(new Rect(x, y, 64, 17), new Rect(635, 678, 663, 168)).Should().Be(from);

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
