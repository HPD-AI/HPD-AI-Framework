using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Tests.AgentConfigSettings;
using Xunit;
using HpdSettings = HPD.Agent.Settings;

namespace HPD.Agent.Tests.AgentConfigSettings;

/// <summary>Nested settings groups: member-wise layering with each member's own rule, presence, multi-segment resets, strict paths, schema.</summary>
public class NestedSettingsTests
{
    private static JsonElement Json(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
    private static ImmutableArray<string> A(params string[] items) => [.. items];
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);

    private static OuterSettings Definition() => new() { Inner = new InnerSettings { Calls = 10, Locked = 7, Deep = new DeepSettings { Level = 4 } } };

    private static SettingsLayer<OuterSettings> Layer(OuterSettings value, string path = "run", params string[] resets)
        => new(value, [.. resets], path);

    private static OuterSettings Resolve(OuterSettings definition, params SettingsLayer<OuterSettings>[] layers) => HpdSettings.Resolve(definition, layers);

    // --- the table and presence ------------------------------------------------------------------------------------------------------

    [Fact]
    public void Group_IsAMember_RunSettableWhenAnyMemberInsideIs()
    {
        var inner = OuterSettings.Members.Single(static member => member.Name == "inner");
        var frozen = OuterSettings.Members.Single(static member => member.Name == "frozen");
        Assert.True(inner.IsGroup); Assert.True(inner.RunSettable); Assert.Equal(typeof(InnerSettings), inner.WholeValueType);
        Assert.True(frozen.IsGroup); Assert.False(frozen.RunSettable);
        Assert.True(InnerSettings.Members.Single(static member => member.Name == "deep").RunSettable);
        Assert.False(OuterSettings.Members.Single(static member => member.Name == "flag").IsGroup);
    }

    [Fact]
    public void Group_ReadsPlain_AndCountsAsSetWhenAnyMemberInsideIsSet()
    {
        var plain = new OuterSettings();
        Assert.Equal(8, plain.Inner.Calls); Assert.Equal(1, plain.Inner.Deep.Level); Assert.Equal(4, plain.Frozen.Size);
        Assert.False(HpdSettings.IsSet(plain, "inner"));

        var deepOnly = new OuterSettings { Inner = new InnerSettings { Deep = new DeepSettings { Level = 3 } } };
        Assert.True(HpdSettings.IsSet(deepOnly, "inner"));
        Assert.True(HpdSettings.IsSet(deepOnly.Inner, "deep"));
        Assert.False(HpdSettings.IsSet(deepOnly.Inner, "calls"));
        Assert.True(HpdSettings.IsSet(new OuterSettings { Inner = new InnerSettings { Cap = null } }, "inner")); // an explicit null is a set member

        Assert.Throws<ArgumentNullException>(() => new OuterSettings { Inner = null! });
    }

