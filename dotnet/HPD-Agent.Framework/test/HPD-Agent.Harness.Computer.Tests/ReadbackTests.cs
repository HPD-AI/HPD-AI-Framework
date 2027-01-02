using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The shared read-back verifier and the generated rules it applies.</summary>
public class ReadbackTests
{
    private static StateResolution States(State[] present, State[]? unknown = null) =>
        new(present.ToHashSet(), (unknown ?? []).ToHashSet(), new HashSet<State>());

    private static ElementSnapshot Snap(State[]? present = null, State[]? unknown = null, string? text = null, double? number = null, string? scroll = null, bool secure = false) =>
        new(States(present ?? [], unknown),
            text is null ? Evidence<string>.Unknown("not read") : Evidence<string>.Known(text),
            number is null ? Evidence<double>.Unknown("not read") : Evidence<double>.Known(number.Value),
            scroll is null ? Evidence<string>.Unknown("not read") : Evidence<string>.Known(scroll),
            secure);

    private static ReadbackRule Rule(AccessibleAction a) => ActionReadback.For(a)!;

    [Fact]
    public void Every_action_but_the_composites_has_a_generated_rule()
    {
        foreach (var action in Enum.GetValues<AccessibleAction>())
        {
            var rule = ActionReadback.For(action);
            if (action is AccessibleAction.Check or AccessibleAction.Uncheck) rule.Should().BeNull();
            else rule.Should().NotBeNull(action.ToString());
        }
    }

    [Fact]
    public void Generated_rules_carry_the_spec()
    {
        Rule(AccessibleAction.Toggle).Proof.Should().Be(ReadbackProof.StateFlips);
        Rule(AccessibleAction.Toggle).States.Should().Equal(State.Checked, State.Pressed);
        Rule(AccessibleAction.ScrollIntoView).Should().Match<ReadbackRule>(r => r.Proof == ReadbackProof.StateAbsent && r.States[0] == State.Offscreen);
        Rule(AccessibleAction.SetValue).SecureUnverifiable.Should().BeTrue();
        Rule(AccessibleAction.Press).Proof.Should().Be(ReadbackProof.None);
        Rule(AccessibleAction.CloseWindow).Proof.Should().Be(ReadbackProof.WindowAbsent);
    }

    [Fact]
    public void A_flip_needs_both_reads_known()
    {
        var r = Rule(AccessibleAction.Toggle);
        Readback.Evaluate(r, Snap([State.Checked]), Snap([]), null).Value!.Detail.Should().Be("on -> off");
        Readback.Evaluate(r, Snap([]), Snap([State.Pressed]), null).Value!.Detail.Should().Be("off -> on");
        Readback.Evaluate(r, Snap([State.Checked]), Snap([State.Checked]), null).IsAbsent.Should().BeTrue();
        Readback.Evaluate(r, Snap([State.Checked]), Snap([], unknown: [State.Checked]), null).IsUnknown.Should().BeTrue();
    }

    [Fact]
    public void Unknown_is_never_absent()
    {
        var into = Rule(AccessibleAction.ScrollIntoView);
        Readback.Evaluate(into, Snap(), Snap(unknown: [State.Offscreen]), null).IsUnknown.Should().BeTrue();
        Readback.Evaluate(into, Snap([State.Offscreen]), Snap([]), null).IsKnown.Should().BeTrue();
        Readback.Evaluate(Rule(AccessibleAction.Expand), Snap(), Snap(unknown: [State.Expanded]), null).IsUnknown.Should().BeTrue();
    }

    [Fact]
    public void Values_compare_as_numbers_when_they_are_numbers()
    {
        var r = Rule(AccessibleAction.SetValue);
        Readback.Evaluate(r, Snap(), Snap(number: 40), "40.0").IsKnown.Should().BeTrue();
        Readback.Evaluate(r, Snap(), Snap(text: "typed"), "typed").Value!.Detail.Should().Be("value equals the requested 5 characters");
        Readback.Evaluate(r, Snap(), Snap(text: "other"), "typed").IsAbsent.Should().BeTrue();
        Readback.Evaluate(r, Snap(), Snap(), "typed").IsUnknown.Should().BeTrue();
        Readback.Evaluate(Rule(AccessibleAction.Increment), Snap(number: 1), Snap(number: 2), null).Value!.Detail.Should().Be("1 -> 2");
        Readback.Evaluate(Rule(AccessibleAction.Decrement), Snap(number: 1), Snap(number: 2), null).IsAbsent.Should().BeTrue();
    }

    [Fact]
    public async Task A_secure_value_is_never_read_back()
    {
        var o = await Readback.VerifyAsync(new AccessibleActionRequest(AccessibleAction.SetValue, "hunter2"), "r", Snap(secure: true),
            _ => throw new InvalidOperationException("a secure field must not be re-read"), null, Deadline.After(TimeSpan.FromSeconds(5)));
        o.Effect.Should().Be(ActionEffect.Unverifiable);
        (o.Hint ?? "").Should().NotContain("hunter2");
    }

    [Fact]
    public async Task Press_is_unverifiable_without_reading()
    {
        var o = await Readback.VerifyAsync(new AccessibleActionRequest(AccessibleAction.Press), "r", Snap(),
            _ => throw new InvalidOperationException("nothing to read"), null, Deadline.After(TimeSpan.FromSeconds(5)));
        o.Effect.Should().Be(ActionEffect.Unverifiable);
        o.Delivery.Should().Be(Delivery.DeliveredUnverified);
    }

