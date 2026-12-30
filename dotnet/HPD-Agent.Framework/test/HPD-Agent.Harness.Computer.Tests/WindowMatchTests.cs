using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Linux;
using Xunit;

namespace HPD.Agent.Harness.Computer.Tests;

/// <summary>Which display-server window an accessible window is: the one the evidence singles out, or none.</summary>
public class WindowMatchTests
{
    private static readonly Rect Big = new(0, 0, 900, 700), Small = new(500, 40, 260, 120), Other = new(40, 500, 260, 120);

    private static WindowCandidate<int> C(int id, string? title, Rect at, bool active = false, bool popup = false) => new(id, title, [at], active, Popup: popup);

    private static int? Pick(AccessibleWindow? target, params WindowCandidate<int>[] all) => WindowMatch.Pick(target, all).Window?.Id;

    [Fact]
    public void A_small_window_is_found_beside_a_large_one() =>
        Assert.Equal(2, Pick(new("Find", Small, true, 2, 0), C(1, "Notes", Big), C(2, "Find", Small, active: true)));

    [Fact]
    public void Same_titles_are_told_apart_by_place_then_activity()
    {
        Assert.Equal(2, Pick(new("Untitled", Other, null, 2, 1), C(1, "Untitled", Small), C(2, "Untitled", Other)));
        Assert.Equal(1, Pick(new("Untitled", null, true, 2, 1), C(1, "Untitled", Small, active: true), C(2, "Untitled", Other)));
        Assert.Equal(2, Pick(new("Untitled", null, false, 2, 1), C(1, "Untitled", Small, active: true), C(2, "Untitled", Other)));
    }

    [Fact]
    public void Windows_nothing_tells_apart_are_refused_with_the_reason()
    {
        var (window, why) = WindowMatch.Pick(new AccessibleWindow("Untitled", null, false, 2, 1), [C(1, "Untitled", Small), C(2, "Untitled", Other)]);
        Assert.Null(window);
        Assert.Contains("several windows titled \"Untitled\"", why, StringComparison.Ordinal);
        Assert.Null(Pick(null, C(1, "A", Small), C(2, "B", Other)));
    }

    [Fact]
    public void A_twin_left_after_its_namesake_closed_is_not_it()
    {
        var closed = new AccessibleWindow("Untitled", Small, true, 2, 1, Listed: false);
        Assert.Equal((null, null), WindowMatch.Pick(closed, [C(2, "Untitled", Other, active: true)]));
        Assert.Equal((null, null), WindowMatch.Pick(new AccessibleWindow("Question", Small, true, 2, 0, Listed: false), [C(1, "Notes", Big)]));
    }

    [Fact]
    public void A_single_title_left_on_the_display_is_not_enough_when_the_application_has_two()
    {
        // The other one is not on the display yet, or not of this process there: the one that is may be either.
        Assert.Null(Pick(new("Untitled", Small, null, 2, 1), C(2, "Untitled", Other)));
        Assert.Equal(2, Pick(new("Untitled", Other, null, 2, 1), C(2, "Untitled", Other)));
    }

    [Fact]
    public void A_dialog_titled_differently_on_the_two_sides_is_found_by_place_or_by_being_the_only_window()
    {
        Assert.Equal(2, Pick(new("Question", Small, true, 2, 0), C(1, "Notes", Big), C(2, null, Small)));
        Assert.Equal(1, Pick(new("Question", null, null, 1, 0), C(1, "", Small)));
        Assert.Null(Pick(new("Question", null, null, 2, 0), C(1, "", Small)));
    }

    [Fact]
    public void A_popup_is_considered_only_where_the_target_is()
    {
        Assert.Equal(1, Pick(null, C(1, "Notes", Big), C(9, null, Small, popup: true)));
        Assert.Equal(9, Pick(new("Menu", Small, null, 2, 0), C(1, "Notes", Big), C(9, null, Small, popup: true)));
    }
}
