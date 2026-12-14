#pragma warning disable MEAI001
#pragma warning disable OPENAI002
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Providers.Audio.OpenAI;
using Microsoft.Extensions.AI;
using Sdk = OpenAI.Realtime;

namespace HPD.Agent.Voice.Tests.Providers;

/// <summary>
/// The OpenAI realtime session maps what Microsoft.Extensions.AI 11.1 does not: a delete of a conversation item, its
/// acknowledgement, and the client event an error is about.
/// </summary>
public sealed class OpenAIRealtimeSessionMessagesTests
{
    [Fact]
    public async Task ADelete_IsSentAsConversationItemDelete_WithItsEventId_AndOtherMessagesAsTheyAre()
    {
        var inner = new InnerSession();
        await using var session = new OpenAIRealtimeSessionMessages(inner);

        await session.SendAsync(new DeleteConversationItemRealtimeClientMessage("item-9") { MessageId = "delete_1" });
        var commit = new InputAudioBufferCommitRealtimeClientMessage { MessageId = "commit_1" };
        await session.SendAsync(commit);

        var raw = inner.Sent[0];
        Assert.Equal(typeof(RealtimeClientMessage), raw.GetType());
        Assert.Equal("delete_1", raw.MessageId);
        using var json = JsonDocument.Parse(Assert.IsType<string>(raw.RawRepresentation));
        Assert.Equal("conversation.item.delete", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("item-9", json.RootElement.GetProperty("item_id").GetString());
        Assert.Same(commit, inner.Sent[1]);
    }

    [Fact]
    public async Task AnAssistantMessage_IsSentWithOutputText_AndOtherItemsAsMeaiMapsThem()
    {
        var inner = new InnerSession();
        await using var session = new OpenAIRealtimeSessionMessages(inner);

        await session.SendAsync(new CreateConversationItemRealtimeClientMessage(
            new RealtimeConversationItem([new TextContent("We do take walk-ins.")], "item_abc", ChatRole.Assistant)) { MessageId = "create_1" });
        var user = new CreateConversationItemRealtimeClientMessage(
            new RealtimeConversationItem([new TextContent("Saturday?")], "item_def", ChatRole.User));
        await session.SendAsync(user);
        var call = new CreateConversationItemRealtimeClientMessage(
            new RealtimeConversationItem([new FunctionCallContent("call_1", "Hours")], role: ChatRole.Assistant));
        await session.SendAsync(call);

        var raw = inner.Sent[0];
        Assert.Equal(typeof(RealtimeClientMessage), raw.GetType());
        Assert.Equal("create_1", raw.MessageId);
        using var json = JsonDocument.Parse(Assert.IsType<string>(raw.RawRepresentation));
        Assert.Equal("conversation.item.create", json.RootElement.GetProperty("type").GetString());
        var item = json.RootElement.GetProperty("item");
        Assert.Equal("item_abc", item.GetProperty("id").GetString());
        Assert.Equal("message", item.GetProperty("type").GetString());
        Assert.Equal("assistant", item.GetProperty("role").GetString());
        var content = Assert.Single(item.GetProperty("content").EnumerateArray().ToList());
        Assert.Equal("output_text", content.GetProperty("type").GetString());
        Assert.Equal("We do take walk-ins.", content.GetProperty("text").GetString());
        Assert.Same(user, inner.Sent[1]);
        Assert.Same(call, inner.Sent[2]);
    }

    [Fact]
    public async Task TheProvidersDeletedEvent_BecomesTheAcknowledgement_AndAnErrorNamesTheClientEventItIsAbout()
    {
        var deleted = Read("""{"type":"conversation.item.deleted","event_id":"event_1","item_id":"item-9"}""");
        var error = Read("""{"type":"error","event_id":"event_2","error":{"type":"invalid_request_error","code":"item_not_found","message":"No such item.","event_id":"delete_1"}}""");
        var other = new RealtimeServerMessage { Type = RealtimeServerMessageType.RawContentOnly, RawRepresentation = new object() };
        var inner = new InnerSession
        {
            Server =
            [
                new RealtimeServerMessage { Type = RealtimeServerMessageType.RawContentOnly, RawRepresentation = deleted },
                new ErrorRealtimeServerMessage { MessageId = "event_2", Error = new ErrorContent("No such item."), RawRepresentation = error },
                other
            ]
        };
        await using var session = new OpenAIRealtimeSessionMessages(inner);

        var messages = new List<RealtimeServerMessage>();
        await foreach (var message in session.GetStreamingResponseAsync())
            messages.Add(message);

        var acknowledged = Assert.IsType<ConversationItemDeletedRealtimeServerMessage>(messages[0]);
        Assert.Equal("item-9", acknowledged.ItemId);
        Assert.Equal(ConversationItemDeletedRealtimeServerMessage.MessageType, acknowledged.Type);
        Assert.Equal("delete_1", Assert.IsType<ErrorRealtimeServerMessage>(messages[1]).OriginatingMessageId);
        Assert.Same(other, messages[2]);
    }

    [Fact]
    public async Task TheRealtimeClient_GivesSessionsThatMapTheseMessages_AndATranscriptionModel()
    {
        var inner = new InnerClient();
        using var client = new OpenAIRealtimeTranscriptionDefaults(inner);
        var options = new RealtimeSessionOptions { TranscriptionOptions = new TranscriptionOptions() };

        await using var session = await client.CreateSessionAsync(options);

        Assert.IsType<OpenAIRealtimeSessionMessages>(session);
        Assert.Equal(OpenAIAudioProvider.DefaultRealtimeInputTranscriptionModel, options.TranscriptionOptions.ModelId);
        Assert.Same(inner.Session, session.GetService(typeof(InnerSession)));
    }

    [Fact]
    public void TheRealtimeClient_DeclaresItsStreamingUsageSemantics()
    {
        using var client = new OpenAIRealtimeTranscriptionDefaults(new InnerClient());

        var declaration = Assert.IsType<HPD.Agent.Providers.ProviderStreamingUsageSemanticsDeclaration>(
            client.GetService(typeof(HPD.Agent.Providers.ProviderStreamingUsageSemanticsDeclaration)));

        Assert.Equal(HPD.Agent.Providers.ProviderClientFamily.Realtime, declaration.Family);
        Assert.Equal(HPD.Agent.UsageUpdateSemantics.CumulativeSnapshot, declaration.Semantics);
        Assert.Null(client.GetService(typeof(HPD.Agent.Providers.ProviderStreamingUsageSemanticsDeclaration), "keyed"));
    }

    private static Sdk.RealtimeServerUpdate Read(string json) =>
        ModelReaderWriter.Read<Sdk.RealtimeServerUpdate>(BinaryData.FromString(json))!;

    private sealed class InnerClient : IRealtimeClient
    {
        public InnerSession Session { get; } = new();

        public Task<IRealtimeClientSession> CreateSessionAsync(
            RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IRealtimeClientSession>(Session);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class InnerSession : IRealtimeClientSession
    {
        public List<RealtimeClientMessage> Sent { get; } = [];

        public RealtimeServerMessage[] Server { get; init; } = [];

        public RealtimeSessionOptions? Options => null;

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var message in Server)
            {
                await Task.Yield();
                yield return message;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