    [Fact]
    public async Task The_effect_may_show_on_a_later_read()
    {
        var reads = 0;
        var o = await Readback.VerifyAsync(new AccessibleActionRequest(AccessibleAction.Expand), "r", Snap([State.Collapsed]),
            _ => Task.FromResult(Evidence<ElementSnapshot>.Known(++reads < 3 ? Snap([State.Collapsed]) : Snap([State.Expanded]))), null, Deadline.After(TimeSpan.FromSeconds(5)));
        o.Effect.Should().Be(ActionEffect.Confirmed);
        o.Delivery.Should().Be(Delivery.DeliveredVerified);
        o.Evidence.Should().ContainSingle();
        reads.Should().Be(3);
    }

    [Fact]
    public async Task Unchanged_is_a_suspected_noop_and_unreadable_is_unverifiable()
    {
        var unchanged = await Readback.VerifyAsync(new AccessibleActionRequest(AccessibleAction.Select), "r", Snap(),
            _ => Task.FromResult(Evidence<ElementSnapshot>.Known(Snap())), null, Deadline.After(TimeSpan.FromSeconds(5)));
        unchanged.Effect.Should().Be(ActionEffect.SuspectedNoop);
        var unreadable = await Readback.VerifyAsync(new AccessibleActionRequest(AccessibleAction.Select), "r", Snap(),
            _ => Task.FromResult(Evidence<ElementSnapshot>.Unknown("timeout")), null, Deadline.After(TimeSpan.FromSeconds(5)));
        unreadable.Effect.Should().Be(ActionEffect.Unverifiable);
        var gone = await Readback.VerifyAsync(new AccessibleActionRequest(AccessibleAction.Select), "r", Snap(),
            _ => Task.FromResult(Evidence<ElementSnapshot>.Absent("gone")), null, Deadline.After(TimeSpan.FromSeconds(5)));
        gone.Evidence.Should().ContainSingle(e => e.Detail == "gone after the action");
    }

    [Fact]
    public async Task A_closed_window_needs_a_complete_listing()
    {
        Task<Evidence<ElementSnapshot>> NoRead(CancellationToken _) => throw new InvalidOperationException();
        var closed = await Readback.VerifyAsync(new AccessibleActionRequest(AccessibleAction.CloseWindow), "r", Snap(), NoRead,
            _ => Task.FromResult(Evidence<bool>.Known(true)), Deadline.After(TimeSpan.FromSeconds(5)));
        closed.Effect.Should().Be(ActionEffect.Confirmed);
        var incomplete = await Readback.VerifyAsync(new AccessibleActionRequest(AccessibleAction.CloseWindow), "r", Snap(), NoRead,
            _ => Task.FromResult(Evidence<bool>.Unknown("an app did not answer")), Deadline.After(TimeSpan.FromSeconds(5)));
        incomplete.Effect.Should().Be(ActionEffect.Unverifiable);
        var noListing = await Readback.VerifyAsync(new AccessibleActionRequest(AccessibleAction.CloseWindow), "r", Snap(), NoRead, null, Deadline.After(TimeSpan.FromSeconds(5)));
        noListing.Effect.Should().Be(ActionEffect.Unverifiable);
    }

    [Fact]
    public void Restore_needs_every_listed_state_absent()
    {
        var rule = Rule(AccessibleAction.RestoreWindow);
        rule.States.Should().Equal(State.Minimized, State.Maximized);
        Readback.Evaluate(rule, Snap([State.Maximized]), Snap([State.Maximized]), null).IsAbsent.Should().BeTrue("a window still full screen is not restored");
        Readback.Evaluate(rule, Snap([State.Maximized]), Snap([], [State.Maximized]), null).IsUnknown.Should().BeTrue();
        Readback.Evaluate(rule, Snap([State.Maximized]), Snap([]), null).IsKnown.Should().BeTrue();
    }

    [Fact]
    public void A_state_absent_action_is_already_done_only_on_known_absence()
    {
        var req = new AccessibleActionRequest(AccessibleAction.RestoreWindow);
        Readback.AlreadyDone(req, "r", Snap([])).Should().NotBeNull();
        Readback.AlreadyDone(req, "r", Snap([State.Maximized])).Should().BeNull();
        Readback.AlreadyDone(req, "r", Snap([], [State.Maximized])).Should().BeNull("unknown is not absent");
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(int.MaxValue, false)]
    public async Task What_comes_late_is_looked_for_a_few_times_on_a_computer_that_stalls(int after, bool found)
    {
        // Each look takes longer than the whole time to wait.
        var looks = 0;
        Task<bool> Look()
        {
            System.Threading.Thread.Sleep(30);
            return Task.FromResult(++looks > after);
        }

        (await Readback.UntilAsync(Look, TimeSpan.FromMilliseconds(10), Deadline.After(TimeSpan.FromSeconds(10)), default)).Should().Be(found);
        looks.Should().BeInRange(4, 5);
    }

    [Fact]
    public async Task The_end_of_the_whole_step_ends_the_looking()
    {
        var looks = 0;
        (await Readback.UntilAsync(() => Task.FromResult(++looks < 0), TimeSpan.FromSeconds(10), Deadline.After(TimeSpan.Zero), default)).Should().BeFalse();
        looks.Should().Be(1);
    }
}
