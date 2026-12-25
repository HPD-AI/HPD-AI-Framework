using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The shared composite executor, route-step preconditions, generated enum names and the error table.</summary>
public class CompositeAndStepTests
{
    private static StateResolution States(params State[] present) => new(present.ToHashSet(), new HashSet<State>(), new HashSet<State>());

    private static Outcome Done(string route) => new(Delivery.DeliveredVerified, ActionEffect.Confirmed, route, [new("state_readback", "off -> on")]);
    private static Outcome Noop(string route) => new(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, route, [new("readback", "unchanged")]);
    private static Outcome NotHere(string route) => Outcome.Refused(RefusalCode.ActionUnsupported, route);

    [Fact]
    public async Task What_is_never_checked_is_not_already_unchecked()
    {
        var none = new StateResolution(new HashSet<State>(), new HashSet<State>(), new HashSet<State>());
        async Task<Outcome> Uncheck(Role role) => await CompositeAction.RunAsync(ActionReadback.Composite(AccessibleAction.Uncheck)!, role, none, "test", (_, _, _) => throw new InvalidOperationException("nothing is sent"));
        (await Uncheck(Role.Cell)).Refusal.Should().Be(RefusalCode.ActionUnsupported);
        (await Uncheck(Role.Checkbox)).Effect.Should().Be(ActionEffect.Confirmed);
        (await Uncheck(Role.Button)).Effect.Should().Be(ActionEffect.Confirmed, "a toggle button that is up");
    }

    [Fact]
    public async Task Check_on_a_checked_element_sends_nothing()
    {
        var sent = new List<AccessibleAction>();
        var o = await CompositeAction.RunAsync(ActionReadback.Composite(AccessibleAction.Check)!, Role.Checkbox, States(State.Checked), "x.check",
            (r, _, _) => { sent.Add(r.Action); return Task.FromResult(Done("x")); });
        o.Delivery.Should().Be(Delivery.NotDelivered);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_radio_tries_toggle_then_select_then_press()
    {
        // The WinForms case: no Toggle pattern, Select does nothing, the press checks it.
        var sent = new List<AccessibleAction>();
        ReadbackRule? used = null;
        var o = await CompositeAction.RunAsync(ActionReadback.Composite(AccessibleAction.Check)!, Role.Radio, States(), "uia.check", (r, verify, _) =>
        {
            sent.Add(r.Action);
            used = verify;
            return Task.FromResult(r.Action switch { AccessibleAction.Toggle => NotHere("toggle"), AccessibleAction.Select => Noop("select"), _ => Done("press") });
        });
        sent.Should().Equal(AccessibleAction.Toggle, AccessibleAction.Select, AccessibleAction.Press);
        o.Effect.Should().Be(ActionEffect.Confirmed);
        o.Route.Should().Be("uia.check/toggle+select+press");
        used!.Proof.Should().Be(ReadbackProof.StateFlips, "each step is verified as 'on' flipping");
    }

    [Fact]
    public async Task A_radio_is_never_unchecked_on_its_own()
    {
        var o = await CompositeAction.RunAsync(ActionReadback.Composite(AccessibleAction.Uncheck)!, Role.Radio, States(State.Checked), "x.uncheck",
            (_, _, _) => throw new InvalidOperationException("nothing may be sent"));
        o.Refusal.Should().Be(RefusalCode.ActionUnsupported);
    }

    [Fact]
    public async Task A_checkbox_stops_at_the_first_step_that_did_something()
    {
        var sent = new List<AccessibleAction>();
        var o = await CompositeAction.RunAsync(ActionReadback.Composite(AccessibleAction.Check)!, Role.Checkbox, States(), "x.check",
            (r, _, _) => { sent.Add(r.Action); return Task.FromResult(Done("toggle")); });
        sent.Should().Equal(AccessibleAction.Toggle);
        o.Effect.Should().Be(ActionEffect.Confirmed);
    }

    private static ActionStep Step(AccessibleAction action, AccessibilityPlatform platform, int index = 0) =>
        NativeActionRoutes.All.Single(r => r.Action == action && r.Platform == platform).Steps[index];

    [Fact]
    public void Preconditions_gate_route_steps_and_unknown_skips()
    {
        var expand = Step(AccessibleAction.Expand, AccessibilityPlatform.Atspi);
        expand.AppliesTo(Role.Button, new FakeFacts("TOGGLE_BUTTON").With("EXPANDABLE")).Should().BeTrue();
        expand.AppliesTo(Role.ProgressBar, new FakeFacts("PROGRESS_BAR")).Should().BeFalse("only an EXPANDABLE element is expanded by activate");
        expand.AppliesTo(Role.Button, new FakeFacts("TOGGLE_BUTTON").WithUnknown("EXPANDABLE")).Should().BeFalse("an unreadable precondition skips the step");

        var setValue = Step(AccessibleAction.SetValue, AccessibilityPlatform.Uia);
        setValue.AppliesTo(Role.TextBox, new FakeFacts("Edit").WithValue("ValueIsReadOnly", "false")).Should().BeTrue();
        setValue.AppliesTo(Role.TextBox, new FakeFacts("Edit").WithValue("ValueIsReadOnly", "true")).Should().BeFalse();
    }

    [Theory]
    [InlineData("ToggleToggleState", 1, "On")]
    [InlineData("ToggleToggleState", 2, "Indeterminate")]
    [InlineData("ExpandCollapseExpandCollapseState", 3, "LeafNode")]
    public void Uia_enum_names_come_from_the_metadata(string property, int value, string name)
    {
        UiaEnums.ValueName(property, value).Should().Be(name);
        UiaEnums.IsEnumProperty(property).Should().BeTrue();
        UiaEnums.ValueName(property, 99).Should().BeNull();
    }

    [Fact]
    public void Native_errors_come_from_the_spec()
    {
        NativeErrors.Uia(0x80040201u).Should().Be((EvidenceKind.Absent, "gone"));
        NativeErrors.Uia(0x80004005u).Should().BeNull("E_FAIL is not listed: unknown, never a guess");
        NativeErrors.Atspi("org.freedesktop.DBus.Error.UnknownMethod").Should().Be((EvidenceKind.Absent, "UnknownMethod"));
        NativeErrors.Atspi("org.freedesktop.DBus.Error.ServiceUnknown").Should().Be((EvidenceKind.Absent, "gone"));
        NativeErrors.Ax("CannotComplete")!.Value.Kind.Should().Be(EvidenceKind.Unknown);
        Evidence.FromNativeError<int>(null, "HRESULT 0x80004005").Reason.Should().Be("HRESULT 0x80004005");
    }
}
