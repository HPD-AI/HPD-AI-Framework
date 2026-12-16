using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace HPD.Agent.Tests.SourceGenerator;

/// <summary>Compiles snippets through the generator, loads the result, and runs the generated Apply/Layer/Validate code.</summary>
public class RunOverridesLayeringTests
{
    private const string Settings = """
        using System.Collections.Immutable;
        using HPD.Agent;
        namespace Ns;
        public sealed record Paging { public int Size { get; init; } = 10; public int Max { get; init; } = 100; }
        public sealed record Settings
        {
            [RunOverridable] public int Rows { get; init; } = 100;
            [RunOverridable] public string? Note { get; init; }
            [RunOverridable] public string Name { get; init; } = "base";
            [RunOverridable(Combine.Append)] public string Prompt { get; init; } = "";
            [RunOverridable(Combine.Append)] public ImmutableArray<string> Tags { get; init; } = ImmutableArray<string>.Empty;
            [RunOverridable(Combine.Narrow)] public ImmutableArray<string> Deny { get; init; } = ImmutableArray.Create("shell");
            [RunOverridable(Combine.Subset)] public ImmutableArray<string> Allow { get; init; } = ImmutableArray.Create("a", "b");
            [RunOverridable] public Paging Paging { get; init; } = new();
            [RunOverridable] public Paging? Extra { get; init; }
            public string Locked { get; init; } = "locked";
            [RunOverridable] public long? Cap { get; init; }
            [RunOverridable] public Level Level { get; init; } = Level.Low;
        }
        public enum Level { Low, High }
        public static class Probe
        {
            public static string Try(System.Func<string> action)
            {
                try { return action(); }
                catch (AgentRunConfigurationException ex) { return ex.Code + "|" + ex.Message; }
            }
            public static string Join(ImmutableArray<string> items) => string.Join(",", items);
            public static string Describe(Settings s) => $"{s.Rows}/{s.Note}/{s.Name}/{s.Prompt}/{Join(s.Tags)}/{Join(s.Deny)}/{Join(s.Allow)}/{s.Paging.Size}/{s.Paging.Max}/{s.Extra?.Size}";
        """;

