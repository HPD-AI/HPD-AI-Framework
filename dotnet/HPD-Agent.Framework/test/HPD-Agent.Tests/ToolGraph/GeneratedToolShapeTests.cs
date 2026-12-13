using System.Reflection;
using HPD.Agent.Tests.SourceGenerator;
using HPD.Agent.ToolGraph;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>Walks cursors over the output schemas the tool generator really writes.</summary>
public sealed class GeneratedToolShapeTests
{
    private const string Source = """
        using System.Collections.Generic;
        using System.Text.Json.Serialization;
        using System.Threading.Tasks;
        using HPD.Agent;

        namespace ShapeTools;

        public enum Severity { Low, [JsonStringEnumMemberName("crit")] Critical }
        public sealed record Issue(string Id, Severity Severity, IReadOnlyList<string> Labels) { public string? Assignee { get; init; } }
        public sealed record Page
        {
            public required IReadOnlyList<Issue> Items { get; init; }
            public int Total { get; init; }
            public Dictionary<string, int>? Facets { get; init; }
            [JsonPropertyName("next_cursor")] public string? Cursor { get; init; }
        }

        [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
        [JsonDerivedType(typeof(Succeeded), "ok")]
        [JsonDerivedType(typeof(Failed), "failed")]
        public abstract record Outcome;
        public sealed record Succeeded(int Count) : Outcome;
        public sealed record Failed(string Reason) : Outcome;
        public sealed record TreeNode(string Name, IReadOnlyList<TreeNode> Children);

        public partial class ShapeHarness
        {
            [AIFunction] public Task<Page> Search(string query) => Task.FromResult(new Page { Items = [], Total = 0 });
            [AIFunction] public ValueTask<Outcome> Run(bool succeed) => ValueTask.FromResult<Outcome>(new Succeeded(1));
            [AIFunction] public TreeNode Tree() => new("root", []);
            [AIFunction] public object Anything() => 1;
        }
        """;

    private static readonly Lazy<IReadOnlyDictionary<string, AIFunction>> Loaded = new(() =>
    {
        var assembly = GeneratedContractAssembly.Load(Source, new global::HPDToolSourceGenerator().AsSourceGenerator());
        var harness = Activator.CreateInstance(assembly.GetType("ShapeTools.ShapeHarness", throwOnError: true)!)!;
        var registration = assembly.GetTypes().Single(static type => type.Name == "ShapeHarnessRegistration");
        var create = registration.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(static method => method.Name == "CreateToolHarness" && method.GetParameters().Length == 3);
        return ((IEnumerable<AIFunction>)create.Invoke(null, [harness, null, null])!).ToDictionary(static f => f.Name, StringComparer.Ordinal);
    });

    private static SchemaCursor Shape(string tool) =>
        AIOutputContract.TryGet(Loaded.Value[tool], out var contract) ? contract.Cursor : SchemaCursor.Unknown;

    private static ToolGraphPathCheck Check(string tool, string path)
    {
        Assert.True(ToolGraphPath.TryParse(path, out var parsed, out var issue), issue?.Message);
        return ToolGraphPathChecker.Check(Shape(tool), parsed!);
    }

    [Theory]
    [InlineData("found.items")]
    [InlineData("found.items.0.id")]
    [InlineData("found.items[0].labels[1]")]
    [InlineData("found.total")]
    [InlineData("found.facets.bug")]
    [InlineData("found.next_cursor")]
    public void SearchPaths(string path) => Assert.True(Check("Search", path).IsValid);

    [Fact]
    public void EnumsMapsAndNullablesAreVisibleToTheCursor()
    {
        var severity = Shape("Search").Property("items")!.Items()!.Property("severity")!;
        Assert.Equal("\"Low\" | \"crit\"", ToolGraphLiteralChecker.Describe(severity));
        Assert.True(ToolGraphLiteralChecker.IsAssignable(System.Text.Json.JsonDocument.Parse("\"crit\"").RootElement, severity, out _));
        Assert.False(ToolGraphLiteralChecker.IsAssignable(System.Text.Json.JsonDocument.Parse("\"Critical\"").RootElement, severity, out var issue));
        Assert.Equal("\"Low\", \"crit\"", issue!.Expected);

        Assert.True(Shape("Search").Property("items")!.Items()!.Property("assignee")!.AllowsNull);
        Assert.Equal("integer", ToolGraphLiteralChecker.Describe(Shape("Search").Property("facets")!.AdditionalProperties()!));
    }

    [Fact]
    public void UnionCasesAndRecursionResolveThroughRootDefinitions()
    {
        Assert.True(Check("Run", "r.kind").IsValid);
        Assert.True(Check("Run", "r.count").IsValid);
        Assert.True(Check("Run", "r.reason").IsValid);
        Assert.False(Check("Run", "r.detail").IsValid);

        Assert.True(Check("Tree", "t.children[0].children[1].name").IsValid);
        Assert.False(Check("Tree", "t.children[0].title").IsValid);

        var child = Shape("Tree").Property("children")!.Items()!;
        Assert.Equal(["children", "name"], child.PropertyNames);
        Assert.Equal(["children", "name"], child.Property("children")!.Items()!.PropertyNames);
    }

    [Fact]
    public void AToolWithoutAShape_IsUnknownAndAllowsTheWholeValueOnly()
    {
        Assert.False(AIOutputContract.TryGet(Loaded.Value["Anything"], out _));
        Assert.True(Check("Anything", "raw").IsValid);
        var deeper = Check("Anything", "raw.x");
        Assert.Equal("unknown_shape", deeper.Issue!.Code);
    }
}
