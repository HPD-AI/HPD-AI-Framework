using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Route choice from the generated ladders, effect policy and blocked shortcuts.</summary>
public class InputPlannerTests
{
    private static InputRoute[] Routes(params string[] ids) => InputRouteCatalog.All.Where(r => ids.Contains(r.Id)).ToArray();

    [Fact]
    public void A_covered_point_is_refused_unless_raising_the_window_uncovers_it()
    {
        string? over = "the window \"Chat\"";
        string? Cover((double X, double Y) p) => p.X > 50 ? over : null;
        PointerPlan.Covered([(10, 10)], "r", Cover).Should().BeNull();
        var refused = PointerPlan.Covered([(10, 10), (60, 10)], "r", Cover)!;
        refused.Refusal.Should().Be(RefusalCode.BackgroundOccluded);
        refused.Delivery.Should().Be(Delivery.NotDelivered);
        refused.Hint.Should().Contain("Chat").And.Contain("60,10");
        PointerPlan.Covered([(60, 10)], "r", Cover, () => over = null).Should().BeNull();
    }

    [Fact]
    public void A_background_route_wins_when_the_session_offers_it()
    {
        var plan = InputPlanner.Choose("windows", InputKind.Text, Effect.None, Routes("win_sendinput_unicode", "win_wm_char_edit"));
        plan.Route!.Id.Should().Be("win_wm_char_edit", "it has no effects; the foreground route needs focus_steal");
        InputPlanner.Choose("windows", InputKind.Text, InputRouteCatalog.Allowed("headed"), Routes("win_sendinput_unicode")).Route!.Id.Should().Be("win_sendinput_unicode");
    }

    [Fact]
    public void An_effect_the_policy_does_not_allow_is_policy_denied()
    {
        var plan = InputPlanner.Choose("linux_x11", InputKind.Keyboard, Effect.None, Routes("x11_xtest"));
        plan.Chosen.Should().BeFalse();
        plan.Refusal.Should().Be(RefusalCode.PolicyDenied);
    }

    [Fact]
    public void No_usable_route_is_background_unavailable()
    {
        InputPlanner.Choose("macos", InputKind.Keyboard, Effect.None, []).Refusal.Should().Be(RefusalCode.BackgroundUnavailable);
        InputPlanner.Choose("plan9", InputKind.Keyboard, Effect.None, []).Refusal.Should().Be(RefusalCode.ActionUnsupported);
    }

    [Fact]
    public void Blocked_shortcuts_match_a_superset_of_modifiers_and_ranges()
    {
        InputPlanner.IsBlocked("windows", new KeyChordInput([Modifier.LeftAlt], Key.F4)).Should().BeTrue();
        InputPlanner.IsBlocked("windows", new KeyChordInput([Modifier.Alt, Modifier.Shift], Key.F4)).Should().BeTrue();
        InputPlanner.IsBlocked("windows", new KeyChordInput([Modifier.Ctrl], Key.F4)).Should().BeFalse();
        InputPlanner.IsBlocked("linux", new KeyChordInput([Modifier.Ctrl, Modifier.Alt], Key.F7)).Should().BeTrue("ctrl+alt+f1-f12");
        InputPlanner.IsBlocked("macos", new KeyChordInput([Modifier.Meta], Key.Q)).Should().BeTrue();
        InputPlanner.IsBlocked("macos", new KeyChordInput([Modifier.Meta], Key.C)).Should().BeFalse();
        InputPlanner.IsBlocked("macos", new KeyChordInput([Modifier.Primary], Key.Q)).Should().BeTrue("primary is Command there");
        InputPlanner.IsBlocked("linux", new KeyChordInput([Modifier.Primary, Modifier.Alt], Key.F7)).Should().BeTrue("primary is Ctrl there");
    }

    [Theory]
    [InlineData("macos", Modifier.Meta)]
    [InlineData("windows", Modifier.Ctrl)]
    [InlineData("linux", Modifier.Ctrl)]
    internal void Primary_is_sent_as_the_modifier_it_is_on_this_os(string os, Modifier expected)
    {
        InputPlanner.Resolved(os, new KeyChordInput([Modifier.Primary, Modifier.Shift], Key.Z)).Should().BeOfType<KeyChordInput>()
            .Which.Modifiers.Should().Equal(expected, Modifier.Shift);
        InputPlanner.Resolved(os, new ClickInput(default, Modifiers: [Modifier.Primary])).Should().BeOfType<ClickInput>().Which.Modifiers.Should().Equal(expected);
        var plain = new TextInput("primary");
        InputPlanner.Resolved(os, plain).Should().BeSameAs(plain);
    }

    [Fact]
    public void Navigation_keys_are_extended_on_windows()
    {
        Vocabulary.Native.NativeKeyCodes.WindowsExtended(Key.Left).Should().BeTrue();
        Vocabulary.Native.NativeKeyCodes.WindowsExtended(Key.A).Should().BeFalse();
    }

    [Fact]
    public async Task A_skipped_background_rung_falls_to_the_next_and_policy_decides_the_refusal()
    {
        var tried = new List<string>();
        var routes = Routes("win_postmessage", "win_sendinput");
        var o = await InputPlanner.RunAsync("windows", InputKind.Keyboard, Effect.None, routes, r =>
        {
            tried.Add(r.Id);
            return new(InputPlanner.Skip("no focused control"));
        });
        tried.Should().Equal("win_postmessage");
        o.Refusal.Should().Be(RefusalCode.PolicyDenied, "win_sendinput needs effects the headless policy does not allow");
        o.Hint.Should().Contain("no focused control");

        var headed = await InputPlanner.RunAsync("windows", InputKind.Keyboard, InputRouteCatalog.Allowed("headed"), routes, r =>
            new(r.Id == "win_postmessage" ? InputPlanner.Skip("modifiers") : new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, r.Id, [])));
        headed.Route.Should().Be("win_sendinput");
    }

    [Fact]
    public async Task With_nothing_applicable_and_nothing_denied_it_is_background_unavailable()
    {
        var o = await InputPlanner.RunAsync("windows", InputKind.Keyboard, InputRouteCatalog.Allowed("headed"), Routes("win_postmessage"), _ => new(InputPlanner.Skip("deaf class")));
        o.Refusal.Should().Be(RefusalCode.BackgroundUnavailable);
    }

    [Fact]
    public void Primary_and_line_ends_are_resolved_in_every_request_that_can_hold_them()
    {
        var at = new ScreenPoint(1, 2, "cap-1");
        foreach (var (os, key) in new[] { ("macos", NativeKeyCodes.Primary(true)), ("linux", NativeKeyCodes.Primary(false)) })
        {
            PointerPlan.Held(InputPlanner.Resolved(os, new ClickInput(at, Modifiers: [Modifier.Primary]))).Should().Equal(key);
            PointerPlan.Held(InputPlanner.Resolved(os, new ScrollInput(at, 0, 1, [Modifier.Primary]))).Should().Equal(key);
            PointerPlan.Held(InputPlanner.Resolved(os, new DragInput([at, at], Modifiers: [Modifier.Primary, Modifier.Shift]))).Should().Equal(key, Modifier.Shift);
        }
        PointerPlan.Held(new HoverInput(at)).Should().BeEmpty();
        ((TextInput)InputPlanner.Resolved("windows", new TextInput("a\r\nb\rc\n"))).Text.Should().Be("a\nb\nc\n");
    }
}
