using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Outbound;
using HPD.Agent.Voice.Providers;
using HPD.Audio.Primitives;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Voice.Tests;

public class SpeechSynthesisTests
{
    private static readonly VoiceOutputConfig Output = new();

    private static async Task<List<SpeechAudio>> RunAsync(ISpeechSynthesizer synthesizer, string text, string messageId = "m1")
    {
        var audio = new List<SpeechAudio>();
        await foreach (var item in synthesizer.SynthesizeAsync(messageId, AsyncChunks.Of(AsyncChunks.Cut(text, Output)), default))
            audio.Add(item);
        return audio;
    }

    private static TimeSpan Duration(IEnumerable<SpeechAudio> audio) =>
        audio.Aggregate(TimeSpan.Zero, (sum, item) => sum + item.Frame.Duration);

    [Fact]
    public async Task PushText_IsUsed_WhenTheProfileSupportsIt_AndPiecesArePushedInOrder()
    {
        var push = new FakePushFactory();
        var client = new FakeTextToSpeechClient
        {
            Provider = "elevenlabs",
            Push = push,
            Profile = new TextToSpeechCapabilityProfile { SupportsPushTextAudioStreaming = true, SupportsCancellationAfterAudio = true }
        };
        var synthesizer = TextToSpeechSynthesizer.Create(
            client, new TextToSpeechClientConfig { VoiceId = "v1", ModelName = "flash" }, Output, "call-1");

        Assert.Equal(SpeechSynthesisPath.PushText, synthesizer.Path);
        var audio = await RunAsync(synthesizer, "First one. Second one.");

        var request = Assert.Single(push.Requests);
        Assert.Equal("call-1", request.SessionId.Value);
        Assert.Equal("m1", request.ResponseId.Value);
        Assert.Equal("v1", request.VoiceId);
        Assert.Equal("flash", request.ModelId);
        Assert.Equal("pcm_24000", request.OutputFormat);
        Assert.Equal(["First one. ", "Second one. ", ""], push.Inputs.Select(i => i.Text));
        Assert.True(push.Inputs.Last().IsFinalInput);
        Assert.Empty(client.Whole);

        // One run over the whole message, resampled from the stream's 16 kHz to the 24 kHz asked for.
        Assert.All(audio, item => Assert.Equal(0, item.FirstChunk));
        Assert.Equal(1, audio[^1].LastChunk);
        Assert.All(audio, item => Assert.Equal(24000, item.Frame.Format.SampleRate));
        Assert.InRange(Duration(audio).TotalMilliseconds, 200, 260);
    }

    // D20 (e): while a piece plays, the next is already synthesized; audio stays in piece order.
    [Fact]
    public async Task PerPieceSynthesis_StartsTheNextPieceEarly_AndKeepsTheAudioInOrder()
    {
        var client = new FakeTextToSpeechClient { Profile = new TextToSpeechCapabilityProfile { SupportsCompletedTextAudioStreaming = true } };
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Holds["One."] = first;
        var synthesizer = TextToSpeechSynthesizer.Create(client, null, Output, "call");

        var running = RunAsync(synthesizer, "One. Two. Three.");
        await VoiceTestRuntime.WaitUntilAsync(() => client.Streamed.Count == 2, "the next piece starts while the first is held");
        await Task.Delay(50);
        Assert.Equal(["One.", "Two."], client.Streamed);   // lookahead 1: not the third

        first.SetResult();
        var audio = await running;

        Assert.Equal(["One.", "Two.", "Three."], client.Streamed);
        Assert.Equal([0, 1, 2], audio.Select(a => a.FirstChunk).Distinct());
        Assert.Equal(audio.Select(a => a.FirstChunk).Order(), audio.Select(a => a.FirstChunk));
    }

    [Fact]
    public async Task PerPieceSynthesis_CancelsEveryPieceInFlight_OnACut()
    {
        var client = new FakeTextToSpeechClient { Profile = new TextToSpeechCapabilityProfile { SupportsCompletedTextAudioStreaming = true } };
        client.Holds["One."] = new TaskCompletionSource();
        client.Holds["Two."] = new TaskCompletionSource();
        var synthesizer = TextToSpeechSynthesizer.Create(client, null, Output, "call");
        using var cut = new CancellationTokenSource();

        var running = Task.Run(async () =>
        {
            await foreach (var _ in synthesizer.SynthesizeAsync("m1", AsyncChunks.Of(AsyncChunks.Cut("One. Two. Three.", Output)), cut.Token))
            {
            }
        });
        await VoiceTestRuntime.WaitUntilAsync(() => client.Streamed.Count == 2, "two pieces are in flight");
        await cut.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(2, Volatile.Read(ref client.Cancelled));
        Assert.Equal(["One.", "Two."], client.Streamed);
        Assert.Empty(client.Whole); // a cut is no failure: nothing falls back
    }

