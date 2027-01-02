using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Tools;

/// <summary>Input schema modes (065): who decides the mode of a tool, and what the model call receives through a real agent run.</summary>
public sealed class InputSchemaModeTests
{
    private static IReadOnlyDictionary<string, AIFunction> Tools { get; } =
        InputModeToolsRegistration.CreateToolHarness(new InputModeTools()).ToDictionary(static function => function.Name, StringComparer.Ordinal);

    private static JsonElement Shown(string name, ToolInputSettings? agent = null, ToolInputSettings? run = null)
    {
        var options = new ChatOptions { Tools = [Tools[name]] };
        var sent = new ModelFacingTools().Apply(options, new AgentConfig { ToolInputs = agent ?? new() }, run is null ? null : new AgentRunConfig { ToolInputs = run });
        return Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(sent.Tools!)).JsonSchema;
    }

    private static InputSchemaMode ModeOf(string name, JsonElement shown)
    {
        foreach (var mode in new[] { InputSchemaMode.Compact, InputSchemaMode.Hidden })
        {
            if (InputSchemaText.Shown(Tools[name].JsonSchema, mode) is { } schema && schema.GetRawText() == shown.GetRawText())
                return mode;
        }
        Assert.Equal(Tools[name].JsonSchema.GetRawText(), shown.GetRawText());
        return InputSchemaMode.Full;
    }

    /// <summary>Middleware can leave out what would be refused. The mode still decides how much is sent, and the function itself stays as it is.</summary>
    [Theory]
    [InlineData("SaysFull")]
    [InlineData("SaysCompact")]
    public void AFunction_CanBeShownWithASmallerSchema(string name)
    {
        var tool = Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(Tools[name]);
        var smaller = System.Text.Json.Nodes.JsonNode.Parse(tool.JsonSchema.GetRawText())!;
        var gone = smaller["properties"]!.AsObject().First().Key;
        smaller["properties"]!.AsObject().Remove(gone);
        smaller.AsObject().Remove("required");
        var shown = tool.ShownAs(JsonSerializer.SerializeToElement(smaller));

        var sent = Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(new ModelFacingTools().Apply(new ChatOptions { Tools = [shown] }, new AgentConfig(), null).Tools!));
        Assert.False(sent.JsonSchema.GetProperty("properties").TryGetProperty(gone, out _));
        Assert.Equal(tool.JsonSchema.GetRawText(), shown.JsonSchema.GetRawText());
        Assert.Same(tool.ContractDescriptor, shown.ContractDescriptor);
        Assert.Throws<ArgumentException>(() => tool.ShownAs(JsonSerializer.SerializeToElement("x")));
        // The one it was made from is shown as before.
        Assert.True(Shown(name).GetProperty("properties").TryGetProperty(gone, out _));
    }

    // ── Who decides ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Plain", InputSchemaMode.Full)]
    [InlineData("SaysFull", InputSchemaMode.Full)]
    [InlineData("SaysCompact", InputSchemaMode.Compact)]
    [InlineData("SaysHidden", InputSchemaMode.Hidden)]
    public void TheAuthorDecides_WhenNobodyElseDoes(string name, InputSchemaMode expected) => Assert.Equal(expected, ModeOf(name, Shown(name)));

    [Theory]
    [InlineData("Plain", InputSchemaMode.Hidden)]
    [InlineData("SaysFull", InputSchemaMode.Full)]
    [InlineData("SaysCompact", InputSchemaMode.Compact)]
    public void TheDefault_IsForToolsWhoseAuthorSaidNothing(string name, InputSchemaMode expected) =>
        Assert.Equal(expected, ModeOf(name, Shown(name, new() { Default = InputSchemaMode.Hidden })));

    [Fact]
    public void ANamedTool_OverridesItsAuthor_AndTheRunOverridesTheAgent()
    {
        var agent = new ToolInputSettings().Use(InputSchemaMode.Full, "SaysCompact", "Plain").Use(InputSchemaMode.Hidden, "SaysFull");
        Assert.Equal(InputSchemaMode.Full, ModeOf("SaysCompact", Shown("SaysCompact", agent)));
        Assert.Equal(InputSchemaMode.Hidden, ModeOf("SaysFull", Shown("SaysFull", agent)));

        var run = new ToolInputSettings().Use(InputSchemaMode.Compact, "SaysFull");
        Assert.Equal(InputSchemaMode.Compact, ModeOf("SaysFull", Shown("SaysFull", agent, run)));
        Assert.Equal(InputSchemaMode.Full, ModeOf("SaysCompact", Shown("SaysCompact", agent, run))); // the agent's other entries are kept
        Assert.Equal(InputSchemaMode.Compact, ModeOf("SaysCompact", Shown("SaysCompact", agent, new() { Tools = null }))); // an explicit null drops them
    }

    // ── The setting ──────────────────────────────────────────────────────────

    [Fact]
    public void Json_RoundTrips_AndRefusesAnUnknownMode()
    {
        var settings = new ToolInputSettings { Default = InputSchemaMode.Compact }.Use(InputSchemaMode.Hidden, "Act");
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            Settings.WriteJson(writer, settings);
        using var document = JsonDocument.Parse(buffer.ToArray());
        Assert.Equal("""{"default":"compact","tools":{"Act":"hidden"}}""", document.RootElement.GetRawText());
        Assert.Equal(settings, Settings.FromJson<ToolInputSettings>(document.RootElement, "toolInputs"));

        using var wrong = JsonDocument.Parse("""{"tools":{"Act":"tiny"}}""");
        Assert.Contains("toolInputs.tools.Act", Assert.Throws<AgentRunConfigurationException>(() => Settings.FromJson<ToolInputSettings>(wrong.RootElement, "toolInputs")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithToolInputs_SetsTheSection_AndEmptyNamesAreRefused()
    {
        var config = new AgentConfig().WithToolInputs(static t => t.Use(InputSchemaMode.Compact, "A", "B"));
        Assert.Equal(["A", "B"], config.ToolInputs.Tools!.Keys.Order(StringComparer.Ordinal));
        Assert.Throws<InvalidOperationException>(() => config.WithToolInputs(static _ => null!));
        Assert.Throws<ArgumentException>(() => new ToolInputSettings().Use(InputSchemaMode.Compact, " "));
        Assert.Equal(["ToolInputs.Default is invalid."], new ToolInputSettings { Default = (InputSchemaMode)9 }.Validate("ToolInputs"));
    }

    [Fact]
    public void AGeneratedSchema_CarriesWhatATypeSaysOfItself_InTheOrderItWasDeclared()
    {
        var fields = Assert.Single(InputDescribedToolsRegistration.CreateToolHarness(new InputDescribedTools())).JsonSchema.GetProperty("properties");
        Assert.Equal("Moves it.", fields.GetProperty("move").GetProperty("description").GetString());
        Assert.Equal(["target", "to", "amount"], fields.GetProperty("move").GetProperty("properties").EnumerateObject().Select(static field => field.Name));
        Assert.Equal("Waits a while.", Assert.Single(fields.GetProperty("step").GetProperty("oneOf").EnumerateArray().ToList()).GetProperty("description").GetString());
    }

    // ── What is sent ─────────────────────────────────────────────────────────

    [Fact]
    public void OnlyTheSchemaChanges_AndItIsNotStrict()
    {
        var tool = Tools["SaysCompact"];
        var shapes = new ModelFacingTools();
        var options = new ChatOptions { Tools = [tool, Tools["Plain"]] };
        var sent = shapes.Apply(options, new AgentConfig(), null);

        var shown = Assert.IsAssignableFrom<AIFunction>(sent.Tools![0]);
        Assert.Equal(tool.Name, shown.Name);
        Assert.Equal(tool.Description, shown.Description);
        Assert.Equal(false, shown.AdditionalProperties["strict"]);
        Assert.False(tool.AdditionalProperties.ContainsKey("strict"));
        Assert.Same(tool, options.Tools[0]);
        Assert.Same(Tools["Plain"], sent.Tools[1]);
        Assert.Same(shown, shapes.Apply(options, new AgentConfig(), null).Tools![0]);
    }

    [Fact]
    public void AToolHpdDidNotWrite_IsCompactedByName()
    {
        using var document = JsonDocument.Parse("""{"type":"object","properties":{"query":{"type":"object","properties":{"name":{"type":"string","description":"The name to look for."},"role":{"type":"string","description":"The role to look for."}},"additionalProperties":false}},"required":["query"]}""");
        var tool = AIFunctionFactory.CreateDeclaration("remote", "Finds things.", document.RootElement.Clone());
        var sent = new ModelFacingTools().Apply(new ChatOptions { Tools = [tool] }, new AgentConfig().WithToolInputs(static t => t.Use(InputSchemaMode.Compact, "remote")), null);
        Assert.Equal("{ name?: string /* The name to look for. */, role?: string /* The role to look for. */ }",
            Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(sent.Tools!)).JsonSchema.GetProperty("properties").GetProperty("query").GetProperty("description").GetString());
    }

    [Fact]
    public async Task AgentRun_SendsTheText_ChecksTheWholeContract_AndTeachesOnAMistake()
    {
        var client = new Capturing();
        client.Fake.EnqueueToolCall("SaysHidden", "wrong", new Dictionary<string, object?> { ["job"] = Element("""{"kind":"copy","from":"a","too":"b"}""") });
        client.Fake.EnqueueToolCall("SaysHidden", "right", new Dictionary<string, object?> { ["job"] = Element("""{"kind":"copy","from":"a","to":"b"}""") });
        client.Fake.EnqueueTextResponse("done");
        var config = new AgentConfig
        {
            Name = "assistant", MaxAgenticIterations = 5,
            Clients = new ClientsSettings { Chat = new ChatClientSettings { Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" }, ModelName = "test-model" } }
        }.WithToolHarness<InputModeTools>();
        await using var runtime = await new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .AddAgent("assistant", TestAgentFactory.CreateDefinition(config, client)).BuildAsync();
        await runtime.RunAsync("go");

        Assert.All(client.Schemas, static schemas => Assert.Equal("""{"type":"object"}""", schemas["SaysHidden"].GetProperty("properties").GetProperty("job").GetRawText()));
        var results = client.Fake.CapturedRequests[^1].SelectMany(static message => message.Contents).OfType<FunctionResultContent>().ToDictionary(static result => result.CallId);

        var error = Element(Text(results["wrong"].Result)).GetProperty("errors")[0];
        Assert.Equal("{ kind: \"copy\", from: string /* What to copy. */, to: string /* Where to. */ }", error.GetProperty("expected").GetString());
        Assert.Contains("copied a to b", Text(results["right"].Result), StringComparison.Ordinal);
    }

    private static string Text(object? result) => result is JsonElement element ? element.GetRawText() : result?.ToString() ?? string.Empty;

    private static JsonElement Element(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class Capturing : IChatClient
    {
        public FakeChatClient Fake { get; } = new();
        public List<Dictionary<string, JsonElement>> Schemas { get; } = [];
        private void Keep(ChatOptions? options) => Schemas.Add(options!.Tools!.OfType<AIFunctionDeclaration>().ToDictionary(static tool => tool.Name, static tool => tool.JsonSchema));
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Keep(options);
            return Fake.GetResponseAsync(messages, options, cancellationToken);
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Keep(options);
            await foreach (var update in Fake.GetStreamingResponseAsync(messages, options, cancellationToken))
                yield return update;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

[System.Text.Json.Serialization.JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(InputModeCopy), "copy")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(InputModeDelete), "delete")]
public abstract record InputModeJob;

public sealed record InputModeCopy(
    [property: System.ComponentModel.Description("What to copy.")] string From,
    [property: System.ComponentModel.Description("Where to.")] string To) : InputModeJob;

public sealed record InputModeDelete([property: System.ComponentModel.Description("What to delete.")] string Path) : InputModeJob;

public abstract record DescribedBase
{
    public string? Target { get; init; }
}

[System.ComponentModel.Description("Moves it.")]
public sealed record DescribedMove : DescribedBase
{
    public required string To { get; init; }
    public int Amount { get; init; } = 1;
}

[System.Text.Json.Serialization.JsonPolymorphic(TypeDiscriminatorPropertyName = "do")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(DescribedWait), "wait")]
public abstract record DescribedStep;

[System.ComponentModel.Description("Waits a while.")]
public sealed record DescribedWait(int Seconds) : DescribedStep;

public partial class InputDescribedTools
{
    [AIFunction, AIDescription("Moves and waits.")]
    public string Described(DescribedMove move, DescribedStep step) => move.To;
}

public partial class InputModeTools
{
    [AIFunction, AIDescription("Runs a job.")]
    public string Plain(InputModeJob job) => Run(job);

    [AIFunction(InputSchema = InputSchemaMode.Full), AIDescription("Runs a job.")]
    public string SaysFull(InputModeJob job) => Run(job);

    [AIFunction(InputSchema = InputSchemaMode.Compact), AIDescription("Runs a job.")]
    public string SaysCompact(InputModeJob job) => Run(job);

    [AIFunction(InputSchema = InputSchemaMode.Hidden), AIDescription("Runs a job.")]
    public string SaysHidden(InputModeJob job) => Run(job);

    private static string Run(InputModeJob job) => job is InputModeCopy copy ? $"copied {copy.From} to {copy.To}" : "deleted";
}
