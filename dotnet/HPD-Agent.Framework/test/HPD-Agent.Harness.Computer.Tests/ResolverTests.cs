using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The tri-state rules of the spec, applied by the resolvers to the generated tables.</summary>
public class ResolverTests
{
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
    public void Uia_text_is_a_heading_only_for_a_real_heading_level(string level, Role expected)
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
}
