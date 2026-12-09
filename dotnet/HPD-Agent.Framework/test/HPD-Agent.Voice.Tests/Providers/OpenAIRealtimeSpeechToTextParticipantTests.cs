using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Agent.Providers.Audio.OpenAI;
using HPD.Agent.Voice.Providers;

namespace HPD.Agent.Voice.Tests.Providers;

/// <summary>The OpenAI realtime transcription participant: commit correlation, empty commits and server turn detection (D16).</summary>
public sealed class OpenAIRealtimeSpeechToTextParticipantTests
{
    [Fact]
    public async Task ManualCommit_SendsNoTurnDetection_AndTheFinalNamesItsCommit()
    {
        var socket = Ready(serverVad: false);
        await using var participant = Create(socket);
        await participant.ConnectAsync(Request());

        using (var update = JsonDocument.Parse(socket.Sent[0]))
            Assert.Equal(JsonValueKind.Null, update.RootElement.GetProperty("session").GetProperty("audio").GetProperty("input")
                .GetProperty("turn_detection").ValueKind);

        await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(1, new byte[480]));
        var dispatch = await participant.CommitAsync(new() { OperationId = "c1" });
        Assert.Equal(StreamingSpeechToTextCommitDispatchOutcome.DispatchedOutcomeUnknown, dispatch.Outcome);
        using (var commit = JsonDocument.Parse(socket.Sent[^1]))
        {
            Assert.Equal("input_audio_buffer.commit", commit.RootElement.GetProperty("type").GetString());
            Assert.False(string.IsNullOrEmpty(commit.RootElement.GetProperty("event_id").GetString()));
        }

        socket.EnqueueJson(new { type = "input_audio_buffer.committed", item_id = "item-1" });
        socket.EnqueueJson(new { type = "conversation.item.input_audio_transcription.delta", item_id = "item-1", content_index = 0, delta = "hel" });
        socket.EnqueueJson(new { type = "conversation.item.input_audio_transcription.completed", item_id = "item-1", content_index = 0, transcript = "hello" });
        socket.EnqueueClose();
        var observations = await ReadAllAsync(participant);

