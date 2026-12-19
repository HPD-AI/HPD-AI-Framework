using System.Text.Json;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// Conformance check: a real AT-SPI walk of the GTK 3 fixture (recorded by
/// HPD-Agent.Harness.Computer.Linux.LiveSmoke --record under Xvfb) replayed through the
/// generated Linux rules. Each fixture control declares what it should map to.
/// Re-record after a toolkit or vocabulary change; the live smoke checks the same table.
/// </summary>
public class GtkFixtureReplayTests
{
    private static readonly Lazy<Dictionary<string, (RoleResolution Role, StateResolution States, AtspiFacts Facts)>> Mapped = new(Map);

    public static TheoryData<string, Role, State[]> Conforming => new()
    {
        { "HPD A11y Fixture", Role.Window, [] },
        { "Fixture button", Role.Button, [State.Focused] },
        { "Fixture checkbox", Role.Checkbox, [State.Checked] },
        { "Fixture radio A", Role.Radio, [] },
        { "Fixture radio B", Role.Radio, [State.Checked] },
        { "Fixture entry", Role.TextBox, [] },
        { "Fixture switch", Role.Switch, [State.Checked] },
        { "Fixture link", Role.Link, [] },
        { "Fixture toggle", Role.Button, [State.Pressed] },
        { "Fixture password", Role.TextBox, [State.Secure] },
        { "Fixture combo", Role.ComboBox, [] },
        { "Fixture spin", Role.SpinButton, [] },
        { "Fixture slider", Role.Slider, [] },
        { "Fixture progress", Role.ProgressBar, [] },
        { "Fixture expander", Role.Button, [State.Collapsed] },
        { "Fixture table", Role.Table, [] },
        { "Row one", Role.Cell, [] },
        { "Name", Role.ColumnHeader, [] },
        { "Fixture tabs", Role.TabList, [] },
        { "Tab one", Role.Tab, [State.Selected] },
        { "Fixture static text", Role.Text, [] },
        { "File", Role.Menu, [] },
        { "Autosave", Role.MenuItem, [State.Checked] },
    };

    [Theory]
    [MemberData(nameof(Conforming))]
    public void Fixture_control_maps_as_declared(string name, Role role, State[] states)
    {
        var m = Mapped.Value[name];
        m.Role.Role.Should().Be(role, $"native role {m.Facts.NativeRole}");
        foreach (var state in states) m.States.Present.Should().Contain(state, $"native states {string.Join(",", m.Facts.States)}");
    }

    [Fact]
    public void Every_walked_node_has_a_matching_rule()
    {
        Mapped.Value.Values.Where(m => !m.Role.Matched).Select(m => m.Facts.NativeRole).Should().BeEmpty();
    }

    [Fact]
    public void Expander_is_the_disclosure_variant_and_entry_is_single_line()
    {
        Mapped.Value["Fixture expander"].Role.Variant.Should().Be("disclosure");
        Mapped.Value["Fixture entry"].Role.Variant.Should().BeNull("GtkEntry is TEXT + SINGLE_LINE");
    }

    [Fact]
    public void Recorded_action_names_are_the_non_localized_ones()
    {
        Mapped.Value["Fixture switch"].Facts.Actions.Should().Equal("toggle");
        Mapped.Value["Fixture button"].Facts.Actions.Should().Equal("click");
    }

    [Fact]
    public void Every_recorded_state_is_a_known_atspi_state()
    {
        var known = Enumerable.Range(0, 64).Select(i => AtspiNumbers.StateName((uint)i)).OfType<string>().ToHashSet();
        Mapped.Value.Values.SelectMany(m => m.Facts.States).Distinct().Where(s => !known.Contains(s)).Should().BeEmpty();
    }

    private static Dictionary<string, (RoleResolution, StateResolution, AtspiFacts)> Map()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "linux-gtk3-fixture.atspi.json")));
        var result = new Dictionary<string, (RoleResolution, StateResolution, AtspiFacts)>(StringComparer.Ordinal);
        var parents = new List<Role>(); // canonical role at each depth of the current path
        var index = 0;
        foreach (var node in doc.RootElement.GetProperty("nodes").EnumerateArray())
        {
            {
                var depth = node.GetProperty("depth").GetInt32();
                var parent = depth > 0 && parents.Count >= depth ? parents[depth - 1] : (Role?)null;
                var facts = new AtspiFacts(node, parent);
                var role = RoleResolver.Resolve(AccessibilityPlatform.Atspi, facts);
                var states = StateResolver.Resolve(AccessibilityPlatform.Atspi, role.Role, facts);
                if (parents.Count > depth) parents.RemoveRange(depth, parents.Count - depth);
                parents.Add(role.Role);
                var name = node.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (!string.IsNullOrEmpty(name)) result.TryAdd(name, (role, states, facts));
                else result.TryAdd($"#{index}", (role, states, facts));
                index++;
            }
        }
        return result;
    }

    /// <summary>Facts from one recorded AT-SPI node, named through the generated AtspiNumbers tables.</summary>
    internal sealed class AtspiFacts : INativeFacts
    {
        public AtspiFacts(JsonElement node, Role? parent)
        {
            NativeRole = node.GetProperty("native_role").GetString();
            ParentRole = parent;
            States = Strings(node, "states").ToHashSet(StringComparer.Ordinal);
            Interfaces = Strings(node, "interfaces").ToHashSet(StringComparer.Ordinal);
            Actions = Strings(node, "actions").ToArray();
        }

        public string? NativeRole { get; }
        public string? NativeSubrole => null;
        public Role? ParentRole { get; }
        public HashSet<string> States { get; }
        public HashSet<string> Interfaces { get; }
        public string[] Actions { get; }

        private static IEnumerable<string> Strings(JsonElement node, string key) => node.GetProperty(key).EnumerateArray().Select(e => e.GetString()!);

        public Evidence<bool> Test(NativeCondition c) => c.Kind switch
        {
            // A recorded state set is complete, so a missing bit is a known false.
            ConditionKind.State => Evidence<bool>.Known(States.Contains(c.Name)),
            ConditionKind.Interface => Evidence<bool>.Known(Interfaces.Contains(c.Name)),
            ConditionKind.ActionName => Evidence<bool>.Known(Actions.Contains(c.Name, StringComparer.Ordinal)),
            // The dump has no object attributes: xml-roles could not be read.
            ConditionKind.XmlRole => Evidence<bool>.Unknown("object attributes not recorded"),
            _ => Evidence<bool>.Absent("not an AT-SPI condition"),
        };
    }
}
