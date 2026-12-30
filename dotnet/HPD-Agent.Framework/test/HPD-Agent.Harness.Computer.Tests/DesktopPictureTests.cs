using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>What is true of the desktop for all, and what one conversation knows of it.</summary>
public sealed class DesktopPictureTests
{
    private static readonly ObserveOptions Options = new(TimeSpan.FromSeconds(5), 400);

    private static TreeBaseline Tree() => new(new Dictionary<string, Seen>(), false, new HashSet<string>());

    [Fact]
    public void A_window_and_its_narrowed_reads_are_compared_apart()
    {
        var told = new ToldRecord();
        var (whole, view, later) = (Tree(), Tree(), Tree());

        told.SeeWhole("w1", whole).Should().BeNull();
        told.SeeView("w1", "e5", view).Should().BeNull();

        told.SeeView("w1", "e5", later).Should().BeSameAs(view);
        told.SeeView("w2", "e5", later).Should().BeNull("it is another window");
        told.SeeWhole("w1", later).Should().BeSameAs(whole);
        told.Whole("w1").Should().BeSameAs(later);
    }

    [Fact]
    public void Many_narrowed_reads_do_not_push_out_a_window()
    {
        var told = new ToldRecord { WindowCapacity = 2, ViewCapacity = 2 };
        told.SeeWhole("w1", Tree());
        foreach (var view in (string[])["a", "b", "c"]) told.SeeView("w1", view, Tree());

        told.Whole("w1").Should().NotBeNull();
        told.SeeView("w1", "a", Tree()).Should().BeNull("the oldest narrowed read made room");

        told.SeeWhole("w2", Tree());
        told.SeeWhole("w1", Tree());
        told.SeeWhole("w3", Tree());
        told.Whole("w2").Should().BeNull("it was used longest ago");
        told.Whole("w1").Should().NotBeNull();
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
    public async Task What_a_conversation_knows_outlives_a_helper_and_the_next_one_is_listened_to()
    {
        await using var memory = new DesktopConnection(_ => throw new NotSupportedException());
        var (first, second) = (new ChangeFeed(), new ChangeFeed());
        memory.Picture.ListenTo(_ => new(first));
        (await memory.Picture.FeedAsync(default)).Should().BeSameAs(first);
        var seen = Tree();
        memory.Conversation(new("s", "a", null)).Told.SeeWhole("w1", seen);

        memory.Picture.ListenTo(_ => new(second));

        (await memory.Picture.FeedAsync(default)).Should().BeSameAs(second);
        memory.Conversation(new("s", "a", null)).Told.Whole("w1").Should().BeSameAs(seen);
        memory.Conversation(new("s", "b", null)).Told.Whole("w1").Should().BeNull("it is another conversation");
        memory.Conversation(new("s", "b", null)).Refs.Should().BeSameAs(memory.Refs, "a ref means the same to both");
    }
}
