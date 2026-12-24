using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Linux;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Lessons ledger O47: a window manager's frame around a GTK client window.</summary>
public sealed class FrameInsetsTests
{
    [Fact]
    public void Openbox_frame_around_the_fixture_is_its_border_title_bar_and_handle()
    {
        // Observed in the desktop container: AT-SPI frame 160,120 782x685; X11 client 161,140 780x660.
        var insets = FrameInsets.Between(new Rect(160, 120, 782, 685), new Rect(161, 140, 780, 660));
        insets.Should().Be(new FrameInsets(Left: 1, Right: 1, Top: 20, Bottom: 5));
        insets!.Value.Horizontal.Should().Be(2);
        insets.Value.Vertical.Should().Be(25);
    }

    [Fact]
    public void Without_a_window_manager_the_frame_is_the_client() =>
        FrameInsets.Between(new Rect(10, 20, 300, 200), new Rect(10, 20, 300, 200)).Should().Be(FrameInsets.None);

    [Fact]
    public void A_client_not_inside_the_frame_is_no_frame() =>
        FrameInsets.Between(new Rect(10, 20, 300, 200), new Rect(5, 20, 300, 200)).Should().BeNull();

    private static DisplayWindow Shown(string id, string? title, Rect at) => new(id, 7, title, at, false);
    private static WindowInfo Declared(string? title, Rect? at) => new(new WindowId($"d{title}{at}"), 7,
        title is null ? Evidence<string>.Absent() : Evidence<string>.Known(title), at is { } r ? Evidence<Rect>.Known(r) : Evidence<Rect>.Absent(),
        Evidence<bool>.Known(false), Evidence<string>.Known("App"));

    [Fact]
    public void Only_a_window_no_declared_one_can_be_is_undeclared()
    {
        Rect a = new(0, 0, 100, 100), b = new(20, 20, 50, 30);
        string[] Left(DisplayWindow[] shown, params WindowInfo[] declared) => [.. AtspiBackend.UndeclaredOf([.. shown], [.. declared]).Select(w => w.Id)];
        Left([Shown("1", "Doc", a), Shown("2", "Replace file?", b)], Declared("Doc", a)).Should().Equal("2");
        Left([Shown("1", "Doc", a), Shown("2", "Doc", b)], Declared("Doc", b)).Should().Equal(["1"], "the place tells two of one title apart");
        Left([Shown("1", "Doc - App", a)], Declared("Doc", null)).Should().BeEmpty("it says too little to be sure, so nothing is listed twice");
        Left([Shown("1", null, b)], Declared("Doc", a), Declared("Other", b)).Should().BeEmpty();
    }

    [Fact]
    public void A_window_is_taken_for_a_declared_one_only_where_they_agree_or_are_the_only_two_left()
    {
        Rect a = new(0, 0, 100, 100), b = new(20, 20, 50, 30);
        (string, string?)[] Same(DisplayWindow[] shown, params WindowInfo[] declared) => [.. AtspiBackend.Pairs([.. shown], [.. declared]).Select(p => (p.Shown.Id, p.Declared.Title.Value))];
        Same([Shown("1", "Doc", a), Shown("2", "Other", b)], Declared("Other", a), Declared("Doc", b)).Should().BeEquivalentTo([("1", "Doc"), ("2", "Other")]);
        Same([Shown("1", "App", a)], Declared("Doc - App", b)).Should().Equal(("1", "Doc - App"));
        Same([Shown("1", "Splash", b), Shown("2", "App", a)], Declared("Doc - App", null)).Should().BeEmpty("it can be either");
    }
}
