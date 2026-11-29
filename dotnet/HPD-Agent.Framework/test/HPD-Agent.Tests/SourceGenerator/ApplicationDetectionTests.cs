using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using HPD.Agent.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace HPD.Agent.Tests.SourceGenerator;

/// <summary>
/// Only an application publishes an event or input composition. The Native AOT targets give every library a default
/// <c>NativeLib</c>, so it must not make a library an application; a native library host says so with
/// <c>HpdAgentApplication</c>.
/// </summary>
public sealed class ApplicationDetectionTests
{
    public static TheoryData<string> Generators => new() { "events", "inputs" };

    [Theory]
    [MemberData(nameof(Generators))]
    public void Library_WithTheAotDefaultNativeLib_PublishesNoApplication(string generator)
    {
        var generated = Run(generator, OutputKind.DynamicallyLinkedLibrary, ("NativeLib", "Shared"));

        Assert.DoesNotContain(generated, source => source.Contains("RegisterApplication", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void Library_ThatSaysItIsAnApplication_PublishesOne(string generator)
    {
        var generated = Run(
            generator,
            OutputKind.DynamicallyLinkedLibrary,
            ("NativeLib", "Shared"),
            ("HpdAgentApplication", "true"));

        Assert.Contains(generated, source => source.Contains("RegisterApplication", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Generators))]
    public void Executable_PublishesAnApplication(string generator)
    {
        var generated = Run(generator, OutputKind.ConsoleApplication);

        Assert.Contains(generated, source => source.Contains("RegisterApplication", StringComparison.Ordinal));
    }

    private static IReadOnlyList<string> Run(
        string generator,
        OutputKind outputKind,
        params (string Name, string Value)[] properties)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
            .Select(static assembly => MetadataReference.CreateFromFile(assembly.Location))
            .ToImmutableArray<MetadataReference>();
        var compilation = CSharpCompilation.Create(
            "ApplicationDetection",
            [CSharpSyntaxTree.ParseText(
                outputKind == OutputKind.ConsoleApplication ? "public static class Program { public static void Main() { } }" : "public static class Marker { }",
                parseOptions)],
            references,
            new CSharpCompilationOptions(outputKind));
        IIncrementalGenerator incremental = generator == "events"
            ? new CustomEventSourceGenerator()
            : new CustomInputSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [incremental.AsSourceGenerator()],
            parseOptions: parseOptions,
            optionsProvider: new GlobalOptionsProvider(properties.ToDictionary(
                static property => $"build_property.{property.Name}",
                static property => property.Value)));

        return driver.RunGenerators(compilation).GetRunResult().Results
            .SelectMany(static result => result.GeneratedSources)
            .Select(static source => source.SourceText.ToString())
            .ToArray();
    }

    private sealed class GlobalOptionsProvider(Dictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(values);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) =>
            values.TryGetValue(key, out value);
    }
}
