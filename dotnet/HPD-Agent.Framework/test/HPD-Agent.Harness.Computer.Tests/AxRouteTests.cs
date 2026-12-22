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
    public void Only_showing_a_menu_opens_the_context_menu(AccessibleAction action) =>
        Assert.DoesNotContain(NativeActionRoutes.All.Single(r => r.Action == action && r.Platform == AccessibilityPlatform.Ax).Steps, s => s.Target == "AXShowMenu");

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
    [InlineData(Role.Tab, "AXRadioButton")]
    [InlineData(Role.MenuItem, "AXMenuItem")]
    public void Tabs_and_options_are_pressed(Role role, string native) => Assert.Equal("AXPress", First(AccessibleAction.Select, role, new(native)));

    [Fact]
    public void A_web_field_takes_the_focus_before_its_value() =>
        Assert.True(NativeActionRoutes.All.Single(r => r.Action == AccessibleAction.SetValue && r.Platform == AccessibilityPlatform.Ax).Steps.Single().FocusFirstInPage);
}
