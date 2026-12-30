using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Tests;

public class GeneratedVocabularyTests
{
    [Fact]
    public void Every_role_round_trips_through_its_token()
    {
        foreach (var role in Enum.GetValues<Role>())
        {
            RoleInfo.TryParse(RoleInfo.Token(role), out var parsed).Should().BeTrue();
            parsed.Should().Be(role);
        }
    }

    [Theory]
    [InlineData("textfield", Role.TextBox)]
    [InlineData("TextArea", Role.TextBox)]
    [InlineData("incrementor", Role.SpinButton)]
    [InlineData("outline", Role.Tree)]
    [InlineData("statictext", Role.Text)]
    [InlineData("gridcell", Role.Cell)]
    internal void Seed_names_parse_as_aliases(string alias, Role expected)
    {
        RoleInfo.TryParse(alias, out var role).Should().BeTrue();
        role.Should().Be(expected);
    }

    [Fact]
    public void Interactive_roles_are_the_ones_that_get_refs()
    {
        RoleInfo.IsInteractive(Role.Button).Should().BeTrue();
        RoleInfo.IsInteractive(Role.TextBox).Should().BeTrue();
        RoleInfo.IsInteractive(Role.Group).Should().BeFalse();
        RoleInfo.Kind(Role.Window).Should().Be(RoleKind.Surface);
    }

    [Fact]
    public void Delete_is_ambiguous_and_names_both_candidates()
    {
        KeyInfo.Parse("delete", out _, out _, out var candidates).Should().Be(KeyParseResult.Ambiguous);
        candidates.Should().BeEquivalentTo("backspace", "forward_delete");
        KeyInfo.Parse("del", out var key, out _, out _).Should().Be(KeyParseResult.Key);
        key.Should().Be(Key.ForwardDelete);
    }

    [Theory]
    [InlineData("cmd", Modifier.Meta)]
    [InlineData("win", Modifier.Meta)]
    [InlineData("super", Modifier.Meta)]
    [InlineData("option", Modifier.Alt)]
    [InlineData("rcmd", Modifier.RightMeta)]
    [InlineData("primary", Modifier.Primary)]
    internal void Modifier_aliases_map_to_one_canonical_modifier(string token, Modifier expected)
    {
        KeyInfo.Parse(token, out _, out var modifier, out _).Should().Be(KeyParseResult.Modifier);
        modifier.Should().Be(expected);
    }

    [Fact]
    public void Primary_is_command_on_macos_and_ctrl_elsewhere()
    {
        NativeKeyCodes.Primary(macOS: true).Should().Be(Modifier.Meta);
        NativeKeyCodes.Primary(macOS: false).Should().Be(Modifier.Ctrl);
    }

    [Fact]
    public void Key_codes_match_the_platform_headers()
    {
        // Values from Win32 metadata, xorgproto keysymdef.h, linux/input-event-codes.h, HIToolbox Events.h.
        NativeKeyCodes.WindowsVirtualKey(Key.Enter).Should().Be((ushort)0x0D);
        NativeKeyCodes.X11Keysym(Key.Enter).Should().Be(0xFF0Du);
        NativeKeyCodes.Evdev(Key.Enter).Should().Be((ushort)28);
        NativeKeyCodes.MacVirtualKey(Key.Enter).Should().Be((ushort)0x24);
        NativeKeyCodes.WindowsVirtualKey(Key.F24).Should().Be((ushort)0x87);
        NativeKeyCodes.MacVirtualKey(Key.Backspace).Should().Be((ushort)0x33); // kVK_Delete: macOS calls backspace "delete"
        NativeKeyCodes.MacVirtualKey(Key.ForwardDelete).Should().Be((ushort)0x75);
        NativeKeyCodes.MacVirtualKey(Modifier.RightMeta).Should().Be((ushort)0x36);
    }

    [Fact]
    public void Keys_an_os_lacks_have_no_code_there()
    {
        NativeKeyCodes.MacVirtualKey(Key.PrintScreen).Should().BeNull();
        NativeKeyCodes.MacVirtualKey(Key.F21).Should().BeNull();
        // kVK_ContextualMenu is newer than the pinned macOS headers and marked unproven: refused, not guessed.
        NativeKeyCodes.MacVirtualKey(Key.Menu).Should().BeNull();
        NativeKeyCodes.WindowsVirtualKey(Key.Menu).Should().Be((ushort)0x5D);
    }

    [Fact]
    public void Routes_declare_their_side_effects()
    {
        var sendInput = InputRouteCatalog.All.Single(r => r.Id == "win_sendinput");
        sendInput.Effects.Should().Be(Effect.FocusSteal | Effect.CursorMove);
        sendInput.Background.Should().BeFalse();
        InputRouteCatalog.All.Single(r => r.Id == "mac_paste").Effects.Should().Be(Effect.ClipboardWrite);
        InputRouteCatalog.All.Single(r => r.Id == "mac_skylight_pid").IsPrivate.Should().BeTrue();
        InputRouteCatalog.All.Single(r => r.Id == "portal_screenshot").Requires.Should().Contain("portal_consent");
    }

    [Fact]
    public void Every_ladder_names_routes_that_exist()
    {
        var ids = InputRouteCatalog.All.Select(r => r.Id).ToHashSet();
        foreach (var (platform, kind) in new[] { ("windows", "keyboard"), ("macos", "keyboard_background"), ("linux_x11", "text"), ("linux_wayland", "pointer") })
        {
            var ladder = InputRouteCatalog.Ladder(platform, kind);
            ladder.Should().NotBeEmpty();
            ladder.Should().OnlyContain(id => ids.Contains(id));
        }
    }

    [Fact]
    public void Policies_allow_effects_in_increasing_order()
    {
        InputRouteCatalog.Allowed("headless").Should().Be(Effect.None);
        InputRouteCatalog.Allowed("focus_fallback").Should().Be(Effect.FocusSteal);
        InputRouteCatalog.Allowed("headed").Should().Be(Effect.FocusSteal | Effect.CursorMove | Effect.ClipboardWrite);
    }

    [Fact]
    public void Refused_outcome_carries_its_meaning()
    {
        var o = Outcome.Refused(RefusalCode.AmbiguousKey, "keyboard");
        o.Delivery.Should().Be(Delivery.NotDelivered);
        o.Effect.Should().Be(ActionEffect.Refused);
        o.Hint.Should().Contain("explicit name");
    }

    [Fact]
    public void Generated_source_names_the_pinned_specs()
    {
        ComputerVocabularySource.Source.Should().StartWith("HPD-AI/HPD-Agent-InternalDocs@");
        ComputerVocabularySource.AccessibilityVocabularySha256.Should().HaveLength(64);
        ComputerVocabularySource.PhysicalVocabularySha256.Should().HaveLength(64);
    }

    [Fact]
    public void Child_steps_keep_their_child()
    {
        // The generator once dropped child_role/child_subrole, so a scroll rung would have set the slider's value.
        var scroll = HPD.Agent.ToolHarness.Computer.Vocabulary.Native.NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.Scroll && r.Platform == AccessibilityPlatform.Atspi);
        scroll.Steps.Where(s => s.Target == "Value").Should().NotBeEmpty().And.OnlyContain(s => s.Child == "role:scrollbar");
        var close = HPD.Agent.ToolHarness.Computer.Vocabulary.Native.NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.CloseWindow && r.Platform == AccessibilityPlatform.Ax);
        close.Steps.Single().Should().Match<ActionStep>(s => s.Child == "subrole:AXCloseButton" && s.Target == "AXPress");
    }
}