        Assert.Equal(
            [
                (StreamingSpeechToTextObservationKind.PartialTranscript, "hel", "c1"),
                (StreamingSpeechToTextObservationKind.CommittedTranscript, "hello", "c1"),
                (StreamingSpeechToTextObservationKind.SessionClosed, null, null)
            ],
            observations.Select(o => (o.Kind, o.Text, o.CommitOperationId)));
    }

    [Theory]
    [InlineData("https://example.test/v1", "wss://example.test/v1/realtime?intent=transcription")]
    [InlineData("https://example.test/v1/", "wss://example.test/v1/realtime?intent=transcription")]
    [InlineData("http://localhost:8080/v1", "ws://localhost:8080/v1/realtime?intent=transcription")]
    public async Task Connect_OpensATranscriptionSession_ByIntent_NotByModel(string endpoint, string expected)
    {
        // "?model=gpt-live-transcribe" opens a conversation session, which OpenAI refuses for transcription models
        // (the first real call); the model goes in session.audio.input.transcription.model instead.
        var socket = Ready(serverVad: false, model: "gpt-live-transcribe");
        await using var participant = new OpenAIRealtimeSpeechToTextParticipant(
            "secret", new Uri(endpoint), new OpenAISttOptions(), socketFactory: () => socket,
            shutdownTimeout: TimeSpan.FromSeconds(1));
        await participant.ConnectAsync(Request() with { ModelId = "gpt-live-transcribe" });

        Assert.Equal(new Uri(expected), socket.ConnectedTo);
        Assert.DoesNotContain("model=", socket.ConnectedTo!.Query, StringComparison.Ordinal);
        using var update = JsonDocument.Parse(socket.Sent[0]);
        Assert.Equal("gpt-live-transcribe", update.RootElement.GetProperty("session").GetProperty("audio").GetProperty("input")
            .GetProperty("transcription").GetProperty("model").GetString());
    }

    [Fact]
    public async Task OverlappingCommits_AreEachNamedByTheirOwnFinal()
    {
        var socket = Ready(serverVad: false);
        await using var participant = Create(socket);
        await participant.ConnectAsync(Request());

        await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(1, new byte[480]));
        await participant.CommitAsync(new() { OperationId = "c1" });
        await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(2, new byte[480]));
        await participant.CommitAsync(new() { OperationId = "c2" }); // before c1's transcript

        socket.EnqueueJson(new { type = "input_audio_buffer.committed", item_id = "item-1" });
        socket.EnqueueJson(new { type = "input_audio_buffer.committed", item_id = "item-2" });
        socket.EnqueueJson(new { type = "conversation.item.input_audio_transcription.completed", item_id = "item-2", content_index = 0, transcript = "two" });
        socket.EnqueueJson(new { type = "conversation.item.input_audio_transcription.completed", item_id = "item-1", content_index = 0, transcript = "one" });
        socket.EnqueueClose();
        var finals = (await ReadAllAsync(participant)).Where(o => o.Kind == StreamingSpeechToTextObservationKind.CommittedTranscript);

        Assert.Equal([("two", "c2"), ("one", "c1")], finals.Select(o => (o.Text, o.CommitOperationId)));
    }

    [Fact]
    public async Task CommitsWhoseTranscriptNeverCame_StopCountingAfterTheCommitTimeout_AndALateTranscriptStillNamesItsCommit()
    {
        var socket = Ready(serverVad: false);
        var clock = new SteppedClock();
        await using var participant = new OpenAIRealtimeSpeechToTextParticipant(
            "secret", new Uri("https://example.test/v1"), new OpenAISttOptions(), socketFactory: () => socket,
            shutdownTimeout: TimeSpan.FromSeconds(1), commitTimeout: TimeSpan.FromSeconds(5), timeProvider: clock);
        await participant.ConnectAsync(Request());

        ulong sequence = 0;
        for (var i = 1; i <= 16; i++)
        {
            await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(++sequence, new byte[480]));
            await participant.CommitAsync(new() { OperationId = "c" + i });
        }
        await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(++sequence, new byte[480]));
        // Sixteen transcripts owed: the limit holds within the timeout.
        await Assert.ThrowsAsync<InvalidOperationException>(() => participant.CommitAsync(new() { OperationId = "c17" }).AsTask());

        // None came: after the timeout they no longer count, so a lost transcript does not use the limit up for good.
        clock.Advance(TimeSpan.FromSeconds(5));
        await participant.CommitAsync(new() { OperationId = "c17" });

        // The first commit's transcript, late, is still matched to it (the leg drops it if its turn went).
        socket.EnqueueJson(new { type = "input_audio_buffer.committed", item_id = "item-1" });
        socket.EnqueueJson(new { type = "conversation.item.input_audio_transcription.completed", item_id = "item-1", content_index = 0, transcript = "late" });
        socket.EnqueueClose();
        var finals = (await ReadAllAsync(participant)).Where(o => o.Kind == StreamingSpeechToTextObservationKind.CommittedTranscript);
        Assert.Equal([("late", "c1")], finals.Select(o => (o.Text, o.CommitOperationId)));
    }

    private sealed class SteppedClock : TimeProvider
    {
        private long _ticks = TimeSpan.FromHours(1).Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    [Fact]
    public async Task AnEmptyCommit_IsHarmless()
    {
        var socket = Ready(serverVad: false);
        await using var participant = Create(socket);
        await participant.ConnectAsync(Request());
        var sentAfterConnect = socket.Sent.Count;

        // No audio since the last commit: nothing is sent.
        var skipped = await participant.CommitAsync(new() { OperationId = "c0" });
        Assert.Equal(StreamingSpeechToTextCommitDispatchOutcome.Empty, skipped.Outcome);
        Assert.Equal(sentAfterConnect, socket.Sent.Count);

        // Too little audio for OpenAI: input_audio_buffer_commit_empty answers the commit with an empty final, not an error.
        await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(1, new byte[2]));
        await participant.CommitAsync(new() { OperationId = "c1" });
        string eventId;
        using (var commit = JsonDocument.Parse(socket.Sent[^1]))
            eventId = commit.RootElement.GetProperty("event_id").GetString()!;
        socket.EnqueueJson(new { type = "error", error = new { type = "invalid_request_error", code = "input_audio_buffer_commit_empty", message = "buffer too small", event_id = eventId } });
        socket.EnqueueJson(new { type = "error", error = new { type = "invalid_request_error", code = "input_audio_buffer_commit_empty", message = "not ours", event_id = "other" } });
        socket.EnqueueClose();
        var observations = await ReadAllAsync(participant);

        Assert.Equal(StreamingSpeechToTextParticipantState.Stopped, participant.State);
        Assert.Equal(
            [(StreamingSpeechToTextObservationKind.CommittedTranscript, "", "c1"), (StreamingSpeechToTextObservationKind.SessionClosed, null, null)],
            observations.Select(o => (o.Kind, o.Text, o.CommitOperationId)));
    }

    [Fact]
    public async Task AFailedItem_AnswersItsCommit_AsARecoverableError_AndOtherErrorsCarryTheirCode()
    {
        var socket = Ready(serverVad: false);
        await using var participant = Create(socket);
        await participant.ConnectAsync(Request());
        await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(1, new byte[480]));
        await participant.CommitAsync(new() { OperationId = "c1" });

        socket.EnqueueJson(new { type = "input_audio_buffer.committed", item_id = "item-1" });
        socket.EnqueueJson(new { type = "conversation.item.input_audio_transcription.failed", item_id = "item-1", content_index = 0, error = new { message = "nope" } });
        socket.EnqueueJson(new { type = "error", error = new { code = "rate_limit_exceeded", message = "slow down" } });
        socket.EnqueueClose();
        var observations = await ReadAllAsync(participant);

        Assert.Equal(StreamingSpeechToTextObservationKind.Error, observations[0].Kind);
        Assert.Equal(OpenAIRealtimeSpeechToTextParticipant.TranscriptionFailedCode, observations[0].SafeCode);
        Assert.Equal("c1", observations[0].CommitOperationId);
        Assert.Equal("rate_limit_exceeded", observations[1].SafeCode);
    }

    [Fact]
    public async Task ManualCommit_AServerCommitWithNoCommitSent_IsACorrelationError()
    {
        var socket = Ready(serverVad: false);
        await using var participant = Create(socket);
        await participant.ConnectAsync(Request());

        socket.EnqueueJson(new { type = "input_audio_buffer.committed", item_id = "item-1" });
        socket.EnqueueClose();
        var observations = await ReadAllAsync(participant);

        Assert.Equal("openai-realtime-correlation-failed", observations[0].SafeCode);
    }

    [Fact]
    public async Task ProviderTurnDetection_ForGptTranscribe_SendsServerVad_AndTakesTheServersCommits()
    {
        var socket = Ready(serverVad: true);
        await using var participant = Create(socket);
        await participant.ConnectAsync(Request() with
        {
            CommitStrategy = StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection
        });

        using (var update = JsonDocument.Parse(socket.Sent[0]))
        {
            var turnDetection = update.RootElement.GetProperty("session").GetProperty("audio").GetProperty("input").GetProperty("turn_detection");
            Assert.Equal("server_vad", turnDetection.GetProperty("type").GetString());
            Assert.Equal(OpenAIRealtimeSpeechToTextParticipant.ServerVadSilenceDurationMs, turnDetection.GetProperty("silence_duration_ms").GetInt32());
        }
        await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(1, new byte[480]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => participant.CommitAsync(new() { OperationId = "c1" }).AsTask());

        socket.EnqueueJson(new { type = "input_audio_buffer.speech_started", item_id = "item-1" });
        socket.EnqueueJson(new { type = "input_audio_buffer.speech_stopped", item_id = "item-1" });
        socket.EnqueueJson(new { type = "input_audio_buffer.committed", item_id = "item-1" });
        socket.EnqueueJson(new { type = "conversation.item.input_audio_transcription.completed", item_id = "item-1", content_index = 0, transcript = "hi" });
        socket.EnqueueClose();
        var observations = await ReadAllAsync(participant);

        var final = Assert.Single(observations, o => o.Kind == StreamingSpeechToTextObservationKind.CommittedTranscript);
        Assert.Equal("hi", final.Text);
        Assert.Null(final.CommitOperationId);
        Assert.DoesNotContain(socket.Sent.Select(Encoding.UTF8.GetString), m => m.Contains("input_audio_buffer.commit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProviderTurnDetection_UsesTheServerVadSettingsOfTheProviderOptions()
    {
        var socket = Ready(serverVad: true);
        await using var participant = new OpenAIRealtimeSpeechToTextParticipant(
            "secret", new Uri("https://example.test/v1"),
            new OpenAISttOptions
            {
                ServerVadThreshold = 0.7,
                ServerVadPrefixPaddingMilliseconds = 300,
                ServerVadSilenceDurationMilliseconds = 500
            },
            socketFactory: () => socket, shutdownTimeout: TimeSpan.FromSeconds(1));
        await participant.ConnectAsync(Request() with
        {
            CommitStrategy = StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection
        });

        using var update = JsonDocument.Parse(socket.Sent[0]);
        var turnDetection = update.RootElement.GetProperty("session").GetProperty("audio").GetProperty("input").GetProperty("turn_detection");
        Assert.Equal(0.7, turnDetection.GetProperty("threshold").GetDouble());
        Assert.Equal(300, turnDetection.GetProperty("prefix_padding_ms").GetInt32());
        Assert.Equal(500, turnDetection.GetProperty("silence_duration_ms").GetInt32());
    }

    [Theory]
    [InlineData(1.5, null, null)]
    [InlineData(null, -1, null)]
    [InlineData(null, null, 0)]
    public async Task ServerVadSettingsOutOfRange_AreRefused(double? threshold, int? prefix, int? silence)
    {
        await using var participant = new OpenAIRealtimeSpeechToTextParticipant(
            "secret", new Uri("https://example.test/v1"),
            new OpenAISttOptions
            {
                ServerVadThreshold = threshold,
                ServerVadPrefixPaddingMilliseconds = prefix,
                ServerVadSilenceDurationMilliseconds = silence
            },
            socketFactory: () => new ScriptedSocket(), shutdownTimeout: TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => participant.ConnectAsync(Request()).AsTask());
    }

    [Fact]
    public async Task TheConnectRequestsCommitTimeout_ReplacesTheDefault()
    {
        var socket = Ready(serverVad: false);
        var clock = new SteppedClock();
        await using var participant = new OpenAIRealtimeSpeechToTextParticipant(
            "secret", new Uri("https://example.test/v1"), new OpenAISttOptions(), socketFactory: () => socket,
            shutdownTimeout: TimeSpan.FromSeconds(1), timeProvider: clock);
        await participant.ConnectAsync(Request() with { CommitTimeout = TimeSpan.FromSeconds(1) });

        ulong sequence = 0;
        for (var i = 1; i <= 16; i++)
        {
            await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(++sequence, new byte[480]));
            await participant.CommitAsync(new() { OperationId = "c" + i });
        }
        await participant.WriteAudioAsync(new StreamingSpeechToTextAudioChunk(++sequence, new byte[480]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => participant.CommitAsync(new() { OperationId = "c17" }).AsTask());

        clock.Advance(TimeSpan.FromSeconds(1)); // not the default 5 s
        await participant.CommitAsync(new() { OperationId = "c17" });
    }

    [Fact]
    public async Task ProviderTurnDetection_IsRefusedForTheRealtimeOnlyModel()
    {
        await using var participant = Create(new ScriptedSocket());

        await Assert.ThrowsAsync<NotSupportedException>(() => participant.ConnectAsync(Request() with
        {
            ModelId = "gpt-live-transcribe",
            CommitStrategy = StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection
        }).AsTask());
    }

    private static ScriptedSocket Ready(bool serverVad, string model = "gpt-transcribe")
    {
        var socket = new ScriptedSocket();
        socket.EnqueueJson(new { type = "session.created", session = new { id = "sess-1" } });
        object turnDetection = serverVad ? new { type = "server_vad" } : null!;
        socket.EnqueueRaw(JsonSerializer.Serialize(new
        {
            type = "session.updated",
            session = new
            {
                id = "sess-1",
                type = "transcription",
                audio = new
                {
                    input = new Dictionary<string, object?>
                    {
                        ["format"] = new { type = "audio/pcm", rate = 24_000 },
                        ["transcription"] = new { model },
                        ["turn_detection"] = turnDetection
                    }
                }
            }
        }));
        return socket;
    }

    private static OpenAIRealtimeSpeechToTextParticipant Create(ScriptedSocket socket) =>
        new("secret", new Uri("https://example.test/v1"), new OpenAISttOptions(), socketFactory: () => socket,
            shutdownTimeout: TimeSpan.FromSeconds(1));

    private static StreamingSpeechToTextConnectRequest Request() => new()
    {
        ModelId = "gpt-transcribe",
        AudioFormat = new StreamingSpeechToTextAudioFormat { SampleRateHz = 24_000, ChannelCount = 1, BitsPerSample = 16 }
    };

    private static async Task<List<StreamingSpeechToTextObservation>> ReadAllAsync(IStreamingSpeechToTextParticipant participant)
    {
        var all = new List<StreamingSpeechToTextObservation>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var observation in participant.ReadObservationsAsync(timeout.Token))
            all.Add(observation);
        return all;
    }

    private sealed class ScriptedSocket : IOpenAIRealtimeSttSocket
    {
        private readonly Channel<OpenAIRealtimeSttSocketMessage> _incoming = Channel.CreateUnbounded<OpenAIRealtimeSttSocketMessage>();
        private readonly List<byte[]> _sent = [];

        internal IReadOnlyList<byte[]> Sent
        {
            get { lock (_sent) return [.. _sent]; }
        }

        public bool IsOpen { get; private set; }

        /// <summary>The URL the participant connected to.</summary>
        internal Uri? ConnectedTo { get; private set; }

        public ValueTask ConnectAsync(Uri uri, string apiKey, IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
        {
            ConnectedTo = uri;
            IsOpen = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask SendTextAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            lock (_sent)
                _sent.Add(payload.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask<OpenAIRealtimeSttSocketMessage> ReceiveAsync(CancellationToken cancellationToken) =>
            _incoming.Reader.ReadAsync(cancellationToken);

        public ValueTask CloseAsync(CancellationToken cancellationToken)
        {
            IsOpen = false;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsOpen = false;
            return ValueTask.CompletedTask;
        }

        internal void EnqueueJson<T>(T value) => EnqueueRaw(JsonSerializer.Serialize(value));

        internal void EnqueueRaw(string value) =>
            _incoming.Writer.TryWrite(new(false, Encoding.UTF8.GetBytes(value)));

        internal void EnqueueClose() => _incoming.Writer.TryWrite(new(true, ReadOnlyMemory<byte>.Empty));
    }
}
