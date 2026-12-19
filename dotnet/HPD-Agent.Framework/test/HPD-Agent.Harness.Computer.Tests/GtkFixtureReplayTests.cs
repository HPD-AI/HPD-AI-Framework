using System.Text.Json;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// Conformance check: a real AT-SPI walk of the GTK 3 fixture (hpd-a11y-probe on
/// Xvfb) replayed through the generated Linux rules. Each fixture control declares
/// what it should map to. Known findings are asserted as still differing, so fixing
/// the vocabulary turns them red and they must be moved to the passing table.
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

    // Findings from the first Linux probe run (lessons ledger O6). Each is a vocabulary
    // fix still to make; when it lands, this test fails and the row moves to Conforming.
    [Theory]
    [InlineData("Fixture switch", Role.Switch, "GTK 3 Switch reports TOGGLE_BUTTON, which the spec maps to button")]
    [InlineData("Fixture link", Role.Link, "GTK 3 LinkButton reports BUTTON with the Hyperlink interface")]
    public void Known_finding_still_differs(string name, Role intended, string why)
    {
        Mapped.Value[name].Role.Role.Should().NotBe(intended, why);
    }

    [Fact]
    public void Known_finding_toggle_button_reports_checked_not_pressed()
    {
        // The spec says a two-state push button is button + pressed; GTK sets CHECKED on TOGGLE_BUTTON.
        var toggle = Mapped.Value["Fixture toggle"];
        toggle.Role.Role.Should().Be(Role.Button);
        toggle.States.Present.Should().NotContain(State.Pressed);
        toggle.Facts.States.Should().Contain("CHECKED");
    }

    private static Dictionary<string, (RoleResolution, StateResolution, AtspiFacts)> Map()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "linux-gtk3-fixture.atspi.json")));
        var result = new Dictionary<string, (RoleResolution, StateResolution, AtspiFacts)>(StringComparer.Ordinal);
        foreach (var window in doc.RootElement.GetProperty("windows").EnumerateArray())
        {
            var parents = new List<Role>(); // canonical role at each depth of the current path
            foreach (var node in window.GetProperty("nodes").EnumerateArray())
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
                else result.TryAdd($"#{node.GetProperty("index_path").GetString()}", (role, states, facts));
            }
        }
        return result;
    }

    /// <summary>Facts from one recorded AT-SPI node, named through the generated AtspiNumbers tables.</summary>
    internal sealed class AtspiFacts : INativeFacts
    {
        public AtspiFacts(JsonElement node, Role? parent)
        {
            NativeRole = AtspiNumbers.RoleName(node.GetProperty("role").GetUInt32());
            ParentRole = parent;
            States = node.GetProperty("state_bits").EnumerateArray().Select(b => AtspiNumbers.StateName(b.GetUInt32())).OfType<string>().ToHashSet(StringComparer.Ordinal);
            Interfaces = node.GetProperty("interfaces").EnumerateArray().Select(i => i.GetString()!).ToHashSet(StringComparer.Ordinal);
        }

        public string? NativeRole { get; }
        public string? NativeSubrole => null;
        public Role? ParentRole { get; }
        public HashSet<string> States { get; }
        public HashSet<string> Interfaces { get; }

        public Evidence<bool> Test(NativeCondition c) => c.Kind switch
        {
            // A recorded state set is complete, so a missing bit is a known false.
            ConditionKind.State => Evidence<bool>.Known(States.Contains(c.Name)),
            ConditionKind.Interface => Evidence<bool>.Known(Interfaces.Contains(c.Name)),
            // The dump has no object attributes: xml-roles could not be read.
            ConditionKind.XmlRole => Evidence<bool>.Unknown("object attributes not recorded"),
            _ => Evidence<bool>.Absent("not an AT-SPI condition"),
        };
    }
}
