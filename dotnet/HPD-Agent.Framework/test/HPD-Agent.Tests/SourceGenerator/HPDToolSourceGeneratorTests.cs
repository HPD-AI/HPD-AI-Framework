using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using Microsoft.Extensions.AI; // For AIFunction
using HPD.Agent; // For ToolHarnessAttribute


namespace HPD.Agent.Tests.SourceGenerator;

public class HPDToolSourceGeneratorTests
{
    private static (string? generatedCode, ImmutableArray<Diagnostic> diagnostics) RunGenerator(
        string source,
        bool includeCompilationDiagnostics = false)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

        // Use all assemblies already loaded in the test AppDomain so that transitive
        // dependencies of HPD-Agent (IAgentMiddleware, context types, etc.) resolve
        // correctly and GetDeclaredSymbol does not return null due to binding errors.
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .ToArray();

        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            new[] { CSharpSyntaxTree.ParseText(source, parseOptions) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new global::HPDToolSourceGenerator(); // HPDToolSourceGenerator is in the global namespace
        // Pass parseOptions to the driver so generated syntax trees use the same language version
        // as the input trees, avoiding "Inconsistent language versions" with Roslyn 5.
        CSharpGeneratorDriver.Create(
                generators: new ISourceGenerator[] { generator.AsSourceGenerator(), new HPD.Agent.SourceGenerator.SourceGeneration.AgentConfigSettingsGenerator().AsSourceGenerator() },
                additionalTexts: Enumerable.Empty<AdditionalText>(),
                parseOptions: parseOptions,
                optionsProvider: null)
            .RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

        if (includeCompilationDiagnostics)
            diagnostics = diagnostics.AddRange(outputCompilation.GetDiagnostics());

        var generatedSyntaxTrees = outputCompilation.SyntaxTrees
            .Where(st => st.FilePath.Contains("g.cs")) // Filter for generated files
            .ToImmutableArray();

        // Join all generated source code into a single string for easier assertion
        var generatedSourceCode = string.Join("\n\n", generatedSyntaxTrees.Select(st => st.GetText().ToString()));

        return (generatedSourceCode, diagnostics);
    }

