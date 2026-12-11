using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Builders;
using HPD.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>What one model call was given.</summary>
public sealed record ModelCall(
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<string> Tools,
    ChatToolMode? ToolMode,
    ChatResponseFormat? Format,
    string? Instructions)
{
    public ChatOptions? Options { get; init; }
}

/// <summary>Answers each call with the contents its script gives.</summary>
public sealed class ContentClient(Func<int, AIContent[]> script) : IChatClient
{
    private int _calls;

    public ConcurrentQueue<ModelCall> Calls { get; } = new();

    public static ContentClient Text(params string[] answers) =>
        new(call => [new TextContent(answers[Math.Min(call, answers.Length - 1)])]);

    public static ContentClient Calls_(params (string Tool, string Json)[] calls) => new(call =>
    {
        var (tool, json) = calls[Math.Min(call, calls.Length - 1)];
        return [new FunctionCallContent($"call-{call}", tool,
            JsonSerializer.Deserialize<Dictionary<string, object?>>(json))];
    });

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("content", null, "model") : null;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var call = Interlocked.Increment(ref _calls) - 1;
        Calls.Enqueue(new ModelCall(
            messages.ToList(),
            options?.Tools?.Select(tool => tool.Name).ToList() ?? [],
            options?.ToolMode,
            options?.ResponseFormat,
            options?.Instructions)
        { Options = options?.Clone() });
        // A model that is called again and again has not had its turn ended.
        if (call > 6)
            throw new InvalidOperationException("The turn did not end.");
        yield return new ChatResponseUpdate(ChatRole.Assistant, script(call))
            { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop };
        await Task.CompletedTask;
    }
}

public sealed record Verdict([property: Description("Whether it can be published")] bool Approved, int Score, string Notes);

public sealed record Refund(decimal Amount);

public sealed record Question(string Text);