    [Fact]
    public void Group_EqualityIsMemberWise_AnEmptyGroupEqualsAnUnsetOne()
    {
        Assert.Equal(new OuterSettings(), new OuterSettings { Inner = new InnerSettings() });
        var a = new OuterSettings { Inner = new InnerSettings { Calls = 3, Deep = new DeepSettings { Mode = Strictness.Strict } } };
        var b = new OuterSettings { Inner = new InnerSettings { Calls = 3, Deep = new DeepSettings { Mode = Strictness.Strict } } };
        Assert.Equal(a, b); Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, new OuterSettings());
        Assert.NotEqual(a, new OuterSettings { Inner = new InnerSettings { Calls = 3 } });
        Assert.NotEqual(new OuterSettings { Inner = new InnerSettings { Calls = 8 } }, new OuterSettings()); // set to the default is still set
        Assert.NotEqual(new OuterSettings { Inner = new InnerSettings { Deep = new DeepSettings { Level = 2 } } },
            new OuterSettings { Inner = new InnerSettings { Deep = new DeepSettings { Level = 3 } } });
    }

    // --- layering -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Layer_CombinesAGroupMemberByMember_KeepingWhatTheHigherLayerLeavesUnset()
    {
        var lower = new OuterSettings { Inner = new InnerSettings { Calls = 3, Denied = A("a"), Deep = new DeepSettings { Level = 2 } } };
        var higher = new OuterSettings
        {
            Flag = true,
            Inner = new InnerSettings { Cap = 5, Denied = A("a", "b"), Deep = new DeepSettings { Mode = Strictness.Strict } }
        };

        var result = HpdSettings.Layer(lower, higher, "outer");

        Assert.True(result.Flag);
        Assert.Equal(3, result.Inner.Calls);
        Assert.Equal(5, result.Inner.Cap);
        Assert.Equal(new[] { "a", "b" }, result.Inner.Denied.ToArray());
        Assert.Equal(2, result.Inner.Deep.Level);
        Assert.Equal(Strictness.Strict, result.Inner.Deep.Mode);
        Assert.True(HpdSettings.IsSet(result.Inner, "calls"));
        Assert.False(HpdSettings.IsSet(result.Inner, "locked"));

        Assert.Equal(3, lower.Inner.Calls); Assert.False(HpdSettings.IsSet(lower.Inner, "cap"));   // the inputs are not changed
        Assert.Equal(Strictness.Loose, lower.Inner.Deep.Mode);
    }

    [Fact]
    public void Layer_LeavesAnUnsetGroupAlone()
    {
        var lower = new OuterSettings { Inner = new InnerSettings { Calls = 3 } };
        Assert.Equal(lower with { Flag = true }, HpdSettings.Layer(lower, new OuterSettings { Flag = true }));
        Assert.Equal(3, HpdSettings.Layer(lower, new OuterSettings { Flag = true }).Inner.Calls);
        Assert.Equal(3, HpdSettings.Layer(lower, new OuterSettings { Inner = new InnerSettings() }).Inner.Calls);
    }

    [Fact]
    public void Layer_AppliesTheNestedMembersOwnRule_AndNamesTheFullPath()
    {
        var narrow = Fails(() => HpdSettings.Layer(
            new OuterSettings { Inner = new InnerSettings { Denied = A("a") } },
            new OuterSettings { Inner = new InnerSettings { Denied = A("b") } }, "outer", "the definition", "the run"));
        Assert.Equal("override_narrow_violation", narrow.Code);
        Assert.Equal("outer.inner.denied", narrow.Path);
        Assert.Contains("would drop \"a\" set by the definition", narrow.Message, StringComparison.Ordinal);

        var deep = Fails(() => HpdSettings.Layer(
            new OuterSettings { Inner = new InnerSettings { Deep = new DeepSettings { Mode = Strictness.Strict } } },
            new OuterSettings { Inner = new InnerSettings { Deep = new DeepSettings { Mode = Strictness.Loose } } }, "outer"));
        Assert.Equal("outer.inner.deep.mode", deep.Path);

        // Replace members just replace, at any depth.
        var replaced = HpdSettings.Layer(
            new OuterSettings { Inner = new InnerSettings { Deep = new DeepSettings { Level = 2 } } },
            new OuterSettings { Inner = new InnerSettings { Deep = new DeepSettings { Level = 5 } } });
        Assert.Equal(5, replaced.Inner.Deep.Level);
    }

    [Fact]
    public void ValidateRun_RefusesADefinitionOnlyMemberInsideAGroup_WithItsPath()
    {
        HpdSettings.ValidateRun(new OuterSettings { Flag = true, Inner = new InnerSettings { Calls = 1, Deep = new DeepSettings { Level = 2 } } });

        var locked = Fails(() => HpdSettings.ValidateRun(new OuterSettings { Inner = new InnerSettings { Locked = 1 } }, "run"));
        Assert.Equal(("override_not_overridable", "run.inner.locked"), (locked.Code, locked.Path));
        var frozen = Fails(() => HpdSettings.ValidateRun(new OuterSettings { Frozen = new FrozenSettings { Size = 1 } }, "run"));
        Assert.Equal(("override_not_overridable", "run.frozen.size"), (frozen.Code, frozen.Path));
    }

    // --- resets ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Reset_ReturnsANestedMemberToTheDefinitionsValue_NotTheLibraryDefault()
    {
        var first = Layer(new OuterSettings { Inner = new InnerSettings { Calls = 1, Deep = new DeepSettings { Level = 9 } } }, "first");
        var second = Layer(new OuterSettings(), "second", "/inner/deep/level");

        var result = Resolve(Definition(), first, second);

        Assert.Equal(4, result.Inner.Deep.Level);   // the definition's 4, not the library's 1
        Assert.Equal(1, result.Inner.Calls);         // untouched sibling keeps the first layer's value
        Assert.Equal(7, result.Inner.Locked);
    }

    [Fact]
    public void Reset_AGroup_ReturnsEveryMemberInsideItToTheDefinition()
    {
        var first = Layer(new OuterSettings { Flag = true, Inner = new InnerSettings { Calls = 1, Cap = 5, Deep = new DeepSettings { Level = 9 } } }, "first");
        var second = Layer(new OuterSettings(), "second", "/inner");

        var result = Resolve(Definition(), first, second);

        Assert.Equal(Definition().Inner, result.Inner);
        Assert.False(HpdSettings.IsSet(result.Inner, "cap"));
        Assert.True(result.Flag);                    // outside the group
    }

    [Fact]
    public void Reset_ANestedGroup_LeavesItsParentsOtherMembers()
    {
        var first = Layer(new OuterSettings { Inner = new InnerSettings { Calls = 1, Deep = new DeepSettings { Level = 9 } } }, "first");
        var second = Layer(new OuterSettings(), "second", "/inner/deep");

        var result = Resolve(Definition(), first, second);

        Assert.Equal(1, result.Inner.Calls);
        Assert.Equal(4, result.Inner.Deep.Level);
        Assert.Equal(Definition().Inner.Deep, result.Inner.Deep);
    }

    [Fact]
    public void Reset_AMemberAndASetInTheSameLayer_Conflict()
    {
        var member = Fails(() => Resolve(Definition(), Layer(new OuterSettings { Inner = new InnerSettings { Calls = 1 } }, "run", "/inner/calls")));
        Assert.Equal(("override_reset_conflict", "run.inner.calls"), (member.Code, member.Path));
        // Setting a sibling is fine.
        Resolve(Definition(), Layer(new OuterSettings { Inner = new InnerSettings { Cap = 1 } }, "run", "/inner/calls"));

        var group = Fails(() => Resolve(Definition(), Layer(new OuterSettings { Inner = new InnerSettings { Deep = new DeepSettings { Level = 2 } } }, "run", "/inner")));
        Assert.Equal(("override_reset_conflict", "run.inner"), (group.Code, group.Path));
        var deep = Fails(() => Resolve(Definition(), Layer(new OuterSettings { Inner = new InnerSettings { Deep = new DeepSettings { Level = 2 } } }, "run", "/inner/deep")));
        Assert.Equal("run.inner.deep", deep.Path);
    }

    [Fact]
    public void Reset_CannotLoosenWhatALowerLayerTightened_AnywhereUnderTheResetPath()
    {
        var first = Layer(new OuterSettings { Inner = new InnerSettings { Denied = A("a"), Deep = new DeepSettings { Mode = Strictness.Strict } } }, "first");

        var member = Fails(() => Resolve(Definition(), first, Layer(new OuterSettings(), "second", "/inner/denied")));
        Assert.Equal(("override_narrow_violation", "second.inner.denied"), (member.Code, member.Path));
        var group = Fails(() => Resolve(Definition(), first, Layer(new OuterSettings(), "second", "/inner")));
        Assert.Equal("override_narrow_violation", group.Code);
        Assert.StartsWith("second.inner.", group.Path, StringComparison.Ordinal);
        var deep = Fails(() => Resolve(Definition(), first, Layer(new OuterSettings(), "second", "/inner/deep")));
        Assert.Equal("second.inner.deep.mode", deep.Path);

        // A member that only replaces is reset freely, even beside tightened ones.
        Assert.Equal(10, Resolve(Definition(), Layer(new OuterSettings { Inner = new InnerSettings { Calls = 1, Denied = A("a") } }, "first"), Layer(new OuterSettings(), "second", "/inner/calls")).Inner.Calls);
    }

    [Theory]
    [InlineData("/inner/bogus", "override_reset_unknown", "run.resets")]
    [InlineData("/inner/calls/x", "override_reset_unknown", "run.resets")]
    [InlineData("/bogus", "override_reset_unknown", "run.resets")]
    [InlineData("/inner/deep/nope", "override_reset_unknown", "run.resets")]
    [InlineData("/inner//calls", "override_reset_invalid", "run.resets")]
    [InlineData("/inner/", "override_reset_invalid", "run.resets")]
    [InlineData("/inner/~2", "override_reset_invalid", "run.resets")]
    [InlineData("/inner/locked", "override_not_overridable", "run.inner.locked")]
    [InlineData("/frozen", "override_not_overridable", "run.frozen")]
    [InlineData("/frozen/size", "override_not_overridable", "run.frozen.size")]
    public void Reset_RefusesAPointerThatDoesNotNameARunSettableMember(string pointer, string code, string path)
    {
        var error = Fails(() => Resolve(Definition(), Layer(new OuterSettings(), "run", pointer)));
        Assert.Equal((code, path), (error.Code, error.Path));
    }

    [Fact]
    public void Reset_UsesTheSectionPrefixInItsMessages_ForANestedPointer()
    {
        var error = Fails(() => HpdSettings.Resolve(Definition(),
        [
            new SettingsLayer<OuterSettings>(new OuterSettings(), ["/inner/bogus"], "run.outer", "/outer", "run.resets")
        ]));
        Assert.Equal("run.resets", error.Path);
        Assert.Contains("'/outer/inner/bogus' does not name a member", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compose_ExpandsAGroupResetTheHigherLayerPartlySets_AndResolvesTheSame()
    {
        var below = Layer(new OuterSettings { Inner = new InnerSettings { Cap = 5, Calls = 1, Deep = new DeepSettings { Level = 9 } } }, "below");
        var lower = Layer(new OuterSettings(), "lower", "/inner");
        var higher = Layer(new OuterSettings { Inner = new InnerSettings { Calls = 2 } }, "higher");

        var (value, resets) = HpdSettings.Compose(lower.Value, lower.Resets, higher.Value, higher.Resets);

        Assert.Equal(2, value.Inner.Calls);
        Assert.DoesNotContain("/inner", resets);
        Assert.DoesNotContain("/inner/calls", resets);
        Assert.Equal(new[] { "/inner/cap", "/inner/deep/level", "/inner/deep/mode", "/inner/denied" }, resets.OrderBy(static r => r, StringComparer.Ordinal).ToArray());   // not locked: a run cannot have set it
        Assert.Equal(
            Resolve(Definition(), below, lower, higher),
            Resolve(Definition(), below, new SettingsLayer<OuterSettings>(value, resets, "composed")));
    }

    [Fact]
    public void Compose_KeepsAGroupReset_WhenTheHigherLayerSetsNothingInIt_AndDropsASupersededMemberReset()
    {
        var kept = HpdSettings.Compose(new OuterSettings(), ["/inner"], new OuterSettings { Flag = true }, default);
        Assert.Equal(new[] { "/inner" }, kept.Resets.ToArray());

        var dropped = HpdSettings.Compose(new OuterSettings(), ["/inner/calls"], new OuterSettings { Inner = new InnerSettings { Calls = 2 } }, default);
        Assert.Empty(dropped.Resets);
        Assert.Equal(2, dropped.Value.Inner.Calls);
    }

    [Fact]
    public void Compose_RefusesAResetOfWhatTheLowerLayerTightened()
    {
        var error = Fails(() => HpdSettings.Compose(new OuterSettings { Inner = new InnerSettings { Denied = A("a") } }, default,
            new OuterSettings(), ["/inner"]));
        Assert.Equal(("override_narrow_violation", "run.inner.denied"), (error.Code, error.Path));
    }

    // --- JSON -----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Json_ReadsAndWritesNestedGroups_OnlySetMembers()
    {
        var read = HpdSettings.FromJson<OuterSettings>(Json("""{"flag":true,"inner":{"calls":2,"cap":null,"deep":{"level":5}}}"""), "outer");

        Assert.True(read.Flag); Assert.Equal(2, read.Inner.Calls); Assert.Null(read.Inner.Cap); Assert.Equal(5, read.Inner.Deep.Level);
        Assert.True(HpdSettings.IsSet(read.Inner, "cap")); Assert.False(HpdSettings.IsSet(read.Inner, "locked"));
        Assert.False(HpdSettings.IsSet(read, "frozen"));

        var text = HpdSettings.ToJson(read).GetRawText();
        Assert.Equal("""{"flag":true,"inner":{"calls":2,"cap":null,"deep":{"level":5}}}""", text);
        Assert.Equal(read, HpdSettings.FromJson<OuterSettings>(Json(text), "outer"));
        Assert.Equal("{}", HpdSettings.ToJson(new OuterSettings { Inner = new InnerSettings() }).GetRawText());
    }

    [Theory]
    [InlineData("""{"inner":{"bogus":1}}""", false, "override_unknown_member", "outer.inner.bogus")]
    [InlineData("""{"inner":{"deep":{"bogus":1}}}""", false, "override_unknown_member", "outer.inner.deep.bogus")]
    [InlineData("""{"inner":{"deep":{"Level":1}}}""", false, "override_unknown_member", "outer.inner.deep.Level")]
    [InlineData("""{"inner":{"deep":{"level":"x"}}}""", false, "override_invalid_value", "outer.inner.deep.level")]
    [InlineData("""{"inner":{"deep":{"mode":7}}}""", false, "override_invalid_value", "outer.inner.deep.mode")]
    [InlineData("""{"inner":{"denied":["a",2]}}""", false, "override_invalid_value", "outer.inner.denied[1]")]
    [InlineData("""{"inner":{"calls":1,"calls":2}}""", false, "override_duplicate_member", "outer.inner.calls")]
    [InlineData("""{"inner":null}""", false, "override_null_not_allowed", "outer.inner")]
    [InlineData("""{"inner":{"deep":null}}""", false, "override_null_not_allowed", "outer.inner.deep")]
    [InlineData("""{"inner":5}""", false, "override_invalid_type", "outer.inner")]
    [InlineData("""{"inner":{"locked":1}}""", true, "override_not_overridable", "outer.inner.locked")]
    [InlineData("""{"frozen":{"size":1}}""", true, "override_not_overridable", "outer.frozen")]
    public void Json_ReportsTheFullNestedPath(string json, bool run, string code, string path)
    {
        var error = Fails(() => HpdSettings.FromJson<OuterSettings>(Json(json), "outer", run));
        Assert.Equal((code, path), (error.Code, error.Path));
    }

    [Fact]
    public void Json_DefinitionMembersInsideAGroup_AreAllowedWhenNotReadingARun()
    {
        var read = HpdSettings.FromJson<OuterSettings>(Json("""{"inner":{"locked":3},"frozen":{"size":9}}"""), "outer");
        Assert.Equal(3, read.Inner.Locked); Assert.Equal(9, read.Frozen.Size);
    }

    [Fact]
    public void Json_TheConverterOnTheTypeReadsNestedGroupsThroughAContext()
    {
        var read = JsonSerializer.Deserialize("""{"inner":{"deep":{"level":6}}}""", TestSettingsJsonContext.Default.OuterSettings)!;
        Assert.Equal(6, read.Inner.Deep.Level);
        Assert.Equal("""{"inner":{"deep":{"level":6}}}""", JsonSerializer.Serialize(read, TestSettingsJsonContext.Default.OuterSettings));
        var error = Fails(() => JsonSerializer.Deserialize("""{"inner":{"deep":{"nope":6}}}""", TestSettingsJsonContext.Default.OuterSettings));
        Assert.Equal("outer.inner.deep.nope", error.Path);
    }

    [Fact]
    public void Schema_DescribesTheNestedGroupsWithTheirOwnRunFlagsAndRules()
    {
        var schema = HpdSettings.JsonSchema<OuterSettings>();
        var inner = schema["properties"]!["inner"]!;
        Assert.Equal("object", inner["type"]!.GetValue<string>());
        Assert.False(inner["additionalProperties"]!.GetValue<bool>());
        Assert.True(inner["x-runSettable"]!.GetValue<bool>());
        Assert.Null(inner["x-combine"]);
        Assert.False(schema["properties"]!["frozen"]!["x-runSettable"]!.GetValue<bool>());

        var deep = inner["properties"]!["deep"]!;
        Assert.Equal("replace", deep["properties"]!["level"]!["x-combine"]!.GetValue<string>());
        Assert.Equal("narrow", deep["properties"]!["mode"]!["x-combine"]!.GetValue<string>());
        Assert.False(inner["properties"]!["locked"]!["x-runSettable"]!.GetValue<bool>());
        Assert.Null(inner["properties"]!["presence"]);

        var described = HpdSettings.Describe<OuterSettings>();
        // A group is described in place, run flags and all, so it is not a whole value a schema exporter has to name; the table still knows its type.
        Assert.Empty(described.WholeValues);
        Assert.Equal(typeof(InnerSettings), OuterSettings.Members.Single(static member => member.Name == "inner").WholeValueType);
        Assert.Equal(typeof(FrozenSettings), OuterSettings.Members.Single(static member => member.Name == "frozen").WholeValueType);
        Assert.Empty(HpdSettings.Describe<InnerSettings>().WholeValues);
    }
}
