using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Tests.AgentConfigSettings;
using Xunit;
using HpdSettings = HPD.Agent.Settings;

namespace HPD.Agent.Tests.AgentConfigSettings;

public class SettingsTests
{
    private static JsonElement Json(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
    private static ImmutableArray<string> A(params string[] items) => [.. items];
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);

    // 1. Generated bodies
    [Fact]
    public void Unset_ReadsDefault_Set_ReadsValue_ExplicitNullIsSet()
    {
        var s = new TestSettings();
        Assert.True(s.ShowResultShape); Assert.Null(s.MaxInlineResultBytes);
        Assert.Empty(s.DeniedTools); Assert.False(s.DeniedTools.IsDefault);
        Assert.Equal(new[] { "a", "b", "c" }, s.AllowedTools.ToArray());
        Assert.False(HpdSettings.IsSet(s, "showResultShape"));
        Assert.False(HpdSettings.IsSet(s, "maxInlineResultBytes"));

        var set = new TestSettings { ShowResultShape = false, MaxInlineResultBytes = 5 };
        Assert.False(set.ShowResultShape); Assert.Equal(5, set.MaxInlineResultBytes);
        Assert.True(HpdSettings.IsSet(set, "showResultShape"));

        var explicitNull = new TestSettings { MaxInlineResultBytes = null };
        Assert.Null(explicitNull.MaxInlineResultBytes);
        Assert.True(HpdSettings.IsSet(explicitNull, "maxInlineResultBytes"));
        Assert.NotEqual(new TestSettings(), explicitNull);

        var setToDefault = new TestSettings { ShowResultShape = true };
        Assert.True(setToDefault.ShowResultShape); Assert.True(HpdSettings.IsSet(setToDefault, "showResultShape"));
    }

    [Fact]
    public void With_KeepsPresence_AndEqualityTracksPresence()
    {
        var a = new TestSettings { ShowResultShape = false, DeniedTools = A("x") };
        var b = a with { MaxInlineResultBytes = 9 };
        Assert.True(HpdSettings.IsSet(b, "showResultShape")); Assert.True(HpdSettings.IsSet(b, "deniedTools"));
        Assert.True(HpdSettings.IsSet(b, "maxInlineResultBytes")); Assert.False(HpdSettings.IsSet(a, "maxInlineResultBytes"));
        Assert.False(a.ShowResultShape);

        Assert.Equal(new TestSettings { ShowResultShape = false, DeniedTools = A("x") }, a);
        Assert.Equal(new TestSettings { ShowResultShape = false, DeniedTools = A("x") }.GetHashCode(), a.GetHashCode());
        Assert.True(new TestSettings() == new TestSettings());
        Assert.NotEqual(new TestSettings { ShowResultShape = true }, new TestSettings());   // differ only in presence
        Assert.NotEqual(new TestSettings { Label = null }, new TestSettings());
        Assert.NotEqual(new TestSettings { ShowResultShape = false }, new TestSettings { ShowResultShape = true });
    }

