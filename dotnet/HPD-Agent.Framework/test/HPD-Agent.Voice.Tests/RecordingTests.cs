using System.Buffers.Binary;
using HPD.Agent.Providers;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Recording;
using HPD.Audio.Primitives;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// <see cref="VoiceRecordingConfig"/>: the call's audio as one stereo WAV (caller left, agent right) stored when the call
/// ends, and each spoken reply's played audio stored as it ends.
/// </summary>
public sealed class RecordingTests
{
    private const string Caller = "+15557770000";

    private static readonly AudioFormat Pcm16k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 16000, ChannelCount = 1 };

    private static readonly AudioFormat Pcm24k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 24000, ChannelCount = 1 };

    [Fact]
    public async Task CallRecorder_PlacesTheCallerAndTheAgent_OnOneTimeline_InAStereoWav()
    {
        var clock = new ManualClock();
        await using var recorder = new CallRecorder("call-1", clock);

        // 100 ms in, the caller's 100 ms arrive at once: the first frame ended now, so the track starts with 80 ms of
        // silence and the rest follows it.
        clock.Now = TimeSpan.FromMilliseconds(100);
        var caller = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        for (var i = 0; i < 5; i++)
            caller.Writer.TryWrite(new InboundAudioFrame(Constant(320, 500), Pcm16k, 320, TimeSpan.FromMilliseconds(20 * i)));
        caller.Writer.TryComplete();
        await recorder.RecordCallerAsync(caller.Reader, CancellationToken.None);

        // At 500 ms the agent's 20 ms (24 kHz) is read to play.
        clock.Now = TimeSpan.FromMilliseconds(500);
        recorder.RecordAgent(new AudioFrame { Data = Constant(480, 1000), Format = Pcm24k, SamplesPerChannel = 480 });

        var recording = await recorder.FinishAsync(CancellationToken.None);
        Assert.NotNull(recording);
        await using var wav = recording.Value.Wav;
        var bytes = new byte[wav.Length];
        await wav.ReadExactlyAsync(bytes);

        Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(22)));
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24)));
        var samples = (bytes.Length - 44) / 4;
        Assert.Equal(8000 + 320, samples);
        Assert.Equal(TimeSpan.FromMilliseconds(520), recording.Value.Duration);
        Assert.Equal(0, Left(bytes, 1279));
        Assert.Equal(500, Left(bytes, 1280));
        Assert.Equal(500, Left(bytes, 2879));
        Assert.Equal(0, Left(bytes, 2880));
        Assert.Equal(0, Right(bytes, 4000));
        Assert.Equal(0, Left(bytes, 8100));
        Assert.InRange(Right(bytes, 8000 + 200), 500, 1500);
    }

    [Fact]
    public async Task ReplyAudio_KeepsWhatPlayed_AsAWav_WithADurableEvent()
    {
        var store = new InMemoryContentStore();
        var events = new CollectingSink();
        var recorder = new ReplyAudioRecorder(store, "s1", "main", "call-1", events);

        var capture = recorder.Begin("m1");
        var frames = new List<AudioFrame>();
        await foreach (var frame in capture.Wrap(Frames(10)))
            frames.Add(frame);
        // Cut after 60 ms of the 200 ms: only that is kept.
        capture.Finish(TimeSpan.FromMilliseconds(60));
        await recorder.DrainAsync(Wait);

        Assert.Equal(10, frames.Count);
        var captured = Assert.IsType<SpeechOutputArtifactCapturedEvent>(Assert.Single(events.Events));
        Assert.Equal("m1", captured.MessageId);
        Assert.Equal("call-1", captured.CallId);
        Assert.Equal("audio/wav", captured.MediaType);
        Assert.Equal(TimeSpan.FromMilliseconds(60), captured.Duration);
        var audio = await store.ReadBytesAsync(new ContentAddress(ContentScope.Create("s1"), captured.ContentId));
        Assert.NotNull(audio);
        Assert.Equal(44 + 960 * 2, audio.Length);

        // Nothing played: nothing kept.
        var silent = recorder.Begin("m2");
        await foreach (var _ in silent.Wrap(Frames(3))) { }
        silent.Finish(TimeSpan.Zero);
        await recorder.DrainAsync(Wait);
        Assert.Single(events.Events);
    }

    [Fact]
    public async Task ACallWithRecordingOn_StoresTheCallAudio_AndEachSpokenReply_BeforeCallEnded()
    {
        var provider = new VoiceFakeProvider();
        var store = new InMemoryContentStore();
        var config = Agent(new ScriptedChatClient()).WithVoice(voice => voice with
        {
            Greeting = "Hello, thanks for calling.",
            Recording = new VoiceRecordingConfig { CallAudio = true, ReplyAudio = true }
        });
        await using var runtime = await new AgentRuntimeBuilder(VoiceFakeProvider.Composition(provider))
            .AddAgent(AgentId, config, isDefault: true)
            .WithContentStore(store)
            .AddVoice()
            .BuildAsync();
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        // The greeting's 260 ms play, then the caller speaks for 600 ms.
        await WaitUntilAsync(() => call.Sink.Received >= TimeSpan.FromMilliseconds(260), "the greeting plays");
        var thread = (await OpenChannel(runtime, Caller).ResolveAsync(null)).Thread;
        await Task.Delay(300);
        for (var i = 0; i < 6; i++)
        {
            await call.SpeakAsync(TimeSpan.FromMilliseconds(100), voice: true);
            await Task.Delay(100);
        }
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        var journal = await runtime.SessionStore.CollectThreadEventsAsync(thread.SessionId, thread.ThreadId, CancellationToken.None) ?? [];
        var reply = Assert.Single(journal.OfType<SpeechOutputArtifactCapturedEvent>());
        Assert.Equal(call.Id, reply.CallId);
        Assert.Equal(TimeSpan.FromMilliseconds(260), reply.Duration);
        var recorded = Assert.Single(journal.OfType<CallRecordingCapturedEvent>());
        Assert.Equal(["caller", "agent"], recorded.Channels);
        Assert.Equal("audio/wav", recorded.MediaType);
        var order = journal.Select(evt => evt.GetType()).ToList();
        Assert.True(order.IndexOf(typeof(CallRecordingCapturedEvent)) < order.IndexOf(typeof(CallEndedEvent)));

        var wav = await store.ReadBytesAsync(new ContentAddress(ContentScope.Create(thread.SessionId), recorded.ContentId));
        Assert.NotNull(wav);
        Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22)));
        var samples = (wav.Length - 44) / 4;
        Assert.Equal(recorded.Duration, TimeSpan.FromSeconds(samples / 16000.0));
        Assert.True(recorded.Duration >= TimeSpan.FromMilliseconds(800), $"the recording lasts {recorded.Duration}");
        Assert.True(Energy(wav, left: true) > 0, "the caller is recorded");
        Assert.True(Energy(wav, left: false) > 0, "the agent is recorded");
    }

    private static AgentConfig Agent(IChatClient chat)
    {
        var config = new AgentConfig { Name = AgentId }.WithChatClient(chat);
        var provider = new ProviderReference { Key = VoiceFakeProvider.Key };
        config = config with { Clients = config.Clients with { SpeechToText = new SpeechToTextClientConfig { Provider = provider, ModelName = "stt-model" } } };
        config = config with { Clients = config.Clients with { TextToSpeech = new TextToSpeechClientConfig { Provider = provider, ModelName = "tts-model" } } };
        config = config with { Clients = config.Clients with { VoiceActivity = new VoiceActivityClientConfig { Provider = provider } } };
        config = config with { Clients = config.Clients with { EndOfTurn = new EndOfTurnClientConfig { Provider = provider } } };
        return config;
    }

    private static async IAsyncEnumerable<AudioFrame> Frames(int count)
    {
        for (var i = 0; i < count; i++)
        {
            await Task.Yield();
            yield return new AudioFrame { Data = Constant(320, 700), Format = Pcm16k, SamplesPerChannel = 320 };
        }
    }

    private static byte[] Constant(int samples, short value)
    {
        var bytes = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), value);
        return bytes;
    }

    private static short Left(byte[] wav, int sample) => BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + sample * 4));

    private static short Right(byte[] wav, int sample) => BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + sample * 4 + 2));

    private static long Energy(byte[] wav, bool left)
    {
        long sum = 0;
        for (var i = 0; i < (wav.Length - 44) / 4; i++)
            sum += Math.Abs((int)(left ? Left(wav, i) : Right(wav, i)));
        return sum;
    }

    private sealed class ManualClock : TimeProvider
    {
        public TimeSpan Now { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    private sealed class CollectingSink : IVoiceEventSink
    {
        public List<AgentEvent> Events { get; } = [];

        public ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken = default)
        {
            lock (Events)
                Events.Add(evt);
            return ValueTask.CompletedTask;
        }
    }
}
