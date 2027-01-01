using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using HPD.ML.NeuralNetworks.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>Builds code as a user's project would: C# 14, the generator, the analyzers, and all warnings.</summary>
internal sealed class Build
{
    private const string Usings = "global using System; global using System.Collections.Generic; global using System.Linq; global using HPD.ML.NeuralNetworks; global using static HPD.ML.NeuralNetworks.Tensor;";
    private static readonly CSharpParseOptions Language = new(LanguageVersion.CSharp14);
    private static readonly MetadataReference[] Platform = [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Where(p => !Path.GetFileName(p).StartsWith("Microsoft.CodeAnalysis") && !Path.GetFileName(p).StartsWith("xunit")).Select(p => MetadataReference.CreateFromFile(p))];
    private static int _count;

    public CSharpCompilation Compilation { get; }
    public Diagnostic[] Messages { get; }
    public string Generated { get; }
    private readonly Build[] _references;
    private Assembly? _loaded;

    private Build(CSharpCompilation compilation, Diagnostic[] messages, string generated, Build[] references)
        => (Compilation, Messages, Generated, _references) = (compilation, messages, generated, references);

    public static CSharpCompilation Compile(string name, IEnumerable<string> files, string usings = Usings, params MetadataReference[] references)
        => CSharpCompilation.Create(name, [.. files.Prepend(usings).Select((f, i) => CSharpSyntaxTree.ParseText(f, Language, $"/src/File{i}.cs"))],
            [.. Platform, .. references], new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    public static GeneratorDriver Driver(bool track = false) => CSharpGeneratorDriver.Create([new ModuleGenerator().AsSourceGenerator(), new OperationGenerator().AsSourceGenerator()], parseOptions: Language,
        driverOptions: new(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: track));

    public static Build Of(params string[] files) => Named($"Test{Interlocked.Increment(ref _count)}", files);

    public static Build Named(string name, string[] files, params Build[] references)
    {
        var compilation = Compile(name, files, references: [.. references.Select(r => MetadataReference.CreateFromImage(r.Emit()))]);
        var driver = Driver().RunGeneratorsAndUpdateCompilation(compilation, out var output, out var problems);
        Assert.All(driver.GetRunResult().Results, result => Assert.Null(result.Exception));
        var found = output.WithAnalyzers([new LostLayerAnalyzer(), new ChangedVariableAnalyzer(), new ScopeAnalyzer()]).GetAllDiagnosticsAsync().Result;
        Assert.DoesNotContain(found, d => d.Id == "AD0001"); // An analyzer that threw.
        return new((CSharpCompilation)output, [.. problems.Concat(found).Where(d => d.Severity >= DiagnosticSeverity.Warning).OrderBy(d => d.Location.SourceSpan.Start)],
            string.Join("\n", driver.GetRunResult().GeneratedTrees), references);
    }

    /// <summary>Code that must build without any message.</summary>
    public static Build Good(params string[] files) { var build = Of(files); Assert.Empty(build.Messages); return build; }

    /// <summary>Code with one mistake, which stands between [| and |]. Nothing else may be reported.</summary>
    /// <returns>The text that a user reads.</returns>
    public static string Bad(string id, params string[] files)
    {
        var spans = files.SelectMany((f, i) => Regex.Matches(f, @"\[\|(.*?)\|\]").Select(m => (File: $"/src/File{i + 1}.cs", m.Index, Text: m.Groups[1].Value))).ToArray();
        var message = Assert.Single(Of([.. files.Select(f => f.Replace("[|", "").Replace("|]", ""))]).Messages);
        var (file, start, text) = Assert.Single(spans);
        Assert.Equal((id, file, start, text.Length), (message.Id, message.Location.GetLineSpan().Path, message.Location.SourceSpan.Start, message.Location.SourceSpan.Length));
        return message.GetMessage();
    }

    public byte[] Emit()
    {
        using var stream = new MemoryStream();
        var result = Compilation.Emit(stream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return stream.ToArray();
    }

    public Assembly Load()
    {
        if (_loaded is not null) return _loaded;
        foreach (var reference in _references) reference.Load();
        return _loaded = AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(Emit()));
    }

    public Module Create(string type, params object?[] settings) => (Module)Activator.CreateInstance(Load().GetType(type, throwOnError: true)!, settings)!;

    /// <summary>Builds networks in the namespace 'place', with code that trains 'create' in a pipeline and saves the model.</summary>
    public static Build Trainable(string place, string classes, string create) => Good($$"""
        using HPD.ML.Abstractions;
        using HPD.ML.Core;
        using HPD.ML.Serialization.Zip;
        namespace {{place}}
        {
            {{classes}}
            public static class Shop
            {
                static readonly IDataHandle data = InMemoryDataHandle.FromColumns(
                    ("Features", Enumerable.Range(0, 16).Select(i => new[] { i / 16f, i % 3 }).ToArray()), ("Price", Enumerable.Range(0, 16).Select(i => i / 4f).ToArray()));
                public static float[] Train(string path)
                {
                    var model = ILearner.NeuralNetwork("Price", () => {{create}}, options: new() { Epochs = 3 }).Fit(data);
                    model.Save(path);
                    return Scores(model);
                }
                public static float[] Load(string path) => Scores(IModel.Load(path));
                static float[] Scores(IModel model)
                {
                    using var rows = model.Transform.Apply(data).GetCursor(["Score"]);
                    var scores = new List<float>();
                    while (rows.MoveNext()) scores.Add(rows.Current.GetValue<float>("Score"));
                    return [.. scores];
                }
            }
        }
        """);

    /// <summary>Calls Train or Load of a trainable build.</summary>
    public float[] Shop(string method, string place, string path)
        => (float[])Load().GetType($"{place}.Shop", throwOnError: true)!.GetMethod(method)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [path], null)!;

