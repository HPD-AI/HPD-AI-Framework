using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.SourceGenerator;

/// <summary>
/// Tests the generated output contracts of tools, their agreement with the tool-result serializer,
/// and the runtime path and value checks built on them.
/// </summary>
public sealed class AIOutputContractGenerationTests
{
    private const string HarnessSource = """
        using System.Collections.Generic;
        using System.Text.Json;
        using System.Text.Json.Serialization;
        using System.Threading.Tasks;
        using HPD.Agent;

        namespace OutputTools;

        public enum Severity { Low, [JsonStringEnumMemberName("crit")] Critical }

        public sealed record Issue(string Id, string Title, Severity Severity, IReadOnlyList<string> Labels)
        {
            public string? Assignee { get; init; }
            public string URLValue { get; init; } = "";
            public int Score;
        }

        public sealed record SearchResult
        {
            public required IReadOnlyList<Issue> Items { get; init; }
            public int Total { get; init; }
            public Dictionary<string, int>? Facets { get; init; }
            [JsonIgnore] public string Secret { get; init; } = "";
            [JsonPropertyName("next_cursor")] public string? Cursor { get; init; }
        }

        [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
        [JsonDerivedType(typeof(Succeeded), "ok")]
        [JsonDerivedType(typeof(Failed), "failed")]
        public abstract record Outcome;
        public sealed record Succeeded(int Count) : Outcome;
        public sealed record Failed(string Reason) : Outcome;

        public sealed record TreeNode(string Name, IReadOnlyList<TreeNode> Children);

        [AIKeyedUnion]
        [AIRecursiveContract(MaxDepth = 3)]
        [JsonDerivedType(typeof(Leaf))]
        [JsonDerivedType(typeof(Group))]
        public abstract record Item;
        public sealed record Leaf : Item { [AIUnionKey] public required string Call { get; init; } }
        public sealed record Group : Item { [AIUnionKey] public required IReadOnlyList<Item> Steps { get; init; } }

        public partial class OutputHarness
        {
            [AIFunction] public Task<SearchResult> Search(string query) => Task.FromResult(new SearchResult
            {
                Items = [new Issue("1", "Login fails", Severity.Critical, ["bug"]) { URLValue = "u", Score = 3 }],
                Total = 1,
                Secret = "hidden"
            });

            [AIFunction] public ValueTask<Outcome> Run(bool succeed) =>
                ValueTask.FromResult<Outcome>(succeed ? new Succeeded(2) : new Failed("no"));

            [AIFunction] public TreeNode Tree() => new("root", [new("child", [])]);

            [AIFunction] public string Echo(string text) => text;

            [AIFunction] public void Fire() { }

            [AIFunction] public Task Wait() => Task.CompletedTask;

            [AIFunction] public object Anything() => 1;

            [AIFunction(InvocationModePolicy = AgentInvocationModePolicy.ModelChoice)]
            public IReadOnlyList<Item> Plan(IReadOnlyList<Item> items) => items;
        }
        """;

    private static readonly Lazy<(object Harness, IReadOnlyDictionary<string, AIFunction> Functions)> Loaded = new(() =>
    {
        var assembly = GeneratedContractAssembly.Load(HarnessSource, new global::HPDToolSourceGenerator().AsSourceGenerator());
        var harness = Activator.CreateInstance(assembly.GetType("OutputTools.OutputHarness", throwOnError: true)!)!;
        var registration = assembly.GetTypes().Single(static type => type.Name == "OutputHarnessRegistration");
        var create = registration.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(static method => method.Name == "CreateToolHarness" && method.GetParameters().Length == 3);
        var functions = (IEnumerable<AIFunction>)create.Invoke(null, [harness, null, null])!;
        return (harness, functions.ToDictionary(static function => function.Name, StringComparer.Ordinal));
    });

    private static IReadOnlyDictionary<string, AIFunction> Functions => Loaded.Value.Functions;

