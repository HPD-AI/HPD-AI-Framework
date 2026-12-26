using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using HPD.Agent.ToolHarness.Computer.Windows;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// The OS-independent parts of the UIA backend: its property table against the generated
/// rules, value rendering, rule evaluation over UIA facts, and HRESULT classification.
/// Only tables and pure functions are touched, so these run on any OS; the live behaviour
/// is covered by HPD-Agent.Harness.Computer.Windows.LiveSmoke on a Windows runner.
/// </summary>
[SupportedOSPlatform("windows10.0")] // analyzer only: nothing here calls UI Automation
public class UiaBackendTests
{
    private static IEnumerable<NativeCondition> UiaConditions() =>
        NativeRoleRules.Uia.SelectMany(r => r.When.Concat(r.Unless))
            .Concat(NativeStateRules.Uia.SelectMany(r => r.All.Concat(r.Any)));

    [Fact]
    public void Every_property_the_generated_rules_test_is_read()
    {
        var read = UiaProperties.Read.Select(p => p.Name).ToHashSet();
        UiaConditions().Where(c => c.Kind is ConditionKind.PropertyTrue or ConditionKind.PropertyEquals or ConditionKind.PropertyIn)
            .Select(c => c.Name).Distinct().Where(n => !read.Contains(n)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("abcdef", 0, 4, 4)]
    [InlineData("abcdef", 4, 4, 2)]
    [InlineData("ab\ncd", 0, 4, 2)] // up to a key of its own
    [InlineData("abc\ud83d\ude00", 0, 4, 3)] // a pair is not split
    [InlineData("\ud83d\ude00a", 0, 1, 2)]
    [InlineData("ab\ud83d", 0, 3, 3)] // half of one as it comes
    [InlineData("\ud83db", 0, 1, 1)]
    public void Text_goes_in_groups(string text, int start, int most, int length) =>
        Win32InputBackend.GroupAt(text, start, most).Should().Be(length);

    [Fact]
    public void Every_pattern_the_generated_rules_and_routes_use_is_read()
    {
        var read = UiaProperties.Patterns.Select(p => p.Name).ToHashSet();
        UiaConditions().Where(c => c.Kind == ConditionKind.Pattern).Select(c => c.Name)
            .Concat(NativeActionRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Uia).SelectMany(r => r.Steps).Where(s => s.Mechanism == "pattern").Select(s => s.Target))
            .Distinct().Where(n => !read.Contains(n)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("ToggleToggleState", 1, "On")]
    [InlineData("ToggleToggleState", 2, "Indeterminate")]
    [InlineData("ExpandCollapseExpandCollapseState", 0, "Collapsed")]
    [InlineData("ExpandCollapseExpandCollapseState", 3, "LeafNode")]
    [InlineData("HeadingLevel", 80052, "HeadingLevel2")]
    [InlineData("HeadingLevel", 80050, "HeadingLevel_None")]
    [InlineData("ProcessId", 4242, "4242")]
    public void Enum_values_render_by_metadata_name(string property, int value, string expected)
    {
        UiaProperties.RenderInt(property, value).Should().Be(Evidence<string>.Known(expected));
    }

    [Fact]
    public void An_enum_value_outside_the_metadata_is_unknown_not_a_guess()
    {
        UiaProperties.RenderInt("HeadingLevel", 12345).IsUnknown.Should().BeTrue();
        UiaProperties.RenderInt("ToggleToggleState", 7).IsUnknown.Should().BeTrue();
    }

    [Fact]
    public void Control_type_ids_name_the_rules_native_role()
    {
        UiaProperties.ControlTypeName(50000).Should().Be("Button");
        UiaProperties.ControlTypeName(50020).Should().Be("Text");
        UiaProperties.ControlTypeName(49999).Should().Be("ControlType49999");
    }

    private static UiaNodeFacts Facts(int controlType, params (string Name, Evidence<string> Value)[] props)
    {
        var d = props.ToDictionary(p => p.Name, p => p.Value);
        d["ControlType"] = Evidence<string>.Known(controlType.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new UiaNodeFacts(d, Evidence<HashSet<string>>.Known([]), Evidence<string>.Known("42.1"), Evidence<Rect>.Absent(), null);
    }

    [Fact]
    public void Uia_facts_drive_the_heading_rule()
    {
        RoleResolver.Resolve(AccessibilityPlatform.Uia, Facts(50020, ("HeadingLevel", Evidence<string>.Known("HeadingLevel3")))).Role.Should().Be(Role.Heading);
        RoleResolver.Resolve(AccessibilityPlatform.Uia, Facts(50020, ("HeadingLevel", Evidence<string>.Known("HeadingLevel_None")))).Role.Should().Be(Role.Text);
        var unknown = RoleResolver.Resolve(AccessibilityPlatform.Uia, Facts(50020, ("HeadingLevel", Evidence<string>.Unknown("timeout"))));
        unknown.Role.Should().Be(Role.Text);
        unknown.SkippedUnknown.Should().BeTrue();
    }

    [Fact]
    public void A_property_the_backend_did_not_read_is_unknown()
    {
        Facts(50000).Test(new NativeCondition(ConditionKind.PropertyTrue, "IsDialog")).IsUnknown.Should().BeTrue();
    }

    [Fact]
    public void Disabled_needs_a_known_false()
    {
        var disabled = StateResolver.Resolve(AccessibilityPlatform.Uia, Role.Button, Facts(50000, ("IsEnabled", Evidence<string>.Known("false"))));
        disabled.Present.Should().Contain(State.Disabled);
        var unread = StateResolver.Resolve(AccessibilityPlatform.Uia, Role.Button, Facts(50000, ("IsEnabled", Evidence<string>.Unknown("timeout"))));
        unread.Present.Should().NotContain(State.Disabled);
        unread.Unknown.Should().Contain(State.Disabled);
    }

    [Theory]
    [InlineData(0x80040201u, "Absent", "gone")]          // UIA_E_ELEMENTNOTAVAILABLE
    [InlineData(0x80010108u, "Absent", "gone")]          // RPC_E_DISCONNECTED
    [InlineData(0x80040204u, "Absent", "not supported")] // UIA_E_NOTSUPPORTED
    [InlineData(0x80004002u, "Absent", "not supported")] // E_NOINTERFACE
    [InlineData(0x80131505u, "Unknown", "timeout")]      // UIA_E_TIMEOUT
    [InlineData(0x80004005u, "Unknown", "HRESULT 0x80004005")] // E_FAIL: never a guess
    public void Hresults_classify_as_evidence(uint hresult, string kind, string reason)
    {
        var e = UiaCall.Classify<bool>(unchecked((int)hresult));
        e.Kind.ToString().Should().Be(kind);
        e.Reason.Should().Be(reason);
    }

    [Theory]
    [InlineData("ToggleToggleState", "Toggle")]
    [InlineData("SelectionItemIsSelected", "SelectionItem")]
    [InlineData("SelectionCanSelectMultiple", "Selection")]
    [InlineData("ValueIsReadOnly", "Value")]
    [InlineData("RangeValueValue", "RangeValue")]
    [InlineData("ExpandCollapseExpandCollapseState", "ExpandCollapse")]
    [InlineData("LegacyIAccessibleState", "LegacyIAccessible")]
    [InlineData("IsEnabled", null)]
    [InlineData("HeadingLevel", null)]
    public void Pattern_properties_belong_to_their_pattern(string property, string? pattern)
    {
        UiaProperties.OwnerPattern(property).Should().Be(pattern);
    }

    [Fact]
    public void Every_pattern_property_belongs_to_a_pattern_the_backend_reads()
    {
        var read = UiaProperties.Patterns.Select(p => p.Name).ToHashSet();
        UiaProperties.Read.Select(p => UiaProperties.OwnerPattern(p.Name)).OfType<string>().Where(o => !read.Contains(o)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(1200, 1201)]
    [InlineData(0, 1)]
    [InlineData(int.MaxValue, int.MaxValue)] // the first Windows run read no children: int.MaxValue + 1 overflowed
    public void Child_read_limit_never_overflows(int limit, int expected)
    {
        UiaBackend.ChildReadLimit(limit).Should().Be(expected);
    }

    [Fact]
    public void Every_route_precondition_is_read()
    {
        var read = UiaProperties.Read.Select(p => p.Name).ToHashSet();
        var patterns = UiaProperties.Patterns.Select(p => p.Name).ToHashSet();
        foreach (var c in NativeActionRoutes.All.Where(r => r.Platform == AccessibilityPlatform.Uia).SelectMany(r => r.Steps).SelectMany(s => s.When ?? []))
            (c.Kind == ConditionKind.Pattern ? patterns.Contains(c.Name) : read.Contains(c.Name))
                .Should().BeTrue($"{c.Kind} {c.Name} is a route precondition the UIA backend must read");
    }
}
