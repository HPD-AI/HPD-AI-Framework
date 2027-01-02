using HPD.Agent.Tests.SourceGenerator;
using System.Collections.Immutable;
using HPD.Agent.SourceGenerator.SourceGeneration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace HPD.Agent.Tests.AgentConfigSettings;

/// <summary>Diagnostics and output of the [AgentConfig] generator, compiled from snippets.</summary>
public class AgentConfigGeneratorTests
{
    private const string Header = "using System.Collections.Immutable;\nusing HPD.Agent;\nnamespace Ns;\npublic enum Level { Low, High }\n";

    private static (string Generated, string[] GeneratorIds, string[] CompileErrors) Run(string body)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location)).Select(a => (MetadataReference)SharedReference.To(a.Location)).ToArray();
        var compilation = CSharpCompilation.Create("AgentConfigSnippet" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(Header + body, parseOptions)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var driver = CSharpGeneratorDriver.Create([new AgentConfigSettingsGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);
        var generated = string.Join("\n", output.SyntaxTrees.Where(t => t.FilePath.EndsWith(".g.cs", StringComparison.Ordinal)).Select(t => t.GetText().ToString()));
        var ids = generatorDiagnostics.Where(d => d.Id.StartsWith("HPDCFG", StringComparison.Ordinal)).Select(d => d.Id).ToArray();
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && !d.Id.StartsWith("HPDCFG", StringComparison.Ordinal)).Select(d => d.Id + " " + d.GetMessage()).ToArray();
        return (generated, ids, errors);
    }

    private static string[] Ids(string body) => Run(body).GeneratorIds;

    [Fact]
    public void ValidRecord_GeneratesBodiesTableAndCompilesCleanly()
    {
        var (generated, ids, errors) = Run("""
            [AgentConfig] public sealed partial record S {
                [RunConfig(Combine.Replace)] public partial bool A { get; init; } = true;
                [RunConfig(Combine.Narrow)] public partial ImmutableArray<string> Deny { get; init; }
                [RunConfig(Combine.Subset)] public partial ImmutableArray<int> Allow { get; init; }
                [RunConfig(Combine.Narrow)] public partial Level Mode { get; init; }
                [RunConfig] public partial long? Cap { get; init; }
                internal partial string Locked { get; init; } = "x";
            }
            """);
        Assert.Empty(ids); Assert.Empty(errors);
        Assert.Contains("internal ulong Presence { get; init; }", generated);
        Assert.Contains("Presence |= 1UL;", generated);
        Assert.Contains("Presence |= 32UL;", generated);
        Assert.Contains("SettingsMember.List<global::Ns.S, string>(\"deny\"", generated);
        Assert.Contains("SettingsMember.Enum<global::Ns.S, global::Ns.Level>(\"mode\"", generated);
        Assert.Contains("SettingsMember.Value<global::Ns.S, long?>(\"cap\"", generated);
        Assert.Contains("\"locked\", \"Locked\", false", generated);
        var code = string.Join("\n", generated.Split('\n').Where(line => !line.TrimStart().StartsWith("///", StringComparison.Ordinal)));
        Assert.DoesNotContain("System.Reflection", code);
        Assert.DoesNotContain("set;", code);
    }

    [Fact] public void Hpdcfg010_NotSealed() => Assert.Contains("HPDCFG010", Ids("[AgentConfig] public partial record S { public partial bool A { get; init; } }"));
    [Fact] public void Hpdcfg010_NotPartial() => Assert.Contains("HPDCFG010", Ids("[AgentConfig] public sealed record S { public bool A { get; init; } }"));
    [Fact] public void Hpdcfg010_NotARecord() => Assert.Contains("HPDCFG010", Ids("[AgentConfig] public sealed partial class S { public partial bool A { get; init; } }"));
    [Fact] public void Hpdcfg010_Generic() => Assert.Contains("HPDCFG010", Ids("[AgentConfig] public sealed partial record S<T> { public partial bool A { get; init; } }"));
    [Fact] public void Hpdcfg010_Nested() => Assert.Contains("HPDCFG010", Ids("public static class O { [AgentConfig] public sealed partial record S { public partial bool A { get; init; } } }"));

    [Fact]
    public void Hpdcfg011_RunConfigOutsideAgentConfig() =>
        Assert.Contains("HPDCFG011", Ids("public sealed partial record S { [RunConfig] public partial bool A { get; init; } }"));

    [Fact]
    public void Hpdcfg012_CombineNotValidForType()
    {
        Assert.Contains("HPDCFG012", Ids("[AgentConfig] public sealed partial record S { [RunConfig(Combine.Narrow)] public partial bool A { get; init; } }"));
        Assert.Contains("HPDCFG012", Ids("[AgentConfig] public sealed partial record S { [RunConfig(Combine.Subset)] public partial string B { get; init; } = \"\"; }"));
        Assert.Contains("HPDCFG012", Ids("[AgentConfig] public sealed partial record S { [RunConfig(Combine.Subset)] public partial Level L { get; init; } }"));
        Assert.Contains("HPDCFG012", Ids("[AgentConfig] public sealed partial record S { [RunConfig(Combine.Narrow)] public partial Level? L { get; init; } }"));
        Assert.Contains("HPDCFG012", Ids("[AgentConfig] public sealed partial record S { [RunConfig(Combine.Narrow)] public partial long? N { get; init; } }"));
    }

    [Fact]
    public void Hpdcfg013_MemberMustBePartialPropertyWithGetInit()
    {
        Assert.Contains("HPDCFG013", Ids("[AgentConfig] public sealed partial record S { public bool A { get; init; } }"));
        Assert.Contains("HPDCFG013", Ids("[AgentConfig] public sealed partial record S { public partial bool A { get; set; } }"));
        Assert.Contains("HPDCFG013", Ids("[AgentConfig] public sealed partial record S { public partial bool A { get; } }"));
        Assert.Contains("HPDCFG013", Ids("[AgentConfig] public sealed partial record S { public partial bool Presence { get; init; } }"));
    }

    [Fact]
    public void Hpdcfg014_MoreThan64Members()
    {
        var sixtyFour = string.Join("\n", Enumerable.Range(0, 64).Select(i => $"public partial int M{i} {{ get; init; }}"));
        Assert.DoesNotContain("HPDCFG014", Ids($"[AgentConfig] public sealed partial record S {{ {sixtyFour} }}"));
        Assert.Contains("HPDCFG014", Ids($"[AgentConfig] public sealed partial record S {{ {sixtyFour}\npublic partial int Extra {{ get; init; }} }}"));
    }

    [Fact]
    public void Hpdcfg015_UnsupportedMemberType()
    {
        Assert.Contains("HPDCFG015", Ids("[AgentConfig] public sealed partial record S { public partial object A { get; init; } }"));
        Assert.Contains("HPDCFG015", Ids("[AgentConfig] public sealed partial record S { public partial ImmutableArray<object> A { get; init; } }"));
        Assert.Contains("HPDCFG015", Ids("[AgentConfig] public sealed partial record S { public partial System.Collections.Generic.List<string> A { get; init; } = new(); }"));
    }

    [Fact]
    public void AgentSection_WritesExtensionMembersAndARegistration_WithoutReflection()
    {
        var (generated, ids, errors) = Run("""
            [AgentConfig(Section = "browser", AgentSection = true)] public sealed partial record BrowserSettings {
                [RunConfig(Combine.Replace)] public partial bool Headless { get; init; }
                public partial int Width { get; init; } = 1;
            }
            [AgentConfig(Section = "storage", AgentSection = true)] public sealed partial record StorageSettings { public partial string Folder { get; init; } = ""; }
            """);
        Assert.Empty(ids); Assert.Empty(errors);
        Assert.Contains("extension(global::HPD.Agent.AgentConfig config)", generated);
        Assert.Contains("public global::Ns.BrowserSettings Browser => global::HPD.Agent.AgentSettingsSections.Get<global::Ns.BrowserSettings>(config);", generated);
        Assert.Contains("public global::HPD.Agent.AgentConfig WithBrowser(", generated);
        Assert.Contains("extension(global::HPD.Agent.AgentRunConfig run)", generated);
        Assert.Contains("public global::Ns.BrowserSettings? Browser => global::HPD.Agent.AgentSettingsSections.Get<global::Ns.BrowserSettings>(run);", generated);
        Assert.Contains("[global::System.Runtime.CompilerServices.ModuleInitializer]", generated);
        Assert.Contains("AgentSettingsSections.Register<global::Ns.BrowserSettings>()", generated);
        // A record with no [RunConfig] member has no run side; there is exactly one run extension block (browser's).
        Assert.Equal(1, generated.Split("extension(global::HPD.Agent.AgentRunConfig run)").Length - 1);
        Assert.Equal(2, generated.Split("extension(global::HPD.Agent.AgentConfig config)").Length - 1);
        var code = string.Join("\n", generated.Split('\n').Where(line => !line.TrimStart().StartsWith("///", StringComparison.Ordinal)));
        Assert.DoesNotContain("System.Reflection", code);
        Assert.DoesNotContain("typeof(", code);
    }

    [Fact]
    public void RecordsWithoutAgentSection_GetNoExtensionMembers()
    {
        var (generated, ids, errors) = Run("[AgentConfig(Section = \"environment\")] public sealed partial record Harnessy { [RunConfig] public partial bool A { get; init; } }");
        Assert.Empty(ids); Assert.Empty(errors);
        Assert.DoesNotContain("extension(", generated);
        Assert.DoesNotContain("ModuleInitializer", generated);
    }

    [Fact]
    public void Hpdcfg016_InvalidAgentSection()
    {
        Assert.Contains("HPDCFG016", Ids("[AgentConfig(AgentSection = true)] public sealed partial record S { public partial bool A { get; init; } }"));
        Assert.Contains("HPDCFG016", Ids("[AgentConfig(Section = \"Browser\", AgentSection = true)] public sealed partial record S { public partial bool A { get; init; } }"));
        Assert.Contains("HPDCFG016", Ids("[AgentConfig(Section = \"my-browser\", AgentSection = true)] public sealed partial record S { public partial bool A { get; init; } }"));
        Assert.DoesNotContain("HPDCFG016", Ids("[AgentConfig(Section = \"browser\", AgentSection = true)] internal sealed partial record S { public partial bool A { get; init; } }"));
    }

    [Fact]
    public void Hpdcfg017_SectionNameCollides_WithCoreMembers_AndWithAnotherRecordOfTheProject()
    {
        // 'voice' is AgentConfig.Voice and AgentRunConfig.Voice; 'resets' is AgentRunConfig.Resets; 'withVoice' would hide behind a core method name only by property, so 'compaction' too.
        Assert.Contains("HPDCFG017", Ids("[AgentConfig(Section = \"voice\", AgentSection = true)] public sealed partial record S { public partial bool A { get; init; } }"));
        Assert.Contains("HPDCFG017", Ids("[AgentConfig(Section = \"resets\", AgentSection = true)] public sealed partial record S { public partial bool A { get; init; } }"));
        Assert.Contains("HPDCFG017", Ids("[AgentConfig(Section = \"clients\", AgentSection = true)] public sealed partial record S { public partial bool A { get; init; } }"));
        var duplicate = Ids("""
            [AgentConfig(Section = "browser", AgentSection = true)] public sealed partial record A1 { public partial bool A { get; init; } }
            [AgentConfig(Section = "browser", AgentSection = true)] public sealed partial record A2 { public partial bool A { get; init; } }
            """);
        Assert.Equal(2, duplicate.Count(static id => id == "HPDCFG017"));
        Assert.Empty(Ids("""
            [AgentConfig(Section = "browser", AgentSection = true)] public sealed partial record A1 { public partial bool A { get; init; } }
            [AgentConfig(Section = "mail", AgentSection = true)] public sealed partial record A2 { public partial bool A { get; init; } }
            """));
    }

    [Fact]
    public void Generated_PropertiesHaveOnlyInitAccessors_OnTheEmittedSource()
    {
        var (generated, _, errors) = Run("[AgentConfig] public sealed partial record S { [RunConfig] public partial bool A { get; init; } }");
        Assert.Empty(errors);
        var code = string.Join("\n", generated.Split('\n').Where(line => !line.TrimStart().StartsWith("///", StringComparison.Ordinal)));
        Assert.DoesNotContain(" set ", code); Assert.DoesNotContain("set {", code); Assert.DoesNotContain("set =>", code); Assert.DoesNotContain("set;", code);
    }

    [Fact]
    public void SettingsValue_GeneratesAMembersTableOnly_AndAnAgentConfigMemberUsesItAsAWholeValue()
    {
        var (generated, ids, errors) = Run("""
            [SettingsValue] public sealed partial record Limits { public int Calls { get; init; } = 8; public long? Cap { get; init; } }
            [AgentConfig] public sealed partial record S { [RunConfig] public partial Limits Limits { get; init; } = new(); [RunConfig] public partial Limits? Maybe { get; init; } }
            """);
        Assert.Empty(ids); Assert.Empty(errors);
        Assert.Contains("SettingsCodecs.Whole<global::Ns.Limits>()", generated);
        Assert.Contains("SettingsMember.Value<global::Ns.Limits, int>(\"calls\"", generated);
        Assert.Contains("static _ => true", generated);
        Assert.Contains("SettingsMember.Value<global::Ns.S, global::Ns.Limits?>(\"maybe\"", generated);
        // The value record keeps its own members: one Presence set exists, on S.
        Assert.Equal(1, generated.Split("internal ulong Presence").Length - 1);
    }

    [Fact]
    public void SettingsValue_Diagnostics()
    {
        Assert.Contains("HPDCFG010", Ids("[SettingsValue] public partial record V { public int A { get; init; } }"));            // not sealed
        Assert.Contains("HPDCFG010", Ids("[SettingsValue] public sealed record V { public int A { get; init; } }"));            // not partial
        Assert.Contains("HPDCFG013", Ids("[SettingsValue] public sealed partial record V { public int A { get; set; } }"));      // not get/init
        Assert.Contains("HPDCFG013", Ids("[SettingsValue] public sealed partial record V { [RunConfig] public int A { get; init; } }"));
        Assert.Contains("HPDCFG013", Ids("[SettingsValue] public sealed partial record V { public ImmutableArray<string> A { get; init; } }"));   // lists are not supported inside a whole value
        Assert.Contains("HPDCFG015", Ids("[SettingsValue] public sealed partial record V { public object A { get; init; } = new(); }"));
        // A nested record with no marker is not a supported member type.
        Assert.Contains("HPDCFG015", Ids("public sealed record Plain { public int A { get; init; } }\n[AgentConfig] public sealed partial record S { public partial Plain P { get; init; } = new(); }"));
        Assert.Empty(Ids("[SettingsValue] public sealed partial record V { public int A { get; init; } }\n[SettingsValue] public sealed partial record W { public V Inner { get; init; } = new(); }"));
    }
}