    [Fact]
    public void Diagnostics_ReportOnlyTheUndescribableResultAsInfo()
    {
        var (_, diagnostics) = GeneratedContractAssembly.Generate(HarnessSource, new global::HPDToolSourceGenerator().AsSourceGenerator());

        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var info = Assert.Single(diagnostics, static diagnostic => diagnostic.Id == "HPDAI013");
        Assert.Equal(DiagnosticSeverity.Info, info.Severity);
        Assert.Contains("'Anything'", info.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void NoValueAndUnknownResults_DeclareNoShape()
    {
        Assert.Null(Functions["Fire"].ReturnJsonSchema);
        Assert.Null(Functions["Wait"].ReturnJsonSchema);
        Assert.Null(Functions["Anything"].ReturnJsonSchema);
        Assert.False(AIOutputContract.TryGet(Functions["Anything"], out _));
        Assert.Equal("""{"type":"string"}""", Functions["Echo"].ReturnJsonSchema!.Value.GetRawText());
    }

    [Fact]
    public void AsyncResult_IsUnwrappedAndFollowsSerializerNaming()
    {
        var schema = Functions["Search"].ReturnJsonSchema!.Value;
        var properties = schema.GetProperty("properties");

        Assert.Equal(["items", "total", "facets", "next_cursor"], properties.EnumerateObject().Select(static property => property.Name));
        Assert.Equal(["items", "total"], schema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()!));
        var issue = properties.GetProperty("items").GetProperty("items").GetProperty("properties");
        Assert.Equal(["id", "title", "severity", "labels", "assignee", "urlValue", "score"], issue.EnumerateObject().Select(static property => property.Name));
        Assert.Equal(["Low", "crit"], issue.GetProperty("severity").GetProperty("enum").EnumerateArray().Select(static item => item.GetString()!));
        Assert.Equal("integer", properties.GetProperty("facets").GetProperty("additionalProperties").GetProperty("type").GetString());
    }

    [Fact]
    public async Task SerializedResults_ValidateAgainstTheirDeclaredShapes()
    {
        var search = await SerializeResult("Search", """{"query":"x"}""");
        Assert.Equal("crit", search.GetProperty("items")[0].GetProperty("severity").GetString());
        Assert.Empty(Output("Search").Validate(search));

        Assert.Empty(Output("Run").Validate(await SerializeResult("Run", """{"succeed":true}""")));
        Assert.Empty(Output("Run").Validate(await SerializeResult("Run", """{"succeed":false}""")));
        Assert.Empty(Output("Tree").Validate(await SerializeResult("Tree", "{}")));
    }

    [Fact]
    public void Validate_ReportsShapeErrorsWithPaths()
    {
        using var document = JsonDocument.Parse("""{"items":[{"id":"1","title":"t","severity":"Medium","labels":[],"urlValue":"u","score":1}],"total":"1","extra":true}""");

        var errors = Output("Search").Validate(document.RootElement);

        Assert.Contains(errors, static error => error.Property == "items[0].severity" && error.ErrorCode == "invalid_enum_value");
        Assert.Contains(errors, static error => error.Property == "total" && error.ErrorCode == "invalid_json_kind");
        Assert.Contains(errors, static error => error.Property == "extra" && error.ErrorCode == "unknown_property");
    }

    [Theory]
    [InlineData("")]
    [InlineData("items")]
    [InlineData("items[0].urlValue")]
    [InlineData("items.0.labels[2]")]
    [InlineData("facets.anyKey")]
    [InlineData("next_cursor")]
    public void CheckPath_AcceptsPathsInsideTheShape(string path) =>
        Assert.True(Output("Search").CheckPath(path).IsValid);

    [Fact]
    public void CheckPath_ExplainsAMissingField()
    {
        var result = Output("Search").CheckPath("items[0].url");

        Assert.False(result.IsValid);
        Assert.Equal("invalid_path", result.ErrorCode);
        Assert.Equal(
            "'items[0].url' is not in this tool's output: 'items[0]' has no field 'url'. Its fields are 'assignee', 'id', 'labels', 'score', 'severity', 'title', 'urlValue'.",
            result.Message);
    }

    [Fact]
    public void CheckPath_ExplainsListAndScalarMisuse()
    {
        Assert.Equal(
            "'items.id' is not in this tool's output: 'items' is a list; select an item with an index such as [0].",
            Output("Search").CheckPath("items.id").Message);
        Assert.Equal(
            "'total.value' is not in this tool's output: 'total' has no fields.",
            Output("Search").CheckPath("total.value").Message);
        Assert.Equal("invalid_path", Output("Search").CheckPath("items[x]").ErrorCode);
    }

    [Fact]
    public void Unions_PublishTheirDiscriminatorAndCheckPathsPerCase()
    {
        var schema = Functions["Run"].ReturnJsonSchema!.Value;
        Assert.Equal(2, schema.GetProperty("oneOf").GetArrayLength());
        Assert.True(Output("Run").CheckPath("kind").IsValid);
        Assert.True(Output("Run").CheckPath("count").IsValid);
        Assert.True(Output("Run").CheckPath("reason").IsValid);
        Assert.False(Output("Run").CheckPath("detail").IsValid);
    }

    [Fact]
    public void RecursiveResults_UseDefinitionsAndCheckDeepPaths()
    {
        var schema = Functions["Tree"].ReturnJsonSchema!.Value;
        Assert.Equal("#/$defs/TreeNode", schema.GetProperty("properties").GetProperty("children").GetProperty("items").GetProperty("$ref").GetString());
        Assert.True(Output("Tree").CheckPath("children[0].children[1].name").IsValid);
        Assert.False(Output("Tree").CheckPath("children[0].title").IsValid);
    }

    [Fact]
    public async Task KeyedUnionResults_SerializeInTheirDeclaredShape()
    {
        var function = Functions["Plan"];
        var plan = """{"items":[{"call":"a"},{"steps":[{"call":"b"}]}]}""";

        Assert.Empty(Output("Plan").Validate(await SerializeResult("Plan", plan)));
        Assert.True(Output("Plan").CheckPath("[1].steps[0].call").IsValid);
        Assert.NotNull(function.ReturnJsonSchema);
    }

    [Fact]
    public void ModelChoiceEnvelope_HoistsDefinitionsToItsRoot()
    {
        var schema = Functions["Plan"].JsonSchema;

        Assert.True(schema.TryGetProperty("$defs", out var definitions));
        Assert.True(definitions.TryGetProperty("Item", out _));
        var arguments = schema.GetProperty("properties").GetProperty("arguments");
        Assert.False(arguments.TryGetProperty("$defs", out _));
        Assert.Equal("#/$defs/Item", arguments.GetProperty("properties").GetProperty("items").GetProperty("items").GetProperty("$ref").GetString());
    }

    [Fact]
    public void GeneratedToolBinder_EnforcesKeysAndDepth()
    {
        var binder = ((HPDAIFunctionFactory.HPDAIFunction)Functions["Plan"]).ArgumentBinder!;

        Assert.Empty(Bind(binder, """{"items":[{"steps":[{"steps":[{"call":"x"}]}]}]}""").Errors);
        var tooDeep = Assert.Single(Bind(binder, """{"items":[{"steps":[{"steps":[{"steps":[{"call":"x"}]}]}]}]}""").Errors);
        Assert.Equal("max_depth_exceeded", tooDeep.ErrorCode);
        Assert.Equal("items[0].steps[0].steps[0].steps[0]", tooDeep.Property);
        var neither = Assert.Single(Bind(binder, """{"items":[{}]}""").Errors);
        Assert.Equal("missing_union_key", neither.ErrorCode);
        Assert.Equal("items[0]", neither.Property);
    }

    [Fact]
    public void CustomSerializerOptions_DeriveTheShapeFromTheSerializerMetadata()
    {
        var options = new JsonSerializerOptions(HPDToolArgumentBinder.DefaultSerializerOptions)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        };

        var schema = AIOutputContract.ResolveGeneratedSchema("""{"type":"object"}""", typeof(NamingProbe), options)!.Value;

        Assert.True(schema.GetProperty("properties").TryGetProperty("item_count", out _));
        Assert.True(AIOutputContract.Create(schema).CheckPath("item_count").IsValid);
        Assert.Equal(
            """{"type":"string"}""",
            AIOutputContract.ResolveGeneratedSchema("""{"type":"string"}""", typeof(string), options)!.Value.GetRawText());
    }

