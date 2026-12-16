using System.Runtime.CompilerServices;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Tools;

#pragma warning disable MEAI001

/// <summary>
/// Result shapes in tool descriptions (058) on the realtime transport: a realtime model turn sends the same tools, with
/// the same <c>Returns:</c> lines, as a chat turn of the same agent, in its session setup and in each response it asks for.
/// </summary>
public sealed class ResultShapeRealtimeTests
{
    private const string LookupName = "LookupShapeOrder";
    private const string FireName = "FireShapeEvent";

    private static IReadOnlyDictionary<string, AIFunction> Originals { get; } =
        ShapeToolsRegistration.CreateToolHarness(new ShapeTools())
            .ToDictionary(static function => function.Name, StringComparer.Ordinal);

    [Fact]
    public async Task SettingOn_RealtimeTurn_SendsTheChatTurnsDescriptions()
    {
        var chat = await RunChatAsync(showResultShape: true);
        var session = await RunRealtimeAsync(showResultShape: true);

        var setup = SetupTools(session);
        var response = ResponseTools(session);
        Assert.Equal(chat, setup);
        Assert.Equal(chat, response);

        Assert.Equal(
            "Looks up an order by id.\n" + ResultShapeText.DescriptionLine(Originals[LookupName].ReturnJsonSchema),
            setup.Single(tool => tool.Name == LookupName).Description);
        Assert.Equal("Fires an event.\nReturns: unknown", setup.Single(tool => tool.Name == FireName).Description);
        Assert.All(setup, tool => Assert.Contains("\nReturns: ", tool.Description, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SettingOff_RealtimeTurn_SendsTheOriginalDescriptions()
    {
        var chat = await RunChatAsync(showResultShape: null);
        var session = await RunRealtimeAsync(showResultShape: null);

        var setup = SetupTools(session);
        Assert.Equal(chat, setup);
        Assert.Equal(chat, ResponseTools(session));
        foreach (var name in new[] { LookupName, FireName })
            Assert.Equal(Originals[name].Description, setup.Single(tool => tool.Name == name).Description);
        Assert.All(setup, tool => Assert.DoesNotContain("Returns:", tool.Description, StringComparison.Ordinal));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static ToolText[] Text(IEnumerable<AITool>? tools) =>
        (tools ?? []).OfType<AIFunctionDeclaration>()
            .Select(static tool => new ToolText(tool.Name, tool.Description))
            .OrderBy(static tool => tool.Name, StringComparer.Ordinal)
            .ToArray();

    private static ToolText[] SetupTools(ScriptedRealtimeSession session)
    {
        Assert.NotNull(session.Options);
        var tools = Text(session.Options.Tools);
        Assert.Contains(tools, tool => tool.Name == LookupName);
        return tools;
    }

    private static ToolText[] ResponseTools(ScriptedRealtimeSession session)
    {
        var response = Assert.Single(session.Sent.OfType<CreateResponseRealtimeClientMessage>());
        return Text(response.Tools);
    }

    private static async Task<ToolText[]> RunChatAsync(bool? showResultShape)
    {
        var client = new CapturingChatClient();
        client.Fake.EnqueueTextResponse("done");
        await using (var runtime = await new AgentRuntimeBuilder()
                         .WithEventComposition(TestEventApplication.Composition)
                         .WithHostAutoApproval()
                         .AddAgent("assistant", TestAgentFactory.CreateDefinition(Definition(showResultShape), client))
                         .BuildAsync())
        {
            await runtime.RunAsync("go");
        }

        return Text(Assert.Single(client.Tools));
    }

    private static async Task<ScriptedRealtimeSession> RunRealtimeAsync(bool? showResultShape)
    {
        var session = new ScriptedRealtimeSession(
            [[
                new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDelta) { ResponseId = "resp-1", Text = "done" },
                new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDone) { ResponseId = "resp-1" }
            ]]);
        var chat = new FakeChatClient();
        var definition = TestAgentFactory.CreateDefinition(Definition(showResultShape), chat)
            .WithTransport(AgentModelTransportMode.Realtime);
        definition = definition with { Clients = definition.Clients with { Realtime = new RealtimeClientConfig
        {
            Override = ClientOverride<IRealtimeClient>.Borrow(new FakeRealtimeClient(session), "test", "local", "test.realtime")
        } } };
        await using (var runtime = await new AgentRuntimeBuilder()
                         .WithEventComposition(TestEventApplication.Composition)
                         .WithHostAutoApproval()
                         .AddAgent("assistant", definition)
                         .BuildAsync())
        {
            await runtime.RunAsync("go");
        }

        Assert.Empty(chat.CapturedRequests);
        return session;
    }

    private static AgentConfig Definition(bool? showResultShape) => new AgentConfig
    {
        Name = "assistant",
        MaxAgenticIterations = 5,
        ToolOutputs = new ToolOutputConfig { ShowResultShape = showResultShape }
    }.WithToolHarness<ShapeTools>();

    private sealed record ToolText(string Name, string Description);

    private sealed class CapturingChatClient() : DelegatingChatClient(new FakeChatClient())
    {
        public FakeChatClient Fake => (FakeChatClient)InnerClient;
        public List<IReadOnlyList<AITool>> Tools { get; } = [];

        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Tools.Add(options?.Tools?.ToArray() ?? []);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Tools.Add(options?.Tools?.ToArray() ?? []);
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
    }

    private sealed class FakeRealtimeClient(ScriptedRealtimeSession session) : IRealtimeClient
    {
        public Task<IRealtimeClientSession> CreateSessionAsync(
            RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default)
        {
            session.Options = options;
            return Task.FromResult<IRealtimeClientSession>(session);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    /// <summary>Records the session options and every message sent; answers each response from the next batch.</summary>
    private sealed class ScriptedRealtimeSession(IReadOnlyList<IReadOnlyList<RealtimeServerMessage>> batches) : IRealtimeClientSession
    {
        private int _batch;

        public RealtimeSessionOptions? Options { get; set; }

        public List<RealtimeClientMessage> Sent { get; } = [];

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_batch >= batches.Count)
                yield break;
            foreach (var message in batches[_batch++])
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return message;
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

#pragma warning restore MEAI001
