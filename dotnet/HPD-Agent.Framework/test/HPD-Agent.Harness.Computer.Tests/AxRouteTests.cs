using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Xunit;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Which call the macOS route ladders make first for a control, as browsers and AppKit show it.</summary>
public class AxRouteTests
{
    private static string? First(AccessibleAction action, Role role, FakeFacts facts) =>
        NativeActionRoutes.All.Single(r => r.Action == action && r.Platform == AccessibilityPlatform.Ax)
            .Steps.FirstOrDefault(s => s.AppliesTo(role, facts) && s.Child is null)?.Target;

    [Theory]
    [InlineData(AccessibleAction.Expand)]
    [InlineData(AccessibleAction.Collapse)]
    [InlineData(AccessibleAction.Select)]
    internal void Only_showing_a_menu_opens_the_context_menu(AccessibleAction action) =>
        Assert.DoesNotContain(NativeActionRoutes.All.Single(r => r.Action == action && r.Platform == AccessibilityPlatform.Ax).Steps, s => s.Target == "AXShowMenu");

    [Theory]
    [InlineData("AXStaticText", Role.ListBox, Role.Option)]
    [InlineData("AXStaticText", Role.List, Role.Option)]
    [InlineData("AXStaticText", Role.Group, Role.Text)]
    [InlineData("AXStaticText", null, Role.Text)]
    [InlineData("AXDateTimeArea", Role.Group, Role.TextBox)]
    internal void A_page_names_its_options_and_date_fields_its_own_way(string native, Role? parent, Role role) =>
        Assert.Equal(role, RoleResolver.Resolve(AccessibilityPlatform.Ax, new FakeFacts(native, parent: parent)).Role);

    [Fact]
    public void A_dropdown_opens_by_pressing() => Assert.Equal("AXPress", First(AccessibleAction.Expand, Role.ComboBox, new("AXPopUpButton")));

    [Fact]
    public void An_editable_combo_box_is_expanded_not_pressed() => Assert.Equal("AXExpanded", First(AccessibleAction.Expand, Role.ComboBox, new("AXComboBox")));

    [Fact]
    public void A_web_disclosure_is_a_button_that_lists_its_expanded_state()
    {
        var more = new FakeFacts("AXButton").With("AXExpanded").WithValue("AXExpanded", "false");
        Assert.Equal("AXPress", First(AccessibleAction.Expand, Role.Button, more));
        Assert.Contains(State.Collapsed, StateResolver.Resolve(AccessibilityPlatform.Ax, Role.Button, more).Present);
    }

    [Fact]
    public void A_button_that_only_answers_false_for_expanded_is_neither_collapsed_nor_pressed()
    {
        var plain = new FakeFacts("AXButton").WithValue("AXExpanded", "false");
        Assert.NotEqual("AXPress", First(AccessibleAction.Expand, Role.Button, plain));
        Assert.DoesNotContain(State.Collapsed, StateResolver.Resolve(AccessibilityPlatform.Ax, Role.Button, plain).Present);
    }

    [Theory]
    [InlineData(AccessibleAction.Expand, "true")]
    [InlineData(AccessibleAction.Collapse, "false")]
    internal void A_disclosure_triangle_without_a_press_goes_through_what_it_opens(AccessibleAction action, string state)
    {
        var steps = NativeActionRoutes.All.Single(r => r.Action == action && r.Platform == AccessibilityPlatform.Ax).Steps
            .Where(s => s.Child is null && s.AppliesTo(Role.Button, new FakeFacts("AXDisclosureTriangle"))).ToList();
        Assert.Equal("AXPress", steps[0].Target);
        Assert.Equal(("parent_set_attribute", "AXExpanded", state), (steps[1].Mechanism, steps[1].Target, steps[1].Arguments[0]));
    }

    [Fact]
    public void An_open_dropdown_is_closed_at_the_menu_on_screen() =>
        Assert.Equal(("screen:menu", "AXCancel"), (NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.Collapse && r.Platform == AccessibilityPlatform.Ax).Steps[0].Child,
            NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.Collapse && r.Platform == AccessibilityPlatform.Ax).Steps[0].Target));

    [Theory]
    [InlineData(Role.Tab, "AXRadioButton")]
    [InlineData(Role.MenuItem, "AXMenuItem")]
    internal void Tabs_and_options_are_pressed(Role role, string native) => Assert.Equal("AXPress", First(AccessibleAction.Select, role, new(native)));

    [Fact]
    public void A_web_field_takes_the_focus_before_its_value() =>
        Assert.True(NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.SetValue && r.Platform == AccessibilityPlatform.Ax).Steps.Single().FocusFirstInPage);
}
