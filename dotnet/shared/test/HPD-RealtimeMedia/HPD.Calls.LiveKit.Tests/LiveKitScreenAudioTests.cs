#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Media.Dtls.BouncyCastle.Tests;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.WebRTC;

namespace HPD.Calls.LiveKit.Tests;

// The sound of a shared screen (design V-S8 section 3).
public sealed partial class LiveKitVideoTests
{
    private const int Voiced = 440;
    private const int LeftTone = 700;
    private const int RightTone = 1900;

    [Fact]
    public async Task WithoutScreenAudio_TheCallHasNone_AndAPlaybackShowsThePicture()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = CallsHarness.Create(
            o => o with { Calls = o.Calls with { Video = new RtpVideoOptions { Codecs = codecs, ScreenAudio = null } } });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), ScreenSound("TR_sound"))));
        LiveKitCall bob = await ConnectedAsync(harness);

        Assert.False(bob.ScreenAudio.IsSupported);
        Assert.False(bob.ScreenAudio.State.CanSend);
        Assert.False(bob.ScreenAudio.Outbound.TryWrite(Frame(bob.ScreenAudio.Outbound, LeftTone, LeftTone, 0)));
        Assert.Equal(["microphone", "camera", "screen_share"], PublishSources(sfu));
        Assert.Equal(["TR_bob"], sfu.Subscriptions.SelectMany(s => s.TrackSids));

        await using var film = new Film(10);
        Task<AudioPlaybackResult> playing = bob.PlayScreenAsync(
            AudioSources.Tone(LeftTone, new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48000, ChannelCount = 2 }, TimeSpan.FromMilliseconds(400)), film);
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShare })).AddTrack!.Cid;
        await using SfuPicture seen = await SfuPicture.ReceiveAsync(sfu, cid, codecs);
        await CallsHarness.EventuallyAsync(() => seen.Received.Marks.Length >= 1, "No picture arrived.");
        Assert.Equal(AudioPlaybackOutcome.Completed, (await playing.WaitAsync(CallsHarness.Timeout)).Outcome);
        Assert.DoesNotContain(sfu.AddedTracks, t => t.Source == TrackSource.ScreenShareAudio);
    }

    [Fact]
    public async Task ScreenSound_IsPublishedWithItsFirstWrite_InStereoWithoutDtx_InTheScreensStream()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);

        Assert.True(bob.ScreenAudio.IsSupported);
        Assert.True(bob.ScreenAudio.State.CanSend);
        Assert.False(bob.ScreenAudio.State.CanReceive);
        Assert.Equal(2, bob.ScreenAudio.Outbound.PreferredFormat!.Value.ChannelCount);
        Assert.Single(sfu.AddedTracks);

        Assert.True(bob.ScreenAudio.Outbound.TryWrite(Frame(bob.ScreenAudio.Outbound, LeftTone, RightTone, 0)));
        AddTrackRequest sound = (await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShareAudio })).AddTrack!;
        Assert.True(sound.Stereo);
        Assert.True(sound.DisableDtx);
        Assert.Equal("hpd:bob", sound.Name);
        Assert.True(bob.Screen.Outbound.TryWrite(Picture(6)));
        AddTrackRequest screen = (await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShare })).AddTrack!;
        Assert.Equal(screen.Stream, sound.Stream);
        Assert.NotEqual(bob.Cid, sound.Stream);
        await PublishedAsync(sfu, sound.Cid);
        await PermittedAsync(sfu, "bob", sound.Cid);

        await bob.HangUpAsync();
        await CallsHarness.EventuallyAsync(() => sfu.Room.Membership.PublishedTracks.Count == 0, "Tracks stayed published.");
    }

    [Fact]
    public async Task ScreenSound_WrittenBeforeTheServerHasTheTrack_IsHeld_AndSentThen()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())), setup: s => s.HoldSource = TrackSource.ScreenShareAudio);
        LiveKitCall bob = await ConnectedAsync(harness);
        IAudioSink sink = bob.ScreenAudio.Outbound;

        // One second is held, and no more.
        for (int frame = 0; frame < 50; frame++)
        {
            Assert.True(sink.TryWrite(Frame(sink, LeftTone, RightTone, frame)), $"Frame {frame} was not held.");
        }

        Assert.False(sink.TryWrite(Frame(sink, LeftTone, RightTone, 50)));
        Task write = sink.WriteAsync(Frame(sink, LeftTone, RightTone, 50)).AsTask();
        await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShareAudio });
        Assert.False(write.IsCompleted);
        string cid = sfu.AddedTracks.Last().Cid;

        sfu.ReleasePublish(cid);
        await using var heard = await Heard.ReceiveAsync(sfu, cid);

        await write.WaitAsync(CallsHarness.Timeout);
        await CallsHarness.EventuallyAsync(() => heard.Frames >= 40, "What was held did not arrive: " + heard.Frames);
        heard.AssertTones(LeftTone, RightTone);
    }

    [Fact]
    public async Task APlaybackOfAScreen_WaitsForTheSoundsTrack_SoThatThePictureDoesNotRunAhead()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())), setup: s => s.HoldSource = TrackSource.ScreenShareAudio);
        LiveKitCall bob = await ConnectedAsync(harness);
        var length = TimeSpan.FromSeconds(3);
        await using var film = new Film((int)(length / Film.Interval));

        // The screen's track is there before the playback: the client negotiates no further track while one waits.
        Assert.True(bob.Screen.Outbound.TryWrite(Picture(1)));
        string picture = (await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShare })).AddTrack!.Cid;
        await using SfuPicture seen = await SfuPicture.ReceiveAsync(sfu, picture, codecs);

        Task<AudioPlaybackResult> playing = bob.PlayScreenAsync(AudioSources.Tone(LeftTone, bob.ScreenAudio.Outbound.PreferredFormat!.Value, length), film);
        await CallsHarness.EventuallyAsync(() => seen.Received.Marks.Length >= 1, "No picture arrived.");

        // Nothing of the sound has left: the picture stays at its start, however long that lasts.
        await Task.Delay(800);
        Assert.InRange(seen.Received.Marks.Max(), 1, 3);
        Assert.False(playing.IsCompleted);

        sfu.ReleasePublish((await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShareAudio })).AddTrack!.Cid);
        Assert.Equal(new AudioPlaybackResult(length, AudioPlaybackOutcome.Completed), await playing.WaitAsync(CallsHarness.Timeout));
        Assert.True(seen.Received.Marks.Max() > 50, "The picture did not go on: " + seen.Received.Marks.Max());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScreenSoundTheServerWillNotTake_IsNotSent_AndTheCallGoesOn(bool refused)
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(
            FakeRoom.Join(0, 0, Bob(1, Voice())), setup: s => s.RefuseSource = refused ? TrackSource.ScreenShareAudio : null);
        LiveKitCall bob = await ConnectedAsync(harness);
        IAudioSink sink = bob.ScreenAudio.Outbound;
        Assert.True(sink.TryWrite(Frame(sink, LeftTone, LeftTone, 0)));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShareAudio })).AddTrack!.Cid;
        if (!refused)
        {
            await PublishedAsync(sfu, cid);
            await sfu.SendAsync(new SignalResponse { TrackUnpublished = new TrackUnpublishedResponse { TrackSid = sfu.PublishedSids[cid] } });
        }

        await CallsHarness.EventuallyAsync(() => !bob.ScreenAudio.State.CanSend, "The screen's sound can still be sent.");
        Assert.Equal(CallState.Connected, bob.State);
        Assert.Null(bob.End);
        Assert.True(bob.Audio.State.CanSend);
        Assert.True(bob.Screen.State.CanSend);
        await Assert.ThrowsAsync<CallException>(() => bob.ScreenAudio.PlayAsync(AudioSources.Tone(LeftTone, sink.PreferredFormat!.Value, TimeSpan.FromSeconds(1))));
        Assert.Single(harness.Logs.WithEvent(5574));

        // The picture beside it is still shown.
        await using var film = new Film(10);
        Task<AudioPlaybackResult> playing = bob.PlayScreenAsync(AudioSources.Tone(LeftTone, sink.PreferredFormat!.Value, TimeSpan.FromMilliseconds(400)), film);
        Assert.Equal(AudioPlaybackOutcome.Completed, (await playing.WaitAsync(CallsHarness.Timeout)).Outcome);
    }

    [Fact]
    public async Task ScreenSound_OfTheParticipant_ArrivesInStereo_AndNothingOfItInTheVoice()
    {
        var voice = new Kept();
        await using CallsHarness harness = CallsHarness.Create(
            o => o with { Calls = o.Calls with { Video = new RtpVideoOptions { Codecs = new FakeVideoCodecs() }, Audio = new CallAudioOptions { InboundAudioSink = voice, DetectInBandDtmf = true } } });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), ScreenSound("TR_sound"))));
        LiveKitCall bob = await ConnectedAsync(harness);
        await CallsHarness.EventuallyAsync(() => bob.ScreenAudio.State.CanReceive && bob.Audio.State.CanReceive, "The call cannot receive.");

        await using var sound = await Sent.StartAsync(sfu, "TR_sound", LeftTone, RightTone);
        await using var spoken = await Sent.StartAsync(sfu, "TR_bob", Voiced, Voiced);
        var heard = new Kept();
        using var stop = new CancellationTokenSource();
        Task reading = Task.Run(async () =>
        {
            while (await bob.ScreenAudio.Inbound.ReadAsync(stop.Token) is { HasFrame: true } read)
            {
                heard.Keep(read.Frame.Data.Span, read.Frame.Format);
            }
        });
        await CallsHarness.EventuallyAsync(() => heard.Frames >= 50 && voice.Frames >= 50, "The sounds did not arrive.");

        heard.AssertTones(LeftTone, RightTone);

        Assert.True(voice.Level(0, LeftTone) < 200 && voice.Level(0, RightTone) < 200, "The screen's sound reached the voice.");
        Assert.True(voice.Level(0, Voiced) > 2000, "The voice did not arrive.");
        Assert.True(heard.Level(0, Voiced) < 200, "The voice reached the screen's sound.");

        // A phone key in the sound of a shared video is nobody's key press; the same tones from the microphone are.
        var digits = new ConcurrentQueue<string>();
        Task keys = Task.Run(async () =>
        {
            await foreach (DtmfEvent key in bob.Dtmf.ReadAsync(stop.Token))
            {
                digits.Enqueue(key.Digit.ToString());
            }
        });
        sound.Change(770, 1336);
        await CallsHarness.EventuallyAsync(() => heard.Level(0, 770) > 3000, "The keys' tones did not arrive.");
        sound.Change(LeftTone, RightTone);
        await CallsHarness.EventuallyAsync(() => heard.Level(0, 770) < 400, "The sound did not go on.");
        Assert.Empty(digits);
        spoken.Change(770, 1336);
        await CallsHarness.EventuallyAsync(() => voice.Level(0, 770) > 3000, "The voice's key tones did not arrive.");
        spoken.Change(Voiced, Voiced);
        await CallsHarness.EventuallyAsync(() => !digits.IsEmpty, "The key pressed into the microphone was not heard.");
        Assert.Single(digits);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => keys);
    }

    [Fact]
    public async Task Rejoin_PublishesEachAudioOnItsOwnTrack()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using var writing = new Speaking((bob.Audio.Outbound, Voiced, Voiced), (bob.ScreenAudio.Outbound, LeftTone, RightTone));
        string sound = (await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShareAudio })).AddTrack!.Cid;
        await PublishedAsync(sfu, sound);

        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        await using var replacement = new ScriptedSfu(rejoin) { Room = sfu.Room };
        replacement.Start();
        JoinResponse join = FakeRoom.Join(0, 0, Bob(1, Voice()));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new SignalResponse { Join = join });

        Assert.Equal(sound, (await replacement.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShareAudio })).AddTrack!.Cid);
        Assert.Equal(bob.Cid, (await replacement.NextAsync(r => r.AddTrack is { Source: TrackSource.Microphone })).AddTrack!.Cid);
        await using var voiceHeard = await Heard.ReceiveAsync(replacement, bob.Cid);
        await using var soundHeard = await Heard.ReceiveAsync(replacement, sound);
        await CallsHarness.EventuallyAsync(() => voiceHeard.Frames >= 50 && soundHeard.Frames >= 50, "The sounds did not go on.");

        voiceHeard.AssertTones(Voiced, Voiced);
        soundHeard.AssertTones(LeftTone, RightTone);
        Assert.Null(bob.End);
    }

    [Fact]
    public async Task ABroadcast_HasTheScreensSound()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using LiveKitRoomBroadcast everyone = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);
        Assert.True(everyone.ScreenAudio.IsSupported);
        Assert.True(everyone.ScreenAudio.State.CanSend);
        Assert.False(everyone.ScreenAudio.State.CanReceive);

        await using var writing = new Speaking((everyone.ScreenAudio.Outbound, LeftTone, RightTone));
        AddTrackRequest sound = (await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShareAudio })).AddTrack!;
        Assert.Equal(LiveKitRoomBroadcast.ScreenStreamName, sound.Stream);
        Assert.True(sound.Stereo);
        Assert.True(sound.DisableDtx);
        await PermittedAsync(sfu, "bob", sound.Cid);
        await using var heard = await Heard.ReceiveAsync(sfu, sound.Cid);
        await CallsHarness.EventuallyAsync(() => heard.Frames >= 50, "The broadcast's screen sound did not arrive.");
        heard.AssertTones(LeftTone, RightTone);
    }

    // ---- helpers ----

    private static TrackInfo ScreenSound(string sid) => FakeRoom.AudioTrack(sid, TrackSource.ScreenShareAudio);

    // One 20 ms frame of a tone on each channel, in the sink's format.
    private static AudioFrame Frame(IAudioSink sink, int left, int right, int index)
    {
        AudioFormat format = sink.PreferredFormat ?? new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48000, ChannelCount = 2 };
        int samples = format.SampleRate / 50;
        byte[] pcm = new byte[samples * format.ChannelCount * 2];
        for (int i = 0; i < samples; i++)
        {
            for (int channel = 0; channel < format.ChannelCount; channel++)
            {
                double phase = 2 * Math.PI * (channel == 0 ? left : right) * ((index * samples) + i) / format.SampleRate;
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), (short)(Math.Sin(phase) * 8000));
            }
        }

        return new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples };
    }

    // The decoded frames of one audio, and how loud each tone is on each channel of the last second.
    private sealed class Kept : IAudioFrameViewSink
    {
        private readonly List<short>[] channels = [[], []];
        private int frames;
        private int rate = 48000;

        public int Frames => Volatile.Read(ref frames);

        public bool TryWrite(in AudioFrameView frame)
        {
            Keep(frame.Data, frame.Format);
            return true;
        }

        public void Keep(ReadOnlySpan<byte> data, AudioFormat format)
        {
            lock (channels)
            {
                rate = format.SampleRate;
                int count = data.Length / 2 / format.ChannelCount;
                for (int i = 0; i < count; i++)
                {
                    for (int channel = 0; channel < 2; channel++)
                    {
                        int at = ((i * format.ChannelCount) + Math.Min(channel, format.ChannelCount - 1)) * 2;
                        channels[channel].Add(BinaryPrimitives.ReadInt16LittleEndian(data[at..]));
                    }
                }
            }

            Interlocked.Increment(ref frames);
        }

        // The amplitude of one frequency (Goertzel), over the last half second.
        public double Level(int channel, int frequency)
        {
            lock (channels)
            {
                List<short> samples = channels[channel];
                int count = Math.Min(samples.Count, rate / 2);
                if (count == 0)
                {
                    return 0;
                }

                double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / rate), one = 0, two = 0;
                for (int i = samples.Count - count; i < samples.Count; i++)
                {
                    (one, two) = (samples[i] + (coefficient * one) - two, one);
                }

                return 2 * Math.Sqrt(Math.Max(0, (one * one) + (two * two) - (coefficient * one * two))) / count;
            }
        }

        public void AssertTones(int left, int right)
        {
            Assert.True(Level(0, left) > 4000, $"The left channel lacks {left} Hz: {Level(0, left):F0}");
            Assert.True(Level(1, right) > 4000, $"The right channel lacks {right} Hz: {Level(1, right):F0}");
            if (left != right)
            {
                Assert.True(Level(0, right) < 400, $"The right tone is in the left channel: {Level(0, right):F0}");
                Assert.True(Level(1, left) < 400, $"The left tone is in the right channel: {Level(1, left):F0}");
            }
        }
    }

    // What the SFU decodes of a published audio.
    private sealed class Heard : IAsyncDisposable
    {
        private readonly Kept kept = new();
        private AudioPipeline pipeline = null!;

        public int Frames => kept.Frames;

        public void AssertTones(int left, int right) => kept.AssertTones(left, right);

        public static async Task<Heard> ReceiveAsync(ScriptedSfu sfu, string cid)
        {
            string mid = null!;
            await CallsHarness.EventuallyAsync(
                () => (mid = sfu.Room.Membership.PublishedTracks.FirstOrDefault(t => t.Cid == cid && t.Sid == sfu.PublishedSids.GetValueOrDefault(cid))?.Mid!) is not null,
                "The track was not published.");
            await CallsHarness.EventuallyAsync(() => sfu.Sfu.Transceivers.Any(t => t.Mid == mid && t.Negotiation is not null), $"m-line {mid} is not negotiated.");
            var heard = new Heard();
            heard.pipeline = Media.Start(sfu.TransceiverOf(mid), heard.kept);
            return heard;
        }

        public ValueTask DisposeAsync() => pipeline.DisposeAsync();
    }

    // Tones written to the call's sinks in real time, until disposed.
    private sealed class Speaking : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly (IAudioSink Sink, int Left, int Right)[] sounds;
        private readonly Task writing;

        public Speaking(params (IAudioSink Sink, int Left, int Right)[] written)
        {
            sounds = written;
            writing = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
                for (int index = 0; await timer.WaitForNextTickAsync(stop.Token); index++)
                {
                    lock (sounds)
                    {
                        foreach ((IAudioSink sink, int left, int right) in sounds)
                        {
                            sink.TryWrite(Frame(sink, left, right, index));
                        }
                    }
                }
            });
        }

        /// <summary>Changes the tones of every sound written.</summary>
        public void Change(int left, int right)
        {
            lock (sounds)
            {
                for (int i = 0; i < sounds.Length; i++)
                {
                    sounds[i] = (sounds[i].Sink, left, right);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await writing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // A participant's audio, as the SFU sends it on the section the client subscribed.
    private sealed class Sent : IAsyncDisposable
    {
        private AudioPipeline pipeline = null!;
        private Speaking speaking = null!;

        public static async Task<Sent> StartAsync(ScriptedSfu sfu, string sid, int left, int right)
        {
            string mid = await sfu.MidOfAsync(sid);
            await CallsHarness.EventuallyAsync(() => sfu.Sfu.Transceivers.Any(t => t.Mid == mid && t.Negotiation is not null), $"m-line {mid} is not negotiated.");
            var sent = new Sent();
            sent.pipeline = Media.Start(sfu.TransceiverOf(mid), null, new AudioEncodingOptions { Content = AudioContent.Music });
            sent.speaking = new Speaking((sent.pipeline.OutboundAudio!, left, right));
            return sent;
        }

        public void Change(int left, int right) => speaking.Change(left, right);

        public async ValueTask DisposeAsync()
        {
            await speaking.DisposeAsync();
            await pipeline.DisposeAsync();
        }
    }
}
