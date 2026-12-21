using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// The OS-independent parts of the AX backend: what it reads, against the generated AX rules and
/// sources. Live behaviour is covered by HPD-Agent.Harness.Computer.MacOS.LiveSmoke on a macOS runner.
/// </summary>
[SupportedOSPlatform("macos")] // analyzer only: tables, no AX calls
public class AxBackendTests
{
    [Fact]
    public void Every_attribute_the_generated_rules_compare_is_read()
    {
        var conditions = NativeRoleRules.For(AccessibilityPlatform.Ax).SelectMany(r => r.When.Concat(r.Unless))
            .Concat(NativeStateRules.For(AccessibilityPlatform.Ax).SelectMany(r => r.All.Concat(r.Any))).ToList();
        conditions.Where(c => c.Kind == ConditionKind.AttributeEquals).Select(c => c.Name).Distinct()
            .Where(n => !AxNodeFacts.Attributes.Contains(n)).Should().BeEmpty();
        conditions.Where(c => c.Kind == ConditionKind.AttributeSettable).Select(c => c.Name).Distinct()
            .Where(n => !AxNodeFacts.SettableChecks.Contains(n)).Should().BeEmpty();
        AxNodeFacts.Attributes.Should().Contain(["AXRole", "AXSubrole", "AXTitle", "AXValue", "AXEnabled"]);
    }

    [Fact]
    public void The_ax_backend_handles_every_generated_property_source()
    {
        NativePropertySources.All.Where(s => s.Platform == AccessibilityPlatform.Ax && !AxBackend.Handles(s))
            .Select(s => string.Join("+", s.Members)).Should().BeEmpty();
    }

    [Fact]
    public void Every_ax_event_source_is_a_notification()
    {
        foreach (var kind in EventInfo.All)
            EventInfo.Sources(AccessibilityPlatform.Ax, kind).Should().OnlyContain(s => s.Mechanism == EventMechanism.AxNotification && s.Names.All(n => n.StartsWith("AX", StringComparison.Ordinal)));
    }

    [Fact]
    public void Every_ax_route_mechanism_is_one_the_backend_drives()
    {
        NativeActionRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Ax).SelectMany(r => r.Steps)
            .Select(s => s.Mechanism).Distinct().Should().BeSubsetOf(["action", "set_attribute", "parent_set_attribute"]);
    }

    [Fact]
    public void Every_route_precondition_is_read()
    {
        foreach (var c in NativeActionRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Ax).SelectMany(r => r.Steps).SelectMany(s => s.When ?? []))
            (c.Kind switch
            {
                ConditionKind.AttributeSettable => AxNodeFacts.SettableChecks.Contains(c.Name),
                ConditionKind.AttributeEquals => AxNodeFacts.Attributes.Contains(c.Name),
                _ => true,
            }).Should().BeTrue($"{c.Kind} {c.Name} is a route precondition the AX backend must read");
    }
}

/// <summary>AX window ids keep the title, so a window whose element was replaced is found again.</summary>
public class AxWindowIdTests
{
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("macos")] // analyzer only: string handling
    public void A_window_id_round_trips_with_a_title_that_has_separators()
    {
        var id = HPD.Agent.ToolHarness.Computer.MacOS.AxBackend.EncodeWindow(42, 7, "ab12cd-1", "A|B title");
        HPD.Agent.ToolHarness.Computer.MacOS.AxBackend.TryDecodeWindow(id, out var pid, out var start, out var token, out var title).Should().BeTrue();
        (pid, start, token, title).Should().Be((42, 7L, "ab12cd-1", "A|B title"));
        HPD.Agent.ToolHarness.Computer.MacOS.AxBackend.TryDecodeWindow(new WindowId("ax|42|7|1"), out _, out _, out _, out var none).Should().BeTrue();
        none.Should().BeNull();
    }
}
