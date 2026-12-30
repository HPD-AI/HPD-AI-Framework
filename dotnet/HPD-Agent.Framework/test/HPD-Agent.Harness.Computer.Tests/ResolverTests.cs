using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The tri-state rules of the spec, applied by the resolvers to the generated tables.</summary>
public class ResolverTests
{
    [Fact]
    public void A_button_with_a_hyperlink_is_a_link_only_in_gtk()
    {
        // Browsers put Hyperlink on every embedded object, their plain buttons too.
        RoleResolver.Resolve(AccessibilityPlatform.Atspi, new FakeFacts("BUTTON").With("Hyperlink", "gtk")).Role.Should().Be(Role.Link);
        RoleResolver.Resolve(AccessibilityPlatform.Atspi, new FakeFacts("BUTTON").With("Hyperlink")).Role.Should().Be(Role.Button);
        RoleResolver.Resolve(AccessibilityPlatform.Atspi, new FakeFacts("BUTTON").With("Hyperlink", "HAS_POPUP")).Role.Should().Be(Role.MenuButton);
    }

    [Fact]
    public void A_blank_cell_that_toggles_is_a_box_and_only_a_blank_one_is_asked_for_its_actions()
    {
        static FakeFacts Cell(params string[] has) => new FakeFacts("TABLE_CELL").With("Action").With(has);
        static bool Asks(FakeFacts f) => RoleResolver.Asks(AccessibilityPlatform.Atspi, f, ConditionKind.ActionName);
        RoleResolver.Resolve(AccessibilityPlatform.Atspi, Cell("toggle")).Role.Should().Be(Role.Checkbox);
        RoleResolver.Resolve(AccessibilityPlatform.Atspi, Cell("Text")).Role.Should().Be(Role.Cell);
        RoleResolver.Resolve(AccessibilityPlatform.Atspi, Cell()).Role.Should().Be(Role.Cell);
        Asks(Cell()).Should().BeTrue();
        Asks(Cell("Text")).Should().BeFalse("a sheet's cells are words, and each question costs a call");
        Asks(Cell("Image")).Should().BeFalse();
        var words = new FakeFacts("TABLE_CELL") { Named = true }.With("Action", "toggle");
        RoleResolver.Resolve(AccessibilityPlatform.Atspi, words).Role.Should().Be(Role.Cell, "Qt offers toggle on every cell of a table");
        Asks(words).Should().BeFalse();
        Asks(new FakeFacts("TABLE_CELL")).Should().BeFalse();
    }

    [Fact]
    public void A_box_without_an_action_does_not_say_whether_it_is_on()
    {
        StateResolution Of(string role, params string[] has) => StateResolver.Resolve(AccessibilityPlatform.Atspi, role == "RADIO_BUTTON" ? Role.Radio : Role.Checkbox, new FakeFacts(role).With(has));
        Of("CHECK_BOX").Unknown.Should().Contain(State.Checked);
        Of("CHECK_BOX", "Action").Unknown.Should().NotContain(State.Checked);
        Of("CHECK_BOX", "CHECKED").Present.Should().Contain(State.Checked);
        Of("RADIO_BUTTON").Unknown.Should().NotContain(State.Checked);
    }

    [Fact]
    public void A_tab_that_cannot_be_selected_is_selected_when_it_is_the_focused_one()
    {
        StateResolver.Resolve(AccessibilityPlatform.Atspi, Role.Tab, new FakeFacts("PAGE_TAB").With("FOCUSED")).Present.Should().Contain(State.Selected);
        StateResolver.Resolve(AccessibilityPlatform.Atspi, Role.Tab, new FakeFacts("PAGE_TAB").With("FOCUSED", "SELECTABLE")).Present.Should().NotContain(State.Selected);
        StateResolver.Resolve(AccessibilityPlatform.Atspi, Role.Button, new FakeFacts("BUTTON").With("FOCUSED")).Present.Should().NotContain(State.Selected);
    }

