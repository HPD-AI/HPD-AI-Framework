using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Tools;

/// <summary>
/// Result shapes in tool descriptions (058): what the model call receives when the setting is on or off, through a
/// real agent run, and how ResultShapedTools shapes a request.
/// </summary>
public sealed class ResultShapeModelCallTests
{
    private const string LookupName = "LookupShapeOrder";
    private const string FireName = "FireShapeEvent";
    private const string LookupDescription = "Looks up an order by id.";
    private const string FireDescription = "Fires an event.";
    private const string ContainerName = nameof(CollapsedShapeTools);
    private const string CollapsedChildName = "GetCollapsedShapeOrder";
    private const string CollapsedChildDescription = "Gets an order from the collapsed tools.";

    private static IReadOnlyDictionary<string, AIFunction> Originals { get; } =
        ShapeToolsRegistration.CreateToolHarness(new ShapeTools())
            .ToDictionary(static function => function.Name, StringComparer.Ordinal);

    // ── Through an agent run ─────────────────────────────────────────────────

    [Fact]
    public async Task SettingOff_ByDefault_SendsTheToolsUnchanged()
    {
        var client = new CapturingChatClient();
        client.Fake.EnqueueTextResponse("done");

        await RunAsync(client, Definition());

        var tools = Assert.Single(client.Tools);
        AssertOriginal(tools, LookupName);
        AssertOriginal(tools, FireName);
        Assert.All(tools.OfType<AIFunctionDeclaration>(), tool =>
        {
            Assert.False(IsShaped(tool), $"{tool.Name} was replaced by {tool.GetType().FullName}");
            Assert.DoesNotContain("Returns:", tool.Description, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task SettingOn_AppendsEachToolsReturnsLine_AndKeepsTheSchemas()
    {
        var off = new CapturingChatClient();
        off.Fake.EnqueueTextResponse("done");
        await RunAsync(off, Definition());
        var on = new CapturingChatClient();
        on.Fake.EnqueueTextResponse("done");

        await RunAsync(on, Definition(showResultShape: true));

        var before = Assert.Single(off.Tools).OfType<AIFunctionDeclaration>().ToDictionary(static tool => tool.Name);
        var after = Assert.Single(on.Tools).OfType<AIFunctionDeclaration>().ToDictionary(static tool => tool.Name);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));

        var lookup = Originals[LookupName];
        Assert.NotNull(lookup.ReturnJsonSchema);
        var lookupLine = ResultShapeText.DescriptionLine(lookup.ReturnJsonSchema);
        Assert.Equal("Returns: { id: string, total: integer }", lookupLine);
        Assert.Equal(LookupDescription + "\n" + lookupLine, after[LookupName].Description);

        Assert.Null(Originals[FireName].ReturnJsonSchema);
        Assert.Equal(FireDescription + "\nReturns: unknown", after[FireName].Description);

        foreach (var (name, original) in before)
        {
            var shaped = after[name];
            Assert.True(IsShaped(shaped), $"{name} was not shaped");
            Assert.Equal(
                string.IsNullOrEmpty(original.Description)
                    ? ResultShapeText.DescriptionLine(original.ReturnJsonSchema)
                    : original.Description + "\n" + ResultShapeText.DescriptionLine(original.ReturnJsonSchema),
                shaped.Description);
            Assert.Equal(original.JsonSchema.GetRawText(), shaped.JsonSchema.GetRawText());
            Assert.Equal(original.ReturnJsonSchema?.GetRawText(), shaped.ReturnJsonSchema?.GetRawText());
        }
        Assert.Equal(lookup.JsonSchema.GetRawText(), after[LookupName].JsonSchema.GetRawText());
        Assert.Equal(lookup.ReturnJsonSchema!.Value.GetRawText(), after[LookupName].ReturnJsonSchema!.Value.GetRawText());
    }

    [Fact]
    public async Task SettingOn_TheModelsCallStillRunsTheRealFunction()
    {
        var client = new CapturingChatClient();
        client.Fake.EnqueueToolCall(LookupName, "call-1", new Dictionary<string, object?> { ["id"] = "A-17" });
        client.Fake.EnqueueTextResponse("done");

        await RunAsync(client, Definition(showResultShape: true));

        Assert.Equal(2, client.Tools.Count);
        Assert.All(client.Tools, tools => Assert.EndsWith(
            "\n" + ResultShapeText.DescriptionLine(Originals[LookupName].ReturnJsonSchema),
            Function(tools, LookupName).Description,
            StringComparison.Ordinal));
        var result = Assert.Single(client.Fake.CapturedRequests[1].SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>());
        Assert.Equal("call-1", result.CallId);
        Assert.Null(result.Exception);
        var text = result.Result is JsonElement element ? element.GetRawText() : result.Result?.ToString();
        Assert.Contains("A-17", text, StringComparison.Ordinal);
        Assert.Contains("42", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(null, true, true)]
    [InlineData(false, true, true)]
    public async Task RunSetting_Wins(bool? agentSetting, bool runSetting, bool expectLine)
    {
        var client = new CapturingChatClient();
        client.Fake.EnqueueTextResponse("done");

        await RunAsync(client, Definition(agentSetting),
            new AgentRunConfig { ToolOutputs = new ToolOutputConfigOverrides { ShowResultShape = runSetting } });

        var lookup = Function(Assert.Single(client.Tools), LookupName);
        Assert.Equal(
            expectLine ? LookupDescription + "\n" + ResultShapeText.DescriptionLine(Originals[LookupName].ReturnJsonSchema) : LookupDescription,
            lookup.Description);
        Assert.Equal(expectLine, IsShaped(lookup));
    }

    [Fact]
    public async Task ToolGraphAgent_WithTheSettingUnset_ShowsResultShapes()
    {
        var client = new CapturingChatClient();
        client.Fake.EnqueueTextResponse("done");

        await RunAsync(client, Definition().WithToolGraph());

        var tools = Assert.Single(client.Tools);
        Assert.Equal(
            LookupDescription + "\n" + ResultShapeText.DescriptionLine(Originals[LookupName].ReturnJsonSchema),
            Function(tools, LookupName).Description);
        Assert.Equal(FireDescription + "\nReturns: unknown", Function(tools, FireName).Description);
    }

    [Fact]
    public async Task CollapsedTool_CarriesItsLineOnceRevealed()
    {
        var client = new CapturingChatClient();
        client.Fake.EnqueueToolCall(ContainerName, "expand");
        client.Fake.EnqueueTextResponse("done");
        var config = Definition(showResultShape: true).WithToolHarness<CollapsedShapeTools>();
        config = config with { Collapsing = new CollapsingConfig { Enabled = true } };

        await RunAsync(client, config);

        Assert.Equal(2, client.Tools.Count);
        var first = client.Tools[0].OfType<AIFunctionDeclaration>().ToList();
        Assert.Contains(first, tool => tool.Name == ContainerName);
        Assert.DoesNotContain(first, tool => tool.Name == CollapsedChildName);

        var second = client.Tools[1];
        var child = Function(second, CollapsedChildName);
        var original = Assert.Single(
            CollapsedShapeToolsRegistration.CreateToolHarness(new CollapsedShapeTools()),
            static function => function.Name == CollapsedChildName);
        Assert.NotNull(original.ReturnJsonSchema);
        Assert.Equal(
            CollapsedChildDescription + "\n" + ResultShapeText.DescriptionLine(original.ReturnJsonSchema),
            child.Description);
        Assert.Equal(original.JsonSchema.GetRawText(), child.JsonSchema.GetRawText());
    }

    [Fact]
    public async Task SettingOff_TheModelTurnGetsTheIterationsOptionsInstance()
    {
        var off = new CapturingChatClient();
        off.Fake.EnqueueTextResponse("done");
        var offSpy = new OptionsSpy();
        await RunAsync(off, Definition(), middleware: offSpy);

        var collapsed = Assert.Single(offSpy.IterationOptions);
        var request = Assert.Single(offSpy.RequestOptions);
        Assert.Same(collapsed, request);
        Assert.Same(collapsed, Assert.Single(off.Options));

        var on = new CapturingChatClient();
        on.Fake.EnqueueTextResponse("done");
        var onSpy = new OptionsSpy();
        await RunAsync(on, Definition(showResultShape: true), middleware: onSpy);

        var onCollapsed = Assert.Single(onSpy.IterationOptions);
        var onRequest = Assert.Single(onSpy.RequestOptions);
        Assert.NotSame(onCollapsed, onRequest);
        Assert.Same(onRequest, Assert.Single(on.Options));
        Assert.All(onCollapsed.Tools!.OfType<AIFunctionDeclaration>(), tool => Assert.False(IsShaped(tool)));
        Assert.All(onRequest.Tools!.OfType<AIFunctionDeclaration>(), tool => Assert.True(IsShaped(tool)));
    }

    // ── ResultShapedTools ────────────────────────────────────────────────────

    [Fact]
    public void Apply_SettingOff_ReturnsTheSameOptions()
    {
        var options = new ChatOptions { Tools = [Originals[LookupName], Originals[FireName]] };
        var shapedTools = new ResultShapedTools();

        Assert.Same(options, shapedTools.Apply(options, new AgentConfig(), null));
        Assert.Same(options, shapedTools.Apply(options, null, null));
        Assert.Same(options, shapedTools.Apply(options, new AgentConfig { ToolOutputs = new ToolOutputConfig { ShowResultShape = false } }, null));
        Assert.Same(Originals[LookupName], options.Tools[0]);
        Assert.Same(Originals[FireName], options.Tools[1]);

        // On, but nothing to shape.
        var on = new AgentConfig { ToolOutputs = new ToolOutputConfig { ShowResultShape = true } };
        var empty = new ChatOptions();
        Assert.Same(empty, shapedTools.Apply(empty, on, null));
        var noTools = new ChatOptions { Tools = [] };
        Assert.Same(noTools, shapedTools.Apply(noTools, on, null));
    }

    [Fact]
    public async Task Apply_SettingOn_ShapesACopy_AndReusesTheWrapper()
    {
        var nonFunction = new HostedWebSearchTool();
        var options = new ChatOptions { Tools = [Originals[LookupName], nonFunction], ModelId = "m" };
        var agent = new AgentConfig { ToolOutputs = new ToolOutputConfig { ShowResultShape = true } };
        var shapedTools = new ResultShapedTools();

        var first = shapedTools.Apply(options, agent, null);
        var second = shapedTools.Apply(options, agent, null);

        Assert.NotSame(options, first);
        Assert.NotSame(first, second);
        Assert.Equal("m", first.ModelId);
        Assert.Same(Originals[LookupName], options.Tools[0]);
        Assert.Same(nonFunction, options.Tools[1]);
        Assert.Equal(2, options.Tools.Count);
        Assert.Equal(LookupDescription, options.Tools[0].Description);
        var shaped = Assert.IsAssignableFrom<AIFunction>(first.Tools![0]);
        Assert.Same(shaped, second.Tools![0]);
        Assert.Same(nonFunction, first.Tools[1]);
        Assert.True(IsShaped(shaped));
        Assert.Equal(LookupName, shaped.Name);
        Assert.Equal(LookupDescription + "\n" + ResultShapeText.DescriptionLine(Originals[LookupName].ReturnJsonSchema), shaped.Description);

        // HPD functions need the runtime's context to run (covered by the agent-run test); the wrapper still exposes
        // the function it wraps, and a plain function runs through it.
        Assert.Same(Originals[LookupName], shaped.GetService(Originals[LookupName].GetType()));
        var echo = AIFunctionFactory.Create((string id) => "echo " + id, "echo", "Echoes an id.");
        var shapedEcho = Assert.IsAssignableFrom<AIFunction>(
            Assert.Single(shapedTools.Apply(new ChatOptions { Tools = [echo] }, agent, null).Tools!));
        Assert.StartsWith("Echoes an id.\nReturns: ", shapedEcho.Description, StringComparison.Ordinal);
        var result = await shapedEcho.InvokeAsync(new AIFunctionArguments { ["id"] = "B-2" });
        var text = result is JsonElement element ? element.GetRawText() : result?.ToString();
        Assert.Contains("echo B-2", text, StringComparison.Ordinal);

        // The run's setting turns it off again.
        Assert.Same(options, shapedTools.Apply(options, agent,
            new AgentRunConfig { ToolOutputs = new ToolOutputConfigOverrides { ShowResultShape = false } }));
    }

    [Fact]
    public void Apply_DeclarationWithoutDescription_GetsOnlyTheLine()
    {
        var declaration = new BareDeclaration();
        var options = new ChatOptions { Tools = [declaration] };

        var shapedOptions = new ResultShapedTools()
            .Apply(options, new AgentConfig { ToolOutputs = new ToolOutputConfig { ShowResultShape = true } }, null);

        var sent = Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(shapedOptions.Tools!));
        Assert.IsNotAssignableFrom<AIFunction>(sent);
        Assert.True(IsShaped(sent));
        Assert.Equal("bare", sent.Name);
        Assert.Equal("Returns: string", sent.Description);
        Assert.Equal(declaration.JsonSchema.GetRawText(), sent.JsonSchema.GetRawText());
        Assert.Equal(declaration.ReturnJsonSchema!.Value.GetRawText(), sent.ReturnJsonSchema!.Value.GetRawText());
        Assert.Same(declaration, Assert.Single(options.Tools));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static void AssertOriginal(IReadOnlyList<AITool> tools, string name)
    {
        var sent = Function(tools, name);
        Assert.Equal(Originals[name].Name, sent.Name);
        Assert.Equal(Originals[name].Description, sent.Description);
        Assert.Equal(Originals[name].JsonSchema.GetRawText(), sent.JsonSchema.GetRawText());
    }

    private static AIFunctionDeclaration Function(IReadOnlyList<AITool> tools, string name) =>
        Assert.Single(tools.OfType<AIFunctionDeclaration>(), tool => tool.Name == name);

    private static bool IsShaped(AITool tool) => tool.GetType().DeclaringType == typeof(ResultShapedTools);

    private static AgentConfig Definition(bool? showResultShape = null) => new AgentConfig
    {
        Name = "assistant",
        MaxAgenticIterations = 5,
        ToolOutputs = new ToolOutputConfig { ShowResultShape = showResultShape },
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig
            {
                Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" },
                ModelName = "test-model"
            }
        }
    }.WithToolHarness<ShapeTools>();

    private static async Task RunAsync(
        CapturingChatClient client, AgentConfig config, AgentRunConfig? runConfig = null, IAgentMiddleware? middleware = null)
    {
        var builder = new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .AddAgent("assistant", TestAgentFactory.CreateDefinition(config, client));
        if (middleware is not null)
            builder.WithMiddleware(middleware);
        await using var runtime = await builder.BuildAsync();
        await runtime.RunAsync("go", runConfig: runConfig);
    }

    /// <summary>Records the options and the tool list of each model call, then answers from a <see cref="FakeChatClient"/>.</summary>
    private sealed class CapturingChatClient() : DelegatingChatClient(new FakeChatClient())
    {
        public FakeChatClient Fake => (FakeChatClient)InnerClient;
        public List<ChatOptions?> Options { get; } = [];
        public List<IReadOnlyList<AITool>> Tools { get; } = [];

        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Capture(options);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Capture(options);
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }

        private void Capture(ChatOptions? options)
        {
            Options.Add(options);
            Tools.Add(options?.Tools?.ToArray() ?? []);
        }
    }

    private sealed class BareDeclaration : AIFunctionDeclaration
    {
        public override string Name => "bare";
        public override string Description => "";
        public override JsonElement JsonSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();
        public override JsonElement? ReturnJsonSchema { get; } = JsonDocument.Parse("""{"type":"string"}""").RootElement.Clone();
    }

    /// <summary>The options each iteration's middleware saw (the turn's collapsed options) and each model-turn request's.</summary>
    private sealed class OptionsSpy : IAgentMiddleware
    {
        public List<ChatOptions> IterationOptions { get; } = [];
        public List<ChatOptions> RequestOptions { get; } = [];

        public Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
        {
            IterationOptions.Add(context.Options);
            return Task.CompletedTask;
        }

        // An iterator, so the pipeline's probe call records nothing; the request is recorded when the turn runs.
        public async IAsyncEnumerable<AgentModelUpdate>? WrapModelTurnStreamingAsync(
            AgentModelTurnRequest request,
            Func<AgentModelTurnRequest, IAsyncEnumerable<AgentModelUpdate>> handler,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            RequestOptions.Add(request.Options);
            await foreach (var update in handler(request).WithCancellation(cancellationToken))
                yield return update;
        }
    }
}

public sealed record ShapeOrder(string Id, int Total);

public partial class ShapeTools
{
    [AIFunction, AIDescription("Looks up an order by id.")]
    public ShapeOrder LookupShapeOrder(string id) => new(id, 42);

    [AIFunction, AIDescription("Fires an event.")]
    public void FireShapeEvent() { }
}

[Collapse("Order tools that start collapsed.")]
public partial class CollapsedShapeTools
{
    [AIFunction, AIDescription("Gets an order from the collapsed tools.")]
    public ShapeOrder GetCollapsedShapeOrder(string id) => new(id, 7);
}
