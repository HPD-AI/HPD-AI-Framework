using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Route choice from the generated ladders, effect policy and blocked shortcuts.</summary>
public class InputPlannerTests
{
    private static InputRoute[] Routes(params string[] ids) => InputRouteCatalog.All.Where(r => ids.Contains(r.Id)).ToArray();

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
    }

    [Fact]
    public void Navigation_keys_are_extended_on_windows()
    {
        Vocabulary.Native.NativeKeyCodes.WindowsExtended(Key.Left).Should().BeTrue();
        Vocabulary.Native.NativeKeyCodes.WindowsExtended(Key.A).Should().BeFalse();
    }
}
