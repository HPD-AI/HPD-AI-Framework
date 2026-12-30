using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>What stops a batch before a step: a window the model was never told of, and the user's message.</summary>
public sealed class ActGuardTests
{
    private static Task<ActResult> Run(ActHost host, params ActStep[] steps) => ActRunnerTests.Run(host, null, "w1", steps);

    [Fact]
    public async Task A_dialog_that_opens_in_front_stops_the_steps_meant_for_the_window_behind_it()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OnPerform = desk.OpenInFront;

        var result = await Run(host, new ActPress { Target = "e2" }, new ActCheck { Target = "e4" }, new ActPress { Target = "e2" });

        result.Ok.Should().BeFalse();
        (result.Completed, result.StoppedAt, result.NotAttempted, result.InputEmitted).Should().Be((1, 1, 1, true));
        var stopped = result.Steps[1];
        (stopped.Error!.Code, stopped.Delivery, stopped.Retry, stopped.Window).Should().Be(("window_opened", "not_delivered", "safe", "w2"));
        stopped.Error.Message.Should().Contain("w2 \"Export PDF\" opened in front of w1");
        desk.Performed.Should().ContainSingle();
        result.Windows!.Opened.Should().Equal("w2");
        result.Changes!.Single(c => c.Window == "w2").Outline.Should().Contain("Format: PDF");
    }

    [Fact]
    public async Task Once_told_of_it_the_model_may_go_on_behind_it()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OnPerform = desk.OpenInFront;
        await Run(host, new ActPress { Target = "e2" }, new ActCheck { Target = "e4" });

        (await Run(host, new ActCheck { Target = "e4" })).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task A_dialog_that_opened_between_the_calls_stops_the_first_step_and_is_shown()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OpenInFront();

        var result = await Run(host, new ActPress { Target = "e2" });

        (result.StoppedAt, result.InputEmitted).Should().Be((0, false));
        result.Steps[0].Error!.Code.Should().Be("window_opened");
        desk.Performed.Should().BeEmpty();
        result.Windows!.Opened.Should().Equal("w2");
        result.Changes!.Single(c => c.Window == "w2").Outline.Should().Contain("Format: PDF");
        ((ObserveTree)result.Next!.Request).Window.Should().Be("w2");
    }

    [Fact]
    public async Task Steps_that_aim_into_the_new_window_or_wait_for_it_go_on()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OnPerform = desk.OpenInFront;

        var result = await Run(host,
            new ActPress { Target = "e2" },
            new ActWait { Until = new WaitCondition { Window = new WaitWindow { TitleContains = "export" } }, TimeoutMs = 3000 },
            new ActPress { Find = new ActQuery { Name = "Format: PDF" } });

        result.Ok.Should().BeTrue(result.Steps[^1].ToString());
    }

    private static ActPress Find(string name) => new() { Find = new ActQuery { Name = name } };

    [Fact]
    public async Task A_find_follows_into_the_window_the_batch_opened_and_the_batch_goes_on_there()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OnPerform = () => { if (desk.Performed.Count == 1) desk.OpenInFront(); };

        var result = await Run(host, new ActPress { Target = "e2" }, Find("Format: PDF"), Find("Format: PDF"));

        result.Ok.Should().BeTrue(result.Steps[^1].ToString());
        result.Steps.Skip(1).Should().OnlyContain(s => s.Window == "w2");
        result.Windows!.Opened.Should().Equal("w2");
        result.Changes!.Single(c => c.Window == "w2").Outline.Should().Contain("Format: PDF");
    }

    [Fact]
    public async Task A_find_whose_match_is_behind_the_new_window_sends_nothing()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OnPerform = desk.OpenInFront;

        var result = await Run(host, new ActPress { Target = "e2" }, Find("Save"));

        var stopped = result.Steps[1];
        (stopped.Error!.Code, stopped.Retry, stopped.Window).Should().Be(("window_opened", "safe", "w2"));
        stopped.Error.Message.Should().Contain("is behind it: e");
        desk.Performed.Should().ContainSingle();
    }

    [Fact]
    public async Task A_find_that_matches_in_both_windows_sends_nothing_and_names_both()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OtherNodes.Add(ActRunnerTests.Desk.Node(2, 0, 1, Role.Button, "Save", window: ActRunnerTests.Desk.Other));
        desk.OnPerform = desk.OpenInFront;

        var result = await Run(host, new ActPress { Target = "e2" }, Find("Save"));

        result.Steps[1].Error!.Code.Should().Be("window_opened");
        result.Steps[1].Error!.Message.Should().Contain("Both have a match").And.Contain("in w2").And.Contain("in w1");
        desk.Performed.Should().ContainSingle();
    }

    [Theory]
    [InlineData(State.Hidden, true)]
    [InlineData(State.Offscreen, false)]
    internal async Task A_match_behind_that_the_app_does_not_show_does_not_count(State behind, bool follows)
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OtherNodes.Add(ActRunnerTests.Desk.Node(2, 0, 1, Role.Button, "Save", window: ActRunnerTests.Desk.Other));
        lock (desk.Nodes) desk.Nodes[1] = desk.Nodes[1] with { States = ActRunnerTests.Desk.States([behind]) };
        desk.OnPerform = () => { if (desk.Performed.Count == 1) desk.OpenInFront(); };

        var result = await Run(host, new ActPress { Target = "e2" }, Find("Save"));

        result.Ok.Should().Be(follows);
        result.Steps[1].Window.Should().Be("w2");
        desk.Performed.Should().HaveCount(follows ? 2 : 1);
    }

    [Fact]
    public async Task A_find_that_matches_nowhere_stops_on_the_new_window_and_shows_it()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OnPerform = desk.OpenInFront;

        var result = await Run(host, new ActPress { Target = "e2" }, Find("Nowhere"));

        result.Steps[1].Error!.Code.Should().Be("window_opened");
        result.Steps[1].Error!.Message.Should().Contain("Neither has a match");
        result.Changes!.Single(c => c.Window == "w2").Outline.Should().Contain("Format: PDF");
    }

    [Fact]
    public async Task A_find_does_not_follow_into_a_window_that_opened_before_the_batch()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OpenInFront();

        var result = await Run(host, Find("Format: PDF"));

        (result.StoppedAt, result.InputEmitted).Should().Be((0, false));
        result.Steps[0].Error!.Code.Should().Be("window_opened");
    }

    [Fact]
    public async Task A_find_that_names_its_window_stays_in_it()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OnPerform = desk.OpenInFront;

        var result = await Run(host, new ActPress { Target = "e2" }, new ActPress { Find = new ActQuery { Name = "Format: PDF", Window = "w1" } });

        result.Steps[1].Error!.Code.Should().Be("window_opened");
        desk.Performed.Should().ContainSingle();
    }

    [Fact]
    public async Task When_the_dialog_closes_the_batch_goes_on_in_the_window_behind_it()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.OnPerform = () =>
        {
            if (desk.Performed.Count == 1) desk.OpenInFront();
            else { desk.CloseOther(); desk.Stir(); }
        };

        var result = await Run(host, new ActPress { Target = "e2" }, Find("Format: PDF"), Find("Save"));

        result.Ok.Should().BeTrue(result.Steps[^1].ToString());
        result.Steps.Select(s => s.Window).Should().Equal("w1", "w2", "w1");
    }

    [Fact]
    public async Task Another_apps_window_stops_nothing()
    {
        var (desk, host) = await ActRunnerTests.StartAsync(d => (d.OtherProcess, d.OtherApp) = (9, "Mail"));
        desk.OnPerform = desk.OpenInFront;

        var result = await Run(host, new ActPress { Target = "e2" }, new ActCheck { Target = "e4" });

        result.Ok.Should().BeTrue();
        result.Windows!.Opened.Should().Equal("w2");
    }

    [Fact]
    public async Task The_windows_are_listed_again_only_when_something_was_heard()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        async Task<int> ListedBy(int steps)
        {
            desk.Checked.Clear();
            var before = desk.Listed;
            await Run(host, [.. Enumerable.Range(0, steps).Select(i => (ActStep)(i % 2 == 0 ? new ActCheck { Target = "e4" } : new ActPress { Target = "e2" }))]);
            return desk.Listed - before;
        }

        var one = await ListedBy(1);
        (await ListedBy(8)).Should().Be(one, "the app said nothing");
    }

    [Fact]
    public async Task The_users_message_stops_the_batch_before_its_next_step()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        var waiting = false;
        host = host with { UserWaiting = () => waiting };
        desk.OnPerform = () => waiting = true;

        var result = await Run(host, new ActPress { Target = "e2" }, new ActWait { Until = new WaitCondition { Settle = true } }, new ActPress { Target = "e2" });

        (result.Ok, result.StoppedAt, result.NotAttempted, result.InputEmitted).Should().Be((false, 1, 1, true));
        (result.Steps[1].Error!.Code, result.Steps[1].Retry).Should().Be(("user_message", "safe"));
        result.Next.Should().BeNull("the message comes first");
        desk.Performed.Should().ContainSingle();
    }

    [Fact]
    public void The_steps_a_new_window_does_not_stop_are_steps()
    {
        ActStep[] pass = [new ActWait { Until = new WaitCondition { Settle = true } }, new ActOpen { App = "x" }, new ActSetClipboard { Text = "x" }];
        pass.Select(ActRunner.KindOf).Should().OnlyContain(k => ActRules.PassesNewWindow(k));
        ActRules.PassesNewWindow(ActRunner.KindOf(new ActPress())).Should().BeFalse();
    }
}
