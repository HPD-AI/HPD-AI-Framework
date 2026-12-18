using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent;
using Xunit;
using HpdSettings = HPD.Agent.Settings;

namespace HPD.Agent.Tests.AgentConfigSettings;

/// <summary>A nested <c>[SettingsValue]</c> record is one value: replaced as a unit, compared by value, read strictly, nested in the schema.</summary>
public class WholeValueTests
{
    private static JsonElement Json(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);

    [Fact]
    public void RunValue_ReplacesTheWholeNestedRecord_NotMemberByMember()
    {
        var definition = new WholeSettings { Limits = new TestLimits { Calls = 3, Cap = 100 } };
        var run = new WholeSettings { Limits = new TestLimits { Calls = 1 } };

        var effective = HpdSettings.Resolve(definition, [new(run, default, "run")]);

        Assert.Equal(1, effective.Limits.Calls);
        Assert.Null(effective.Limits.Cap);            // the definition's Cap does not survive: the record was replaced
        Assert.Equal(new TestLimits { Calls = 1 }, effective.Limits);
        // A run that leaves it unset keeps the definition's record.
        Assert.Equal(definition.Limits, HpdSettings.Resolve(definition, [new(new WholeSettings { Flag = true }, default, "run")]).Limits);
    }

    [Fact]
    public void Equality_ComparesTheNestedRecordsByValue()
    {
        Assert.Equal(new WholeSettings { Limits = new TestLimits { Calls = 2, Cap = 1 } }, new WholeSettings { Limits = new TestLimits { Calls = 2, Cap = 1 } });
        Assert.Equal(new WholeSettings { Limits = new TestLimits { Calls = 2, Cap = 1 } }.GetHashCode(), new WholeSettings { Limits = new TestLimits { Calls = 2, Cap = 1 } }.GetHashCode());
        Assert.NotEqual(new WholeSettings { Limits = new TestLimits { Calls = 2 } }, new WholeSettings { Limits = new TestLimits { Calls = 3 } });
        Assert.NotEqual(new WholeSettings { Limits = new TestLimits { Cap = 1 } }, new WholeSettings { Limits = new TestLimits { Cap = 2 } });
        // The nested record itself has no presence: setting a member to its default equals leaving it unset.
        Assert.Equal(new TestLimits { Calls = 8 }, new TestLimits());
        Assert.NotEqual(new WholeSettings { Limits = new TestLimits() }, new WholeSettings());   // the member is set on one side only
    }

    [Fact]
    public void Reset_RestoresTheDefinitionsWholeRecord()
    {
        var definition = new WholeSettings { Limits = new TestLimits { Calls = 3, Cap = 7 } };
        var lower = new WholeSettings { Limits = new TestLimits { Calls = 1 } };
        var effective = HpdSettings.Resolve(definition, [new(lower, default, "run[0]"), new(new WholeSettings(), ["/limits"], "run[1]")]);
        Assert.Equal(new TestLimits { Calls = 3, Cap = 7 }, effective.Limits);
        Assert.False(HpdSettings.IsSet(HpdSettings.Resolve(new WholeSettings(), [new(lower, default, "run[0]"), new(new WholeSettings(), ["/limits"], "run[1]")]), "limits"));
    }

    [Fact]
    public void Json_ReadsTheNestedRecordStrictly_KeepingItsOwnDefaultsForOmittedMembers()
    {
        var read = HpdSettings.FromJson<WholeSettings>(Json("""{"limits":{"calls":2,"mode":"strict"},"optional":null}"""));
        Assert.Equal(new TestLimits { Calls = 2, Mode = Strictness.Strict }, read.Limits);
        Assert.Null(read.Limits.Cap);
        Assert.True(HpdSettings.IsSet(read, "optional")); Assert.Null(read.Optional);

        var unknown = Fails(() => HpdSettings.FromJson<WholeSettings>(Json("""{"limits":{"calls":2,"bogus":1}}""")));
        Assert.Equal("override_unknown_member", unknown.Code); Assert.Equal("settings.limits.bogus", unknown.Path);
        var duplicate = Fails(() => HpdSettings.FromJson<WholeSettings>(Json("""{"limits":{"calls":2,"calls":3}}""")));
        Assert.Equal("override_duplicate_member", duplicate.Code); Assert.Equal("settings.limits.calls", duplicate.Path);
        var mistyped = Fails(() => HpdSettings.FromJson<WholeSettings>(Json("""{"limits":{"calls":"two"}}""")));
        Assert.Equal("override_invalid_value", mistyped.Code); Assert.Equal("settings.limits.calls", mistyped.Path);
        var nullInner = Fails(() => HpdSettings.FromJson<WholeSettings>(Json("""{"limits":{"calls":null}}""")));
        Assert.Equal("override_null_not_allowed", nullInner.Code); Assert.Equal("settings.limits.calls", nullInner.Path);
        var nullWhole = Fails(() => HpdSettings.FromJson<WholeSettings>(Json("""{"limits":null}""")));
        Assert.Equal("override_null_not_allowed", nullWhole.Code); Assert.Equal("settings.limits", nullWhole.Path);
        Assert.Equal("override_invalid_type", Fails(() => HpdSettings.FromJson<WholeSettings>(Json("""{"limits":[]}"""))).Code);
        Assert.Equal("settings.limits.mode", Fails(() => HpdSettings.FromJson<WholeSettings>(Json("""{"limits":{"mode":"bogus"}}"""))).Path);
    }

