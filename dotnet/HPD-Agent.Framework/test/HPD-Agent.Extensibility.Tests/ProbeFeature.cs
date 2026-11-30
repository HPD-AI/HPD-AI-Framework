using System.Runtime.CompilerServices;
using HPD.Agent;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

[DurableEvent(Required = true)]
[EventType("PROBE_NOTE")]
public sealed record ProbeNoteEvent(string Text) : AgentEvent;

[DurableEvent(Required = true)]
[EventType("PROBE_APPROVAL_REQUEST")]
public sealed record ProbeApprovalRequestEvent(string ApprovalId, string SourceName)
    : AgentEvent, IAgentRequestEvent<ProbeApprovalResponseEvent>
{
    public string RequestId => ApprovalId;
}

[DurableEvent(Required = true)]
[EventType("PROBE_APPROVAL_RESPONSE")]
public sealed record ProbeApprovalResponseEvent(string ApprovalId, string SourceName, bool Approved)
    : AgentEvent, IAgentResponseEvent
{
    public string RequestId => ApprovalId;
}

/// <summary>A feature as another package would write it.</summary>
public sealed class ProbeFeature(List<string>? disposals = null, string name = "probe") : IAgentRuntimeFeature
{
    public AgentRuntimeFeatureContext Context { get; private set; } = null!;

    public int Builds { get; private set; }

    public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken)
    {
        Context = context;
        Builds++;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        disposals?.Add(name);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Answers with a fixed text and remembers the instructions it was given.</summary>
public sealed class FixedClient(string answer) : IChatClient
{
    public List<string?> Instructions { get; } = [];

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fixed", null, "model") : null;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Instructions.Add(options?.Instructions);
        yield return new ChatResponseUpdate(ChatRole.Assistant, answer)
            { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop };
        await Task.CompletedTask;
    }
}
