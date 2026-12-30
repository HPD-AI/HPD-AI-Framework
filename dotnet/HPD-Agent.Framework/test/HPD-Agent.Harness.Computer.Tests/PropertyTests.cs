using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using HPD.Agent.ToolHarness.Computer.Windows;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Generated property sources, the shared resolver, and backend coverage of every source.</summary>
public class PropertyTests
{
    private static Task<Evidence<string>> Read(PropertyResolverHarness h, Property p, bool secure = false) =>
        PropertyResolver.ResolveAsync(AccessibilityPlatform.Uia, p, h.Facts, secure, h.Read).AsTask();

    /// <summary>Answers sources from a table keyed by the first member.</summary>
    private sealed class PropertyResolverHarness(FakeFacts facts, Dictionary<string, Evidence<string>> answers)
    {
        public FakeFacts Facts { get; } = facts;
        public List<string> Asked { get; } = [];
        public ValueTask<Evidence<string>> Read(PropertySource s)
        {
            Asked.Add(s.Members[0]);
            return ValueTask.FromResult(answers.TryGetValue(s.Members[0], out var e) ? e : Evidence<string>.Absent("no answer"));
        }
    }

    [Fact]
    public void Every_property_has_a_type_and_sources_per_os()
    {
        PropertyInfo.All.Should().HaveCount(16);
        PropertyInfo.Type(Property.Bounds).Should().Be(PropertyType.Rect);
        PropertyInfo.Type(Property.Range).Should().Be(PropertyType.Range);
        PropertyInfo.NeverReadWhenSecure(Property.Value).Should().BeTrue();
        PropertyInfo.NeverReadWhenSecure(Property.Name).Should().BeFalse();
        NativePropertySources.For(AccessibilityPlatform.Uia, Property.Description).Select(s => s.Members[0]).Should().Equal("FullDescription", "HelpText");
        NativePropertySources.For(AccessibilityPlatform.Uia, Property.Url).Should().BeEmpty("UIA does not expose a URL");
    }

    [Fact]
    public async Task The_first_non_empty_source_wins_in_order()
    {
        var h = new PropertyResolverHarness(new FakeFacts("Text"), new() { ["FullDescription"] = Evidence<string>.Known(""), ["HelpText"] = Evidence<string>.Known("help") });
        (await Read(h, Property.Description)).Should().Be(Evidence<string>.Known("help"));
        h.Asked.Should().Equal("FullDescription", "HelpText");
    }

    [Fact]
    public async Task An_unreadable_source_is_unknown_unless_a_later_one_answers()
    {
        var unknownThenNothing = new PropertyResolverHarness(new FakeFacts("Text"), new() { ["FullDescription"] = Evidence<string>.Unknown("timeout") });
        (await Read(unknownThenNothing, Property.Description)).IsUnknown.Should().BeTrue();
        var unknownThenAnswer = new PropertyResolverHarness(new FakeFacts("Text"), new() { ["FullDescription"] = Evidence<string>.Unknown("timeout"), ["HelpText"] = Evidence<string>.Known("help") });
        (await Read(unknownThenAnswer, Property.Description)).Value.Should().Be("help");
    }

    [Fact]
    public async Task A_gated_source_is_read_only_when_the_gate_holds()
    {
        var closed = new PropertyResolverHarness(new FakeFacts("Edit"), new() { ["ValueValue"] = Evidence<string>.Known("x") });
        (await Read(closed, Property.Value)).IsAbsent.Should().BeTrue();
        closed.Asked.Should().BeEmpty("no Value or RangeValue pattern");
        var open = new PropertyResolverHarness(new FakeFacts("Edit").With("Value"), new() { ["ValueValue"] = Evidence<string>.Known("x") });
        (await Read(open, Property.Value)).Value.Should().Be("x");
        var unknownGate = new PropertyResolverHarness(new FakeFacts("Edit").WithUnknown("Value", "RangeValue"), new() { ["ValueValue"] = Evidence<string>.Known("x") });
        (await Read(unknownGate, Property.Value)).IsUnknown.Should().BeTrue();
    }

    [Fact]
    public async Task A_secure_value_is_never_read_and_unexposed_is_absent()
    {
        var h = new PropertyResolverHarness(new FakeFacts("Edit").With("Value"), new() { ["ValueValue"] = Evidence<string>.Known("hunter2") });
        var secure = await Read(h, Property.Value, secure: true);
        secure.IsAbsent.Should().BeTrue();
        h.Asked.Should().BeEmpty();
        (await Read(h, Property.Url)).Reason.Should().Contain("not exposed");
    }

    [Fact]
    public void Formats_are_invariant()
    {
        PropertyFormat.Rect(new Rect(1, 2.5, 30, 40)).Should().Be("1,2.5,30,40");
        PropertyFormat.Range(0, 100).Should().Be("0..100");
    }

    [Fact]
    public void The_atspi_backend_handles_every_generated_source()
    {
        NativePropertySources.All.Where(s => s.Platform == AccessibilityPlatform.Atspi)
            .SelectMany(s => s.Members).Distinct().Where(m => !AtspiBackend.HandledMembers.Contains(m)).Should().BeEmpty();
    }

    [Fact]
    [SupportedOSPlatform("windows10.0")] // analyzer only: tables, no UI Automation calls
    public void The_uia_backend_handles_every_generated_source_and_resolves_every_name()
    {
        NativePropertySources.All.Where(s => s.Platform == AccessibilityPlatform.Uia && !UiaBackend.Handles(s))
            .Select(s => string.Join("+", s.Members)).Should().BeEmpty();
        UiaProperties.UnresolvedProperties.Should().BeEmpty();
        UiaProperties.UnresolvedPatterns.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-0.5, true)]
    [InlineData(6.89984963091613E-310, false)] // memory the app never wrote
    [InlineData(double.NaN, false)]
    public void A_number_the_app_never_wrote_is_none(double value, bool number) => PropertyFormat.IsNumber(value).Should().Be(number);
}
