using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Virtualization detection from the generated conditions.</summary>
public class VirtualizationTests
{
    [Fact]
    public void Each_os_detects_from_its_generated_conditions()
    {
        Virtualization.Detect(AccessibilityPlatform.Uia, new FakeFacts("List").With("ItemContainer")).IsTrue().Should().BeTrue();
        Virtualization.Detect(AccessibilityPlatform.Uia, new FakeFacts("List")).IsFalse().Should().BeTrue();
        Virtualization.Detect(AccessibilityPlatform.Atspi, new FakeFacts("TABLE").With("MANAGES_DESCENDANTS")).IsTrue().Should().BeTrue();
        Virtualization.Detect(AccessibilityPlatform.Ax, new FakeFacts("AXOutline")).IsTrue().Should().BeTrue();
        Virtualization.Detect(AccessibilityPlatform.Ax, new FakeFacts("AXGroup")).IsFalse().Should().BeTrue();
    }

    [Fact]
    public void An_unreadable_condition_is_unknown_so_the_walk_stays_bounded()
    {
        Virtualization.Detect(AccessibilityPlatform.Uia, new FakeFacts("List").WithUnknown("ItemContainer")).IsUnknown.Should().BeTrue();
    }

    [Fact]
    public void The_probe_bound_is_the_tree_default() =>
        new TreeQuery().MaxManagedChildren.Should().Be(VirtualizationInfo.MaxProbe).And.Be(1200);
}
