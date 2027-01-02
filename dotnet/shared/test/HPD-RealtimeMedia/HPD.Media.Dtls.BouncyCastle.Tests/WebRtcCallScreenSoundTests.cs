#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.RtpTransport;
using HPD.Media.TestSupport;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.Video.Primitives;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>The sound of a shared screen on a browser call (design V-S8 sections 3.1 and 3.2).</summary>
public sealed class WebRtcCallScreenSoundTests
{
    private const int Voiced = 440;
    private const int Left = 700;
    private const int Right = 1900;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // As a browser sends the sound of a tab when the section says stereo=1 and maxaveragebitrate=96000.
    private static AudioEncodingOptions Music { get; } = new() { Content = AudioContent.Music, Bitrate = 96000 };

    private static RtpAudioCodec Opus() => RealtimeMediaDefaults.OpusCodec;

    private static WebRtcCallOptions Options(FakeVideoCodecs codecs) => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200),
        Codecs = [Opus()],
        Video = new RtpVideoOptions { Codecs = codecs }
    };

    [Fact]
    public async Task APageWithVoiceCameraScreenAndItsSound_HasEachApart_AndTheSoundInStereo()
    {
        var voice = new Heard();
        var codecs = new FakeVideoCodecs();
        await using var peer = new BrowserPeer([BrowserPeer.Opus]);
        WebRtcTransceiver microphone = peer.AddAudio();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcTransceiver sound = peer.AddScreenAudio("screen");
        WebRtcTransceiver screen = peer.AddScreen("screen");
        sound.SetFormatParameters("audio/opus", "stereo=1;sprop-stereo=1;maxaveragebitrate=96000");
        WebRtcCall call = await peer.OfferAsync(Options(codecs) with
        {
            Audio = new CallAudioOptions { InboundAudioSink = voice, DetectInBandDtmf = true }
        });
        await peer.ConnectedAsync();

        Assert.Equal(WebRtcSectionKind.Voice, peer.AnswerNames[microphone.Mid]);
        Assert.Equal(WebRtcSectionKind.Camera, peer.AnswerNames[camera.Mid]);
        Assert.Equal(WebRtcSectionKind.Screen, peer.AnswerNames[screen.Mid]);
        Assert.Equal(WebRtcSectionKind.ScreenAudio, peer.AnswerNames[sound.Mid]);
        Assert.Equal("sendrecv", peer.Answered(sound));
        AssertStereo(Section(peer.Answer, sound.Mid), 96000);
        Assert.DoesNotContain("stereo=1", Section(peer.Answer, microphone.Mid), StringComparison.Ordinal);
        Assert.DoesNotContain("maxaveragebitrate", Section(peer.Answer, microphone.Mid), StringComparison.Ordinal);
        Assert.Equal(StreamOf(peer.Answer, screen.Mid), StreamOf(peer.Answer, sound.Mid));
        Assert.Equal(StreamOf(peer.Answer, microphone.Mid), StreamOf(peer.Answer, camera.Mid));
        Assert.NotEqual(StreamOf(peer.Answer, microphone.Mid), StreamOf(peer.Answer, sound.Mid));
        Assert.True(call.ScreenAudio.IsSupported);
        Assert.Equal(2, call.ScreenAudio.Outbound.PreferredFormat!.Value.ChannelCount);

        var peerVoice = new Heard();
        var peerSound = new Heard();
        AudioSink(out IAudioSink spoken, peer.StartAudio(microphone, peerVoice, Opus()));
        AudioSink(out IAudioSink shared, peer.StartAudio(sound, peerSound, Opus(), Music));
        var digits = new ConcurrentQueue<DtmfEvent>();
        using var stop = new CancellationTokenSource();
        var atCall = new Heard();
        Task hearing = atCall.ReadAsync(call.ScreenAudio, stop.Token);
        Task keys = Task.Run(async () =>
        {
            await foreach (DtmfEvent key in call.Dtmf.ReadAsync(stop.Token))
            {
                digits.Enqueue(key);
            }
        });

        await using var tones = new Tones(
            (spoken, Voiced, Voiced), (shared, Left, Right),
            (call.Audio.Outbound, 600, 600), (call.ScreenAudio.Outbound, 800, 2300));

        await UntilAsync(() => voice.Is(Voiced, Voiced) && atCall.Is(Left, Right) && peerVoice.Is(600, 600) && peerSound.Is(800, 2300));
        Assert.True(voice.Level(0, Left) < 300 && voice.Level(0, Right) < 300 && voice.Level(1, Right) < 300, "The screen's sound reached the voice.");
        Assert.True(atCall.Level(0, Voiced) < 300 && atCall.Level(1, Voiced) < 300, "The voice reached the screen's sound.");

        // The pictures of the two, at the same time.
        await using var cameraAtCall = new WebRtcCallVideoTests.Pictures(call.Video);
        await using var screenAtCall = new WebRtcCallVideoTests.Pictures(call.Screen);
        BrowserPeer.Received cameraAtPeer = peer.ReceiveVideo(camera);
        BrowserPeer.Received screenAtPeer = peer.ReceiveVideo(screen);
        var sendingCamera = peer.SendVideo(camera);
        var sendingScreen = peer.SendVideo(screen);
        await UntilAsync(() => cameraAtCall.Count >= 3 && screenAtCall.Count >= 3 && cameraAtPeer.Marks.Length >= 3 && screenAtPeer.Marks.Length >= 3, () =>
        {
            sendingCamera.OutboundVideo!.TryWrite(WebRtcCallVideoTests.Picture(1));
            sendingScreen.OutboundVideo!.TryWrite(WebRtcCallVideoTests.Picture(2));
            call.Video.Outbound.TryWrite(WebRtcCallVideoTests.Picture(3));
            call.Screen.Outbound.TryWrite(WebRtcCallVideoTests.Picture(4));
        });
        Assert.Equal([1], cameraAtCall.Marks);
        Assert.Equal([2], screenAtCall.Marks);
        Assert.Equal([3], cameraAtPeer.Marks.Distinct());
        Assert.Equal([4], screenAtPeer.Marks.Distinct());

        // A phone key in the sound of a shared video is nobody's key press.
        tones.Change(1, 770, 1336, mixed: true);
        await UntilAsync(() => atCall.Level(0, 770) > 2000);
        tones.Change(1, Left, Right);
        await UntilAsync(() => atCall.Level(0, 770) < 300);
        Assert.Empty(digits);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hearing);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => keys);
    }

    [Fact]
    public async Task AnOfferByHpd_NamesItsSections_AndAsksForStereoOfTheScreensSoundAlone()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(new FakeVideoCodecs()));
        Assert.Equal(
            [WebRtcSectionKind.Voice, WebRtcSectionKind.Camera, WebRtcSectionKind.Screen, WebRtcSectionKind.ScreenAudio],
            offerer.LocalDescription.Sections.OrderBy(named => named.Key, StringComparer.Ordinal).Select(named => named.Value));
        string voiceMid = MidOf(offerer.LocalDescription, WebRtcSectionKind.Voice);
        string soundMid = MidOf(offerer.LocalDescription, WebRtcSectionKind.ScreenAudio);
        AssertStereo(Section(offerer.LocalDescription.Sdp, soundMid), 96000);
        Assert.DoesNotContain("stereo=1", Section(offerer.LocalDescription.Sdp, voiceMid), StringComparison.Ordinal);

        WebRtcCallOptions options = Options(new FakeVideoCodecs()) with
        {
            Video = new RtpVideoOptions
            {
                Codecs = new FakeVideoCodecs(),
                ScreenAudio = new ScreenAudioOptions { Encoding = new AudioEncodingOptions { Content = AudioContent.Music, Bitrate = 64000 } }
            }
        };
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, options);
        AssertStereo(Section(answerer.LocalDescription.Sdp, soundMid), 64000);
        Assert.DoesNotContain("stereo=1", Section(answerer.LocalDescription.Sdp, voiceMid), StringComparison.Ordinal);
        Assert.Equal(offerer.LocalDescription.Sections.OrderBy(named => named.Key), answerer.LocalDescription.Sections.OrderBy(named => named.Key));
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        using var stop = new CancellationTokenSource();
        var voiceThere = new Heard();
        var soundThere = new Heard();
        var voiceHere = new Heard();
        var soundHere = new Heard();
        Task[] reading =
        [
            voiceThere.ReadAsync(answerer.Audio, stop.Token), soundThere.ReadAsync(answerer.ScreenAudio, stop.Token),
            voiceHere.ReadAsync(offerer.Audio, stop.Token), soundHere.ReadAsync(offerer.ScreenAudio, stop.Token)
        ];
        await using var tones = new Tones(
            (offerer.Audio.Outbound, Voiced, Voiced), (offerer.ScreenAudio.Outbound, Left, Right),
            (answerer.Audio.Outbound, 600, 600), (answerer.ScreenAudio.Outbound, 800, 2300));
        await UntilAsync(() => voiceThere.Is(Voiced, Voiced) && soundThere.Is(Left, Right) && voiceHere.Is(600, 600) && soundHere.Is(800, 2300));

        // The voice goes first on a bad path, then the screen's sound and picture.
        RtpPriority PriorityOf(string mid) =>
            offerer.PeerConnection.Transceivers.Single(transceiver => transceiver.Mid == mid).Sender.CurrentEncoding(0).Priority;
        Assert.Equal((RtpPriority.High, RtpPriority.Medium), (PriorityOf(voiceMid), PriorityOf(soundMid)));

        await stop.CancelAsync();
        foreach (Task task in reading)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
    }

    [Fact]
    public async Task APageWithAScreenAndItsSound_AndNoMicrophone_IsHeard()
    {
        var codecs = new FakeVideoCodecs();
        await using var peer = new BrowserPeer([BrowserPeer.Opus]);
        WebRtcTransceiver screen = peer.AddScreen("screen");
        WebRtcTransceiver sound = peer.AddScreenAudio("screen");
        sound.SetFormatParameters("audio/opus", "stereo=1;sprop-stereo=1");
        WebRtcCall call = await peer.OfferAsync(Options(codecs));
        await peer.ConnectedAsync();
        Assert.False(call.Audio.State.CanReceive);
        Assert.True(call.ScreenAudio.State.CanReceive);
        Assert.Equal("sendrecv", peer.Answered(screen));
        Assert.Equal("sendrecv", peer.Answered(sound));

        using var stop = new CancellationTokenSource();
        var heard = new Heard();
        Task hearing = heard.ReadAsync(call.ScreenAudio, stop.Token);
        AudioSink(out IAudioSink shared, peer.StartAudio(sound, new Heard(), Opus(), Music));
        await using var tones = new Tones((shared, Left, Right));
        await UntilAsync(() => heard.Is(Left, Right));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hearing);
    }

    [Fact]
    public async Task TheScreensSound_StopsAndStartsAgain_AndTheVoiceGoesOn()
    {
        var voice = new Heard();
        await using var peer = new BrowserPeer([BrowserPeer.Opus]);
        WebRtcTransceiver microphone = peer.AddAudio();
        peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(new FakeVideoCodecs()) with { Audio = new CallAudioOptions { InboundAudioSink = voice } });
        await peer.ConnectedAsync();
        Assert.False(call.ScreenAudio.State.CanReceive);
        AudioSink(out IAudioSink spoken, peer.StartAudio(microphone, new Heard(), Opus()));
        await using var tones = new Tones((spoken, Voiced, Voiced));
        using var stop = new CancellationTokenSource();
        var heard = new Heard();
        Task hearing = heard.ReadAsync(call.ScreenAudio, stop.Token);

        WebRtcTransceiver? last = null;
        for (int share = 0; share < 2; share++)
        {
            WebRtcTransceiver sound = peer.AddScreenAudio("screen");
            sound.SetFormatParameters("audio/opus", "stereo=1;sprop-stereo=1");
            await peer.OfferAsync();
            Assert.Equal("sendrecv", peer.Answered(sound));
            Assert.Equal(WebRtcSectionKind.ScreenAudio, peer.AnswerNames[sound.Mid]);
            Assert.True(call.ScreenAudio.State.CanReceive);
            AudioSink(out IAudioSink shared, peer.StartAudio(sound, new Heard(), Opus(), Music));
            await using (var sharing = new Tones((shared, Left + (100 * share), Right)))
            {
                await UntilAsync(() => heard.Is(Left + (100 * share), Right));
            }

            sound.Stop();
            await peer.OfferAsync();
            Assert.False(call.ScreenAudio.State.CanReceive);
            Assert.False(call.ScreenAudio.State.CanSend);
            last = sound;
        }

        Assert.NotNull(last);
        int before = voice.Frames;
        await UntilAsync(() => voice.Frames >= before + 50 && voice.Is(Voiced, Voiced));
        Assert.Equal(CallState.Connected, call.State);
        Assert.Null(call.Failure);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hearing);
    }

    [Fact]
    public async Task WithoutScreenAudio_ItsSectionIsAnsweredInactive_AndAPlaybackShowsThePicture()
    {
        var codecs = new FakeVideoCodecs();
        await using var peer = new BrowserPeer([BrowserPeer.Opus]);
        WebRtcTransceiver microphone = peer.AddAudio();
        WebRtcTransceiver screen = peer.AddScreen();
        WebRtcTransceiver sound = peer.AddScreenAudio();
        WebRtcCall call = await peer.OfferAsync(Options(codecs) with { Video = new RtpVideoOptions { Codecs = codecs, ScreenAudio = null } });
        await peer.ConnectedAsync();

        Assert.False(call.ScreenAudio.IsSupported);
        Assert.Equal("sendrecv", peer.Answered(microphone));
        Assert.Equal("sendrecv", peer.Answered(screen));
        Assert.Equal("inactive", peer.Answered(sound));
        // The section keeps the name the page gave it; nothing flows on it.
        Assert.Equal(WebRtcSectionKind.ScreenAudio, peer.AnswerNames[sound.Mid]);
        Assert.False(call.ScreenAudio.State.CanSend);
        Assert.False(call.ScreenAudio.State.CanReceive);

        // The playback has nowhere to send the sound: the picture is shown by the machine's clock.
        BrowserPeer.Received pictures = peer.ReceiveVideo(screen);
        await using var speech = new WebRtcCallVideoTests.Voice();
        await using var picture = new WebRtcCallVideoTests.Avatar();
        AudioPlaybackResult shown = await call.PlayScreenAsync(speech, picture).WaitAsync(Timeout);
        Assert.Equal(AudioPlaybackOutcome.Completed, shown.Outcome);
        await UntilAsync(() => pictures.Marks.Length >= 20);
    }

    [Fact]
    public async Task ASecondAudioSectionThatIsNotNamed_IsNotTheScreensSound()
    {
        await using var peer = new BrowserPeer([BrowserPeer.Opus]);
        peer.AddAudio();
        WebRtcTransceiver second = peer.AddAudio();
        peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(new FakeVideoCodecs()));

        Assert.Equal("inactive", peer.Answered(second));
        Assert.False(call.ScreenAudio.State.CanReceive);
    }

    [Fact]
    public async Task APlaybackOfAScreenAndItsSound_ArrivesInStepByCaptureTime()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(new FakeVideoCodecs()));
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(new FakeVideoCodecs()));
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        var heard = new List<TimeSpan>();
        var seen = new Dictionary<byte, (TimeSpan CapturedAt, long ArrivedAt)>();
        await using var machine = new StallMonitor();
        using var stop = new CancellationTokenSource(Timeout);
        Task hearing = Task.Run(async () =>
        {
            bool loud = false;
            await foreach (AudioFrame frame in answerer.ScreenAudio.ReadAsync(stop.Token))
            {
                bool now = MemoryMarshal.Cast<byte, short>(frame.Data.Span).ContainsAnyExceptInRange((short)-4000, (short)4000);
                if (now && !loud && frame.CaptureTime is { } at)
                {
                    heard.Add(at);
                    if (heard.Count == WebRtcCallVideoTests.Voice.Bursts)
                    {
                        return;
                    }
                }

                loud = now;
            }
        });
        Task seeing = Task.Run(async () =>
        {
            await foreach (OwnedVideoFrame frame in answerer.Screen.ReadAsync(stop.Token))
            {
                using (frame)
                {
                    if (frame.Frame.CaptureTime is { } at)
                    {
                        seen.TryAdd(frame.Frame.Y.Data.Span[0], (at, System.Diagnostics.Stopwatch.GetTimestamp()));
                        if (seen.ContainsKey(WebRtcCallVideoTests.Voice.MarkOfBurst(WebRtcCallVideoTests.Voice.Bursts - 1)))
                        {
                            return;
                        }
                    }
                }
            }
        });

        await using var sound = new WebRtcCallVideoTests.Voice();
        await using var picture = new WebRtcCallVideoTests.Avatar();
        AudioPlaybackResult result = await offerer.PlayScreenAsync(sound, picture).WaitAsync(Timeout);
        Assert.Equal(AudioPlaybackOutcome.Completed, result.Outcome);
        await Task.WhenAll(hearing, seeing).WaitAsync(Timeout);

        Assert.Equal(WebRtcCallVideoTests.Voice.Bursts, heard.Count);
        for (int burst = 0; burst < WebRtcCallVideoTests.Voice.Bursts; burst++)
        {
            (TimeSpan picturedAt, long arrivedAt) = seen[WebRtcCallVideoTests.Voice.MarkOfBurst(burst)];
            TimeSpan apart = (picturedAt - heard[burst]).Duration();

            // As for the voice and its picture: a stall of the machine makes the picture later by that stall, and by no more.
            long since = arrivedAt - (long)((apart + TimeSpan.FromMilliseconds(40)).TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
            TimeSpan stalled = machine.During(since, arrivedAt);
            Assert.True(
                apart <= TimeSpan.FromMilliseconds(40) + stalled,
                $"Burst {burst}: sound at {heard[burst]}, picture at {picturedAt}; the machine stalled for {stalled.TotalMilliseconds:F0} ms then ({machine}).");
        }
    }

    /// <summary>A network that is gone holds a playback of the screen's sound as it holds one of the voice.</summary>
    [Fact]
    public async Task APlaybackOfTheScreensSound_WaitsWhileTheNetworkIsGone()
    {
        using var relay = new CutRelay();
        await using var peer = new BrowserPeer([BrowserPeer.Opus], waits: true) { Offering = CutRelay.WithoutCandidates, Answering = relay.Redirect };
        WebRtcTransceiver sound = peer.AddScreenAudio();
        peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(new FakeVideoCodecs()));
        await peer.ConnectedAsync();
        peer.StartAudio(sound, new Heard(), Opus());

        var length = TimeSpan.FromSeconds(30);
        var format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48000, ChannelCount = 2 };
        Task<AudioPlaybackResult> playing = call.ScreenAudio.PlayAsync(new short[48000 * 2 * 30], format);
        await UntilAsync(() => relay.Count(DatagramKind.Rtp) > 50);

        relay.Cut = true;
        await UntilAsync(() => call.State == CallState.Disconnected);

        // The hold follows the state by what it takes to stop the playback.
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        long heldAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await Task.Delay(TimeSpan.FromSeconds(3));
        long mendedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.Equal(0, relay.Count(DatagramKind.Rtp, heldAt, mendedAt));
        relay.Cut = false;

        AudioPlaybackResult played = await playing.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(new AudioPlaybackResult(length, AudioPlaybackOutcome.Completed), played);
    }

    private static void AssertStereo(string section, int bitrate)
    {
        string fmtp = Assert.Single(section.Split("\r\n"), line => line.StartsWith("a=fmtp:111 ", StringComparison.Ordinal));
        string[] parameters = fmtp["a=fmtp:111 ".Length..].Split(';');
        Assert.Contains("stereo=1", parameters);
        Assert.Contains("sprop-stereo=1", parameters);
        Assert.Contains($"maxaveragebitrate={bitrate}", parameters);
    }

    private static string Section(string sdp, string mid) =>
        Assert.Single(sdp.Split("\r\nm="), section => section.Contains($"\r\na=mid:{mid}\r\n", StringComparison.Ordinal));

    private static string StreamOf(string sdp, string mid) =>
        System.Text.RegularExpressions.Regex.Match(Section(sdp, mid), @"a=msid:(\S+)").Groups[1].Value;

    private static string MidOf(WebRtcCallDescription description, WebRtcSectionKind kind) =>
        description.Sections.Single(named => named.Value == kind).Key;

    private static void AudioSink(out IAudioSink sink, HPD.Audio.Rtp.AudioPipeline pipeline)
    {
        Assert.NotNull(pipeline.OutboundAudio);
        sink = pipeline.OutboundAudio;
    }

    private static async Task UntilAsync(Func<bool> done, Action? meanwhile = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        while (!done())
        {
            Assert.True(clock.Elapsed < Timeout, "It did not come to pass.");
            meanwhile?.Invoke();
            await timer.WaitForNextTickAsync();
        }
    }

    // Writes a tone per channel to each sink, 20 ms every 20 ms, until disposed.
    private sealed class Tones : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly (IAudioSink Sink, int Left, int Right, bool Mixed)[] sinks;
        private readonly Task writing;

        public Tones(params (IAudioSink Sink, int Left, int Right)[] sinks)
        {
            this.sinks = [.. sinks.Select(sink => (sink.Sink, sink.Left, sink.Right, false))];
            writing = Task.Run(WriteAsync);
        }

        /// <param name="mixed">Both tones in both channels, as a phone key is.</param>
        public void Change(int index, int left, int right, bool mixed = false)
        {
            lock (sinks)
            {
                sinks[index] = (sinks[index].Sink, left, right, mixed);
            }
        }

        private async Task WriteAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long written = 0;
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                // By the clock, so that a late tick is made up and the sound has no holes.
                for (; written <= clock.ElapsedMilliseconds / 20; written++)
                {
                    lock (sinks)
                    {
                        foreach ((IAudioSink sink, int left, int right, bool mixed) in sinks)
                        {
                            Write(sink, left, right, mixed, written);
                        }
                    }
                }
            }
        }

        private static void Write(IAudioSink sink, int left, int right, bool mixed, long frame)
        {
            AudioFormat format = sink.PreferredFormat!.Value;
            int samples = format.SampleRate / 50;
            byte[] pcm = new byte[samples * format.ChannelCount * 2];
            for (int i = 0; i < samples; i++)
            {
                double at = 2 * Math.PI * ((frame * samples) + i) / format.SampleRate;
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    double value = mixed
                        ? (Math.Sin(at * left) + Math.Sin(at * right)) * 6000
                        : Math.Sin(at * (channel == 0 ? left : right)) * 10000;
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), (short)value);
                }
            }

            _ = sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing);
            stop.Dispose();
        }
    }

    // Keeps the last half second of each channel of what it is given.
    private sealed class Heard : IAudioFrameViewSink
    {
        private readonly List<short>[] channels = [[], []];
        private int rate = 48000;
        private int frames;

        public int Frames => Volatile.Read(ref frames);

        public bool TryWrite(in AudioFrameView frame)
        {
            Keep(frame.Data, frame.Format);
            return true;
        }

        public Task ReadAsync(CallAudio audio, CancellationToken cancellationToken) => Task.Run(async () =>
        {
            await foreach (AudioFrame frame in audio.ReadAsync(cancellationToken))
            {
                Keep(frame.Data.Span, frame.Format);
            }
        });

        /// <summary>Whether each side carries its own tone, and next to nothing of the other side's when they differ.</summary>
        public bool Is(int left, int right) =>
            Level(0, left) > 4000 && Level(1, right) > 4000 && (left == right || (Level(0, right) < 500 && Level(1, left) < 500));

        /// <summary>The amplitude of a frequency in one channel over the last half second; 0 before there is that much.</summary>
        public double Level(int channel, int frequency)
        {
            lock (channels)
            {
                List<short> samples = channels[channel];
                if (samples.Count < rate / 2)
                {
                    return 0;
                }

                double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / rate);
                double previous = 0;
                double beforePrevious = 0;
                foreach (short value in samples)
                {
                    double current = value + (coefficient * previous) - beforePrevious;
                    beforePrevious = previous;
                    previous = current;
                }

                double power = (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
                return 2 * Math.Sqrt(Math.Max(power, 0)) / samples.Count;
            }
        }

        private void Keep(ReadOnlySpan<byte> data, AudioFormat format)
        {
            lock (channels)
            {
                rate = format.SampleRate;
                ReadOnlySpan<short> samples = MemoryMarshal.Cast<byte, short>(data);
                for (int i = 0; i + format.ChannelCount <= samples.Length; i += format.ChannelCount)
                {
                    channels[0].Add(samples[i]);
                    channels[1].Add(samples[i + format.ChannelCount - 1]);
                }

                foreach (List<short> channel in channels)
                {
                    if (channel.Count > rate / 2)
                    {
                        channel.RemoveRange(0, channel.Count - (rate / 2));
                    }
                }
            }

            Interlocked.Increment(ref frames);
        }
    }
}