public sealed class WorkflowOutputTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private static async Task<AgentRuntime> Runtime(
        string id, GraphBuilder workflow, params (string Name, IChatClient Client)[] agents)
    {
        var builder = new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowOutputTests).Assembly.GetName().Name!);
        foreach (var (name, client) in agents)
        {
            builder.AddAgent(
                name,
                new AgentConfig { Name = name, SystemInstructions = "Answer." }.WithChatClient(client),
                isDefault: name == agents[0].Name);
        }

        return await builder.AddWorkflow(id, workflow).BuildAsync();
    }

    // Every tool call a model is shown must be followed by its result, or a provider refuses the request.
    private static void AssertToolCallsAreAnswered(ModelCall call)
    {
        var results = call.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
            .Select(result => result.CallId).ToHashSet();
        Assert.All(
            call.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>(),
            toolCall => Assert.Contains(toolCall.CallId, results));
    }

    private static GraphBuilder Review(StructuredOutputMode mode) => AgentWorkflow.Create("review")
        .AddAgent("write", "writer")
        .AddAgent("review", "reviewer", node => node.StructuredOutput<Verdict>(mode, Json))
        .AddAgent("publish", "publisher")
        .Start("write")
        .Output("publish")
        .From("write").To("review").Done()
        .From("review").To("write").WhenFalse("approved").Done()
        .From("review").To("publish").WhenTrue("approved").Done();

    [Theory]
    [InlineData(StructuredOutputMode.Native)]
    [InlineData(StructuredOutputMode.Tool)]
    public async Task StructuredOutput_RoutesOnItsProperties_AcrossALoop(StructuredOutputMode mode)
    {
        const string no = """{"approved":false,"score":2,"notes":"too short"}""";
        const string yes = """{"approved":true,"score":9,"notes":"good"}""";
        var writer = ContentClient.Text("draft 1", "draft 2");
        var reviewer = mode == StructuredOutputMode.Native
            ? ContentClient.Text(no, yes)
            : ContentClient.Calls_(("return_result", no), ("return_result", yes));
        var publisher = ContentClient.Text("published");
        await using var runtime = await Runtime(
            "review", Review(mode), ("writer", writer), ("reviewer", reviewer), ("publisher", publisher));

        var result = await runtime.RunWorkflowAsync("review", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("published", result.Output);
        Assert.Equal(2, reviewer.Calls.Count);
        Assert.Contains("too short", writer.Calls.ElementAt(1).Messages[^1].Text);
        Assert.Contains("\"score\":2", writer.Calls.ElementAt(1).Messages[^1].Text);
        var first = reviewer.Calls.First();
        if (mode == StructuredOutputMode.Native)
        {
            var format = Assert.IsType<ChatResponseFormatJson>(first.Format);
            Assert.Contains("approved", format.Schema!.Value.GetRawText());
            Assert.DoesNotContain("return_result", first.Tools);
        }
        else
        {
            Assert.Contains("return_result", first.Tools);
            Assert.Equal(ChatToolMode.RequireAny, first.ToolMode);
            Assert.Null(first.Format);
        }

        // The writer and the publisher are asked for plain text.
        Assert.All(writer.Calls.Concat(publisher.Calls), call => Assert.Null(call.Format));
        AssertToolCallsAreAnswered(reviewer.Calls.ElementAt(1));
    }

    [Fact]
    public async Task UnionOutput_RoutesOnTheShapeChosen()
    {
        var triage = ContentClient.Calls_(("return_Refund", """{"amount":12.5}"""));
        var refunds = ContentClient.Text("refunded");
        var support = ContentClient.Text("answered");
        await using var runtime = await Runtime(
            "union",
            AgentWorkflow.Create("union")
                .AddAgent("triage", "triage", node => node.UnionOutput<Refund, Question>(Json))
                .AddAgent("refund", "refunds")
                .AddAgent("answer", "support")
                .Start("triage")
                .Output("refund", "answer")
                .From("triage").To("refund").WhenEquals("matched_type", "Refund").Done()
                .From("triage").To("answer").WhenEquals("matched_type", "Question").Done(),
            ("triage", triage), ("refunds", refunds), ("support", support));

        var result = await runtime.RunWorkflowAsync("union", "my money").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("refunded", result.Output);
        Assert.Empty(support.Calls);
        Assert.Contains("return_Refund", triage.Calls.Single().Tools);
        Assert.Contains("return_Question", triage.Calls.Single().Tools);
        Assert.Contains("\"amount\":12.5", refunds.Calls.Single().Messages[^1].Text);
    }

    private static GraphBuilder Desk() => AgentWorkflow.Create("desk")
        .AddAgent("triage", "triage", node => node
            .Handoff("billing", "Charges and refunds")
            .Handoff("tech", "Faults"))
        .AddAgent("billing", "billing")
        .AddAgent("tech", "tech")
        .Start("triage")
        .Output("billing", "tech")
        .From("triage").To("billing").WhenEquals("handoff_target", "billing").Done()
        .From("triage").To("tech").WhenEquals("handoff_target", "tech").Done();

    [Fact]
    public async Task Handoff_RunsOnlyTheChosenTarget_AndEndsTheTurnAtOnce()
    {
        var triage = ContentClient.Calls_(("handoff_to_tech", "{}"));
        var billing = ContentClient.Text("billed");
        var tech = ContentClient.Text("fixed");
        await using var runtime = await Runtime(
            "desk", Desk(), ("triage", triage), ("billing", billing), ("tech", tech));
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        var result = await runtime.RunWorkflowAsync("desk", "it is broken", sessionId).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("fixed", result.Output);
        Assert.Empty(billing.Calls);
        var call = triage.Calls.Single();
        Assert.Contains("handoff_to_billing", call.Tools);
        Assert.Contains("Charges and refunds", call.Instructions);
        // The target gets the request, not the routing.
        Assert.Equal("it is broken", tech.Calls.Single().Messages[^1].Text);
    }

    [Fact]
    public async Task AReusedThread_CanBeSentOnAfterAnOutputTool()
    {
        var triage = ContentClient.Calls_(("handoff_to_tech", "{}"));
        await using var runtime = await Runtime(
            "desk",
            AgentWorkflow.Create("desk")
                .AddAgent("triage", "triage", node => node
                    .UseOwnThread(ThreadRetention.Reuse)
                    .Handoff("tech", "Faults"))
                .AddAgent("tech", "tech")
                .Start("triage")
                .Output("tech")
                .From("triage").To("tech").WhenEquals("handoff_target", "tech").Done(),
            ("triage", triage), ("tech", ContentClient.Text("fixed")));
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        var first = await runtime.RunWorkflowAsync("desk", "one", sessionId).Completion.WaitAsync(Wait);
        var second = await runtime.RunWorkflowAsync("desk", "two", sessionId).Completion.WaitAsync(Wait);

        Assert.True(first.Success && second.Success, first.Error ?? second.Error);
        Assert.Equal(2, triage.Calls.Count);
        AssertToolCallsAreAnswered(triage.Calls.ElementAt(1));
    }

    [Theory]
    [InlineData(StructuredOutputMode.Native)]
    [InlineData(StructuredOutputMode.Tool)]
    public async Task AnAnswerOfTheWrongShape_FailsTheNode(StructuredOutputMode mode)
    {
        await using var runtime = await Runtime(
            "one",
            AgentWorkflow.Create("one")
                .AddAgent("review", "reviewer", node => node.StructuredOutput<Verdict>(mode, Json))
                .Start("review"),
            ("reviewer", ContentClient.Text("I would rather chat")));

        var result = await runtime.RunWorkflowAsync("one", "go").Completion.WaitAsync(Wait);

        Assert.Equal(WorkflowOutcome.Failed, result.Outcome);
        Assert.Contains("node 'review'", result.Error);
    }

    [Fact]
    public async Task OutputsAreSavedInTheWorkflowFile()
    {
        var config = GraphConfigSerializer.DeserializeConfig(
            """
            graphId: desk
            name: desk
            start: [triage]
            output: [billing, review]
            nodes:
              triage:
                agentId: triage
                handoff:
                  billing: Charges and refunds
                  review: Everything else
              billing: { agentId: billing }
              review:
                agentId: reviewer
                outputMode: Tool
                output:
                  type: object
                  properties: { approved: { type: boolean } }
                  required: [approved]
            edges:
              - { from: triage, to: billing, when: { type: FieldEquals, field: handoff_target, value: billing } }
              - { from: triage, to: review, when: { type: FieldEquals, field: handoff_target, value: review } }
            """,
            HpdConfigFormat.Yaml,
            new GraphDocumentOptions { NodeKinds = [new AgentNodeKind()] })!;
        var builder = new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowOutputTests).Assembly.GetName().Name!);
        var triage = ContentClient.Calls_(("handoff_to_review", "{}"));
        var reviewer = ContentClient.Calls_(("return_result", """{"approved":true}"""));
        foreach (var (name, client) in new (string, IChatClient)[]
                 { ("triage", triage), ("billing", ContentClient.Text("billed")), ("reviewer", reviewer) })
        {
            builder.AddAgent(name, new AgentConfig { Name = name }.WithChatClient(client), isDefault: name == "triage");
        }

        await using var runtime = await builder.AddWorkflow("desk", config).BuildAsync();

        var result = await runtime.RunWorkflowAsync("desk", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("{\"approved\":true}", result.Output);
    }

    [Fact]
    public async Task BrokenOutputSettingsStopTheRuntimeFromBuilding()
    {
        async Task<string> Error(GraphBuilder workflow) => (await Assert.ThrowsAsync<WorkflowInvalidException>(
            () => Runtime("w", workflow, ("a", ContentClient.Text("x"))))).Message;

        Assert.Contains("no edge leads there", await Error(AgentWorkflow.Create("w")
            .AddAgent("one", "a", node => node.Handoff("two", "Two"))
            .Start("one")));
        Assert.Contains("needs a condition", await Error(AgentWorkflow.Create("w")
            .AddAgent("one", "a", node => node.Handoff("two", "Two"))
            .AddAgent("two", "a")
            .Start("one")
            .Output("two")
            .From("one").To("two").Done()));
        Assert.Throws<InvalidOperationException>(() => AgentWorkflow.Create("w")
            .AddAgent("one", "a", node => node.StructuredOutput<Verdict>(serializerOptions: Json).Handoff("two", "Two")));
        Assert.Throws<ArgumentException>(() => AgentWorkflow.Create("w")
            .AddAgent("one", "a", node => node.StructuredOutput<int[]>(serializerOptions: Json)));
    }
}
