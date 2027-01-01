using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.DataSources.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace HPD.ML.DataSources.SourceGenerator.Tests;

public sealed class ColumnsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("columns").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly CSharpParseOptions Language = new(LanguageVersion.CSharp14, DocumentationMode.Diagnose);
    private static readonly MetadataReference[] Platform = [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Where(p => !Path.GetFileName(p).StartsWith("Microsoft.CodeAnalysis")).Select(p => MetadataReference.CreateFromFile(p))];

    private const string House = "[Columns(\"houses.csv\")] public static partial class House;";

    private void Save(string text, string name = "houses.csv", Encoding? encoding = null) => File.WriteAllText(Path.Combine(_folder, name), text, encoding ?? new UTF8Encoding(false));

    private static CSharpCompilation Compile(string code) => CSharpCompilation.Create("Test",
        [CSharpSyntaxTree.ParseText("using HPD.ML.Abstractions;\nusing HPD.ML.DataSources;\n" + code, Language, "/elsewhere/File.cs")], Platform,
        new(OutputKind.DynamicallyLinkedLibrary, specificDiagnosticOptions: [new("CS1591", ReportDiagnostic.Suppress)])); // the classes here have no comments

    private GeneratorDriver Driver() => CSharpGeneratorDriver.Create([new ColumnsGenerator().AsSourceGenerator()], parseOptions: Language, optionsProvider: new Options(_folder));

    private (Compilation Output, string[] Messages) Build(string code)
    {
        var driver = Driver().RunGeneratorsAndUpdateCompilation(Compile(code), out var output, out var problems);
        Assert.Null(driver.GetRunResult().Results.Single().Exception);
        return (output, [.. problems.Concat(output.GetDiagnostics()).Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => $"{d.Id}: {d.GetMessage()}")]);
    }

    /// <summary>The names that a class has, by building it and reading them.</summary>
    private static Dictionary<string, string> Names(Compilation output, string type)
    {
        using var image = new MemoryStream();
        var built = output.Emit(image);
        Assert.True(built.Success, string.Join("\n", built.Diagnostics));
        var found = Assembly.Load(image.ToArray()).GetType(type, throwOnError: true)!;
        if (found.ContainsGenericParameters)
            found = found.MakeGenericType([.. found.GetGenericArguments().Select(_ => typeof(object))]);
        var symbol = output.GetTypeByMetadataName(type)!;
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        return symbol.GetMembers().Where(m => m.IsStatic && m is (IPropertySymbol or IFieldSymbol) && !m.IsImplicitlyDeclared).ToDictionary(
            m => m.Name,
            m => (found.GetProperty(m.Name, any)?.GetValue(null) ?? found.GetField(m.Name, any)!.GetValue(null))!.ToString()!);
    }

    private Dictionary<string, string> Good(string code, string type = "House")
    {
        var (output, messages) = Build(code);
        Assert.Empty(messages);
        return Names(output, type);
    }

    private static string Text(params string[] pairs) => string.Join(", ", pairs);
    private static string Text(Dictionary<string, string> constants) => string.Join(", ", constants.Select(c => $"{c.Key}={c.Value}"));

    [Fact]
    public void EveryColumn_HasAName()
    {
        Save("Size,City,Price\n50,Paris,100\n");
        Assert.Equal(Text("Size=Size", "City=City", "Price=Price"), Text(Good(House + " class Use { static string Label = House.Price; }")));
    }

    [Fact]
    public void ATypo_DoesNotCompile()
    {
        Save("Size,City,Price\n50,Paris,100\n");
        Assert.Equal("CS0117: 'House' does not contain a definition for 'Prise'", Assert.Single(Build(House + " class Use { string label = House.Prise; }").Messages));
    }

    [Theory]
    [InlineData("House size (m²)", "House_size__m__")]
    [InlineData("2nd floor", "_2nd_floor")]
    [InlineData("class", "class")]
    [InlineData(" City", "City")]
    [InlineData("Größe", "Größe")]
    [InlineData("%", "_")]
    [InlineData("a\u200Bb", "ab")]
    [InlineData("a\\b<c>&\u2028d", "a_b_c___d")]
    [InlineData("ToString", "ToString")]
    public void OtherCharacters_BecomeUnderscores(string column, string name)
    {
        Save($"{column},Price\n");
        Assert.Equal($"{name}={column}, Price=Price", Text(Good(House)));
        // Written as people would.
        Good(House + $" class Use {{ static string Label = House.{(name == "class" ? "@class" : name)}; }}");
    }

    [Fact]
    public void AClass_CanBeAnywhere()
    {
        Save("Size,Price\n");
        const string mark = "[Columns(\"houses.csv\")]";
        Assert.Equal("Size=Size, Price=Price", Text(Good($"namespace My.@class; partial class Outer<T> where T : class {{ partial record struct Middle {{ {mark} internal partial record House; }} }}", "My.class.Outer`1+Middle+House")));
        Good($"{mark} partial class House<T> {{ }}", "House`1");
        // They differ only in case, and in where they are.
        Good($"{mark} partial class HOUSE; {mark} partial class House; namespace A {{ {mark} partial class House; }}");
    }

    [Fact]
    public void WhatTheClassHasAlready_IsLeftAlone()
    {
        Save("a b,a-b,Price\n");
        Assert.StartsWith("HPDDS005: The columns 'a b' and 'a-b' would all be called 'a_b' in C#", Assert.Single(Build(House).Messages));
        Assert.Equal("Features=Features, a_b=a b, dash=a-b, Price=Price", Text(Good("""
            [Columns("houses.csv")]
            public static partial class House
            {
                public const string Features = "Features", a_b = "a b", dash = "a-b";
            }
            """)));
    }

    [Fact]
    public void ColumnsWithoutAName_AreLeftOut_AsPandasWritesThem()
    {
        Save(",Size,Size\n0,1,2\n");
        Assert.Equal("Size=Size", Text(Good(House)));
    }

    [Fact]
    public void SeparatorAndQuote_CanBeOthers()
    {
        Save("Size;'Price; now'\n");
        Assert.Equal("Size=Size, Price__now=Price; now", Text(Good("[Columns(\"houses.csv\", Separator = ';', Quote = '\\'')] static partial class House;")));
        Assert.Contains("If these are several, say what is between them, as in [Columns(\"houses.csv\", Separator = ';')].", Assert.Single(Build(House).Messages));
        Save("Size\tPrice\n");
        Assert.Contains("Separator = '\\t'", Assert.Single(Build(House).Messages));
    }

    [Fact]
    public void Mistakes_SayWhatToDo()
    {
        void Says(string id, string part, string code = House)
        {
            string message = Assert.Single(Build(code).Messages);
            Assert.StartsWith(id + ": ", message);
            Assert.Contains(part, message);
        }
        Says("HPDDS002", "There is no file 'houses.csv'. The path starts at the folder of the project.");
        Save("");
        Says("HPDDS003", "'houses.csv': the file is empty.");
        Save("\nSize\n");
        Says("HPDDS003", "its first line is empty.");
        Save("Size,\"Price\n1,2\n");
        Says("HPDDS003", "a quote in its first line is never closed.");
        Save("Size,House\n");
        Says("HPDDS004", "a column 'House'");
        Says("HPDDS001", "Write 'partial class Home'", "[Columns(\"houses.csv\")] static class Home { }");
        Says("HPDDS001", "Write 'partial class Home'", "class Outer { [Columns(\"houses.csv\")] static partial class Home; }");
        Says("HPDDS001", "A 'file' class", "[Columns(\"houses.csv\")] file static partial class Home;");
    }

    [Fact]
    public void TheFile_IsLookedAtInEveryBuild_AndCanBeOpenElsewhere()
    {
        Save("Size\n");
        var driver = Driver().RunGenerators(Compile(House));
        Save("Size,Price\n");
        using var excel = new FileStream(Path.Combine(_folder, "houses.csv"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        driver.RunGeneratorsAndUpdateCompilation(Compile(House), out var output, out _);
        Assert.Equal("Size=Size, Price=Price", Text(Names(output, "House")));
    }

    [Fact]
    public void OnlyTheFirstLine_IsRead()
    {
        using (var file = File.Create(Path.Combine(_folder, "houses.csv")))
        {
            file.Write("Size,Price\n"u8);
            // Too long to be read into memory whole. Not longer: on Windows it takes that much room on the disk.
            file.SetLength(1L << 31);
        }
        Assert.Equal(2, Good(House).Count);
    }

    private const string Typed = """
        [Columns("houses.csv")]
        public static partial class House
        {
            public static partial ColumnName<float> Price { get; }
            public static partial ColumnName<string> City { get; }
        }
        """;

    [Fact]
    public void ADeclaredColumn_HasItsType_AndTheOthersHaveNone()
    {
        Save("Size,City,Price\n50,Paris,100\n");
        const string use = """
             class Use
            {
                static readonly Expr<bool> Cheap = House.Price < 100f & House.City.Is("Paris") & House.City.Is(House.City);
                static readonly Expr<float> Half = House.Price / 2f;
                static readonly string[] Wanted = [House.Size, House.City, House.Price];
                static ColumnName<float> Typed = House.Price;
                static ColumnName Untyped = House.Size;
            }
            """;

        Assert.Equal("Price=Price, City=City, Size=Size", Text(Good(Typed + use)));
        Assert.Contains("CS0019", Assert.Single(Build(Typed + " class Use { object x = House.City < 5; }").Messages));
        Assert.Contains("CS0019", Assert.Single(Build(Typed + " class Use { object x = House.Size < 5; }").Messages));
    }

    [Fact]
    public void AName_IsOneObject()
    {
        Save("Size,City,Price\n");
        var (output, _) = Build(Typed + " static class Use { public static bool Same => object.ReferenceEquals(House.Price, House.Price); }");
        using var image = new MemoryStream();
        Assert.True(output.Emit(image).Success);

        Assert.True((bool)Assembly.Load(image.ToArray()).GetType("Use")!.GetProperty("Same")!.GetValue(null)!);
    }

    [Fact]
    public void ADeclaredColumnThatIsNotInTheFile_IsAnError()
    {
        Save("Size,Price\n");

        string message = Assert.Single(Build(Typed).Messages);

        Assert.StartsWith("HPDDS007: There is no column for the property 'City' in 'houses.csv'.", message);
        Assert.Contains("the columns are: Size, Price", message);
    }

    /// <summary>The build and LoadCsv have a reader each. If they disagree, a column that compiles is not there.</summary>
    [Fact]
    public void TheNames_AreThoseOfLoadCsv()
    {
        var random = new Random(1);
        string path = Path.Combine(_folder, "random.csv");
        int compared = 0, refused = 0;
        var read = typeof(ColumnsGenerator).Assembly.GetType("HPD.ML.DataSources.SourceGenerator.CsvHeader", throwOnError: true)!.GetMethod("Read")!;
        for (int i = 0; i < 4000; i++)
        {
            string text = string.Concat(Enumerable.Range(0, random.Next(1, 14)).Select(_ => random.GetItems(["a", "b", "é", " ", ",", ",", "\"", "\"", "\"\"", "\n", "\r\n", "\r", "\t"], 1)[0]));
            File.WriteAllText(path, text, random.GetItems<Encoding>([new UTF8Encoding(false), Encoding.UTF8, Encoding.Unicode], 1)[0]);
            string[]? expected = null, found = null;
            try { expected = CsvNames(path); } catch (InvalidOperationException) { }
            try { found = [.. (List<string>)read.Invoke(null, [path, ',', '"'])!]; } catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { }
            if (found is null)
            {
                Assert.True(expected is null or [], $"Only LoadCsv reads {SymbolDisplay.FormatLiteral(text, true)}");
                refused++;
            }
            else if (expected is not null)
            {
                Assert.True(found.SequenceEqual(expected), $"{SymbolDisplay.FormatLiteral(text, true)}: {string.Join("|", found)} but LoadCsv {string.Join("|", expected)}");
                compared++;
            }
        }
        Assert.InRange(compared, 1500, 4000);
        Assert.InRange(refused, 100, 4000);
    }

    private static string[] CsvNames(string path)
        => (string[])[.. CsvSource.Open(path, new CsvOptions()).Schema.Fields.Select(f => f.Name)];

    [Fact]
    public void TheReadme_ExplainsEveryMessage()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "HPD-ML.Framework.slnx"))) folder = folder.Parent!;
        string readme = File.ReadAllText(Path.Combine(folder.FullName, "src/HPD.ML.DataSources/README.md"));
        var ids = typeof(ColumnsGenerator).Assembly.GetType("HPD.ML.DataSources.SourceGenerator.Errors", throwOnError: true)!.GetFields()
            .Select(f => ((DiagnosticDescriptor)f.GetValue(null)!).Id).ToArray();
        Assert.Equal(7, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Contains($"`{id}`", readme));
    }

    private sealed class Options(string folder) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Values(folder);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;

        private sealed class Values(string folder) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
                => (value = key == "build_property.ProjectDir" ? folder + Path.DirectorySeparatorChar : null) is not null;
        }
    }
}