    [Fact]
    public void Generated_Type_IsImmutable_AndWithYieldsIndependentInstances()
    {
        foreach (var property in typeof(TestSettings).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (property.Name == "EqualityContract") continue;
            var set = property.SetMethod;
            Assert.True(set is null || set.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit"),
                $"{property.Name} must have an init-only accessor, not a setter.");
        }
        var presence = typeof(TestSettings).GetProperty("Presence", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(presence.SetMethod!.IsAssembly);   // internal, not public
        Assert.Null(typeof(TestSettings).GetProperty("Presence", BindingFlags.Instance | BindingFlags.Public));

        var original = new TestSettings { ShowResultShape = false };
        var copy = original with { MaxInlineResultBytes = 3 };
        Assert.NotSame(original, copy);
        Assert.False(HpdSettings.IsSet(original, "maxInlineResultBytes"));
        Assert.Null(original.MaxInlineResultBytes);
        Assert.Equal(3, copy.MaxInlineResultBytes);
        Assert.False(original.ShowResultShape);
    }

    // 2. Layer
    [Fact]
    public void Layer_Replace_UnsetKeepsLower_NarrowAdds_SubsetRequiresMembership()
    {
        var lower = new TestSettings { ShowResultShape = false, MaxInlineResultBytes = 10, DeniedTools = A("shell"), AllowedTools = A("a", "b") };
        var higher = new TestSettings { MaxInlineResultBytes = null, DeniedTools = A("shell", "web"), AllowedTools = A("b") };
        var layered = HpdSettings.Layer(lower, higher);
        Assert.False(layered.ShowResultShape);                       // unset keeps lower
        Assert.Null(layered.MaxInlineResultBytes);                   // explicit null replaces
        Assert.True(HpdSettings.IsSet(layered, "maxInlineResultBytes"));
        Assert.Equal(new[] { "shell", "web" }, layered.DeniedTools.ToArray());
        Assert.Equal(new[] { "b" }, layered.AllowedTools.ToArray());
        Assert.False(HpdSettings.IsSet(layered, "label"));
        Assert.False(HpdSettings.IsSet(layered, "mode"));

        var drop = Fails(() => HpdSettings.Layer(lower, new TestSettings { DeniedTools = A("web") }, "run", "the definition", "run[0]"));
        Assert.Equal("override_narrow_violation", drop.Code); Assert.Equal("run.deniedTools", drop.Path);
        Assert.Equal("run.deniedTools would drop \"shell\" set by the definition; run[0] must keep it.", drop.Message);

        var outside = Fails(() => HpdSettings.Layer(lower, new TestSettings { AllowedTools = A("a", "z") }, "run"));
        Assert.Equal("override_subset_violation", outside.Code); Assert.Equal("run.allowedTools", outside.Path);
        Assert.Contains("\"z\"", outside.Message);

        var enumDrop = Fails(() => HpdSettings.Layer(new TestSettings { Mode = Strictness.Strict }, new TestSettings { Mode = Strictness.Loose }, "run"));
        Assert.Equal("override_narrow_violation", enumDrop.Code); Assert.Equal("run.mode", enumDrop.Path);
        Assert.Equal(Strictness.Strict, HpdSettings.Layer(new TestSettings { Mode = Strictness.Normal }, new TestSettings { Mode = Strictness.Strict }).Mode);
    }

    [Fact]
    public void Subset_OverAnUnsetLowerLayer_IsUnrestricted_AndBoundsTheLayersAbove()
    {
        // The library default is not a restriction: nothing set the list, so the first list that does is accepted as it is.
        var unset = new TestSettings();
        Assert.False(HpdSettings.IsSet(unset, "allowedTools"));
        var first = HpdSettings.Layer(unset, new TestSettings { AllowedTools = A("x", "y") });
        Assert.Equal(new[] { "x", "y" }, first.AllowedTools.ToArray());

        // Later layers must be a subset of it.
        var third = Fails(() => HpdSettings.Resolve(unset, [new(new TestSettings { AllowedTools = A("x", "y") }, default, "run[0]"), new(new TestSettings { AllowedTools = A("x", "z") }, default, "run[1]")]));
        Assert.Equal("override_subset_violation", third.Code);
        Assert.Equal(new[] { "x" }, HpdSettings.Resolve(unset, [new(new TestSettings { AllowedTools = A("x", "y") }, default, "run[0]"), new(new TestSettings { AllowedTools = A("x") }, default, "run[1]")]).AllowedTools.ToArray());

        // An explicitly empty list is set and allows nothing.
        var empty = new TestSettings { AllowedTools = [] };
        Assert.True(HpdSettings.IsSet(empty, "allowedTools"));
        Assert.Equal("override_subset_violation", Fails(() => HpdSettings.Layer(empty, new TestSettings { AllowedTools = A("x") })).Code);
        Assert.Empty(HpdSettings.Layer(empty, new TestSettings { AllowedTools = [] }).AllowedTools);
    }

    [Fact]
    public void Resolve_ThreeLayers_AppliesInOrder_AndLayerKeepsPresenceUnion()
    {
        var definition = new TestSettings { MaxInlineResultBytes = 100, DeniedTools = A("shell"), MaxReadBytesPerTurn = 7 };
        var run1 = new TestSettings { MaxInlineResultBytes = 50, DeniedTools = A("shell", "web") };
        var run2 = new TestSettings { ShowResultShape = false, DeniedTools = A("shell", "web", "ftp"), MaxInlineResultBytes = 25 };
        var effective = HpdSettings.Resolve(definition, [new(run1, default, "run[0]"), new(run2, default, "run[1]")]);
        Assert.Equal(25, effective.MaxInlineResultBytes);
        Assert.False(effective.ShowResultShape);
        Assert.Equal(new[] { "shell", "web", "ftp" }, effective.DeniedTools.ToArray());
        Assert.Equal(7, effective.MaxReadBytesPerTurn);      // definition-only value survives

        var error = Fails(() => HpdSettings.Resolve(definition, [new(run1, default, "run[0]"), new(new TestSettings { DeniedTools = A("shell") }, default, "run[1]")]));
        Assert.Equal("run[1].deniedTools would drop \"web\" set by run[0]; run[1] must keep it.", error.Message);
        var first = Fails(() => HpdSettings.Resolve(definition, [new(new TestSettings { DeniedTools = A("x") }, default, "run[0]")]));
        Assert.Contains("set by the definition", first.Message);
    }

    // 3. Resets
    [Fact]
    public void Reset_ReturnsToDefinitionValue_NotLibraryDefault_EvenWhenIntermediateLayerSetIt()
    {
        var definition = new TestSettings { ShowResultShape = false, MaxInlineResultBytes = 100 };
        var run1 = new TestSettings { ShowResultShape = true, MaxInlineResultBytes = 1, Label = "x" };
        var reset = new SettingsLayer<TestSettings>(new TestSettings(), ["/showResultShape", "/maxInlineResultBytes", "/label"], "run[1]");
        var effective = HpdSettings.Resolve(definition, [new(run1, default, "run[0]"), reset]);
        Assert.False(effective.ShowResultShape);                     // definition's false, not library true
        Assert.Equal(100, effective.MaxInlineResultBytes);           // nullable returns to definition's value, not null
        Assert.False(HpdSettings.IsSet(effective, "label"));         // definition never set it
        Assert.Equal(definition, effective);

        // a layer above the reset still applies
        var later = HpdSettings.Resolve(definition, [new(run1, default, "run[0]"), reset, new(new TestSettings { ShowResultShape = true }, default, "run[2]")]);
        Assert.True(later.ShowResultShape);
    }

    [Fact]
    public void Reset_Errors_NameFullPath()
    {
        var definition = new TestSettings();
        SettingsLayer<TestSettings> Layer(TestSettings value, params string[] resets) => new(value, [.. resets], "run");
        var defOnly = Fails(() => HpdSettings.Resolve(definition, [Layer(new(), "/maxReadBytesPerTurn")]));
        Assert.Equal("override_not_overridable", defOnly.Code); Assert.Equal("run.maxReadBytesPerTurn", defOnly.Path);
        var unknown = Fails(() => HpdSettings.Resolve(definition, [Layer(new(), "/nope")]));
        Assert.Equal("override_reset_unknown", unknown.Code); Assert.Equal("run.resets", unknown.Path); Assert.Contains("'/nope'", unknown.Message);
        Assert.Equal("override_reset_invalid", Fails(() => HpdSettings.Resolve(definition, [Layer(new(), "")])).Code);
        Assert.Equal("override_reset_invalid", Fails(() => HpdSettings.Resolve(definition, [Layer(new(), "label")])).Code);
        Assert.Equal("override_reset_invalid", Fails(() => HpdSettings.Resolve(definition, [Layer(new(), "/a~2")])).Code);
        Assert.Equal("override_reset_unknown", Fails(() => HpdSettings.Resolve(definition, [Layer(new(), "/label/x")])).Code);
        var conflict = Fails(() => HpdSettings.Resolve(definition, [Layer(new TestSettings { Label = "x" }, "/label")]));
        Assert.Equal("override_reset_conflict", conflict.Code); Assert.Equal("run.label", conflict.Path);
        var loosen = Fails(() => HpdSettings.Resolve(definition, [new(new TestSettings { DeniedTools = A("a") }, default, "run[0]"), new(new TestSettings(), ["/deniedTools"], "run[1]")]));
        Assert.Equal("override_narrow_violation", loosen.Code); Assert.Equal("run[1].deniedTools", loosen.Path);
        // nothing beneath changed it: a reset of a Narrow member is harmless
        Assert.Equal(definition, HpdSettings.Resolve(definition, [Layer(new(), "/deniedTools")]));
    }

    [Fact]
    public void DefinitionOnlyMember_SetInARunLayer_IsRefusedWithFullPath()
    {
        var error = Fails(() => HpdSettings.Resolve(new TestSettings(), [new(new TestSettings { MaxReadBytesPerTurn = 1 }, default, "run[0].toolOutputs")]));
        Assert.Equal("override_not_overridable", error.Code); Assert.Equal("run[0].toolOutputs.maxReadBytesPerTurn", error.Path);
        Assert.Equal("run[0].toolOutputs.maxReadBytesPerTurn cannot be changed for a run.", error.Message);
    }

    // 4. JSON
    [Fact]
    public void FromJson_Strict_ReadsSetMembers_AndRefusesBadInput()
    {
        var read = HpdSettings.FromJson<TestSettings>(Json("""{"showResultShape":false,"maxInlineResultBytes":null,"deniedTools":["x"],"mode":"strict","maxReadBytesPerTurn":9}"""));
        Assert.False(read.ShowResultShape); Assert.Null(read.MaxInlineResultBytes); Assert.True(HpdSettings.IsSet(read, "maxInlineResultBytes"));
        Assert.Equal(new[] { "x" }, read.DeniedTools.ToArray()); Assert.Equal(Strictness.Strict, read.Mode); Assert.Equal(9, read.MaxReadBytesPerTurn);
        Assert.False(HpdSettings.IsSet(read, "label"));

        (string Code, string Path) Err(string json, bool run = false, string path = "run")
        { var e = Fails(() => HpdSettings.FromJson<TestSettings>(Json(json), path, run)); return (e.Code, e.Path); }
        Assert.Equal(("override_unknown_member", "run.bogus"), Err("""{"bogus":1}"""));
        Assert.Equal(("override_unknown_member", "run.ShowResultShape"), Err("""{"ShowResultShape":true}"""));
        Assert.Equal(("override_duplicate_member", "run.label"), Err("""{"label":"a","label":"b"}"""));
        Assert.Equal(("override_invalid_value", "run.showResultShape"), Err("""{"showResultShape":"yes"}"""));
        Assert.Equal(("override_invalid_value", "run.deniedTools[1]"), Err("""{"deniedTools":["a",2]}"""));
        Assert.Equal(("override_invalid_value", "run.deniedTools"), Err("""{"deniedTools":"a"}"""));
        Assert.Equal(("override_invalid_value", "run.mode"), Err("""{"mode":1}"""));
        Assert.Equal(("override_invalid_value", "run.mode"), Err("""{"mode":"bogus"}"""));
        Assert.Equal(("override_invalid_value", "run.maxInlineResultBytes"), Err("""{"maxInlineResultBytes":1.5}"""));
        Assert.Equal(("override_null_not_allowed", "run.showResultShape"), Err("""{"showResultShape":null}"""));
        Assert.Equal(("override_null_not_allowed", "run.deniedTools"), Err("""{"deniedTools":null}"""));
        Assert.Equal(("override_invalid_type", "run"), Err("[]"));
        Assert.Equal(("override_not_overridable", "run.maxReadBytesPerTurn"), Err("""{"maxReadBytesPerTurn":1}""", run: true));
        Assert.Equal(("override_not_overridable", "run.toolOutputs.maxReadBytesPerTurn"), Err("""{"maxReadBytesPerTurn":1}""", run: true, path: "run.toolOutputs"));
        Assert.Equal(1, HpdSettings.FromJson<TestSettings>(Json("""{"maxInlineResultBytes":1}"""), "run", run: true).MaxInlineResultBytes);
        Assert.Equal("run.label", Err("""{"label":1}""").Path);
        Assert.Null(HpdSettings.FromJson<TestSettings>(Json("""{"label":null}""")).Label);
        Assert.True(HpdSettings.IsSet(HpdSettings.FromJson<TestSettings>(Json("""{"label":null}""")), "label"));
    }

    [Fact]
    public void ToJson_WritesOnlySetMembers_RoundTripPreservesPresence_AndPresenceIsNotInJsonOrSchema()
    {
        Assert.Equal("{}", HpdSettings.ToJson(new TestSettings()).GetRawText());
        var original = new TestSettings { ShowResultShape = true, MaxInlineResultBytes = null, DeniedTools = A("a"), Mode = Strictness.Normal, MaxReadBytesPerTurn = 2 };
        var json = HpdSettings.ToJson(original);
        Assert.Equal("""{"showResultShape":true,"maxInlineResultBytes":null,"deniedTools":["a"],"mode":"normal","maxReadBytesPerTurn":2}""", json.GetRawText());
        var back = HpdSettings.FromJson<TestSettings>(json);
        Assert.Equal(original, back);
        Assert.True(HpdSettings.IsSet(back, "showResultShape")); Assert.False(HpdSettings.IsSet(back, "label"));
        Assert.DoesNotContain("presence", json.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var schema = HpdSettings.JsonSchema<TestSettings>();
        var schemaText = schema.ToJsonString();
        Assert.DoesNotContain("presence", schemaText, StringComparison.OrdinalIgnoreCase);
        var properties = schema["properties"]!.AsObject();
        Assert.Equal(["showResultShape", "maxInlineResultBytes", "label", "deniedTools", "allowedTools", "mode", "maxReadBytesPerTurn"], properties.Select(p => p.Key).ToArray());
        Assert.Equal("boolean", (string)properties["showResultShape"]!["type"]!);
        Assert.Equal(["integer", "null"], properties["maxInlineResultBytes"]!["type"]!.AsArray().Select(n => (string)n!).ToArray());
        Assert.Equal("array", (string)properties["deniedTools"]!["type"]!);
        Assert.Equal("narrow", (string)properties["deniedTools"]!["x-combine"]!);
        Assert.Equal("subset", (string)properties["allowedTools"]!["x-combine"]!);
        Assert.Equal(["loose", "normal", "strict"], properties["mode"]!["enum"]!.AsArray().Select(n => (string)n!).ToArray());
        Assert.False((bool)properties["maxReadBytesPerTurn"]!["x-runSettable"]!);
        Assert.True((bool)properties["label"]!["x-runSettable"]!);
        Assert.False((bool)schema["additionalProperties"]!);
    }

    // 6. AOT-safe JSON through a source-generated context (no reflection serializer)
    [Fact]
    public void SourceGeneratedJsonContext_RoundTripsThroughTheConverter()
    {
        var original = new TestSettings { ShowResultShape = false, MaxInlineResultBytes = null, DeniedTools = A("shell"), MaxReadBytesPerTurn = 4 };
        var json = JsonSerializer.Serialize(original, TestSettingsJsonContext.Default.TestSettings);
        Assert.Equal("""{"showResultShape":false,"maxInlineResultBytes":null,"deniedTools":["shell"],"maxReadBytesPerTurn":4}""", json);
        var back = JsonSerializer.Deserialize(json, TestSettingsJsonContext.Default.TestSettings)!;
        Assert.Equal(original, back);
        var map = JsonSerializer.Deserialize("""{"a":{"label":"x"},"b":{}}""", TestSettingsJsonContext.Default.DictionaryStringTestSettings)!;
        Assert.Equal("x", map["a"].Label); Assert.False(HpdSettings.IsSet(map["b"], "label"));
        var error = Assert.Throws<AgentRunConfigurationException>(() => JsonSerializer.Deserialize("""{"nope":1}""", TestSettingsJsonContext.Default.TestSettings));
        Assert.Equal("settings.nope", error.Path);
        Assert.False(TestSettingsJsonContext.Default.Options.TypeInfoResolver is null);
    }
}