    private sealed record NamingProbe(int ItemCount);

    private static AIOutputContract Output(string function)
    {
        Assert.True(AIOutputContract.TryGet(Functions[function], out var contract));
        return contract;
    }

    private static AIFunctionBindingResult Bind(Func<JsonElement, AIFunctionBindingResult> binder, string json)
    {
        using var document = JsonDocument.Parse(json);
        return binder(document.RootElement.Clone());
    }

    /// <summary>Binds arguments with the generated binder, calls the tool method, and serializes its result as the runtime does.</summary>
    private static async Task<JsonElement> SerializeResult(string name, string arguments)
    {
        var function = (HPDAIFunctionFactory.HPDAIFunction)Functions[name];
        using var document = JsonDocument.Parse(arguments);
        var binding = function.ArgumentBinder!(document.RootElement.Clone());
        Assert.Empty(binding.Errors);
        var harness = Loaded.Value.Harness;
        var method = harness.GetType().GetMethod(name)!;
        var values = method.GetParameters().Select(parameter =>
        {
            var dtoType = binding.Value!.GetType();
            return (object?)dtoType.GetProperty(parameter.Name!)?.GetValue(binding.Value) ?? dtoType.GetField(parameter.Name!)!.GetValue(binding.Value);
        }).ToArray();
        var returned = method.Invoke(harness, values);
        if (returned is not null && returned.GetType().Name.StartsWith("ValueTask", StringComparison.Ordinal))
            returned = returned.GetType().GetMethod("AsTask")!.Invoke(returned, null);
        if (returned is Task task)
        {
            await task;
            returned = task.GetType().GetProperty("Result")!.GetValue(task);
        }
        return JsonSerializer.SerializeToElement(returned, function.HPDOptions.ResultType!, function.JsonSerializerOptions);
    }
}