    [Fact]
    public void A_read_only_field_is_not_set()
    {
        var step = Vocabulary.Native.NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.SetValue && r.Platform == AccessibilityPlatform.Atspi).Steps.Single(s => s.Target == "EditableText");
        step.AppliesTo(Role.TextBox, new FakeFacts("TEXT")).Should().BeTrue();
        step.AppliesTo(Role.TextBox, new FakeFacts("TEXT").With("READ_ONLY")).Should().BeFalse();
    }

    [Fact]
    public void Uia_button_with_expand_collapse_is_a_menu_button()
    {
        var r = RoleResolver.Resolve(AccessibilityPlatform.Uia, new FakeFacts("Button").With("ExpandCollapse"));
        r.Role.Should().Be(Role.MenuButton);
        r.Matched.Should().BeTrue();
    }

    [Fact]
    public void Uia_plain_button_is_a_button()
    {
        RoleResolver.Resolve(AccessibilityPlatform.Uia, new FakeFacts("Button")).Role.Should().Be(Role.Button);
    }

    [Fact]
    public void Unknown_unless_read_does_not_exclude_the_unrefined_role()
    {
        // ExpandCollapse availability could not be read: keep the unrefined role (button), never guess menubutton.
        var r = RoleResolver.Resolve(AccessibilityPlatform.Uia, new FakeFacts("Button").WithUnknown("ExpandCollapse"));
        r.Role.Should().Be(Role.Button);
    }

    [Fact]
    public void Unknown_when_read_skips_the_refinement_and_says_so()
    {
        // AT-SPI LIST_ITEM is an option only inside a listbox; with the parent unresolved the refinement is skipped.
        var r = RoleResolver.Resolve(AccessibilityPlatform.Atspi, new FakeFacts("LIST_ITEM"));
        r.Role.Should().Be(Role.ListItem);
        r.SkippedUnknown.Should().BeTrue();

        RoleResolver.Resolve(AccessibilityPlatform.Atspi, new FakeFacts("LIST_ITEM", parent: Role.ListBox)).Role.Should().Be(Role.Option);
    }

    [Fact]
    public void Ax_subrole_rules_win_over_the_plain_role()
    {
        RoleResolver.Resolve(AccessibilityPlatform.Ax, new FakeFacts("AXCheckBox", "AXSwitch")).Role.Should().Be(Role.Switch);
        RoleResolver.Resolve(AccessibilityPlatform.Ax, new FakeFacts("AXCheckBox")).Role.Should().Be(Role.Checkbox);
        RoleResolver.Resolve(AccessibilityPlatform.Ax, new FakeFacts("AXTextField", "AXSearchField")).Variant.Should().Be("search");
    }

    [Fact]
    public void Uia_tab_names_are_inverted_against_aria()
    {
        RoleResolver.Resolve(AccessibilityPlatform.Uia, new FakeFacts("TabItem")).Role.Should().Be(Role.Tab);
        RoleResolver.Resolve(AccessibilityPlatform.Uia, new FakeFacts("Tab")).Role.Should().Be(Role.TabList);
    }

    [Fact]
    public void An_unmapped_native_role_is_unknown_and_not_matched()
    {
        var r = RoleResolver.Resolve(AccessibilityPlatform.Ax, new FakeFacts("AXSomethingNew"));
        r.Role.Should().Be(Role.Unknown);
        r.Matched.Should().BeFalse();
    }

    [Fact]
    public void Atspi_disabled_needs_all_three_bits_unset()
    {
        var off = StateResolver.Resolve(AccessibilityPlatform.Atspi, Role.Button, new FakeFacts("BUTTON"));
        off.Present.Should().Contain(State.Disabled);
        var readOnly = StateResolver.Resolve(AccessibilityPlatform.Atspi, Role.Button, new FakeFacts("BUTTON").With("READ_ONLY"));
        readOnly.Present.Should().NotContain(State.Disabled, "a read-only control is not disabled");
    }

    [Fact]
    public void Unreadable_state_is_unknown_not_absent()
    {
        var s = StateResolver.Resolve(AccessibilityPlatform.Uia, Role.Checkbox,
            new FakeFacts("CheckBox").With("Toggle").WithUnknown("ToggleToggleState"));
        s.Present.Should().NotContain(State.Checked);
        s.Unknown.Should().Contain(State.Checked);
    }

    [Fact]
    public void Checked_applies_only_to_checkable_roles()
    {
        var facts = new FakeFacts("CheckBox").With("Toggle").WithValue("ToggleToggleState", "On");
        StateResolver.Resolve(AccessibilityPlatform.Uia, Role.Checkbox, facts).Present.Should().Contain(State.Checked);
        StateResolver.Resolve(AccessibilityPlatform.Uia, Role.Group, facts).Present.Should().NotContain(State.Checked);
    }

    [Fact]
    public void Ax_expanded_reads_either_attribute()
    {
        StateResolver.Resolve(AccessibilityPlatform.Ax, Role.TreeItem, new FakeFacts("AXRow", "AXOutlineRow").WithValue("AXDisclosing", "true"))
            .Present.Should().Contain(State.Expanded);
    }

    [Fact]
    public void Atspi_password_text_is_secure_by_role()
    {
        StateResolver.Resolve(AccessibilityPlatform.Atspi, Role.TextBox, new FakeFacts("PASSWORD_TEXT").With("ENABLED"))
            .Present.Should().Contain(State.Secure);
    }

    // Lessons ledger O9: HeadingLevel is an enum, never a boolean.
    [Theory]
    [InlineData("HeadingLevel2", Role.Heading)]
    [InlineData("HeadingLevel9", Role.Heading)]
    [InlineData("HeadingLevel_None", Role.Text)]
    internal void Uia_text_is_a_heading_only_for_a_real_heading_level(string level, Role expected)
    {
        RoleResolver.Resolve(AccessibilityPlatform.Uia, new FakeFacts("Text").WithValue("HeadingLevel", level)).Role.Should().Be(expected);
    }

    [Fact]
    public void Uia_unreadable_heading_level_keeps_text_and_says_so()
    {
        var r = RoleResolver.Resolve(AccessibilityPlatform.Uia, new FakeFacts("Text").WithUnknown("HeadingLevel"));
        r.Role.Should().Be(Role.Text);
        r.SkippedUnknown.Should().BeTrue();
    }

    [Fact]
    public void Uia_heading_level_numbers_decode_from_the_metadata_values()
    {
        HPD.Agent.ToolHarness.Computer.Vocabulary.Native.UiaEnums.HeadingLevelName(80050).Should().Be("HeadingLevel_None");
        HPD.Agent.ToolHarness.Computer.Vocabulary.Native.UiaEnums.HeadingLevelNumber(80053).Should().Be(3);
        HPD.Agent.ToolHarness.Computer.Vocabulary.Native.UiaEnums.HeadingLevelNumber(80050).Should().BeNull();
    }

    [Fact]
    public void The_spec_has_no_hand_written_uia_hooks_left()
    {
        HPD.Agent.ToolHarness.Computer.Vocabulary.Native.NativeStateRules.Uia.Where(r => r.Hook is not null).Select(r => r.State).Should().BeEmpty();
    }

    [Fact]
    public void A_selected_radio_is_checked_but_a_selected_checkbox_is_not()
    {
        var radio = new FakeFacts("RadioButton").With("SelectionItem", "SelectionItemIsSelected");
        StateResolver.Resolve(AccessibilityPlatform.Uia, Role.Radio, radio).Present.Should().Contain(State.Checked);
        var checkbox = new FakeFacts("CheckBox").With("SelectionItem", "SelectionItemIsSelected");
        StateResolver.Resolve(AccessibilityPlatform.Uia, Role.Checkbox, checkbox).Present.Should().NotContain(State.Checked, "the radio row narrows checked to radio");
    }

    [Theory]
    [InlineData(8, State.Pressed)]          // STATE_SYSTEM_PRESSED
    [InlineData(2048, State.Busy)]          // STATE_SYSTEM_BUSY
    [InlineData(1073741824, State.HasPopup)] // STATE_SYSTEM_HASPOPUP
    internal void Legacy_state_bits_come_from_the_metadata(int bits, State expected)
    {
        var f = new FakeFacts("Button").With("LegacyIAccessible").WithValue("LegacyIAccessibleState", (bits | 1048576).ToString(System.Globalization.CultureInfo.InvariantCulture));
        StateResolver.Resolve(AccessibilityPlatform.Uia, Role.Button, f).Present.Should().Contain(expected);
        var none = new FakeFacts("Button").With("LegacyIAccessible").WithValue("LegacyIAccessibleState", "1048576");
        StateResolver.Resolve(AccessibilityPlatform.Uia, Role.Button, none).Present.Should().NotContain(expected);
    }

    [Fact]
    public void Secure_is_fail_safe()
    {
        var known = StateResolver.Resolve(AccessibilityPlatform.Uia, Role.TextBox, new FakeFacts("Edit").With("IsPassword"));
        known.MayBeSecure.Should().BeTrue();
        var unreadable = StateResolver.Resolve(AccessibilityPlatform.Uia, Role.TextBox, new FakeFacts("Edit").WithUnknown("IsPassword"));
        unreadable.MayBeSecure.Should().BeTrue("a password flag that could not be read is treated as set");
        var plain = StateResolver.Resolve(AccessibilityPlatform.Uia, Role.TextBox, new FakeFacts("Edit"));
        plain.MayBeSecure.Should().BeFalse();
        StateResolver.Resolve(AccessibilityPlatform.Atspi, Role.TextBox, new FakeFacts("PASSWORD_TEXT")).MayBeSecure.Should().BeTrue();
        StateResolver.Resolve(AccessibilityPlatform.Ax, Role.TextBox, new FakeFacts("AXTextField", "AXSecureTextField")).MayBeSecure.Should().BeTrue();
    }
}