    [Fact]
    public void HarnessMiddlewareIdentity_AllowsGlobalRegistration()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns;
            [Middleware("harnessOnly")]
            public sealed class Candidate : IToolHarnessMiddleware { }
            [ToolHarnessMiddleware(typeof(Candidate))]
            public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            """;
        var (generated, diagnostics) = RunGenerator(source, includeCompilationDiagnostics: true);
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("typeof(global::Ns.Candidate)", generated);
        Assert.Contains("Name: \"harnessOnly\"", generated);
    }

    [Fact]
    public void GlobalMiddleware_RequiresExplicitIdentity()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns;
            [Middleware(" ")]
            public sealed class Candidate : IAgentMiddleware { }
            """;
        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, d => d.Id == "HPDMW005");
    }

    [Fact]
    public void GlobalMiddleware_DuplicateIdentityIsDiagnosed()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns;
            [Middleware("duplicate")]
            public sealed class First : IAgentMiddleware { }
            [Middleware("duplicate")]
            public sealed class Second : IAgentMiddleware { }
            """;
        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, d => d.Id == "HPDMW004");
    }

    [Fact]
    public void MiddlewareSettings_AreSharedByGlobalAndHarnessFactories()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            using System.Text.Json.Serialization;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { public partial int Limit { get; init; } = 10; }
            [Middleware(Candidate.Identity)]
            public sealed class Candidate(IConfig<Settings> config) : IAgentMiddleware, IToolHarnessMiddleware
            {
                public const string Identity = "candidate";
            }
            [AgentConfig] public sealed partial record HarnessSettings { public partial int Retries { get; init; } = 1; }
            [Collapse("Example", Middlewares = [typeof(Candidate)])]
            public partial class Harness(IConfig<HarnessSettings> config) { [AIFunction] public string Ping() => "pong"; }
            [ToolHarnessMiddleware(typeof(Candidate))]
            public partial class OtherHarness { [AIFunction] public string Ping() => "pong"; }
            """;
        var (generated, diagnostics) = RunGenerator(source);
        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        // Both harnesses read the same identity-addressed settings; neither redeclares them.
        Assert.Equal(2, CountOccurrences(generated, "CreateMiddlewareConfig<global::Ns.Settings>(global::HPD.Agent.Generated.MiddlewareConfig_"));
        Assert.DoesNotContain("GetHarnessConfiguration<", generated);
        // Global registry entry plus one descriptor per harness reference one definition.
        Assert.Equal(3, CountOccurrences(generated, "Config: global::HPD.Agent.Generated.MiddlewareConfig_") +
            CountOccurrences(generated, "Config = global::HPD.Agent.Generated.MiddlewareConfig_"));
        // Global construction passes the framework-owned handle.
        Assert.Contains("CreateWithConfig: handle => new Ns.Candidate((global::HPD.Agent.IConfig<global::Ns.Settings>)handle)", generated);
        Assert.Contains("new(\"candidate\", typeof(", generated);
    }

    [Theory]
    [InlineData("[Collapse(\"Example\", Middlewares = [typeof(Candidate)])]")]
    [InlineData("[ToolHarnessMiddleware(typeof(Candidate))]")]
    public void MiddlewareSettings_RequireDeclaredIdentity(string declaration)
    {
        var source = $$"""
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { public partial int Limit { get; init; } }
            public sealed class Candidate(IConfig<Settings> config) : IToolHarnessMiddleware { }
            {{declaration}}
            public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            """;
        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, d => d.Id == "HPDCFG002");
    }

    [Fact]
    public void MiddlewareSettings_DuplicateIdentityAcrossEagerAndGatedDeclarationsIsDiagnosed()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            using System.Text.Json.Serialization;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { public partial int Limit { get; init; } }
            [Middleware("shared")]
            public sealed class First(IConfig<Settings> config) : IToolHarnessMiddleware { }
            [Middleware("shared")]
            public sealed class Second(IConfig<Settings> config) : IToolHarnessMiddleware { }
            [ToolHarnessMiddleware(typeof(First))]
            [Collapse("Example", Middlewares = [typeof(Second)])]
            public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            """;
        var (_, diagnostics) = RunGenerator(source);
        var error = diagnostics.SingleOrDefault(d => d.Id == "HPDCFG006");
        Assert.True(error is not null, string.Join(" | ", diagnostics.Select(d => d.Id + ": " + d.GetMessage())));
        Assert.Contains("shared", error!.GetMessage());
    }

    [Fact]
    public void SettingsRecordWithRunMembers_TakenPlainlyByAHarness_IsDiagnosed()
    {
        var source = """
            using HPD.Agent;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { [RunConfig(Combine.Replace)] public partial int MaxRows { get; init; } = 100; }
            public partial class Harness(Settings settings) { [AIFunction] public string Ping() => "pong"; }
            """;
        var (_, diagnostics) = RunGenerator(source);
        var error = Assert.Single(diagnostics, d => d.Id == "HPDCFG020");
        Assert.Contains("IConfig<Settings>", error.GetMessage());
    }

    [Fact]
    public void SettingsRecordWithRunMembers_TakenPlainlyByGlobalMiddleware_IsDiagnosed()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { [RunConfig(Combine.Replace)] public partial int Limit { get; init; } = 1; }
            [Middleware("plain")] public sealed class Plain(Settings settings) : IAgentMiddleware { }
            """;
        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, d => d.Id == "HPDCFG020");
    }

    [Fact]
    public void SettingsRecordWithRunMembers_TakenPlainlyByAHarnessMiddleware_IsDiagnosed()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { [RunConfig(Combine.Replace)] public partial int Limit { get; init; } = 1; }
            [Middleware("plain")] public sealed class Plain(Settings settings) : IToolHarnessMiddleware { }
            [ToolHarnessMiddleware(typeof(Plain))]
            public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            """;
        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, d => d.Id == "HPDCFG020");
    }

    [Fact]
    public void SettingsRecordWithRunMembers_ReadThroughIConfig_IsAccepted()
    {
        var source = """
            using HPD.Agent;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { [RunConfig(Combine.Replace)] public partial int MaxRows { get; init; } = 100; }
            public partial class Harness(IConfig<Settings> config) { [AIFunction] public string Ping() => "pong"; }
            """;
        var (generated, diagnostics) = RunGenerator(source, includeCompilationDiagnostics: true);
        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains("context.GetHarnessConfig<global::Ns.Settings>()", generated);
        Assert.DoesNotContain("AgentDefaults", generated);
    }

    [Fact]
    public void SettingsRecordWithoutRunMembers_TakenPlainly_IsActivatedFromTheDefinitionValue()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { public partial int MaxRows { get; init; } = 100; }
            [AgentConfig] public sealed partial record Limits { public partial int Cap { get; init; } = 1; }
            [Middleware("plain")] public sealed class Plain(Limits limits) : IAgentMiddleware { }
            public partial class Harness(Settings settings) { [AIFunction] public string Ping() => "pong"; }
            """;
        var (generated, diagnostics) = RunGenerator(source, includeCompilationDiagnostics: true);
        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains("context.GetHarnessConfig<global::Ns.Settings>().AgentDefaults", generated);
        Assert.Contains("CreateWithConfig: handle => new Ns.Plain(((global::HPD.Agent.IConfig<global::Ns.Limits>)handle).AgentDefaults)", generated);
    }

    [Fact]
    public void SettingsRecordWithAProcessLocalMember_CannotBeComponentConfiguration()
    {
        var source = """
            using HPD.Agent;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { [ProcessLocal] public partial object? Callback { get; init; } }
            public partial class Harness(IConfig<Settings> config) { [AIFunction] public string Ping() => "pong"; }
            """;
        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, d => d.Id == "HPDCFG001" && d.GetMessage().Contains("ProcessLocal"));
    }

    [Fact]
    public void ComponentSettings_GenerateOnlyAContractHolder()
    {
        var source = """
            using HPD.Agent;
            namespace Ns;
            [AgentConfig] public sealed partial record Settings { [RunConfig(Combine.Replace)] public partial int MaxRows { get; init; } = 100; }
            public partial class Harness(IConfig<Settings> config) { [AIFunction] public string Ping() => "pong"; }
            """;
        var (generated, _) = RunGenerator(source);
        Assert.Contains("ConfigContract<global::Ns.Settings> Contract = new(", generated);
        Assert.DoesNotContain("Overrides", generated);
        Assert.DoesNotContain("ConfigSchema", generated);
    }


    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [Fact]
    public void GeneratedSubAgentDescriptor_CarriesToolHarnessActivationProvenance()
    {
        var source = """
            using HPD.Agent;

            namespace GeneratedContracts;

            [Collapse("Specialists on demand.")]
            public partial class ResearchHarness
            {
                [SubAgent]
                public static SubAgent Researcher() => SubAgent.FromConfig(
                    "research-agent", "researcher", "Researches.", new AgentConfig());
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains("ParentToolHarness = @\"ResearchHarness\"", generatedCode);
        Assert.Contains("RequiresToolHarnessActivation = true", generatedCode);
    }

    [Fact]
    public void CollapseInstructions_RejectNonConstantAttributeArguments()
    {
        // Method calls are not legal C# attribute arguments. Check compiler diagnostics,
        // rather than treating generated text as evidence that the source is valid.
        var HARNESSource = @$"
using HPD.Agent;
using System;

namespace TestToolHarnesses
{{
    public static class DynamicInstructionsProvider
    {{
        public static string GetInstructions()
        {{
            return ""Dynamic instructions for the collapsed ToolHarness."";
        }}
    }}

    [Collapse(""Test collapsed ToolHarness"",   FunctionResult = DynamicInstructionsProvider.GetInstructions())]
    public partial class CollapsedTestToolHarness
    {{
        [AIFunction]
        public string HelloWorld() => ""Hello!"";
    }}
}}
";

        // Act
        var (generatedCode, diagnostics) = RunGenerator(HARNESSource, includeCompilationDiagnostics: true);

        // Assert
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "CS0182");
        Assert.DoesNotContain("var dynamicInstructions = DynamicInstructionsProvider.GetInstructions();", generatedCode);
    }
    
    [Fact]
    public void GeneratedToolHarness_WithCustomAIFunctionName_UsesCustomFunctionName()
    {
        var source = @"
using HPD.Agent;
using System;

namespace TestToolHarnesses
{
    public partial class WeatherToolHarness
    {
        [AIFunction(Name = ""get_weather""), AIDescription(""Gets weather for a city"")]
        public string GetWeather(string city) => city;
    }
}
";

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.NotNull(generatedCode);
        Assert.Contains("FunctionNames: new string[] { \"get_weather\" }", generatedCode);
        Assert.Contains("Name = \"get_weather\"", generatedCode);
        Assert.Contains("JsonDocument.Parse", generatedCode);
        Assert.Contains("\\\"city\\\":{\\\"type\\\":\\\"string\\\"", generatedCode);
        Assert.DoesNotContain("CreateJsonSchema(\r\n        typeof(GetWeatherArgs)", generatedCode);
    }

    [Fact]
    public void GeneratedToolHarness_WithStaticCollapseInstructions_ContainsCorrectCode()
    {
        // Arrange
        var HARNESSource = @$"
using HPD.Agent;
using System;

namespace TestToolHarnesses
{{
    [Collapse(""Test static collapsed ToolHarness"",   FunctionResult = ""Static instructions here."")]
    public partial class StaticCollapsedTestToolHarness
    {{
        [AIFunction]
        public string HelloStatic() => ""Hello Static!"";
    }}
}}
";
        // Act
        var (generatedCode, diagnostics) = RunGenerator(HARNESSource);

        // Assert
        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.NotNull(generatedCode);
        Assert.Contains("Static instructions here.", generatedCode);
    }

    [Fact]
    public void GeneratedToolHarness_WithEnumParameter_ParsesStringEnumArguments()
    {
        var source = @"
using HPD.Agent;
using System;

namespace TestToolHarnesses
{
    public enum SearchMode
    {
        Files,
        Content
    }

    [Collapse(""Enum toolharness"", FunctionResult = ""ok"")]
    public partial class EnumToolHarness
    {
        [AIFunction]
        public string Search(string pattern, SearchMode mode = SearchMode.Files) => mode.ToString();
    }
}
";

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.NotNull(generatedCode);
        Assert.Contains("ArgumentBinder = BindSearchArguments", generatedCode);
        Assert.Contains("HPDGeneratedToolArgumentBinder.ValidateProperties(json, \"\", \"pattern\", \"mode\")", generatedCode);
        Assert.Contains("GetBoundArguments<EnumToolHarness_SearchArgs>()", generatedCode);
        Assert.Contains("\"Files\" => global::TestToolHarnesses.SearchMode.Files", generatedCode);
        Assert.Contains("\\\"enum\\\":[\\\"Files\\\",\\\"Content\\\"]", generatedCode);
        Assert.DoesNotContain("HPDToolArgumentBinder.BindOptional", generatedCode);
    }

    [Fact]
    public void GeneratedToolHarness_WithUnion_CompilesStrictDirectBinder()
    {
        var source = """
            using System.Text.Json.Serialization;
            using HPD.Agent;

            namespace GeneratedContracts
            {
                [JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
                [JsonDerivedType(typeof(LaunchRequest), "launch")]
                [JsonDerivedType(typeof(ContinueRequest), "continue")]
                public abstract record OperationRequest;
                public sealed record LaunchRequest(string Target) : OperationRequest;
                public sealed record ContinueRequest(string DebugTreeId, int? ThreadId = null) : OperationRequest;

                [Collapse("Union", FunctionResult = "ok")]
                public partial class UnionToolHarness
                {
                    [AIFunction]
                    public string Execute(OperationRequest request) => request.GetType().Name;
                }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.False(string.IsNullOrEmpty(generatedCode), string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString())));
        Assert.Contains("unknown_union_discriminator", generatedCode);
        Assert.Contains("var discriminatorValue", generatedCode);
        Assert.Contains("new string[] { \"launch\", \"continue\" }", generatedCode);
        Assert.Contains("\"launch\" => BindContract_Execute_request_case_launch", generatedCode);
        Assert.Contains("GetBoundArguments<UnionToolHarness_ExecuteArgs>()", generatedCode);
        Assert.DoesNotContain("JsonSerializer.Deserialize", generatedCode);
    }

    [Fact]
    public void GeneratedToolHarness_ActionUnion_ComposesBranchPolicyBeforeFactory()
    {
        var source = """
            using System.Text.Json.Serialization;
            using HPD.Agent;
            namespace GeneratedContracts
            {
                [JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
                [JsonDerivedType(typeof(Read), "read")]
                [JsonDerivedType(typeof(Run), "run")]
                public abstract record Request;
                [AIFunctionAction("read", Replay = ActionReplayPolicy.Idempotent)]
                public sealed record Read(string Id) : Request;
                [AIFunctionAction("run", InvocationModePolicy = AIFunctionActionInvocationModePolicy.ModelChoice,
                    InvocationModeHandling = AIFunctionActionInvocationModeHandling.ToolBody)]
                public sealed record Run(string Id) : Request;
                [Collapse("Action", FunctionResult = "ok")]
                public partial class Harness
                {
                    [AIFunction(Replay = ReplayPolicy.Idempotent)]
                    public string Execute(Request request) => "ok";
                }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains("VerifiedAIFunctionActionComposition", generatedCode);
        Assert.DoesNotContain("OperationContractSchemaComposed", generatedCode);
        Assert.Contains("AIFunctionOperationContract", generatedCode);
        Assert.DoesNotContain("\\\"invocationMode\\\"", generatedCode);
        Assert.Contains("Replay = global::ReplayPolicy.Idempotent", generatedCode);
    }

    [Fact]
    public void GeneratedToolHarness_ReadOnly_IsEmittedForFunctionAndActions()
    {
        var source = """
            using System.Text.Json.Serialization;
            using HPD.Agent;
            namespace GeneratedContracts
            {
                [JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
                [JsonDerivedType(typeof(Read), "read")]
                [JsonDerivedType(typeof(Write), "write")]
                [JsonDerivedType(typeof(Inherit), "inherit")]
                public abstract record Request;
                [AIFunctionAction("read", ReadOnly = ActionReadOnly.ReadOnly)]
                public sealed record Read(string Id) : Request;
                [AIFunctionAction("write", ReadOnly = ActionReadOnly.ChangesState)]
                public sealed record Write(string Id) : Request;
                [AIFunctionAction("inherit")]
                public sealed record Inherit(string Id) : Request;
                [Collapse("Action", FunctionResult = "ok")]
                public partial class Harness
                {
                    [AIFunction(ReadOnly = true)]
                    public string Execute(Request request) => "ok";
                    [AIFunction]
                    public string Plain(string id) => id;
                }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains("[\"read\"] = new global::HPD.Agent.AIFunctionActionPolicy", generatedCode);
        Assert.Matches(@"\[""read""\][^\n]*ReadOnly = true", generatedCode);
        Assert.Matches(@"\[""write""\][^\n]*ReadOnly = false", generatedCode);
        Assert.Matches(@"\[""inherit""\][^\n]*ReadOnly = true", generatedCode);
        Assert.Equal(1, CountOccurrences(generatedCode!, "                ReadOnly = true,"));
    }

    [Fact]
    public void GeneratedToolHarness_ActionMismatch_ReportsDiagnostic()
    {
        var source = """
            using System.Text.Json.Serialization;
            using HPD.Agent;
            namespace GeneratedContracts
            {
                [JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
                [JsonDerivedType(typeof(Read), "read")]
                public abstract record Request;
                [AIFunctionAction("wrong")]
                public sealed record Read(string Id) : Request;
                [Collapse("Action", FunctionResult = "ok")]
                public partial class Harness
                {
                    [AIFunction]
                    public string Execute(Request request) => "ok";
                }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPD070");
    }

    [Fact]
    public void GeneratedToolHarness_InvalidActionEnum_ReportsDiagnostic()
    {
        var source = """
            using System.Text.Json.Serialization;
            using HPD.Agent;
            namespace GeneratedContracts
            {
                [JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
                [JsonDerivedType(typeof(Read), "read")]
                public abstract record Request;
                [AIFunctionAction("read", InvocationModePolicy = (AIFunctionActionInvocationModePolicy)99)]
                public sealed record Read(string Id) : Request;
                [Collapse("Action", FunctionResult = "ok")]
                public partial class Harness
                {
                    [AIFunction] public string Execute(Request request) => "ok";
                }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPD070");
    }

    [Fact]
    public void GeneratedToolHarness_ActionAnnotationOutsideUnion_ReportsDiagnostic()
    {
        var source = """
            using HPD.Agent;
            namespace GeneratedContracts
            {
                [AIFunctionAction("read")]
                public sealed record Request(string Id);
                [Collapse("Action", FunctionResult = "ok")]
                public partial class Harness
                {
                    [AIFunction] public string Execute(Request request) => "ok";
                }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPD070");
    }

    [Fact]
    public void GeneratedToolHarness_UndeclaredDerivedAction_ReportsDiagnostic()
    {
        var source = """
            using System.Text.Json.Serialization;
            using HPD.Agent;
            namespace GeneratedContracts
            {
                [JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
                [JsonDerivedType(typeof(Read), "read")]
                public abstract record Request;
                [AIFunctionAction("read")]
                public sealed record Read(string Id) : Request;
                [AIFunctionAction("hidden")]
                public sealed record Hidden(string Id) : Request;
                [Collapse("Action", FunctionResult = "ok")]
                public partial class Harness
                {
                    [AIFunction] public string Execute(Request request) => "ok";
                }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPD070");
    }

    // ── T047 ─────────────────────────────────────────────────────────────────
    // Config constructors become generated execution-owned descriptors.
    [Fact]
    public void SourceGen_ToolHarnessPlainConfigConstructor_IsRejected()
    {
        var source = @"
using HPD.Agent;
using System;

namespace Ns
{
    public class ToolHarnessConfig
    {
        public string? Model { get; set; }
    }

    public partial class ConfiguredToolHarness
    {
        public ConfiguredToolHarness(ToolHarnessConfig config) { }

        [AIFunction]
        public string Ping() => ""pong"";
    }
}
";
        var (generatedCode, diagnostics) = RunGenerator(source);

        var diagnostic = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "HPDHIN011");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("IConfig<T>", diagnostic.GetMessage());
        Assert.NotNull(generatedCode);
        Assert.DoesNotContain("CreateFromConfig", generatedCode);
    }

    [Fact]
    public void SourceGen_ToolHarnessWithoutPublicConstructor_EmitsHPDHIN009()
    {
        var (_, diagnostics) = RunGenerator("""
            using HPD.Agent;
            public sealed class NoPublicConstructorHarness
            {
                private NoPublicConstructorHarness() { }
                [AIFunction] public string Ping() => "pong";
            }
            """);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPDHIN009");
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "HPDACT001");
    }

    [Fact]
    public void SourceGen_ToolHarnessRequiredValueType_EmitsHPDHIN011OnParameter()
    {
        var (_, diagnostics) = RunGenerator("""
            using HPD.Agent;
            public sealed class PrimitiveDependencyHarness(int pageSize)
            {
                [AIFunction] public string Ping() => pageSize.ToString();
            }
            """);

        var diagnostic = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "HPDHIN011");
        Assert.Contains("pageSize", diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan));
        Assert.Contains("'pageSize'", diagnostic.GetMessage());
    }

    [Fact]
    public void SourceGen_ToolHarnessByRefParameters_EmitHPDHIN011()
    {
        var (_, diagnostics) = RunGenerator("""
            using HPD.Agent;
            public sealed class RefDependencyHarness
            {
                public RefDependencyHarness(ref string input, in int count, out string output)
                {
                    output = "";
                }
                [AIFunction] public string Ping() => "pong";
            }
            """);

        Assert.Equal(3, diagnostics.Count(diagnostic => diagnostic.Id == "HPDHIN011"));
    }

    [Fact]
    public void SourceGen_InvalidDependencyDefault_EmitsHPDHIN012()
    {
        var (_, diagnostics) = RunGenerator("""
            using HPD.Agent;
            public interface ISearchClient { }
            public abstract class AbstractSearchClient : ISearchClient { }
            [ToolHarnessDependency(typeof(ISearchClient), typeof(AbstractSearchClient))]
            public sealed class InvalidDefaultHarness(ISearchClient client)
            {
                [AIFunction] public string Ping() => "pong";
            }
            """);

        var diagnostic = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "HPDHIN012");
        Assert.Contains("must be concrete", diagnostic.GetMessage());
    }

    [Fact]
    public void SourceGen_DuplicateDependencyDefault_EmitsHPDHIN013WithFirstDeclaration()
    {
        var (_, diagnostics) = RunGenerator("""
            using HPD.Agent;
            public interface ISearchClient { }
            public sealed class FirstSearchClient : ISearchClient { }
            public sealed class SecondSearchClient : ISearchClient { }
            [ToolHarnessDependency(typeof(ISearchClient), typeof(FirstSearchClient))]
            public class BaseSearchHarness { }
            [ToolHarnessDependency(typeof(ISearchClient), typeof(SecondSearchClient))]
            public sealed class DerivedSearchHarness : BaseSearchHarness
            {
                [AIFunction] public string Ping() => "pong";
            }
            """);

        var diagnostic = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "HPDHIN013");
        Assert.Single(diagnostic.AdditionalLocations);
        Assert.Contains("BaseSearchHarness", diagnostic.GetMessage());
    }

    [Fact]
    public void SourceGen_ToolHarnessEmitsOnlyTheCommonActivationContract()
    {
        var (generatedCode, diagnostics) = RunGenerator("""
            using HPD.Agent;
            public sealed class SingleActivationHarness(string? name = null)
            {
                [AIFunction] public string Ping() => name ?? "pong";
            }
            """);

        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("Activate: context => new global::SingleActivationHarness(", generatedCode);
        Assert.Contains("context.GetOptionalService<", generatedCode);
        Assert.Contains("() ?? default", generatedCode);
        Assert.DoesNotContain("CreateInstance:", generatedCode);
        Assert.DoesNotContain("CreateWithSecrets:", generatedCode);
        Assert.DoesNotContain("CreateFromConfig:", generatedCode);
        Assert.DoesNotContain("ConfigType:", generatedCode);
    }

    [Fact]
    public void SourceGen_ToolHarnessMetadataFactory_UsesJsonTypeInfoLookup()
    {
        var source = @"
using HPD.Agent;
using System;
using System.Collections.Generic;

namespace Ns
{
    public class SearchMetadata : IToolMetadata
    {
        public string? Tenant { get; set; }

        public T? GetProperty<T>(string propertyName, T? defaultValue = default) => defaultValue;

        public bool HasProperty(string propertyName) => propertyName == nameof(Tenant);

        public IEnumerable<string> GetPropertyNames() => new[] { nameof(Tenant) };
    }

    public partial class MetadataToolHarness
    {
        [AIFunction<SearchMetadata>]
        public string Search(string query) => query;
    }
}
";
        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.NotNull(generatedCode);
        AssertDoesNotContainGenericRawTextDeserialize(generatedCode, "Ns.SearchMetadata", "SearchMetadata");
        Assert.Contains("JsonSerializer.Deserialize(json, GetJsonTypeInfo<Ns.SearchMetadata>())", StripGlobalQualifiers(generatedCode));
        Assert.Contains(
            "JsonSerializer.SerializeToElement((Ns.SearchMetadata)metadata, GetJsonTypeInfo<Ns.SearchMetadata>())",
            StripGlobalQualifiers(generatedCode));
        Assert.Contains("No JSON metadata is registered for tool metadata type", generatedCode);
        Assert.Contains("typeof(T).FullName", generatedCode);
    }

    [Fact]
    public void SourceGen_EmitsExecutionOwnedDescriptor_ForParameterlessCtorMiddleware()
    {
        var source = @"
using HPD.Agent;
using HPD.Agent.Middleware;
using System;

namespace Ns
{
    public class ParamlessMiddleware : IToolHarnessMiddleware
    {
        public ParamlessMiddleware() { }
    }

    [Collapse(""Paramless toolharness"", FunctionResult = ""ok"",
        Middlewares = [typeof(ParamlessMiddleware)])]
    public partial class ParamlessToolHarness
    {
        [AIFunction]
        public string Ping() => ""pong"";
    }
}
";
        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.NotNull(generatedCode);
        Assert.Contains("Middleware: new global::HPD.Agent.ToolHarnessMiddlewareDescriptor[]", generatedCode);
        Assert.Contains("ToolHarnessMiddlewareActivation.ExecutionOwned", generatedCode);
        Assert.Contains("ParamlessMiddleware()", generatedCode);
    }

    // ── T049 ─────────────────────────────────────────────────────────────────
    // HPDAG0204: middleware with only a multi-parameter constructor (neither
    // parameterless nor single-config-param) must produce an error diagnostic.
    [Fact]
    public void SourceGen_Emits_HPDAG0204_WhenMiddlewareHasNeitherParamlessNorConfigCtor()
    {
        var source = @"
using HPD.Agent;
using HPD.Agent.Middleware;
using System;

namespace Ns
{
    public class MultiParamMiddleware : IToolHarnessMiddleware
    {
        public MultiParamMiddleware(string a, int b) { }
    }

    [Collapse(""MultiParam toolharness"", FunctionResult = ""ok"",
        Middlewares = [typeof(MultiParamMiddleware)])]
    public partial class MultiParamToolHarness
    {
        [AIFunction]
        public string Ping() => ""pong"";
    }
}
";
        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Contains(diagnostics, d => d.Id == "HPDAG0204" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void SourceGen_Emits_HPDAG0211_ForAmbiguousExecutionActivationShapes()
    {
        var source = @"
using HPD.Agent;
using HPD.Agent.Middleware;
namespace Ns
{
    public sealed record SampleOptions { }
    [Middleware(""ambiguous"")]
    public sealed class AmbiguousMiddleware : IToolHarnessMiddleware
    {
        public AmbiguousMiddleware() { }
        public AmbiguousMiddleware(IConfig<SampleOptions> config) { }
    }
    [Collapse(""Ambiguous"", Middlewares = [typeof(AmbiguousMiddleware)])]
    public partial class Harness { [AIFunction] public string Ping() => ""pong""; }
}
";
        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPDAG0211");
    }

    [Fact]
    public void SourceGen_ServicesOwnershipSuppressesConstructorActivationAndUsesExactChildScope()
    {
        var source = @"
using HPD.Agent;
using HPD.Agent.Middleware;
namespace Ns
{
    [ToolHarnessMiddlewareLifetime(ToolHarnessMiddlewareOwnership.Services)]
    public sealed class ServicesMiddleware : IToolHarnessMiddleware
    {
        public ServicesMiddleware() { }
    }
    [Collapse(""Services"", Middlewares = [typeof(ServicesMiddleware)])]
    public partial class Harness { [AIFunction] public string Ping() => ""pong""; }
}
";
        var (generatedCode, diagnostics) = RunGenerator(source);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains(
            "ToolHarnessMiddlewareActivation.ServicesOwned(context.GetRequiredService<global::Ns.ServicesMiddleware>())",
            generatedCode);
        Assert.DoesNotContain("new global::Ns.ServicesMiddleware()", generatedCode);
    }

    [Fact]
    public void SourceGen_PreservesMiddlewareDeclarationOrder()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public sealed class First : IToolHarnessMiddleware { }
                public sealed class Second : IToolHarnessMiddleware { }
                public sealed class Third : IToolHarnessMiddleware { }
                [Collapse("Ordered", Middlewares = [typeof(Second), typeof(First), typeof(Third)])]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var second = generatedCode!.IndexOf("MiddlewareType = typeof(global::Ns.Second)", StringComparison.Ordinal);
        var first = generatedCode.IndexOf("MiddlewareType = typeof(global::Ns.First)", StringComparison.Ordinal);
        var third = generatedCode.IndexOf("MiddlewareType = typeof(global::Ns.Third)", StringComparison.Ordinal);
        Assert.True(second >= 0 && second < first && first < third);
    }

    [Fact]
    public void SourceGen_EmitsEagerMiddlewareWithoutCollapse()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public sealed class Eager : IToolHarnessMiddleware { }
                [ToolHarnessMiddleware(typeof(Eager))]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains("EagerMiddleware = new global::HPD.Agent.ToolHarnessMiddlewareDescriptor[]", generatedCode);
        Assert.Contains("MiddlewareType = typeof(global::Ns.Eager)", generatedCode);
        Assert.Contains("Middleware: null", generatedCode);
    }

    [Fact]
    public void SourceGen_AllowsDescriptionCollapseWithEagerMiddleware()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public sealed class Eager : IToolHarnessMiddleware { }
                [Collapse("Operations")]
                [ToolHarnessMiddleware(typeof(Eager))]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains("HasDescription: true", generatedCode);
        Assert.Contains("EagerMiddleware = new global::HPD.Agent.ToolHarnessMiddlewareDescriptor[]", generatedCode);
        Assert.Contains("Middleware: null", generatedCode);
    }

    [Fact]
    public void SourceGen_AllowsMixedMiddlewarePolicies()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public sealed class Deferred : IToolHarnessMiddleware { }
                public sealed class Eager : IToolHarnessMiddleware { }
                [Collapse("Operations", Middlewares = [typeof(Deferred)])]
                [ToolHarnessMiddleware(typeof(Eager))]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains("Middleware: new global::HPD.Agent.ToolHarnessMiddlewareDescriptor[]", generatedCode);
        Assert.Contains("EagerMiddleware = new global::HPD.Agent.ToolHarnessMiddlewareDescriptor[]", generatedCode);
        Assert.Contains("typeof(global::Ns.Deferred)", generatedCode);
        Assert.Contains("typeof(global::Ns.Eager)", generatedCode);
    }

    [Fact]
    public void SourceGen_ComposesEagerMiddlewareBaseFirst()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public sealed class BaseMiddleware : IToolHarnessMiddleware { }
                public sealed class DerivedMiddleware : IToolHarnessMiddleware { }
                [ToolHarnessMiddleware(typeof(BaseMiddleware))]
                public class BaseHarness { }
                [ToolHarnessMiddleware(typeof(DerivedMiddleware))]
                public sealed class DerivedHarness : BaseHarness
                {
                    [AIFunction] public string Ping() => "pong";
                }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var baseIndex = generatedCode!.IndexOf("typeof(global::Ns.BaseMiddleware)", StringComparison.Ordinal);
        var derivedIndex = generatedCode.IndexOf("typeof(global::Ns.DerivedMiddleware)", StringComparison.Ordinal);
        Assert.True(baseIndex >= 0 && baseIndex < derivedIndex);
    }

    [Fact]
    public void SourceGen_AllowsMiddlewarePoliciesAcrossInheritance()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public sealed class Deferred : IToolHarnessMiddleware { }
                public sealed class Eager : IToolHarnessMiddleware { }
                [Collapse("Base", Middlewares = [typeof(Deferred)])]
                public class BaseHarness { }
                [ToolHarnessMiddleware(typeof(Eager))]
                public sealed class DerivedHarness : BaseHarness
                {
                    [AIFunction] public string Ping() => "pong";
                }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains("typeof(global::Ns.Deferred)", generatedCode);
        Assert.Contains("typeof(global::Ns.Eager)", generatedCode);
    }

    [Fact]
    public void SourceGen_RejectsSameMiddlewareTypeWithTwoPolicies()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public sealed class Shared : IToolHarnessMiddleware { }
                [Collapse("Operations", Middlewares = [typeof(Shared)])]
                [ToolHarnessMiddleware(typeof(Shared))]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPDAG0214");
    }

    [Fact]
    public void SourceGen_RejectsEmptyEagerDeclaration()
    {
        var source = """
            using HPD.Agent;
            namespace Ns
            {
                [ToolHarnessMiddleware()]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPDAG0213");
    }

    [Fact]
    public void SourceGen_DoesNotInferServicesOwnershipFromDisposalOrConstructorShape()
    {
        var source = """
            using System;
            using System.Threading.Tasks;
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public sealed class DisposableMiddleware : IToolHarnessMiddleware, IDisposable, IAsyncDisposable
                {
                    public void Dispose() { }
                    public ValueTask DisposeAsync() => default;
                }
                [Collapse("Owned", Middlewares = [typeof(DisposableMiddleware)])]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains("ToolHarnessMiddlewareActivation.ExecutionOwned(new global::Ns.DisposableMiddleware())", generatedCode);
        Assert.DoesNotContain("ToolHarnessMiddlewareActivation.ServicesOwned", generatedCode);
    }

    [Fact]
    public void SourceGen_DoesNotInferServicesOwnershipFromDiRegistrationPresence()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            using Microsoft.Extensions.DependencyInjection;
            namespace Ns
            {
                public sealed class Candidate : IToolHarnessMiddleware { }
                public static class Registration
                {
                    public static void Add(IServiceCollection services) => services.AddScoped<Candidate>();
                }
                [Collapse("DI", Middlewares = [typeof(Candidate)])]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (generatedCode, diagnostics) = RunGenerator(source);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains(
            "ToolHarnessMiddlewareActivation.ExecutionOwned(new global::Ns.Candidate())",
            generatedCode);
        Assert.DoesNotContain("ToolHarnessMiddlewareActivation.ServicesOwned", generatedCode);
    }

    [Theory]
    [InlineData("public sealed class Candidate { }", "Outer.Candidate", "HPDAG0203")]
    [InlineData("public abstract class Candidate : IToolHarnessMiddleware { }", "Outer.Candidate", "HPDAG0206")]
    [InlineData("public sealed class Candidate<T> : IToolHarnessMiddleware { }", "Outer.Candidate<int>", "HPDAG0206")]
    [InlineData("private sealed class Candidate : IToolHarnessMiddleware { }", "Outer.Candidate", "HPDAG0206")]
    public void SourceGen_RejectsInvalidMiddlewareContracts(
        string declaration,
        string typeExpression,
        string diagnosticId)
    {
        var source = $$"""
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public static class Outer
                {
                    {{declaration}}
                }
                [Collapse("Invalid", Middlewares = [typeof({{typeExpression}})])]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == diagnosticId && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void SourceGen_Emits_HPDAG0205_ForDuplicateMiddleware()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public sealed class Candidate : IToolHarnessMiddleware { }
                [Collapse("Duplicate", Middlewares = [typeof(Candidate), typeof(Candidate)])]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPDAG0205");
    }

    [Fact]
    public void SourceGen_Emits_HPDAG0207_ForInvalidOwnershipMetadata()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                [ToolHarnessMiddlewareLifetime((ToolHarnessMiddlewareOwnership)99)]
                public sealed class Candidate : IToolHarnessMiddleware { }
                [Collapse("Lifetime", Middlewares = [typeof(Candidate)])]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPDAG0207");
    }

    [Fact]
    public void SourceGen_ConflictingOwnershipAttributes_FailCompilation()
    {
        var source = """
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                [ToolHarnessMiddlewareLifetime(ToolHarnessMiddlewareOwnership.Execution)]
                [ToolHarnessMiddlewareLifetime(ToolHarnessMiddlewareOwnership.Services)]
                public sealed class Candidate : IToolHarnessMiddleware { }
                [Collapse("Conflicting lifetime", Middlewares = [typeof(Candidate)])]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (_, diagnostics) = RunGenerator(source, includeCompilationDiagnostics: true);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "CS0579");
    }

    [Fact]
    public void SourceGen_Emits_HPDAG0208_ForAbstractAgentResourceImplementation()
    {
        var source = """
            using System.Text.Json.Serialization;
            using HPD.Agent;
            using HPD.Agent.Middleware;
            namespace Ns
            {
                public abstract class ResourceImplementation { }
                [ToolHarnessAgentResource(typeof(ResourceImplementation))]
                public interface IResource { }
                public sealed record CandidateOptions { }
                [Middleware("candidate")]
                public sealed class Candidate : IToolHarnessMiddleware
                {
                    public Candidate(IResource resource, string workspace, IConfig<CandidateOptions> config) { }
                }
                [Collapse("Resource", Middlewares = [typeof(Candidate)])]
                public partial class Harness { [AIFunction] public string Ping() => "pong"; }
            }
            """;

        var (_, diagnostics) = RunGenerator(source);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "HPDAG0208");
    }

    private static string StripGlobalQualifiers(string? generatedCode)
    {
        return generatedCode?.Replace("global::", "") ?? "";
    }

    private static void AssertDoesNotContainGenericRawTextDeserialize(string? generatedCode, params string[] typeNames)
    {
        var normalizedCode = StripGlobalQualifiers(generatedCode);

        foreach (var typeName in typeNames)
        {
            Assert.DoesNotContain($"JsonSerializer.Deserialize<{typeName}>(json.GetRawText())", normalizedCode);
        }
    }

    /// <summary>A parameter's description can hold quotes, as an example in JSON does, and two functions can take the same type that holds itself.</summary>
    [Fact]
    public void Two_functions_with_one_recursive_type_and_quotes_in_a_description_compile()
    {
        const string source = """
            using System.ComponentModel;
            using HPD.Agent;

            namespace Things;

            [AIRecursiveContract(MaxDepth = 3)]
            public sealed record Thing
            {
                public string? Name { get; init; }
                public Thing? In { get; init; }
            }

            public sealed class ThingTools
            {
                [AIFunction]
                [Description("Presses.")]
                public string Press([Description("E.g. {\"name\": \"Pay\"}, or a \\ path.")] Thing thing) => "";

                [AIFunction]
                [Description("Reads.")]
                public string Read([Description("What to read.")] Thing? thing = null) => "";
            }
            """;
        var (generated, diagnostics) = RunGenerator(source, includeCompilationDiagnostics: true);
        Assert.NotNull(generated);
        Assert.Empty(diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error));
    }
}
