using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent;
using HPD.Agent.Workflows;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>
/// The model of the lead agent: calls the tool for the lead, and answers any other agent that borrows it. Records the
/// instructions of every call, which say who was asking.
/// </summary>
public sealed class LeadModel(string tool) : IChatClient
{
    public ConcurrentQueue<(string? Instructions, ChatOptions? Options)> Calls { get; } = new();

    public ConcurrentQueue<string> Results { get; } = new();

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("lead", null, "lead-model") : null;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Calls.Enqueue((options?.Instructions, options?.Clone()));
        var result = messages.Last().Contents.OfType<FunctionResultContent>().FirstOrDefault();
        if (result is not null)
            Results.Enqueue(result.Result?.ToString() ?? string.Empty);
        AIContent content = options?.Instructions?.Contains("Lead.", StringComparison.Ordinal) != true
            ? new TextContent("borrowed answer")
            : result is null
                ? new FunctionCallContent($"call-{Calls.Count}", tool, new Dictionary<string, object?> { ["input"] = "go" })
                : new TextContent("done");
        yield return new ChatResponseUpdate(ChatRole.Assistant, [content])
            { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop };
        await Task.CompletedTask;
    }
}

public sealed class WorkflowClientBorrowingTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // "researcher" has no model of its own; "writer" has one.
    private static async Task<(LeadModel Lead, ContentClient Writer, AgentTurnResult Turn)> Run(
        AgentClientInheritance? inheritance = null, ChatClientConfig? chat = null)
    {
        var lead = new LeadModel("Report");
        var writer = ContentClient.Text("own answer");
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowClientBorrowingTests).Assembly.GetName().Name!)
            .WithPermissions()
            .AddAgent("lead", new AgentConfig { Name = "lead", SystemInstructions = "Lead." }
                .WithChatClient(lead)
                .WithToolHarness<ReportHarness>(), isDefault: true)
            .AddAgent("researcher", new AgentConfig { Name = "researcher", SystemInstructions = "Research." })
            .AddAgent("writer", new AgentConfig { Name = "writer", SystemInstructions = "Write." }.WithChatClient(writer))
            .BuildAsync();
        var overrides = new WorkflowRunConfig { ClientInheritance = inheritance };
        if (chat is not null)
            overrides.Clients = overrides.Clients with { Chat = ChatClientConfigOverrides.FromDefinition(chat) };

        var turn = await runtime.RunAsync(
            "Write the report.",
            (await runtime.CreateSessionAsync()).SessionId,
            runConfig: new AgentRunConfig
            {
                Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove },
                FeatureRunConfigs = [overrides]
            }).WaitAsync(Wait);
        return (lead, writer, turn);
    }

    private static int CallsFrom(LeadModel lead, string instructions) =>
        lead.Calls.Count(call => call.Instructions?.Contains(instructions, StringComparison.Ordinal) == true);

    [Fact]
    public async Task AnAgentWithNoModelBorrowsTheCallers_AndOneWithItsOwnKeepsIt()
    {
        var (lead, writer, turn) = await Run(chat: new ChatClientConfig { Temperature = 0.3 });

        Assert.Equal("done", turn.Text);
        Assert.Equal("own answer", Assert.Single(lead.Results));
        Assert.Equal(1, CallsFrom(lead, "Research."));
        Assert.Equal(0, CallsFrom(lead, "Write."));
        Assert.Single(writer.Calls);
        // The override still applies to a borrowed model.
        var borrowed = lead.Calls.Single(call => call.Instructions!.Contains("Research.", StringComparison.Ordinal));
        Assert.Equal(0.3f, borrowed.Options!.Temperature);
        Assert.Equal(0.3f, writer.Calls.Single().Options!.Temperature);
    }

    [Fact]
    public async Task AnEntryCanMakeEveryAgentBorrow()
    {
        var (lead, writer, turn) = await Run(
            new AgentClientInheritance { Chat = ClientFamilyInheritanceMode.InheritResolved });

        Assert.Equal("done", turn.Text);
        Assert.Equal(1, CallsFrom(lead, "Write."));
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public async Task AnEntryCanForbidBorrowing()
    {
        var (lead, _, turn) = await Run(new AgentClientInheritance { Chat = ClientFamilyInheritanceMode.UseOwn });

        Assert.Equal("done", turn.Text);
        Assert.Equal(0, CallsFrom(lead, "Research."));
        Assert.StartsWith("Error invoking function 'Report'", Assert.Single(lead.Results));
    }
}
