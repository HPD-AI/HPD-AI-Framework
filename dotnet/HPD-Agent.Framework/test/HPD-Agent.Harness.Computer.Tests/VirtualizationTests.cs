using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Virtualization detection from the generated conditions.</summary>
public class VirtualizationTests
{
    [Fact]
    public void Each_os_detects_from_its_generated_conditions()
    {
        Virtualization.Detect(AccessibilityPlatform.Uia, Role.List, new FakeFacts("List").With("ItemContainer")).IsTrue().Should().BeTrue();
        Virtualization.Detect(AccessibilityPlatform.Uia, Role.List, new FakeFacts("List")).IsFalse().Should().BeTrue();
        Virtualization.Detect(AccessibilityPlatform.Atspi, null, new FakeFacts("TABLE").With("MANAGES_DESCENDANTS")).IsTrue().Should().BeTrue();
        Virtualization.Detect(AccessibilityPlatform.Ax, Role.Tree, new FakeFacts("AXOutline")).IsTrue().Should().BeTrue();
        Virtualization.Detect(AccessibilityPlatform.Ax, Role.Group, new FakeFacts("AXGroup")).IsFalse().Should().BeTrue();
    }

    [Fact]
    public void Only_collections_virtualize_whatever_their_patterns_say()
    {
        // Census: Chromium's top window on UIA offers ItemContainer; it is no list of realized items.
        Virtualization.Detect(AccessibilityPlatform.Uia, Role.Window, new FakeFacts("Window").With("ItemContainer")).IsFalse().Should().BeTrue();
        Virtualization.Detect(AccessibilityPlatform.Uia, Role.ListBox, new FakeFacts("List").With("ItemContainer")).IsTrue().Should().BeTrue();
    }

    [Fact]
    public void An_unreadable_condition_is_unknown_so_the_walk_stays_bounded()
    {
        Virtualization.Detect(AccessibilityPlatform.Uia, Role.List, new FakeFacts("List").WithUnknown("ItemContainer")).IsUnknown.Should().BeTrue();
    }

    [Fact]
    public void The_probe_bound_is_the_tree_default() =>
        new TreeQuery().MaxManagedChildren.Should().Be(VirtualizationInfo.MaxProbe).And.Be(1200);
}