    [Fact]
    public void RunSettability_DoesNotApplyInsideAWholeValue_ButAppliesToTheMemberHoldingIt()
    {
        // Every member inside is settable because the record is replaced as a unit.
        Assert.Equal(1, HpdSettings.FromJson<WholeSettings>(Json("""{"limits":{"calls":1,"cap":5,"mode":"loose"}}"""), "run", run: true).Limits.Calls);
        var locked = Fails(() => HpdSettings.FromJson<WholeSettings>(Json("""{"locked":{"calls":1}}"""), "run", run: true));
        Assert.Equal("override_not_overridable", locked.Code); Assert.Equal("run.locked", locked.Path);
    }

    [Fact]
    public void Json_RoundTripsThroughTheSourceGeneratedContext_WritingEveryNestedMember()
    {
        var original = new WholeSettings { Limits = new TestLimits { Calls = 4, Cap = 9, Mode = Strictness.Normal }, Flag = true };
        var json = JsonSerializer.Serialize(original, TestSettingsJsonContext.Default.WholeSettings);
        Assert.Equal("""{"limits":{"calls":4,"cap":9,"mode":"normal"},"flag":true}""", json);
        Assert.Equal(original, JsonSerializer.Deserialize(json, TestSettingsJsonContext.Default.WholeSettings));
        Assert.Equal(new TestLimits { Calls = 4 }, JsonSerializer.Deserialize("""{"calls":4}""", TestSettingsJsonContext.Default.TestLimits));
        Assert.Equal("override_unknown_member", Assert.Throws<AgentRunConfigurationException>(() =>
            JsonSerializer.Deserialize("""{"limits":{"nope":1}}""", TestSettingsJsonContext.Default.WholeSettings)).Code);
    }

    [Fact]
    public void Schema_NestsTheWholeValue_WithoutRunFlagsInside_AndDescribeNamesTheNestedType()
    {
        var schema = HpdSettings.JsonSchema<WholeSettings>();
        var limits = schema["properties"]!["limits"]!.AsObject();
        Assert.Equal("object", limits["type"]!.GetValue<string>());
        Assert.False(limits["additionalProperties"]!.GetValue<bool>());
        Assert.True(limits["x-runSettable"]!.GetValue<bool>());
        var inner = limits["properties"]!.AsObject();
        Assert.Equal(new[] { "calls", "cap", "mode" }, inner.Select(static pair => pair.Key).ToArray());
        Assert.Equal("integer", inner["calls"]!["type"]!.GetValue<string>());
        Assert.DoesNotContain(inner, static pair => pair.Value!.AsObject().ContainsKey("x-runSettable"));
        Assert.Equal(new[] { "object", "null" }, ((System.Text.Json.Nodes.JsonArray)schema["properties"]!["optional"]!["type"]!).Select(static node => node!.GetValue<string>()).ToArray());
        Assert.False(schema["properties"]!.AsObject().ContainsKey("presence"));

        var described = HpdSettings.Describe<WholeSettings>();
        Assert.Equal(typeof(TestLimits), described.WholeValues["limits"]);
        Assert.Equal(typeof(TestLimits), described.WholeValues["optional"]);
        Assert.Equal(3, described.WholeValues.Count);
        Assert.Equal(typeof(TestLimits), HpdSettings.Describe<WholeSettings>().WholeValues["locked"]);
        Assert.Empty(HpdSettings.DescribeValue<TestLimits>().WholeValues);
    }
}
