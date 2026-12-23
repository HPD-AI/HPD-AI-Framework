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