    [Fact]
    public async Task WithoutPushSupport_CompletedStreaming_IsUsed_ThenWholeSynthesis()
    {
        var streaming = new FakeTextToSpeechClient
        {
            Push = new FakePushFactory(),
            Profile = new TextToSpeechCapabilityProfile { SupportsCompletedTextAudioStreaming = true }
        };
        var whole = new FakeTextToSpeechClient();

        var streamingSynthesizer = TextToSpeechSynthesizer.Create(streaming, null, Output, "call");
        var wholeSynthesizer = TextToSpeechSynthesizer.Create(whole, null, Output, "call");

        Assert.Equal(SpeechSynthesisPath.CompletedTextStreaming, streamingSynthesizer.Path);
        Assert.Equal(SpeechSynthesisPath.CompletedText, wholeSynthesizer.Path);

        var streamed = await RunAsync(streamingSynthesizer, "First one. Second one.");
        var synthesized = await RunAsync(wholeSynthesizer, "First one. Second one.");

        Assert.Equal(["First one.", "Second one."], streaming.Streamed);
        Assert.Empty(streaming.Whole);
        Assert.Equal(["First one.", "Second one."], whole.Whole);
        // One run per piece; the odd byte split across updates is carried.
        Assert.Equal([0, 1], streamed.Select(a => a.FirstChunk).Distinct());
        Assert.Equal(Duration(synthesized), Duration(streamed));
        Assert.InRange(Duration(streamed).TotalMilliseconds, 209, 211);
    }

