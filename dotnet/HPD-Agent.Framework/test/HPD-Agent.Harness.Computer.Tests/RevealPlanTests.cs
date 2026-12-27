using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Scrolling on macOS: which part of a region without a scroll bar is brought into view.</summary>
public sealed class RevealPlanTests
{
    private static readonly Rect View = new(10, 100, 200, 120);

    /// <summary>Rows of 30, scrolled down by <paramref name="scrolled"/>; out of view they keep their place or lie flat at the edge.</summary>
    private static List<Rect> Rows(double scrolled, bool flat) => Enumerable.Range(0, 60).Select(i =>
    {
        var y = View.Y - scrolled + i * 30;
        if (flat && y >= View.Y + View.Height) return new Rect(10, View.Y + View.Height - 1, 200, 1);
        if (flat && y + 30 <= View.Y) return new Rect(10, View.Y, 200, 1);
        return new Rect(10, y, 200, 30);
    }).ToList();

    [Theory]
    [InlineData(0, "down", false, 7)]     // rows 0-3 in view: row 7 ends 120 below, the nearest to 108
    [InlineData(300, "down", false, 17)]
    [InlineData(300, "up", false, 6)]     // row 6 starts 120 above
    [InlineData(0, "down", true, 5)]      // the second row below, brought to the middle
    [InlineData(300, "up", true, 8)]
    public void A_part_about_a_page_away_is_picked(double scrolled, string direction, bool flat, int row) =>
        RevealPlan.Pick(View, direction, Rows(scrolled, flat)).Should().Be(row);

    [Fact]
    public void Rows_flattened_to_two_points_are_still_out_of_view()
    {
        var rows = Rows(0, true).ConvertAll(r => r.Height == 1 ? r with { Y = r.Y - 1, Height = 2 } : r);
        RevealPlan.Pick(View, "down", rows).Should().Be(5);
    }

    [Theory]
    [InlineData(0, "up", false)]
    [InlineData(0, "up", true)]
    [InlineData(1680, "down", false)]
    [InlineData(1680, "down", true)]
    [InlineData(0, "right", false)]
    public void At_the_end_there_is_none(double scrolled, string direction, bool flat) =>
        RevealPlan.Pick(View, direction, Rows(scrolled, flat)).Should().BeNull();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Where_it_stands_changes_with_every_scroll(bool flat)
    {
        var stands = new[] { 0d, 1, 30, 300, 301 }.Select(s => RevealPlan.Position(View, Rows(s, flat))).ToList();
        stands.Should().OnlyHaveUniqueItems().And.NotContainNulls();
        RevealPlan.Position(View, []).Should().BeNull();
    }

    [Fact]
    public void The_scroll_bar_goes_the_way_that_was_asked()
    {
        var bar = NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.Scroll && r.Platform == AccessibilityPlatform.Ax).Steps.Single(s => s.Mechanism == "action" && s.Child is not null);
        bar.Arguments.Should().BeEquivalentTo("up=AXDecrement", "down=AXIncrement", "left=AXDecrement", "right=AXIncrement");
    }

    [Fact]
    public void A_browser_engine_is_known_by_the_renderer_it_carries()
    {
        var root = Directory.CreateTempSubdirectory("hpd-apps-");
        try
        {
            string App(string name, params string[] inside)
            {
                foreach (var d in inside.Append("MacOS")) Directory.CreateDirectory(Path.Combine(root.FullName, name + ".app", "Contents", d));
                return $"{root.FullName}/{name}.app/Contents/MacOS/{name}"; // as macOS names it, wherever the test runs
            }
#pragma warning disable CA1416 // reads folders only
            WebContent.HasRenderer(App("Notes")).Should().BeFalse();
            WebContent.HasRenderer(App("Plain", "Frameworks/Sparkle.framework/Versions/A")).Should().BeFalse();
            WebContent.HasRenderer(App("Editor", "Frameworks/Editor Helper (Renderer).app")).Should().BeTrue();
            WebContent.HasRenderer(App("Browser", "Frameworks/Browser Framework.framework/Versions/1.2/Helpers/Browser Helper (Renderer).app")).Should().BeTrue();
            WebContent.HasRenderer("/usr/bin/tool").Should().BeFalse();
#pragma warning restore CA1416
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void A_region_the_page_moved_is_followed()
    {
        // A list of rows 30 high, 120 of it in view, that stands at a place and is scrolled so far.
        static List<Rect> At(double top, double scrolled) => [.. Enumerable.Range(0, 60).Select(i => new Rect(10, top + i * 30 - scrolled, 250, 30))];
        var region = new Rect(10, 500, 260, 120);
        var up = region with { Y = 200 };
        var before = RevealPlan.Position(region, region, region, At(500, 0));
        RevealPlan.Position(region, region, up, At(200, 75)).Should().NotBeNull().And.NotBe(before, "the list scrolled, and the page with it");
        RevealPlan.Position(region, region, up, At(200, 0)).Should().Be(before, "only the page moved");
        RevealPlan.Position(region, region, region, At(500, 75)).Should().NotBe(before);

        // Half of it below the window's edge: the page moving a little shows more of it.
        var half = region with { Height = 60 };
        var cut = RevealPlan.Position(half, region, region, At(500, 0));
        RevealPlan.Position(half, region, region with { Y = 480 }, At(480, 0)).Should().NotBe(cut);
        RevealPlan.Position(half, region, up, At(200, 0)).Should().NotBeNull();
    }
}
