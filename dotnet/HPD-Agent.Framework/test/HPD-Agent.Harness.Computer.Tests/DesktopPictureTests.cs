using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The one record of the desktop Observe and Act compare with, and hear its changes through.</summary>
public sealed class DesktopPictureTests
{
    private static readonly ObserveOptions Options = new(TimeSpan.FromSeconds(5), 400);

    private static TreeBaseline Tree() => new(new Dictionary<string, Seen>(), false, new HashSet<string>());

    [Fact]
    public void A_window_and_its_narrowed_reads_are_compared_apart()
    {
        var picture = new DesktopPicture();
        var (whole, view, later) = (Tree(), Tree(), Tree());

        picture.SeeWhole("w1", whole).Should().BeNull();
        picture.SeeView("w1", "e5", view).Should().BeNull();

        picture.SeeView("w1", "e5", later).Should().BeSameAs(view);
        picture.SeeView("w2", "e5", later).Should().BeNull("it is another window");
        picture.SeeWhole("w1", later).Should().BeSameAs(whole);
        picture.Whole("w1").Should().BeSameAs(later);
    }

    [Fact]
    public void Many_narrowed_reads_do_not_push_out_a_window()
    {
        var picture = new DesktopPicture { WindowCapacity = 2, ViewCapacity = 2 };
        picture.SeeWhole("w1", Tree());
        foreach (var view in (string[])["a", "b", "c"]) picture.SeeView("w1", view, Tree());

        picture.Whole("w1").Should().NotBeNull();
        picture.SeeView("w1", "a", Tree()).Should().BeNull("the oldest narrowed read made room");

        picture.SeeWhole("w2", Tree());
        picture.SeeWhole("w1", Tree());
        picture.SeeWhole("w3", Tree());
        picture.Whole("w2").Should().BeNull("it was used longest ago");
        picture.Whole("w1").Should().NotBeNull();
    }

    [Fact]
    public async Task Changes_are_heard_from_the_first_read_on()
    {
        var (desk, state, started) = (new ActRunnerTests.Desk(), new ObserveState(), 0);
        state.Picture.ListenTo(ct => { Interlocked.Increment(ref started); return desk.Subscribe(ct); });

        await ComputerObserver.RunAsync(desk, state, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(desk, state, new ObserveTree("w1"), Options, default);
        (await state.Picture.FeedAsync(default)).Should().NotBeNull();

        started.Should().Be(1, "the tools share one subscription");
    }

    [Fact]
    public async Task A_read_does_not_wait_for_listening_nor_fail_with_it()
    {
        var (desk, state) = (new ActRunnerTests.Desk(), new ObserveState());
        var never = new TaskCompletionSource<ChangeFeed?>();
        state.Picture.ListenTo(_ => new(never.Task));
        (await ComputerObserver.RunAsync(desk, state, new ObserveWindows(), Options, default).WaitAsync(TimeSpan.FromSeconds(5))).Ok.Should().BeTrue();

        var tries = 0;
        state.Picture.ListenTo(_ => ++tries == 1 ? throw new InvalidOperationException("no bus") : new(new ChangeFeed()));
        (await state.Picture.FeedAsync(default)).Should().BeNull();
        (await state.Picture.FeedAsync(default)).Should().NotBeNull("a subscription that failed is tried again");
    }

    [Fact]
    public async Task What_was_seen_outlives_a_helper_and_the_next_one_is_listened_to()
    {
        var picture = new DesktopPicture();
        var (first, second) = (new ChangeFeed(), new ChangeFeed());
        picture.ListenTo(_ => new(first));
        (await picture.FeedAsync(default)).Should().BeSameAs(first);
        var seen = Tree();
        picture.SeeWhole("w1", seen);

        picture.ListenTo(_ => new(second));

        (await picture.FeedAsync(default)).Should().BeSameAs(second);
        picture.Whole("w1").Should().BeSameAs(seen);
    }
}