    private static (string Generated, ImmutableArray<Diagnostic> Diagnostics, Assembly? Assembly, ImmutableArray<Diagnostic> Errors) Compile(string source)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location)).ToArray();
        var compilation = CSharpCompilation.Create("OverridesAssembly" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source, parseOptions) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create(new ISourceGenerator[] { new global::HPDToolSourceGenerator().AsSourceGenerator() }, parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var generated = string.Join("\n", output.SyntaxTrees.Where(tree => tree.FilePath.Contains("g.cs")).Select(tree => tree.GetText().ToString()));
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        if (!errors.IsEmpty || diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)) return (generated, diagnostics, null, errors);
        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        stream.Position = 0;
        return (generated, diagnostics, AssemblyLoadContext.Default.LoadFromStream(stream), errors);
    }

    /// <summary>Runs <c>Ns.Probe.Run()</c> from a snippet whose Probe class body is <paramref name="body"/>.</summary>
    private static string Run(string body, string settings = Settings)
    {
        var (_, diagnostics, assembly, errors) = Compile(settings + "\n" + body + "\n}");
        Assert.True(assembly is not null, string.Join("\n", diagnostics.Concat(errors).Select(d => d.Id + ": " + d.GetMessage() + " @ " + (d.Location.SourceTree?.GetText().Lines[d.Location.GetLineSpan().StartLinePosition.Line] ?? default))));
        return (string)assembly!.GetType("Ns.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
    }

    [Fact]
    public void Replace_HigherLayerWins_AndNestedRecordsMergeMemberByMember()
    {
        var result = Run("""
            public static string Run()
            {
                var lower = new SettingsOverrides { Rows = 5, Paging = new PagingOverrides { Size = 20, Max = 200 } };
                var higher = new SettingsOverrides { Rows = 7, Paging = new PagingOverrides { Size = 30 } };
                var layered = SettingsOverrides.Layer(lower, higher);
                var applied = layered.Apply(new Settings());
                return $"{applied.Rows} {applied.Paging.Size} {applied.Paging.Max} {applied.Locked} {applied.Name}";
            }
            """);
        Assert.Equal("7 30 200 locked base", result);
    }

    [Fact]
    public void Append_JoinsStringsWithNewlineAndConcatenatesArrays_InLayerAndApply()
    {
        var result = Run("""
            public static string Run()
            {
                var lower = new SettingsOverrides { Prompt = "one", Tags = ImmutableArray.Create("x") };
                var higher = new SettingsOverrides { Prompt = "two", Tags = ImmutableArray.Create("y") };
                var layered = SettingsOverrides.Layer(lower, higher);
                var applied = layered.Apply(new Settings { Prompt = "zero", Tags = ImmutableArray.Create("w") });
                return applied.Prompt.Replace("\n", "|") + " " + Join(applied.Tags) + " " + Join(layered.Tags.Value);
            }
            """);
        Assert.Equal("zero|one|two w,x,y x,y", result);
    }

    private const string WholeSettings = """
        using System.Collections.Immutable;
        using System.Text.Json;
        using System.Text.Json.Serialization;
        using HPD.Agent;
        namespace Ns;
        [WholeValue] public sealed record Policy { public required string Kind { get; init; } public int Turns { get; init; } }
        [JsonConverter(typeof(ModeConverter))] public enum Mode { Off, WhenAudio }
        public sealed class ModeConverter : JsonStringEnumConverter<Mode> { public ModeConverter() : base(JsonNamingPolicy.CamelCase, false) { } }
        public sealed record Whole
        {
            [RunOverridable] public Policy? Auto { get; init; }
            public Policy? Fork { get; init; }
            [RunOverridable] public Mode Mode { get; init; } = Mode.Off;
        }
        public static class Probe
        {
            public static string Try(System.Func<string> action)
            {
                try { return action(); }
                catch (AgentRunConfigurationException ex) { return ex.Code + "|" + ex.Message; }
            }
        """;

    [Fact]
    public void WholeValue_IsReplacedAsAWhole_NamedEnumsUseTheirCamelCaseNames_AndLockedMembersAreRefused()
    {
        var result = Run("""
            public static string Run()
            {
                var lower = new WholeOverrides { Auto = new Policy { Kind = "a", Turns = 1 } };
                var higher = new WholeOverrides { Auto = new Policy { Kind = "b" } };
                var layered = WholeOverrides.Layer(lower, higher).Apply(new Whole());
                var cleared = new WholeOverrides { Auto = null }.Apply(new Whole { Auto = new Policy { Kind = "z" } });
                var reset = new WholeOverrides { Resets = ImmutableArray.Create("/auto") }.Apply(new Whole { Auto = new Policy { Kind = "z" } });
                using var named = JsonDocument.Parse("{ \"mode\": \"whenAudio\" }");
                using var number = JsonDocument.Parse("{ \"mode\": 1 }");
                using var locked = JsonDocument.Parse("{ \"fork\": null }");
                var schema = WholeOverrides.JsonSchema()["properties"]!;
                return layered.Auto!.Kind + layered.Auto.Turns + " " + (cleared.Auto is null) + " " + reset.Auto!.Kind
                    + "\n" + WholeOverrides.FromJson(named.RootElement).Apply(new Whole()).Mode
                    + "\n" + new WholeOverrides { Mode = Mode.WhenAudio }.ToJson().GetRawText()
                    + "\n" + Try(() => { WholeOverrides.FromJson(number.RootElement); return "no error"; })
                    + "\n" + Try(() => { WholeOverrides.FromJson(locked.RootElement); return "no error"; })
                    + "\n" + schema["mode"]!["enum"]!.ToJsonString() + " " + schema["auto"]!["x-hpd-whole"];
            }
            """, WholeSettings);
        var lines = result.Split('\n');
        Assert.Equal("b0 True z", lines[0]);
        Assert.Equal("WhenAudio", lines[1]);
        Assert.Equal("{\"mode\":\"whenAudio\"}", lines[2]);
        Assert.StartsWith("override_invalid_value|overrides.mode", lines[3]);
        Assert.StartsWith("override_not_overridable|overrides.fork", lines[4]);
        Assert.Equal("[\"off\",\"whenAudio\"] Ns.Policy", lines[5]);
    }

    [Fact]
    public void Narrow_KeepsEveryLowerItem_AndNamesTheDroppedItemAndLayers()
    {
        var result = Run("""
            public static string Run()
            {
                var kept = SettingsOverrides.Layer(new SettingsOverrides { Deny = ImmutableArray.Create("a") }, new SettingsOverrides { Deny = ImmutableArray.Create("a", "b") });
                var dropped = Try(() => { SettingsOverrides.Layer(new SettingsOverrides { Deny = ImmutableArray.Create("a", "b") }, new SettingsOverrides { Deny = ImmutableArray.Create("a") }, "workflowRunConfigs[0]", "workflowRunConfigs[1]"); return "no error"; });
                var againstDefinition = Try(() => { new SettingsOverrides { Deny = ImmutableArray<string>.Empty }.Apply(new Settings()); return "no error"; });
                var widened = new SettingsOverrides { Deny = ImmutableArray.Create("shell", "net") }.Apply(new Settings());
                return Join(kept.Deny.Value) + "\n" + dropped + "\n" + againstDefinition + "\n" + Join(widened.Deny);
            }
            """);
        var lines = result.Split('\n');
        Assert.Equal("a,b", lines[0]);
        Assert.Equal("override_narrow_violation|overrides.deny would drop \"b\" set by workflowRunConfigs[0]; workflowRunConfigs[1] must keep it.", lines[1]);
        Assert.StartsWith("override_narrow_violation|overrides.deny would drop \"shell\" set by the definition", lines[2]);
        Assert.Equal("shell,net", lines[3]);
    }

    private const string Sandboxed = """
        using System.Collections.Immutable;
        using HPD.Agent;
        namespace Ns;
        public enum Escape { Ask = 0, Deny = 1 }
        public sealed record Sandboxed { [RunOverridable(Combine.Narrow)] public Escape Mode { get; init; } = Escape.Ask; }
        public sealed record Holder { [RunOverridable] public Sandboxed Box { get; init; } = new(); }
        public static class Probe
        {
            public static string Try(System.Func<string> action)
            {
                try { return action(); }
                catch (AgentRunConfigurationException ex) { return ex.Code + "|" + ex.Message; }
            }
        """;

    [Fact]
    public void Narrow_OnAnEnum_KeepsTheStricterValue_AndRefusesToLiftADenial()
    {
        var result = Run("""
            public static string Run()
            {
                var tightened = SandboxedOverrides.Layer(new SandboxedOverrides { Mode = Escape.Ask }, new SandboxedOverrides { Mode = Escape.Deny });
                var lifted = Try(() => { SandboxedOverrides.Layer(new SandboxedOverrides { Mode = Escape.Deny }, new SandboxedOverrides { Mode = Escape.Ask }, "workflowRunConfigs[0]", "workflowRunConfigs[1]"); return "no error"; });
                var againstDefinition = Try(() => { new SandboxedOverrides { Mode = Escape.Ask }.Apply(new Sandboxed { Mode = Escape.Deny }); return "no error"; });
                var restated = SandboxedOverrides.Layer(new SandboxedOverrides { Mode = Escape.Deny }, new SandboxedOverrides { Mode = Escape.Deny });
                return tightened.Mode.Value + "\n" + lifted + "\n" + againstDefinition + "\n" + restated.Mode.Value;
            }
            """, Sandboxed);
        var lines = result.Split('\n');
        Assert.Equal("Deny", lines[0]);
        Assert.Equal("override_narrow_violation|overrides.mode would drop \"Deny\" set by workflowRunConfigs[0]; workflowRunConfigs[1] must keep it.", lines[1]);
        Assert.StartsWith("override_narrow_violation|overrides.mode would drop \"Deny\" set by the definition", lines[2]);
        Assert.Equal("Deny", lines[3]);
    }

    [Fact]
    public void Narrow_CannotBeLoosenedByAReset_OnTheMemberOrItsParent()
    {
        var result = Run("""
            public static string Run()
            {
                var denied = new SandboxedOverrides { Mode = Escape.Deny };
                var member = Try(() => { SandboxedOverrides.Layer(denied, new SandboxedOverrides { Resets = ImmutableArray.Create("/mode") }); return "no error"; });
                var parent = Try(() => { HolderOverrides.Layer(new HolderOverrides { Box = denied }, new HolderOverrides { Resets = ImmutableArray.Create("/box") }); return "no error"; });
                var nothingBeneath = HolderOverrides.Layer(new HolderOverrides(), new HolderOverrides { Resets = ImmutableArray.Create("/box") });
                return member + "\n" + parent + "\n" + nothingBeneath.Resets.Length;
            }
            """, Sandboxed);
        var lines = result.Split('\n');
        Assert.StartsWith("override_narrow_violation|overrides.mode would drop what the lower layer set", lines[0]);
        Assert.StartsWith("override_narrow_violation|overrides.box would drop what the lower layer set", lines[1]);
        Assert.Equal("1", lines[2]);
    }

    private const string Families = """
        using HPD.Agent;
        namespace Ns;
        public enum Fam { Alpha, Beta, [FamilyDefault(Mode.Own)] Gamma }
        public enum Mode { Inherit = 0, Own = 1, Fallback = 2 }
        [PerFamilyOverrides(typeof(Fam), typeof(Mode), Mode.Fallback)]
        public sealed partial record Inheritance;
        public static class Probe
        {
            public static string Try(System.Func<string> action)
            {
                try { return action(); }
                catch (System.Exception ex) when (ex is AgentRunConfigurationException or System.Text.Json.JsonException) { return ex.Message; }
            }
        """;

    [Fact]
    public void PerFamilyOverrides_GenerateOneMemberPerEnumMember_WithDefaultsAndBidirectionalLayering()
    {
        var result = Run("""
            public static string Run()
            {
                var none = new Inheritance();
                var own = Inheritance.Layer(none, new Inheritance { Alpha = Mode.Own });
                var back = Inheritance.Layer(own, new Inheritance { Alpha = Mode.Fallback });
                var reset = Inheritance.Layer(own, new Inheritance { Resets = System.Collections.Immutable.ImmutableArray.Create("/alpha") });
                var json = Inheritance.FromJson(System.Text.Json.JsonDocument.Parse(own.With(Fam.Beta, Mode.Inherit).ToJson().GetRawText()).RootElement);
                var unknown = Try(() => { Inheritance.FromJson(System.Text.Json.JsonDocument.Parse("{\"delta\":\"own\"}").RootElement); return "no error"; });
                return $"{none.For(Fam.Alpha)} {none.For(Fam.Gamma)} {own.For(Fam.Alpha)} {back.For(Fam.Alpha)} {back.Gives(Fam.Alpha)} {reset.For(Fam.Alpha)} {reset.Gives(Fam.Alpha)} {json.For(Fam.Alpha)} {json.For(Fam.Beta)}\n{unknown}\n{own.ToJson().GetRawText()}";
            }
            """, Families);
        var lines = result.Split('\n');
        Assert.Equal("Fallback Own Own Fallback True Fallback False Own Inherit", lines[0]);
        Assert.Contains("delta", lines[1]);
        Assert.Equal("{\"alpha\":\"own\"}", lines[2]);
    }

    [Fact]
    public void Subset_AddsNothing_AndNamesTheAddedItemAndLayers()
    {
        var result = Run("""
            public static string Run()
            {
                var dropped = SettingsOverrides.Layer(new SettingsOverrides { Allow = ImmutableArray.Create("a", "b") }, new SettingsOverrides { Allow = ImmutableArray.Create("a") });
                var added = Try(() => { SettingsOverrides.Layer(new SettingsOverrides { Allow = ImmutableArray.Create("a") }, new SettingsOverrides { Allow = ImmutableArray.Create("a", "c") }, "shared entry", "exact entry"); return "no error"; });
                var againstDefinition = Try(() => { new SettingsOverrides { Allow = ImmutableArray.Create("z") }.Apply(new Settings(), "run"); return "no error"; });
                return Join(dropped.Allow.Value) + "\n" + added + "\n" + againstDefinition + "\n" + Join(new SettingsOverrides { Allow = ImmutableArray.Create("b") }.Apply(new Settings()).Allow);
            }
            """);
        var lines = result.Split('\n');
        Assert.Equal("a", lines[0]);
        Assert.Equal("override_subset_violation|overrides.allow would add \"c\", which shared entry does not allow; exact entry cannot add it.", lines[1]);
        Assert.StartsWith("override_subset_violation|run.allow would add \"z\", which the definition does not allow", lines[2]);
        Assert.Equal("b", lines[3]);
    }

    [Fact]
    public void Validate_RefusesRootUnknownAndNonPatchableResets_WithTheFullPath()
    {
        var result = Run("""
            public static string Run()
            {
                string Check(params string[] resets) => Try(() => { new SettingsOverrides { Resets = ImmutableArray.Create(resets) }.Validate("run.settings"); return "ok"; });
                return string.Join("\n", Check(""), Check("rows"), Check("/locked"), Check("/missing"), Check("/paging/nope"), Check("/rows/deeper"), Check("/rows", "/paging/size", "/Name".Replace("N", "n")));
            }
            """).Split('\n');
        Assert.StartsWith("override_reset_invalid|", result[0]); Assert.Contains("run.settings.resets", result[0]);
        Assert.StartsWith("override_reset_invalid|", result[1]);
        Assert.StartsWith("override_reset_unknown|run.settings.resets: '/locked' does not name", result[2]);
        Assert.StartsWith("override_reset_unknown|", result[3]);
        Assert.StartsWith("override_reset_unknown|", result[4]);
        Assert.StartsWith("override_reset_unknown|", result[5]);
        Assert.Equal("ok", result[6]);
    }

    [Fact]
    public void Validate_RefusesAResetAndAValueForTheSameMemberOrAnAncestorAndDescendant()
    {
        var result = Run("""
            public static string Run()
            {
                string Check(SettingsOverrides layer) => Try(() => { layer.Validate(); return "ok"; });
                return string.Join("\n",
                    Check(new SettingsOverrides { Rows = 1, Resets = ImmutableArray.Create("/rows") }),
                    Check(new SettingsOverrides { Paging = new PagingOverrides { Size = 1 }, Resets = ImmutableArray.Create("/paging") }),
                    Check(new SettingsOverrides { Paging = new PagingOverrides { Size = 1 }, Resets = ImmutableArray.Create("/paging/size") }),
                    Check(new SettingsOverrides { Extra = null, Resets = ImmutableArray.Create("/extra/size") }),
                    Check(new SettingsOverrides { Paging = new PagingOverrides { Size = 1 }, Resets = ImmutableArray.Create("/paging/max") }),
                    Check(new SettingsOverrides { Rows = 1, Resets = ImmutableArray.Create("/paging") }));
            }
            """).Split('\n');
        Assert.Equal("override_reset_conflict|overrides.rows is both given a value and reset in the same layer.", result[0]);
        Assert.StartsWith("override_reset_conflict|overrides.paging ", result[1]);
        Assert.StartsWith("override_reset_conflict|overrides.paging.size ", result[2]);
        Assert.StartsWith("override_reset_conflict|overrides.extra is set to null", result[3]);
        Assert.Equal("ok", result[4]);
        Assert.Equal("ok", result[5]);
    }

    [Fact]
    public void Validate_RefusesExplicitNullWhereTheTypeIsNotNullable_AndAllowsItWhereItIs()
    {
        var result = Run("""
            public static string Run()
            {
                var refused = Try(() => { new SettingsOverrides { Name = null! }.Validate(); return "ok"; });
                var refusedNested = Try(() => { new SettingsOverrides { Paging = null! }.Validate(); return "ok"; });
                var allowed = new SettingsOverrides { Note = null, Extra = null }.Apply(new Settings { Note = "n", Extra = new Paging() });
                return refused + "\n" + refusedNested + "\n" + (allowed.Note is null) + " " + (allowed.Extra is null);
            }
            """).Split('\n');
        Assert.Equal("override_null_not_allowed|overrides.name cannot be null.", result[0]);
        Assert.StartsWith("override_null_not_allowed|overrides.paging", result[1]);
        Assert.Equal("True True", result[2]);
    }

    [Fact]
    public void Layer_KeepsResets_DropsWhatLowerGave_AndApplyWithOnlyResetsIsIdentity()
    {
        var result = Run("""
            public static string Run()
            {
                var lower = new SettingsOverrides { Rows = 5, Paging = new PagingOverrides { Size = 20, Max = 200 } };
                var higher = new SettingsOverrides { Resets = ImmutableArray.Create("/rows", "/paging/size") };
                var layered = SettingsOverrides.Layer(lower, higher);
                var applied = layered.Apply(new Settings { Rows = 42 });
                var identity = new SettingsOverrides { Resets = ImmutableArray.Create("/rows", "/paging") }.Apply(new Settings { Rows = 42 });
                var json = layered.ToJson().GetRawText();
                var again = SettingsOverrides.Layer(layered, new SettingsOverrides { Rows = 9 });
                return $"{layered.Rows.IsSpecified} {Join(layered.Resets)} {applied.Rows} {applied.Paging.Size} {applied.Paging.Max} {identity.Rows} {identity.Paging.Size}\n{json}\n{Join(again.Resets)} {again.Rows.Value}";
            }
            """).Split('\n');
        Assert.Equal("False /rows 42 10 200 42 10", result[0]);
        Assert.Equal("{\"paging\":{\"max\":200,\"resets\":[\"/size\"]},\"resets\":[\"/rows\"]}", result[1]);
        Assert.Equal("/rows 9", result[2]);
    }

    [Fact]
    public void Layer_IsAssociative()
    {
        var result = Run("""
            public static string Run()
            {
                var a = new SettingsOverrides { Rows = 1, Prompt = "a", Tags = ImmutableArray.Create("a"), Deny = ImmutableArray.Create("x"), Allow = ImmutableArray.Create("a", "b"), Paging = new PagingOverrides { Size = 1, Max = 1 } };
                var b = new SettingsOverrides { Rows = 2, Prompt = "b", Tags = ImmutableArray.Create("b"), Deny = ImmutableArray.Create("x", "y"), Allow = ImmutableArray.Create("a"), Paging = new PagingOverrides { Size = 2 }, Resets = ImmutableArray.Create("/name") };
                var c = new SettingsOverrides { Prompt = "c", Tags = ImmutableArray.Create("c"), Deny = ImmutableArray.Create("x", "y", "z"), Paging = new PagingOverrides { Resets = ImmutableArray.Create("/max") }, Resets = ImmutableArray.Create("/rows"), Name = "c2" };
                var left = SettingsOverrides.Layer(SettingsOverrides.Layer(a, b), c);
                var right = SettingsOverrides.Layer(a, SettingsOverrides.Layer(b, c));
                var folded = left.Apply(new Settings { Deny = ImmutableArray.Create("x") });
                // Without resets, folding the layers equals applying them one at a time.
                var plainB = new SettingsOverrides { Rows = b.Rows, Prompt = b.Prompt, Tags = b.Tags, Deny = b.Deny, Allow = b.Allow, Paging = b.Paging };
                var plainC = new SettingsOverrides { Prompt = c.Prompt, Tags = c.Tags, Deny = c.Deny, Name = c.Name };
                var definition = new Settings { Deny = ImmutableArray.Create("x") };
                var plainFold = SettingsOverrides.Layer(SettingsOverrides.Layer(a, plainB), plainC).Apply(definition);
                var sequential = plainC.Apply(plainB.Apply(a.Apply(definition)));
                return left.ToJson().GetRawText() + "\n" + right.ToJson().GetRawText() + "\n" + (Describe(plainFold) == Describe(sequential)) + "\n" + folded.Rows + folded.Name + folded.Prompt.Replace("\n", "|") + folded.Paging.Size + folded.Paging.Max;
            }
            """).Split('\n');
        Assert.Equal(result[0], result[1]);
        Assert.Equal("True", result[2]);
        Assert.Equal("100c2a|b|c2100", result[3]);
    }

    [Fact]
    public void RecordWithAgentSideRunOverridable_IsARootWithoutAnyHarness()
    {
        var source = """
            using HPD.Agent;
            namespace Agent;
            public sealed record ToolOutputs
            {
                [RunOverridable] public bool Enabled { get; init; } = true;
                [RunOverridable] public long MaxBytes { get; init; } = 64;
                public string Internal { get; init; } = "x";
            }
            public static class Probe
            {
                public static string Run() => new ToolOutputsOverrides { MaxBytes = 5 }.Apply(new ToolOutputs()).MaxBytes + "," + new ToolOutputsOverrides { Enabled = false }.ToJson().GetRawText();
            }
            """;
        var (generated, diagnostics, assembly, errors) = Compile(source);
        Assert.True(assembly is not null, string.Join("\n", diagnostics.Concat(errors).Select(d => d.Message())));
        Assert.Contains("record ToolOutputsOverrides", generated);
        Assert.DoesNotContain("@Internal", OverridesOf(generated, "ToolOutputs"));
        Assert.Equal("5,{\"enabled\":false}", assembly!.GetType("Agent.Probe")!.GetMethod("Run")!.Invoke(null, null));
    }

    [Fact]
    public void RecordWithAgentSideRunOverridable_FailingImmutability_ReportsHPDCFG007NamingTheRecordAndReason()
    {
        var (_, diagnostics, _, _) = Compile("""
            using HPD.Agent;
            namespace Agent;
            public sealed record Mutable { [RunOverridable] public int Rows { get; set; } = 1; }
            """);
        var error = Assert.Single(diagnostics, d => d.Id == "HPDCFG007");
        Assert.Contains("Agent.Mutable", error.GetMessage());
        Assert.Contains("unverified mutable", error.GetMessage());
        Assert.Contains("Rows", error.GetMessage());
    }

    [Theory]
    [InlineData("Narrow", "int", "ImmutableArray<T>")]
    [InlineData("Subset", "string", "ImmutableArray<T>")]
    [InlineData("Append", "int", "ImmutableArray<T> or string")]
    public void CombineRuleOnAnUnsupportedType_ReportsHPDCFG007(string rule, string type, string expected)
    {
        var (_, diagnostics, _, _) = Compile($$"""
            using HPD.Agent;
            namespace Agent;
            public sealed record Bad { [RunOverridable(Combine.{{rule}})] public {{type}} Value { get; init; } = default!; }
            """);
        var error = Assert.Single(diagnostics, d => d.Id == "HPDCFG007");
        Assert.Contains($"Combine.{rule}", error.GetMessage());
        Assert.Contains(expected, error.GetMessage());
    }

    [Fact]
    public void ExistingHarnessRoots_StillGenerateOverrides_WithResets()
    {
        var (generated, diagnostics, _, _) = Compile("""
            using HPD.Agent;
            namespace Ns;
            public sealed record Settings { [RunOverridable] public int MaxRows { get; init; } = 100; public string Connection { get; init; } = "d"; }
            public partial class Harness(IConfig<Settings> config) { [AIFunction] public string Ping() => "pong"; }
            """);
        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains("record SettingsOverrides", generated);
        Assert.Contains("ImmutableArray<string> Resets", generated);
        Assert.Contains("public static SettingsOverrides Layer(", generated);
    }

    private const string ReadProbe = """
            public static string Read(string json) => Try(() =>
            {
                using var document = System.Text.Json.JsonDocument.Parse(json);
                var layer = SettingsOverrides.FromJson(document.RootElement, "run");
                var applied = layer.Apply(new Settings { Cap = 9 });
                return $"ok rows={applied.Rows} cap={applied.Cap?.ToString() ?? "null"} level={applied.Level} paging={applied.Paging.Size}/{applied.Paging.Max} extra={applied.Extra?.Size} resets={Join(layer.Resets)}";
            });
        """;

    private static string Reads(params string[] documents) =>
        Run("public static string Run() => " + string.Join(" + \"\\n\" + ", documents.Select(d => "Read(" + Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(d, true) + ")")) + ";\n" + ReadProbe);

    [Fact]
    public void FromJson_ReadsValues_NestedOverrides_NullableNulls_AndResets()
    {
        var lines = Reads(
            """{ "rows": 5, "cap": 100, "level": "High", "paging": { "size": 20 } }""",
            """{ "cap": null }""",
            """{ "level": 1, "extra": { "size": 3 } }""",
            """{ "resets": ["/rows", "/paging/size"] }""").Split('\n');
        Assert.Equal("ok rows=5 cap=100 level=High paging=20/100 extra= resets=", lines[0]);
        Assert.Equal("ok rows=100 cap=null level=Low paging=10/100 extra= resets=", lines[1]);
        Assert.Equal("ok rows=100 cap=9 level=High paging=10/100 extra=3 resets=", lines[2]);
        Assert.Equal("ok rows=100 cap=9 level=Low paging=10/100 extra= resets=/rows,/paging/size", lines[3]);
    }

    [Fact]
    public void FromJson_RefusesUnknownLockedDuplicateAndMistypedMembers_WithTheirPath()
    {
        var lines = Reads(
            """{ "bogus": 1 }""",
            """{ "Rows": 1 }""",
            """{ "locked": "x" }""",
            """{ "rows": 1, "rows": 2 }""",
            """{ "rows": "many" }""",
            """{ "paging": { "size": "big" } }""",
            """{ "paging": { "nope": 1 } }""",
            """{ "level": "Medium" }""",
            """[1]""").Split('\n');
        Assert.Equal("override_unknown_member|run.bogus is not a known run-overridable setting; names are case-sensitive.", lines[0]);
        Assert.Equal("override_unknown_member|run.Rows is not a known run-overridable setting; names are case-sensitive.", lines[1]);
        Assert.Equal("override_not_overridable|run.locked cannot be changed for a run.", lines[2]);
        Assert.Equal("override_duplicate_member|run.rows is given more than once.", lines[3]);
        Assert.Equal("override_invalid_value|run.rows: the value does not have the expected type.", lines[4]);
        Assert.Equal("override_invalid_value|run.paging.size: the value does not have the expected type.", lines[5]);
        Assert.Equal("override_unknown_member|run.paging.nope is not a known run-overridable setting; names are case-sensitive.", lines[6]);
        Assert.Equal("override_invalid_value|run.level: the value does not have the expected type.", lines[7]);
        Assert.Equal("override_invalid_type|run: expected an object.", lines[8]);
    }

    [Fact]
    public void FromJson_AllowsNullOnlyWhereTheSettingIsNullable()
    {
        var lines = Reads(
            """{ "cap": null }""",
            """{ "extra": null }""",
            """{ "rows": null }""",
            """{ "paging": null }""",
            """{ "name": null }""",
            """{ "level": null }""").Split('\n');
        Assert.StartsWith("ok", lines[0]);
        Assert.StartsWith("ok", lines[1]);
        Assert.Equal("override_null_not_allowed|run.rows cannot be null.", lines[2]);
        Assert.Equal("override_null_not_allowed|run.paging cannot be null.", lines[3]);
        Assert.Equal("override_null_not_allowed|run.name cannot be null.", lines[4]);
        Assert.Equal("override_null_not_allowed|run.level cannot be null.", lines[5]);
    }

    [Fact]
    public void FromJson_ValidatesResets_AndRoundTripsThroughToJsonAndSystemTextJson()
    {
        var lines = Reads(
            """{ "resets": ["/nope"] }""",
            """{ "resets": ["rows"] }""",
            """{ "resets": [1] }""",
            """{ "resets": "/rows" }""",
            """{ "rows": 4, "resets": ["/rows"] }""").Split('\n');
        Assert.StartsWith("override_reset_unknown|run.resets: '/nope' does not name a run-overridable setting.", lines[0]);
        Assert.StartsWith("override_reset_invalid|run.resets: 'rows' is not an RFC 6901 pointer.", lines[1]);
        Assert.Equal("override_invalid_type|run.resets[0] must be a string pointer.", lines[2]);
        Assert.Equal("override_invalid_type|run.resets must be an array of RFC 6901 pointers.", lines[3]);
        Assert.StartsWith("override_reset_conflict|run.rows is both given a value and reset", lines[4]);

        var roundTrip = Run("""
            public static string Run()
            {
                var layer = new SettingsOverrides { Rows = 3, Cap = (long?)null, Paging = new PagingOverrides { Size = 4 }, Resets = ImmutableArray.Create("/name") };
                var json = System.Text.Json.JsonSerializer.Serialize(layer);
                var back = System.Text.Json.JsonSerializer.Deserialize<SettingsOverrides>(json)!;
                return json + "\n" + System.Text.Json.JsonSerializer.Serialize(back) + "\n" + (System.Text.Json.JsonSerializer.Deserialize<SettingsOverrides>("null") is null);
            }
            """).Split('\n');
        Assert.Equal("{\"rows\":3,\"paging\":{\"size\":4},\"cap\":null,\"resets\":[\"/name\"]}", roundTrip[0]);
        Assert.Equal(roundTrip[0], roundTrip[1]);
        Assert.Equal("True", roundTrip[2]);
    }

    private static string OverridesOf(string generated, string typeName)
    {
        var start = generated.IndexOf($"record {typeName}Overrides ", StringComparison.Ordinal);
        Assert.True(start >= 0);
        return generated[start..generated.IndexOf("ToJson()", start, StringComparison.Ordinal)];
    }
}

internal static class DiagnosticText
{
    public static string Message(this Diagnostic diagnostic) => diagnostic.Id + ": " + diagnostic.GetMessage();
}