    /// <summary>Trains, saves and loads, and checks that the loaded model predicts the same.</summary>
    public static void TrainsSavesAndLoads(string classes, string create)
    {
        string place = $"Trained{Interlocked.Increment(ref _count)}", path = Path.GetTempFileName();
        try
        {
            var build = Trainable(place, classes, create);
            float[] trained = build.Shop("Train", place, path);
            Assert.True(trained.Distinct().Count() > 1, "A network that always gives the same answer proves nothing.");
            Assert.Equal(trained, build.Shop("Load", place, path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>What the library sees of a network. It uses these internals to save and load.</summary>
internal static class Inside
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;

    public static string[] Parts(this Module network)
    {
        var parts = (ModuleParts)Activator.CreateInstance(typeof(ModuleParts), nonPublic: true)!;
        network.Describe(parts);
        return [.. ((IEnumerable<(string Name, Stored Stored)>)typeof(ModuleParts).GetProperty("Found", Hidden)!.GetValue(parts)!).Select(p => p.Name)];
    }

    /// <summary>Writes the settings, and creates the network again from its name, as a second program does.</summary>
    public static Module Again(this Module network)
    {
        var settings = new MemoryStream();
        using var writer = new BinaryWriter(settings);
        network.WriteOptions(writer);
        settings.Position = 0;
        // Not through the registration, because many tests here have a class of the same name. ProjectTests covers that part.
        var again = (Module)network.GetType().GetMethod("__Create", Hidden)!.Invoke(null, [new BinaryReader(settings)])!;
        Assert.Equal(settings.Length, settings.Position);
        return again;
    }

    /// <summary>What generated code has registered in this program.</summary>
    public static IReadOnlyDictionary<string, Func<BinaryReader, Module>> Registered { get; }
        = (IReadOnlyDictionary<string, Func<BinaryReader, Module>>)typeof(ModuleTypes).GetField("Types", Hidden)!.GetValue(null)!;

    /// <summary>So that a later version of the same class can take its place.</summary>
    public static void Forget(string network) => ((IDictionary<string, Func<BinaryReader, Module>>)Registered).Remove(network);
}
