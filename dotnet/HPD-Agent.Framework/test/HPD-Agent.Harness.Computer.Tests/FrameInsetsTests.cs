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
}
