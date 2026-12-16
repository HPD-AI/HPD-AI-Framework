using System.Runtime.CompilerServices;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

#pragma warning disable MEAI001

/// <summary>A realtime agent's audio: its spoken output passes through live, and uploaded MP3s still reach the model.</summary>
public sealed class RealtimeAgentAudioTests : AgentTestBase
{
    [Fact]
    public async Task OutputAudio_ReachesModelTurnMiddlewareAndTheTurnsEvents_LiveOnly_NeverTheJournal()
    {
        var session = new ScriptedSession(
            new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputAudioTranscriptionDelta)
            {
                ResponseId = "resp-1",
                Text = "Hi there."
            },
            new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputAudioDelta)
            {
                ResponseId = "resp-1",
                Audio = Convert.ToBase64String([1, 2, 3, 4])
            },
            new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputAudioDelta)
            {
                ResponseId = "resp-1",
                Audio = Convert.ToBase64String([5, 6])
            },
            new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputAudioDone) { ResponseId = "resp-1" },
            new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
            {
                ResponseId = "resp-1",
                Status = RealtimeResponseStatus.Completed
            });
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var spy = new AudioSpyMiddleware();
        var agent = TestAgentFactory.CreateWithMiddlewaresAndSessionStore(
            DefaultConfig(), store, middlewares: [spy], circuitBreakerThreshold: 10);
        var events = new List<AgentEvent>();
        using var subscription = agent.Subscribe<AgentEvent>(evt =>
        {
            lock (events)
                events.Add(evt);
            return ValueTask.CompletedTask;
        });

        ThreadKey first;

        try
        {
            first = (await agent.CreateSessionAsync("session-audio", cancellationToken: TestCancellationToken)).Key;
            await agent.RunAsync("Say hi.", first.SessionId, first.ThreadId, runConfig: RealtimeRun(session),
                cancellationToken: TestCancellationToken);
        }
        finally
        {
            await agent.DisposeAsync();
        }

        Assert.Equal(3, spy.AudioUpdates);
        AgentEvent[] captured;
        lock (events)
            captured = [.. events];
        var audio = captured.OfType<AssistantAudioDeltaEvent>().ToArray();
        Assert.Equal(3, audio.Length);
        Assert.Equal([1, 2, 3, 4], audio[0].Audio);
        Assert.Equal([5, 6], audio[1].Audio);
        Assert.True(audio[2].IsFinal);
        var assistantMessageId = captured.OfType<TextMessageStartEvent>().Single(evt => evt.Role == "assistant").MessageId;
        Assert.All(audio, evt => Assert.Equal(assistantMessageId, evt.MessageId));
        Assert.All(audio, evt => Assert.Equal("resp-1", evt.ResponseId));

        // The journal keeps the transcript as the message text, and none of the audio.
        var journal = await store.CollectThreadEventsAsync(first.SessionId, first.ThreadId, TestCancellationToken);
        Assert.NotNull(journal);
        Assert.DoesNotContain(journal, evt => evt is AssistantAudioDeltaEvent);
        var thread = await store.ProjectThreadAsync(first.SessionId, first.ThreadId, ThreadProjectionPurpose.ThreadHistory, TestCancellationToken);
        Assert.Equal("Hi there.", thread!.Messages.Single(message => message.Role == ChatRole.Assistant).Text);
    }

    [Fact]
    public async Task UploadedMp3_OnARealtimeAgent_IsConvertedToPcmAndSent()
    {
        var mp3 = await File.ReadAllBytesAsync(FindRepoFile(
            ["test", "HPD-Agent.Tests", "Content", "Fixtures", "freesound_community-how-are-you-doing-today-103598.mp3"]));
        var session = new ScriptedSession(
            new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDelta)
            {
                ResponseId = "resp-mp3",
                Text = "I am well."
            },
            new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDone) { ResponseId = "resp-mp3" },
            new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
            {
                ResponseId = "resp-mp3",
                Status = RealtimeResponseStatus.Completed
            });
        var agent = TestAgentFactory.Create(circuitBreakerThreshold: 10);

        try
        {
            await agent.RunAsync(
                new UserMessagesInputEvent
                {
                    Messages = [new ChatMessage(ChatRole.User, [AudioContent.Mp3(mp3)]) { MessageId = "uploaded" }],
                    RunConfig = RealtimeRun(session)
                },
                TestCancellationToken);
        }
        finally
        {
            await agent.DisposeAsync();
        }

        Assert.Equal("audio/pcm", session.Options?.InputAudioFormat?.MediaType);
        Assert.Equal(24000, session.Options?.InputAudioFormat?.SampleRate);
        var append = Assert.Single(session.Sent.OfType<InputAudioBufferAppendRealtimeClientMessage>());
        Assert.Equal("audio/pcm", append.Content.MediaType);
        Assert.True(append.Content.Data.Length > mp3.Length);
        Assert.Single(session.Sent.OfType<InputAudioBufferCommitRealtimeClientMessage>());
        Assert.Single(session.Sent.OfType<CreateResponseRealtimeClientMessage>());
    }

    private static AgentRunConfig RealtimeRun(ScriptedSession session) => new()
    {
        Clients = new AgentClientsConfigOverrides {
            Transport = AgentModelTransportMode.Realtime,
            Realtime = RealtimeClientConfigOverrides.FromDefinition(new RealtimeClientConfig
            {
                Override = ClientOverride<IRealtimeClient>.Borrow(new ScriptedClient(session), "test", "local", "test.realtime")
            })
        }
    };

    private static string FindRepoFile(string[] relativeParts, [CallerFilePath] string sourceFile = "")
    {
        var current = new DirectoryInfo(Path.GetDirectoryName(sourceFile)!);
        while (current is not null)
        {
            var candidate = Path.Combine([current.FullName, .. relativeParts]);
            if (File.Exists(candidate))
                return candidate;
            current = current.Parent;
        }

        throw new FileNotFoundException($"Could not find repo file '{Path.Combine(relativeParts)}'.");
    }

    private sealed class AudioSpyMiddleware : IAgentMiddleware
    {
        public int AudioUpdates;

        public async IAsyncEnumerable<AgentModelUpdate>? WrapModelTurnStreamingAsync(
            AgentModelTurnRequest request,
            Func<AgentModelTurnRequest, IAsyncEnumerable<AgentModelUpdate>> handler,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var update in handler(request).WithCancellation(cancellationToken))
            {
                if (update is AgentAudioDeltaUpdate)
                    Interlocked.Increment(ref AudioUpdates);
                yield return update;
            }
        }
    }

    private sealed class ScriptedClient(ScriptedSession session) : IRealtimeClient
    {
        public Task<IRealtimeClientSession> CreateSessionAsync(
            RealtimeSessionOptions? options = null,
            CancellationToken cancellationToken = default)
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

    private sealed class ScriptedSession(params RealtimeServerMessage[] messages) : IRealtimeClientSession
    {
        private readonly Queue<RealtimeServerMessage> _messages = new(messages);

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
            while (_messages.TryDequeue(out var message))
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
