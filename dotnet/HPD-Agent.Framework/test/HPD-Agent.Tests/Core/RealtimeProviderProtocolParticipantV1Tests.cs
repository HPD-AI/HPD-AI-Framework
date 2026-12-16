using System.Runtime.CompilerServices;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

#pragma warning disable MEAI001

public sealed class RealtimeProviderProtocolParticipantV1Tests
{
    [Fact]
    public async Task Participant_owns_explicit_session_lifecycle_and_disposal()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
        {
            ResponseId = "resp-lifecycle",
            Status = RealtimeResponseStatus.Completed
        });
        var participant = new RealtimeProviderProtocolParticipantV1();
        Assert.Equal(RealtimeProviderProtocolPhaseV1.Created, participant.Snapshot.Phase);
        _ = await ReadUpdatesAsync(participant.RunAsync(CreateRequest(session)));
        Assert.Equal(RealtimeProviderProtocolPhaseV1.SessionOpen, participant.Snapshot.Phase);
        Assert.Equal(1, participant.Snapshot.SeenMessageCount);
        await participant.DisposeAsync();
        Assert.Equal(RealtimeProviderProtocolPhaseV1.Disposed, participant.Snapshot.Phase);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await ReadUpdatesAsync(participant.RunAsync(CreateRequest(session))));
    }

    [Fact]
    public async Task RunAsync_SendsMessagesAndResponseRequest()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
        {
            ResponseId = "resp-1",
            Status = RealtimeResponseStatus.Completed
        });
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);

        var updates = await ReadUpdatesAsync(executor.RunAsync(request));

        // The message joins the session's conversation; the response request carries no input, so it answers that.
        Assert.Collection(
            session.Sent,
            message =>
            {
                var item = Assert.IsType<CreateConversationItemRealtimeClientMessage>(message).Item!;
                Assert.Equal(ChatRole.User, item.Role);
                Assert.Equal("Use math.", Assert.Single(item.Contents.OfType<TextContent>()).Text);
            },
            message =>
            {
                var createResponse = Assert.IsType<CreateResponseRealtimeClientMessage>(message);
                Assert.Equal("Be precise.", createResponse.Instructions);
                Assert.Null(createResponse.Items);
            });

        var lifecycle = Assert.IsType<AgentResponseLifecycleUpdate>(Assert.Single(updates));
        Assert.Equal(AgentModelResponseState.Completed, lifecycle.State);
        Assert.Equal("resp-1", lifecycle.ResponseId);
    }

    [Fact]
    public async Task RunAsync_SendsCompatibleAudioThroughInputBufferAndTextAsAConversationItem()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
        {
            ResponseId = "resp-1",
            Status = RealtimeResponseStatus.Completed
        });
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(
            session,
            [
                new ChatMessage(
                    ChatRole.User,
                    [
                        new TextContent("Please answer this audio."),
                        new AudioContent(new byte[] { 1, 2, 3, 4 }, "audio/pcm;rate=16000")
                    ])
                {
                    MessageId = "audio-user-1"
                }
            ]);

        _ = await ReadUpdatesAsync(executor.RunAsync(request));

        Assert.NotNull(session.Options?.InputAudioFormat);
        Assert.Equal("audio/pcm", session.Options.InputAudioFormat.MediaType);
        Assert.Equal(16000, session.Options.InputAudioFormat.SampleRate);
        Assert.Collection(
            session.Sent,
            message =>
            {
                var item = Assert.IsType<CreateConversationItemRealtimeClientMessage>(message).Item!;
                Assert.Equal("audio-user-1", item.Id);
                Assert.Equal(ChatRole.User, item.Role);
                Assert.Equal("Please answer this audio.", Assert.Single(item.Contents.OfType<TextContent>()).Text);
                Assert.Empty(item.Contents.OfType<AudioContent>());
                Assert.Empty(item.Contents.OfType<DataContent>());
            },
            message =>
            {
                var append = Assert.IsType<InputAudioBufferAppendRealtimeClientMessage>(message);
                Assert.Equal("audio/pcm", append.Content.MediaType);
                Assert.Equal([1, 2, 3, 4], append.Content.Data.ToArray());
            },
            message => Assert.IsType<InputAudioBufferCommitRealtimeClientMessage>(message),
            message => Assert.Null(Assert.IsType<CreateResponseRealtimeClientMessage>(message).Items));
    }

    [Fact]
    public async Task RunAsync_RejectsInputAudioItCannotConvert()
    {
        var session = new FakeRealtimeSession();
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(
            session,
            [
                new ChatMessage(
                    ChatRole.User,
                    [
                        AudioContent.Ogg(new byte[] { 1, 2, 3 })
                    ])
            ]);

        var error = await Assert.ThrowsAsync<NotSupportedException>(
            () => ReadUpdatesAsync(executor.RunAsync(request)));

        Assert.Contains("supports input audio/mpeg", error.Message);
        Assert.Null(session.Options);
        Assert.Empty(session.Sent);
    }

    [Fact]
    public async Task RunAsync_ConvertsUploadedMp3ToPcmBeforeSessionSetupAndSending()
    {
        var mp3 = await AudioContent.FromFileAsync(FindRepoFile(
            ["test", "HPD-Agent.Tests", "Content", "Fixtures", "freesound_community-how-are-you-doing-today-103598.mp3"]));
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(ResponseDone("resp-mp3"));
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(
            session,
            [
                new ChatMessage(ChatRole.User, [new DataContent(mp3.Data, MimeTypeRegistry.AudioMpeg) { Name = mp3.Name }])
                {
                    MessageId = "uploaded-mp3"
                }
            ]);

        _ = await ReadUpdatesAsync(executor.RunAsync(request));

        Assert.NotNull(session.Options?.InputAudioFormat);
        Assert.Equal("audio/pcm", session.Options.InputAudioFormat.MediaType);
        Assert.Equal(24000, session.Options.InputAudioFormat.SampleRate);
        var append = Assert.IsType<InputAudioBufferAppendRealtimeClientMessage>(session.Sent[0]);
        Assert.Equal("audio/pcm", append.Content.MediaType);
        Assert.True(append.Content.Data.Length > mp3.Data.Length);
        Assert.IsType<InputAudioBufferCommitRealtimeClientMessage>(session.Sent[1]);
        Assert.IsType<CreateResponseRealtimeClientMessage>(session.Sent[2]);
    }

    // Found from this source file, so it works wherever the build output goes.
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

    [Fact]
    public async Task RunAsync_MapsRealtimeTextAudioAndFinalToolUpdate()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDelta)
        {
            ResponseId = "resp-text",
            Text = "hello"
        });
        session.ServerMessages.Enqueue(new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputAudioDelta)
        {
            ResponseId = "resp-audio",
            Audio = Convert.ToBase64String([1, 2, 3])
        });
        session.ServerMessages.Enqueue(new ResponseOutputItemRealtimeServerMessage(RealtimeServerMessageType.ResponseOutputItemDone)
        {
            ResponseId = "resp-tool",
            Item = new RealtimeConversationItem(
                [
                    new FunctionCallContent(
                        "call-add",
                        "Add",
                        new Dictionary<string, object?> { ["left"] = 2, ["right"] = 3 })
                ])
        });
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);

        var updates = await ReadUpdatesAsync(executor.RunAsync(request));

        var text = Assert.IsType<AgentTextDeltaUpdate>(updates[0]);
        Assert.Equal("hello", text.Text);
        Assert.Equal("resp-text", text.ResponseId);

        var audio = Assert.IsType<AgentAudioDeltaUpdate>(updates[1]);
        Assert.Equal([1, 2, 3], audio.Audio.ToArray());
        Assert.Equal("resp-audio", audio.ResponseId);

        var tool = Assert.IsType<AgentToolCallUpdate>(updates[2]);
        Assert.True(tool.IsFinal);
        Assert.Equal("resp-tool", tool.ResponseId);
        Assert.Equal("call-add", tool.Call.CallId);
        Assert.Equal("Add", tool.Call.Name);
        Assert.Equal(3, updates.Count);
    }

    [Fact]
    public async Task RunAsync_MapsRealtimeInputTranscriptionUpdates()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new InputAudioTranscriptionRealtimeServerMessage(RealtimeServerMessageType.InputAudioTranscriptionDelta)
        {
            ItemId = "item-user",
            ContentIndex = 0,
            Transcription = "hello"
        });
        session.ServerMessages.Enqueue(new InputAudioTranscriptionRealtimeServerMessage(RealtimeServerMessageType.InputAudioTranscriptionCompleted)
        {
            ItemId = "item-user",
            ContentIndex = 0,
            Transcription = "hello there"
        });
        session.ServerMessages.Enqueue(new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDone)
        {
            ResponseId = "resp-final"
        });
        var transcriptionOptions = new TranscriptionOptions
        {
            ModelId = "whisper-1",
            SpeechLanguage = "en"
        };
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session) with
        {
            RunConfig = new AgentRunConfig
            {
                Clients = new AgentClientsConfigOverrides { Realtime = RealtimeClientConfigOverrides.FromDefinition(new RealtimeClientConfig
                {
                    Transcription = new RealtimeTranscriptionRunConfig
                    {
                        ModelName = transcriptionOptions.ModelId,
                        SpeechLanguage = transcriptionOptions.SpeechLanguage,
                        Prompt = transcriptionOptions.Prompt
                    }
                }) }
            }
        };

        var updates = await ReadUpdatesAsync(executor.RunAsync(request));

        Assert.Equal(transcriptionOptions.ModelId, session.Options?.TranscriptionOptions?.ModelId);
        Assert.Equal(transcriptionOptions.SpeechLanguage, session.Options?.TranscriptionOptions?.SpeechLanguage);
        Assert.Collection(
            updates,
            update =>
            {
                var transcript = Assert.IsType<AgentInputTranscriptUpdate>(update);
                Assert.Equal(AgentInputTranscriptStage.Partial, transcript.Stage);
                Assert.Equal("hello", transcript.Text);
                Assert.Equal("item-user", transcript.ItemId);
                Assert.Equal(0, transcript.ContentIndex);
            },
            update =>
            {
                var transcript = Assert.IsType<AgentInputTranscriptUpdate>(update);
                Assert.Equal(AgentInputTranscriptStage.Final, transcript.Stage);
                Assert.Equal("hello there", transcript.Text);
                Assert.True(transcript.IsFinal);
            },
            update =>
            {
                var text = Assert.IsType<AgentTextDeltaUpdate>(update);
                Assert.True(text.IsFinal);
            });
    }

    [Fact]
    public async Task RunAsync_TextDone_KeepsReadingUntilResponseDoneAndCapturesInputTranscript()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDone)
        {
            ResponseId = "resp-final"
        });
        session.ServerMessages.Enqueue(new InputAudioTranscriptionRealtimeServerMessage(RealtimeServerMessageType.InputAudioTranscriptionCompleted)
        {
            ItemId = "item-user",
            ContentIndex = 0,
            Transcription = "How are you doing today?"
        });
        session.ServerMessages.Enqueue(ResponseDone("resp-final"));
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);

        var updates = await ReadUpdatesAsync(executor.RunAsync(request));

        Assert.Collection(
            updates,
            update =>
            {
                var text = Assert.IsType<AgentTextDeltaUpdate>(update);
                Assert.True(text.IsFinal);
            },
            update =>
            {
                var transcript = Assert.IsType<AgentInputTranscriptUpdate>(update);
                Assert.Equal(AgentInputTranscriptStage.Final, transcript.Stage);
                Assert.Equal("How are you doing today?", transcript.Text);
                Assert.Equal("item-user", transcript.ItemId);
            },
            update =>
            {
                var lifecycle = Assert.IsType<AgentResponseLifecycleUpdate>(update);
                Assert.Equal(AgentModelResponseState.Completed, lifecycle.State);
                Assert.Equal("resp-final", lifecycle.ResponseId);
            });
    }

    [Fact]
    public async Task RunAsync_ResponseDone_DrainsLateInputTranscriptForInputAudio()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
        {
            ResponseId = "resp-final",
            Status = RealtimeResponseStatus.Completed
        });
        session.ServerMessages.Enqueue(new InputAudioTranscriptionRealtimeServerMessage(RealtimeServerMessageType.InputAudioTranscriptionCompleted)
        {
            ItemId = "audio-user-1",
            ContentIndex = 0,
            Transcription = "How are you doing today?"
        });
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(
            session,
            [
                new ChatMessage(
                    ChatRole.User,
                    [new AudioContent(new byte[] { 1, 2, 3, 4 }, "audio/pcm;rate=16000")])
                {
                    MessageId = "audio-user-1"
                }
            ],
            new AgentRunConfig
            {
                Clients = new AgentClientsConfigOverrides { Realtime = RealtimeClientConfigOverrides.FromDefinition(new RealtimeClientConfig
                {
                    Transcription = new RealtimeTranscriptionRunConfig { ModelName = "whisper-1" }
                }) }
            });

        var updates = await ReadUpdatesAsync(executor.RunAsync(request));

        Assert.Collection(
            updates,
            update =>
            {
                var lifecycle = Assert.IsType<AgentResponseLifecycleUpdate>(update);
                Assert.Equal(AgentModelResponseState.Completed, lifecycle.State);
            },
            update =>
            {
                var transcript = Assert.IsType<AgentInputTranscriptUpdate>(update);
                Assert.Equal(AgentInputTranscriptStage.Final, transcript.Stage);
                Assert.Equal("How are you doing today?", transcript.Text);
                Assert.Equal("audio-user-1", transcript.ItemId);
            });
    }

    [Fact]
    public async Task RunAsync_MapsRealtimeInputTranscriptionFailure()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new InputAudioTranscriptionRealtimeServerMessage(RealtimeServerMessageType.InputAudioTranscriptionFailed)
        {
            ItemId = "item-user",
            Error = new ErrorContent("could not transcribe")
            {
                ErrorCode = "transcription.failed"
            }
        });
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);

        var updates = await ReadUpdatesAsync(executor.RunAsync(request));

        var transcript = Assert.IsType<AgentInputTranscriptUpdate>(Assert.Single(updates));
        Assert.Equal(AgentInputTranscriptStage.Failed, transcript.Stage);
        Assert.Equal("item-user", transcript.ItemId);
        Assert.Contains("transcription.failed", transcript.Error?.Message);
    }

    [Fact]
    public async Task RunAsync_MapsRealtimeErrorUpdate()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new ErrorRealtimeServerMessage
        {
            OriginatingMessageId = "client-msg-1",
            Error = new ErrorContent("provider failed")
            {
                ErrorCode = "provider.error"
            }
        });
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);

        var updates = await ReadUpdatesAsync(executor.RunAsync(request));

        var error = Assert.IsType<AgentResponseLifecycleUpdate>(Assert.Single(updates));
        Assert.Equal(AgentModelResponseState.Failed, error.State);
        Assert.Equal("client-msg-1", error.ResponseId);
        Assert.Contains("provider.error", error.Error?.Message);
    }

    [Fact]
    public async Task RunAsync_FinalToolCall_ReadsTheResponseToItsEnd()
    {
        // A provider runs one response at a time: the turn returns only once the response with the tool call ended, so
        // the tool results' response is asked for after it, and no event of it is left for the next read.
        var session = new HangingAfterToolRealtimeSession();
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);

        var reading = ReadUpdatesAsync(executor.RunAsync(request));
        await Task.Delay(200);
        Assert.False(reading.IsCompleted);
        Assert.True(session.ContinuationReached);

        session.EndResponse();
        var updates = await reading.WaitAsync(TimeSpan.FromSeconds(5));
        var tool = Assert.IsType<AgentToolCallUpdate>(updates[0]);
        Assert.True(tool.IsFinal);
        Assert.Equal("call-add", tool.Call.CallId);
        var done = Assert.IsType<AgentResponseLifecycleUpdate>(updates[^1]);
        Assert.Equal(AgentModelResponseState.Completed, done.State);
    }

    [Fact]
    public async Task ToolResults_TheirResponseIsReadByTheNextRun_NotTheEndOfTheToolCallsResponse()
    {
        // The tool call's response ends after its call; the tool results' response then speaks. Reading the first to its
        // end keeps the second's text in the run that asked for it (no response is left running under the next turn).
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(ToolCallDone("resp-tool", "call-add"));
        session.ServerMessages.Enqueue(ResponseDone("resp-tool"));
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);

        var first = await ReadUpdatesAsync(executor.RunAsync(request));
        Assert.Single(first.OfType<AgentToolCallUpdate>());
        Assert.Empty(session.ServerMessages);

        await executor.SubmitToolResultsAsync([new FunctionResultContent("call-add", 5)], request);
        session.ServerMessages.Enqueue(new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDelta)
        {
            ResponseId = "resp-answer",
            Text = "It is 5."
        });
        session.ServerMessages.Enqueue(ResponseDone("resp-answer"));

        var second = await ReadUpdatesAsync(executor.RunAsync(request));
        Assert.Equal("It is 5.", Assert.Single(second.OfType<AgentTextDeltaUpdate>()).Text);
        Assert.Equal("resp-answer", Assert.Single(second.OfType<AgentResponseLifecycleUpdate>()).ResponseId);
    }

    [Fact]
    public async Task RunAsync_TextDone_DoesNotDuplicatePriorTextDelta()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDelta)
        {
            ResponseId = "resp-final",
            Text = "The final answer is 20."
        });
        session.ServerMessages.Enqueue(new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputTextDone)
        {
            ResponseId = "resp-final",
            Text = "The final answer is 20."
        });
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);

        var updates = await ReadUpdatesAsync(executor.RunAsync(request));

        Assert.Collection(
            updates,
            update =>
            {
                var text = Assert.IsType<AgentTextDeltaUpdate>(update);
                Assert.False(text.IsFinal);
                Assert.Equal("The final answer is 20.", text.Text);
            },
            update =>
            {
                var text = Assert.IsType<AgentTextDeltaUpdate>(update);
                Assert.True(text.IsFinal);
                Assert.Empty(text.Text);
            });
    }

    [Fact]
    public async Task RunAsync_ExistingSession_SendsOnlyMessagesItHasNotSeen()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
        {
            ResponseId = "resp-1",
            Status = RealtimeResponseStatus.Completed
        });
        session.ServerMessages.Enqueue(new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
        {
            ResponseId = "resp-2",
            Status = RealtimeResponseStatus.Completed
        });
        var executor = new RealtimeProviderProtocolParticipantV1();
        var firstUser = new ChatMessage(ChatRole.User, "Use math.")
        {
            MessageId = "user-1"
        };
        // The first turn's reply is the assistant message assistant-1, whose tool call's result goes to the session.
        var request = CreateRequest(session, [firstUser]) with { ReplyMessageId = "assistant-1" };

        _ = await ReadUpdatesAsync(executor.RunAsync(request));
        await executor.SubmitToolResultsAsync([new FunctionResultContent("call-add", 5)], request, requestResponse: false);
        session.Sent.Clear();

        var priorAssistant = new ChatMessage(
            ChatRole.Assistant,
            [
                new FunctionCallContent(
                    "call-add",
                    "Add",
                    new Dictionary<string, object?> { ["left"] = 2, ["right"] = 3 })
            ])
        {
            MessageId = "assistant-1"
        };
        var priorTool = new ChatMessage(
            ChatRole.Tool,
            [
                new FunctionResultContent("call-add", 5)
            ])
        {
            MessageId = "tool-1"
        };
        var secondUser = new ChatMessage(ChatRole.User, "Now add 10 and 7.")
        {
            MessageId = "user-2"
        };
        var followUpRequest = CreateRequest(
            session,
            [firstUser, priorAssistant, priorTool, secondUser]);

        _ = await ReadUpdatesAsync(executor.RunAsync(followUpRequest));

        var sentResponseRequests = session.Sent
            .OfType<CreateResponseRealtimeClientMessage>()
            .ToList();

        // The session made the reply and was sent the result and the first message: only the new question goes.
        Assert.Null(Assert.Single(sentResponseRequests).Items);
        var sentItem = Assert.Single(session.Sent.OfType<CreateConversationItemRealtimeClientMessage>()).Item!;
        Assert.Equal(ChatRole.User, sentItem.Role);
        Assert.Equal("Now add 10 and 7.", Assert.Single(sentItem.Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task RunAsync_AnotherConversation_GetsASessionOfItsOwn_AndTheSameConversationKeepsIt()
    {
        var session = new FakeRealtimeSession();
        for (var i = 0; i < 3; i++)
            session.ServerMessages.Enqueue(ResponseDone($"resp-{i}"));
        var executor = new RealtimeProviderProtocolParticipantV1();
        var first = new ChatMessage(ChatRole.User, "Thread A.") { MessageId = "a-1" };

        _ = await ReadUpdatesAsync(executor.RunAsync(CreateRequest(session, [first]) with { ReplyMessageId = "a-2" }));
        _ = await ReadUpdatesAsync(executor.RunAsync(CreateRequest(session,
            [first, new(ChatRole.Assistant, "Reply A.") { MessageId = "a-2" }, new(ChatRole.User, "More A.") { MessageId = "a-3" }])));
        Assert.Equal(0, session.Disposals);

        // A request sharing no message with the session is another conversation: a new session, given all of it.
        session.Sent.Clear();
        _ = await ReadUpdatesAsync(executor.RunAsync(CreateRequest(session, [new(ChatRole.User, "Thread B.") { MessageId = "b-1" }])));
        Assert.Equal(1, session.Disposals);
        var item = Assert.Single(session.Sent.OfType<CreateConversationItemRealtimeClientMessage>()).Item!;
        Assert.Equal("Thread B.", Assert.Single(item.Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task SubmitToolResultsAsync_SendsRealtimeFunctionResultAndCreatesNextResponse()
    {
        var session = new FakeRealtimeSession();
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);
        _ = await ReadUpdatesAsync(executor.RunAsync(request));
        session.Sent.Clear();

        await executor.SubmitToolResultsAsync(
            [new FunctionResultContent("call-add", 5)],
            request);

        Assert.Collection(
            session.Sent,
            message =>
            {
                var createItem = Assert.IsType<CreateConversationItemRealtimeClientMessage>(message);
                var result = Assert.Single(createItem.Item.Contents.OfType<FunctionResultContent>());
                Assert.Equal("call-add", result.CallId);
                Assert.Equal(5, result.Result);
            },
            message => Assert.IsType<CreateResponseRealtimeClientMessage>(message));
    }

    [Fact]
    public async Task SubmitToolResultsAsync_TwoConsecutiveCycles_DoesNotDuplicateResponseRequests()
    {
        var session = new FakeRealtimeSession();
        session.ServerMessages.Enqueue(ToolCallDone("resp-add-1", "call-add-1"));
        session.ServerMessages.Enqueue(ResponseDone("resp-add-1"));
        session.ServerMessages.Enqueue(ToolCallDone("resp-add-2", "call-add-2"));
        session.ServerMessages.Enqueue(ResponseDone("resp-add-2"));
        var executor = new RealtimeProviderProtocolParticipantV1();
        var request = CreateRequest(session);

        var firstUpdates = await ReadUpdatesAsync(executor.RunAsync(request));
        var firstTool = Assert.Single(firstUpdates.OfType<AgentToolCallUpdate>());
        Assert.Equal("call-add-1", firstTool.Call.CallId);
        Assert.Equal(1, session.Sent.OfType<CreateResponseRealtimeClientMessage>().Count());

        await executor.SubmitToolResultsAsync(
            [new FunctionResultContent("call-add-1", 5)],
            request);
        Assert.Equal(2, session.Sent.OfType<CreateResponseRealtimeClientMessage>().Count());

        var sentCountBeforeSecondRun = session.Sent.Count;
        var secondUpdates = await ReadUpdatesAsync(executor.RunAsync(request));
        var secondTool = Assert.Single(secondUpdates.OfType<AgentToolCallUpdate>());
        Assert.Equal("call-add-2", secondTool.Call.CallId);
        Assert.Equal(sentCountBeforeSecondRun, session.Sent.Count);

        await executor.SubmitToolResultsAsync(
            [new FunctionResultContent("call-add-2", 7)],
            request);

        var resultItems = session.Sent
            .OfType<CreateConversationItemRealtimeClientMessage>()
            .SelectMany(message => message.Item.Contents)
            .OfType<FunctionResultContent>()
            .Select(result => result.CallId)
            .ToArray();

        Assert.Equal(["call-add-1", "call-add-2"], resultItems);
        Assert.Equal(3, session.Sent.OfType<CreateResponseRealtimeClientMessage>().Count());
    }

    private static AgentModelTurnRequest CreateRequest(
        IRealtimeClientSession session,
        IReadOnlyList<ChatMessage>? messages = null,
        AgentRunConfig? runConfig = null)
    {
        messages ??= new List<ChatMessage>
        {
            new(ChatRole.User, "Use math.")
        };

        return new AgentModelTurnRequest
        {
            Transport = AgentModelTransport.Realtime,
            RealtimeModel = new FakeRealtimeClient(session),
            Messages = messages,
            Options = new ChatOptions
            {
                Instructions = "Be precise."
            },
            RunConfig = runConfig,
            State = AgentLoopState.InitialSafe(
                messages,
                "run-realtime",
                "RealtimeTestAgent"),
            Iteration = 0
        };
    }

    private static async Task<List<AgentModelUpdate>> ReadUpdatesAsync(
        IAsyncEnumerable<AgentModelUpdate> updates)
    {
        var result = new List<AgentModelUpdate>();
        await foreach (var update in updates)
        {
            result.Add(update);
        }

        return result;
    }

    private static ResponseOutputItemRealtimeServerMessage ToolCallDone(string responseId, string callId)
        => new(RealtimeServerMessageType.ResponseOutputItemDone)
        {
            ResponseId = responseId,
            Item = new RealtimeConversationItem(
                [
                    new FunctionCallContent(
                        callId,
                        "Add",
                        new Dictionary<string, object?> { ["left"] = 2, ["right"] = 3 })
                    ])
        };

    private static ResponseCreatedRealtimeServerMessage ResponseDone(string responseId)
        => new(RealtimeServerMessageType.ResponseDone)
        {
            ResponseId = responseId,
            Status = RealtimeResponseStatus.Completed
        };

    private sealed class FakeRealtimeClient(IRealtimeClientSession session) : IRealtimeClient
    {
        public Task<IRealtimeClientSession> CreateSessionAsync(
            RealtimeSessionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (session is FakeRealtimeSession fakeSession)
            {
                fakeSession.Options = options;
            }
            else if (session is HangingAfterToolRealtimeSession hangingSession)
            {
                hangingSession.Options = options;
            }

            return Task.FromResult<IRealtimeClientSession>(session);
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private sealed class FakeRealtimeSession : IRealtimeClientSession
    {
        public RealtimeSessionOptions? Options { get; set; }

        public List<RealtimeClientMessage> Sent { get; } = [];

        public Queue<RealtimeServerMessage> ServerMessages { get; } = [];

        public Task SendAsync(
            RealtimeClientMessage message,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            while (ServerMessages.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return ServerMessages.Dequeue();
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public int Disposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HangingAfterToolRealtimeSession : IRealtimeClientSession
    {
        public RealtimeSessionOptions? Options { get; set; }

        public bool ContinuationReached { get; private set; }

        public List<RealtimeClientMessage> Sent { get; } = [];

        public Task SendAsync(
            RealtimeClientMessage message,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ResponseOutputItemRealtimeServerMessage(RealtimeServerMessageType.ResponseOutputItemDone)
            {
                ResponseId = "resp-tool",
                Item = new RealtimeConversationItem(
                    [
                        new FunctionCallContent(
                            "call-add",
                            "Add",
                            new Dictionary<string, object?> { ["left"] = 2, ["right"] = 3 })
                    ])
            };

            ContinuationReached = true;
            await _ended.Task.WaitAsync(TimeSpan.FromMinutes(5), cancellationToken);
            yield return new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
            {
                ResponseId = "resp-tool",
                Status = RealtimeResponseStatus.Completed
            };
        }

        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void EndResponse() => _ended.TrySetResult();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public ValueTask DisposeAsync()
            => ValueTask.CompletedTask;
    }

}

#pragma warning restore MEAI001