    [Fact]
    public async Task StreamingThatFailsBeforeAudio_FallsBackToWholeSynthesis()
    {
        var client = new FakeTextToSpeechClient
        {
            FailStreaming = true,
            Profile = new TextToSpeechCapabilityProfile { SupportsCompletedTextAudioStreaming = true }
        };
        var audio = await RunAsync(TextToSpeechSynthesizer.Create(client, null, Output, "call"), "Only one.");

        Assert.Equal(["Only one."], client.Whole);
        Assert.InRange(Duration(audio).TotalMilliseconds, 89, 91);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task APushStreamThatFailsOrEndsBeforeAudio_FallsBackToTheFinalText(bool failOpen, bool endWithoutAudio)
    {
        var push = new FakePushFactory { FailOpen = failOpen, EndWithoutAudio = endWithoutAudio };
        var client = new FakeTextToSpeechClient
        {
            Push = push,
            Profile = new TextToSpeechCapabilityProfile { SupportsPushTextAudioStreaming = true }
        };
        var audio = await RunAsync(TextToSpeechSynthesizer.Create(client, null, Output, "call"), "First one. Second one.");

        Assert.Equal(["First one.", "Second one."], client.Whole);
        Assert.Equal([0, 1], audio.Select(a => a.FirstChunk).Distinct());
        if (endWithoutAudio)
            Assert.Equal(1, push.Cancels);
    }

    [Fact]
    public async Task APushStreamThatFailsAfterAudio_Fails()
    {
        var push = new FakePushFactory { FailAfterAudio = true };
        var client = new FakeTextToSpeechClient
        {
            Push = push,
            Profile = new TextToSpeechCapabilityProfile { SupportsPushTextAudioStreaming = true, SupportsCancellationAfterAudio = false }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAsync(TextToSpeechSynthesizer.Create(client, null, Output, "call"), "First one. Second one."));
        Assert.Empty(client.Whole);
        // The profile says the stream cannot be cancelled once audio started, so it is only dropped.
        Assert.Equal(0, push.Cancels);
    }

    [Theory]
    [InlineData("openai", null, "pcm", 24000)]
    [InlineData("elevenlabs", null, "pcm_24000", 24000)]
    [InlineData("other", null, null, 24000)]
    [InlineData("other", "pcm_22050", "pcm_22050", 24000)]
    [InlineData("other", "ulaw_8000", "ulaw_8000", 8000)]
    [InlineData("other", "wav", "wav", 24000)]
    public void TheOutputFormat_IsChosenForTheCall(string provider, string? configured, string? requested, int rate)
    {
        var client = new FakeTextToSpeechClient { Provider = provider };
        var synthesizer = TextToSpeechSynthesizer.Create(client, new TextToSpeechClientConfig { AudioFormat = configured }, Output, "call");

        Assert.Equal(requested, synthesizer.OutputFormat);
        Assert.Equal(rate, synthesizer.SampleRate);
    }

    [Fact]
    public void ThePreferredStreamingFormat_IsUsed_WhenPlayable()
    {
        var client = new FakeTextToSpeechClient
        {
            Profile = new TextToSpeechCapabilityProfile { PreferredStreamingFormats = ["mp3_44100_128", "pcm_16000"] }
        };
        var synthesizer = TextToSpeechSynthesizer.Create(client, null, Output, "call");

        Assert.Equal("pcm_16000", synthesizer.OutputFormat);
        Assert.Equal(16000, synthesizer.SampleRate);
    }

    [Theory]
    [InlineData("mp3")]
    [InlineData("mp3_44100_128")]
    [InlineData("audio/opus")]
    public void AnUnplayableConfiguredFormat_FailsWhenTheLegStarts(string format)
    {
        var exception = Assert.Throws<SpeechAudioFormatException>(() =>
            TextToSpeechSynthesizer.Create(new FakeTextToSpeechClient(), new TextToSpeechClientConfig { AudioFormat = format }, Output, "call-9"));
        Assert.Contains(format, exception.Message);
        Assert.Contains("Clients.TextToSpeech.AudioFormat", exception.Message);
    }

    [Fact]
    public async Task AudioThatTurnsOutUnplayable_FailsSynthesis()
    {
        var client = new FakeTextToSpeechClient { MediaType = "audio/mpeg" };
        var exception = await Assert.ThrowsAsync<SpeechAudioFormatException>(() =>
            RunAsync(TextToSpeechSynthesizer.Create(client, null, Output, "call"), "Hello there."));
        Assert.Contains("audio/mpeg", exception.Message);
    }

    [Fact]
    public async Task ProviderAudio_IsResampledToAPlayableRate()
    {
        // 22.05 kHz is not a rate a call plays: it goes to 24 kHz.
        var client = new FakeTextToSpeechClient { SampleRate = 22050, MediaType = "audio/pcm;rate=22050" };
        var synthesizer = TextToSpeechSynthesizer.Create(client, new TextToSpeechClientConfig { AudioFormat = "pcm_22050" }, Output, "call");
        var audio = await RunAsync(synthesizer, "A sentence of some length.");

        Assert.All(audio, item =>
        {
            Assert.Equal(24000, item.Frame.Format.SampleRate);
            Assert.Equal(1, item.Frame.Format.ChannelCount);
            Assert.Equal(AudioSampleFormat.Pcm16, item.Frame.Format.SampleFormat);
            Assert.True(item.Frame.SamplesPerChannel <= 480);
        });
        Assert.InRange(Duration(audio).TotalMilliseconds, 255, 265);
        // The level survives resampling.
        var last = audio[^1].Frame.Data.Span;
        Assert.InRange((short)(last[0] | (last[1] << 8)), 990, 1010);
    }

    [Fact]
    public void TheDecoder_ReadsWavMuLawAndStereo()
    {
        // A 16 kHz stereo WAV, header split from its data, to the call's 16 kHz.
        var wav = new SpeechAudioDecoder(SpeechAudioFormat.Parse("wav"), 16000);
        var pcm = FakeTextToSpeechClient.Pcm(16000, TimeSpan.FromMilliseconds(100));
        var stereo = new byte[pcm.Length * 2];
        for (var i = 0; i < pcm.Length / 2; i++)
        {
            stereo[i * 4] = pcm[i * 2];
            stereo[i * 4 + 1] = pcm[i * 2 + 1];
            // The right channel is silent, so the mix halves the level.
        }
        var header = WavHeader(16000, channels: 2, dataLength: stereo.Length);
        Assert.Empty(wav.Decode(header.AsSpan(0, 20), "audio/wav"));
        var frames = wav.Decode([.. header[20..], .. stereo], "audio/wav").Concat(wav.Flush()).ToList();
        Assert.Equal(5, frames.Count);
        Assert.All(frames, frame => Assert.Equal(320, frame.SamplesPerChannel));
        Assert.Equal(500, (short)(frames[0].Data.Span[0] | (frames[0].Data.Span[1] << 8)));

        // μ-law at 8 kHz, said by its media type.
        var ulaw = new SpeechAudioDecoder(null, 8000);
        var ulawFrames = ulaw.Decode(Enumerable.Repeat((byte)0xFF, 800).ToArray(), "audio/basic").Concat(ulaw.Flush()).ToList();
        Assert.Equal(TimeSpan.FromMilliseconds(100), ulawFrames.Aggregate(TimeSpan.Zero, (sum, f) => sum + f.Duration));
        Assert.Equal(0, SpeechAudioDecoder.MuLawToLinear(0xFF));
    }

    private static byte[] WavHeader(int rate, int channels, int dataLength)
    {
        var header = new byte[44];
        void Text(int at, string value)
        {
            for (var i = 0; i < 4; i++)
                header[at + i] = (byte)value[i];
        }
        void U32(int at, int value) => BitConverter.TryWriteBytes(header.AsSpan(at, 4), value);
        void U16(int at, int value) => BitConverter.TryWriteBytes(header.AsSpan(at, 2), (short)value);
        Text(0, "RIFF");
        U32(4, 36 + dataLength);
        Text(8, "WAVE");
        Text(12, "fmt ");
        U32(16, 16);
        U16(20, 1);
        U16(22, channels);
        U32(24, rate);
        U32(28, rate * channels * 2);
        U16(32, channels * 2);
        U16(34, 16);
        Text(36, "data");
        U32(40, dataLength);
        return header;
    }
}
