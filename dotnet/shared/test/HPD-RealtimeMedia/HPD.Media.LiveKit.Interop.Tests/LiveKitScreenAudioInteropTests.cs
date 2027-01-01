#nullable enable

using System.Buffers.Binary;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Collections.Concurrent;
using System.Diagnostics;
using HPD.Media.Rtp.Video.Sdp;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// The sound of a shared screen through a real SFU with <c>sync_streams</c> (design V-S8 section 3.3, acceptance row 4),
/// with HPD's own room client as the participant: stereo, apart from the voice, in step with the picture, and each audio on
/// its own track again after a rejoin.
/// </summary>
[Collection(LiveKitServerCollection.Name)]
public sealed class LiveKitScreenAudioInteropTests(LiveKitServerFixture server, ITestOutputHelper output)
{
    private const int Voiced = 440;
    private const int Left = 700;
    private const int Right = 1900;

    // What the picture and the sound change to at the same moment, to see how far apart the two arrive.
    private const int Changed = 3100;
    private const byte Dark = 60;
    private const byte Bright = 180;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly AudioFormat Stereo = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48000, ChannelCount = 2 };

    [DockerFact]
    public async Task ParticipantsScreenSound_ArrivesInStereo_InStepWithItsPicture_AndNothingOfItInTheVoice()
    {
        string room = await CreateRoomAsync();
        var voice = new Heard();
        using IHost host = await StartAgentAsync(room, new CallAudioOptions { InboundAudioSink = voice });
        await using InteropParticipant alice = await JoinAsync(room);
        LiveKitCall call = await CallAsync(host, room, "alice");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        await alice.Room.WaitForMediaConnectedAsync().WaitAsync(Timeout);
        var sound = new Heard();
        var picture = new Seen();
        using var stop = new CancellationTokenSource();
        Task listening = Task.Run(async () =>
        {
            await foreach (AudioFrame frame in call.ScreenAudio.ReadAsync(stop.Token))
            {
                sound.Keep(frame.Data.Span, frame.Format, frame.CaptureTime);
            }
        });
        Task watching = Task.Run(async () =>
        {
            await foreach (OwnedVideoFrame frame in call.Screen.ReadAsync(stop.Token))
            {
                picture.TryWrite(frame);
            }
        });

        LiveKitLocalTrack mic = await alice.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "alice-mic", Name = "alice", StreamId = "av" });
        await using AudioPipeline speaking = InteropAudio.StartPipeline(mic.Transceiver, null);
        await using var voiceWritten = new Writer(speaking.OutboundAudio!, Voiced, Voiced);
        VideoFrame[] shown = Plain(Dark);
        await using InteropVideo.Source screen = await InteropVideo.Source.StartAsync(alice, LiveKitTrackSource.ScreenShare, shown, "shared");
        LiveKitLocalTrack track = await alice.Room.PublishTrackAsync(new LiveKitTrackOptions
        {
            Cid = "alice-screen-sound",
            Name = "alice",
            Source = LiveKitTrackSource.ScreenShareAudio,
            StreamId = "shared",
            Stereo = true,
            Dtx = false
        });
        await using AudioPipeline playing = StartMusic(track.Transceiver);
        await using var written = new Writer(playing.OutboundAudio!, Left, Right);

        await InteropVideo.UntilAsync(() => sound.Frames >= 150 && picture.Count > 10 && voice.Frames >= 50, "The sounds and the picture did not arrive.");
        sound.AssertStereo(output, "LiveKit to HPD");
        Assert.True(voice.Level(0, Left) < 200 && voice.Level(0, Right) < 200, "The screen's sound reached the voice.");

        // Both change at once: the capture times of the first of each after it are the lip sync. A capture time is there
        // once the sender's reports are.
        await InteropVideo.UntilAsync(() => picture.Timed && sound.Timed, "The sound and the picture have no capture times.");
        shown[0] = Plain(Bright)[0];
        written.Change(Changed, Changed);
        await InteropVideo.UntilAsync(() => picture.Turned is not null && sound.Turned is not null, "The change did not arrive.");
        TimeSpan apart = (picture.Turned!.Value - sound.Turned!.Value).Duration();
        output.WriteLine($"screen picture and screen sound {apart.TotalMilliseconds:F0} ms apart");
        Assert.True(apart <= TimeSpan.FromMilliseconds(80), $"The sound and its picture are {apart} apart.");

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listening);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watching);
        await host.StopAsync();
    }

    [DockerFact]
    public async Task TheCallsScreenAndSound_ArriveAtTheParticipant_InStereo_AndAfterARejoinEachOnItsOwnTrack()
    {
        string room = await CreateRoomAsync();
        using IHost host = await StartAgentAsync(room, new CallAudioOptions());
        await using InteropParticipant alice = await JoinAsync(room);
        LiveKitCall call = await CallAsync(host, room, "alice");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        await alice.Room.WaitForMediaConnectedAsync().WaitAsync(Timeout);
        await using var voiceWritten = new Writer(call.Audio.Outbound, Voiced, Voiced);

        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Both turn late enough that the call's sender reports, which give what alice receives its capture times, are there.
        TimeSpan length = TimeSpan.FromSeconds(14);
        TimeSpan turnAt = TimeSpan.FromSeconds(10);
        await using var film = new Film(length, turnAt);
        Task<AudioPlaybackResult> played = call.PlayScreenAsync(new Turning(length, turnAt), film);
        var timeline = new RtpCaptureTimeline();
        timeline.Connected();

        LiveKitRemoteTrack soundTrack = await SubscribedAsync(alice, LiveKitTrackSource.ScreenShareAudio);
        var sound = new Heard();
        await using AudioPipeline hearing = InteropAudio.StartPipeline(soundTrack.Transceiver, sound, timeline);
        LiveKitRemoteTrack screenTrack = await SubscribedAsync(alice, LiveKitTrackSource.ScreenShare);
        var picture = new Seen();
        await using VideoPipeline watching = VideoPipeline.Start(new VideoPipelineOptions
        {
            Receiver = screenTrack.Transceiver.Receiver,
            MediaMap = InteropVideo.Map(screenTrack.Transceiver),
            Codecs = RealtimeMediaDefaults.Video.Codecs,
            InboundSink = picture,
            CaptureTimeline = timeline
        });
        await alice.Room.SetTrackSettingsAsync(screenTrack.TrackSid, new LiveKitTrackSettings());
        Assert.Equal("hpd:alice", soundTrack.Info.Name);
        Assert.Equal(screenTrack.Info.Stream, soundTrack.Info.Stream);

        await InteropVideo.UntilAsync(() => sound.Frames >= 100, "The call's screen sound did not arrive.");
        sound.AssertStereo(output, "HPD to LiveKit");

        // The capture times of the two, on one line by the stream they share: what a browser keeps them in step by.
        await InteropVideo.UntilAsync(() => picture.Turned is not null && sound.Turned is not null, "The change did not arrive.");
        TimeSpan apart = (picture.Turned!.Value - sound.Turned!.Value).Duration();
        output.WriteLine($"the call's screen picture and sound, as the participant places them, {apart.TotalMilliseconds:F0} ms apart");
        Assert.True(apart <= TimeSpan.FromMilliseconds(80), $"The sound and its picture are {apart} apart.");
        Assert.Equal(AudioPlaybackOutcome.Completed, (await played.WaitAsync(Timeout)).Outcome);

        // A full rejoin publishes both again: each audio finds its own track.
        string voiceTrack = (await SubscribedAsync(alice, LiveKitTrackSource.Microphone)).TrackSid;
        LiveKitRoom joined = host.Services.GetRequiredService<LiveKitRooms>().Rooms.Single();
        await ((LiveKitConnectionMembership)joined.Membership).Connection.SimulateServerLeaveAsync(
            LiveKitLeaveAction.Reconnect, LiveKitDisconnectReason.StateMismatch);
        await using var soundWritten = new Writer(call.ScreenAudio.Outbound, Left, Right);
        var voiceAgain = new Heard();
        var soundAgain = new Heard();
        LiveKitRemoteTrack voiceAfter = await SubscribedAsync(alice, LiveKitTrackSource.Microphone, not: voiceTrack);
        LiveKitRemoteTrack soundAfter = await SubscribedAsync(alice, LiveKitTrackSource.ScreenShareAudio, not: soundTrack.TrackSid);
        await using AudioPipeline hearingVoice = InteropAudio.StartPipeline(voiceAfter.Transceiver, voiceAgain);
        await using AudioPipeline hearingSound = InteropAudio.StartPipeline(soundAfter.Transceiver, soundAgain);
        await InteropVideo.UntilAsync(() => voiceAgain.Frames >= 100 && soundAgain.Frames >= 100, "The sounds did not go on after the rejoin.");
        soundAgain.AssertStereo(output, "after the rejoin");
        Assert.True(voiceAgain.Level(0, Voiced) > 4000, $"The voice is not on the voice's track: {voiceAgain.Level(0, Voiced):F0}");
        Assert.True(voiceAgain.Level(0, Left) < 400, "The screen's sound is on the voice's track.");
        Assert.True(soundAgain.Level(0, Voiced) < 400, "The voice is on the screen's track.");
        Assert.Null(call.End);
        await host.StopAsync();
    }

    [DockerFact]
    public async Task ATokenThatDoesNotAllowTheSource_LeavesTheCallWithoutItsScreenSound()
    {
        string room = await CreateRoomAsync();
        using IHost host = await StartAgentAsync(room, new CallAudioOptions(), join: false);
        LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
        string token = LiveKitAccessToken.Create(
            new LiveKitApiCredentials(LiveKitServerFixture.ApiKey, LiveKitServerFixture.ApiSecret),
            new LiveKitTokenOptions
            {
                Identity = "narrow-agent",
                Kind = LiveKitParticipantKind.Agent,
                Video = new LiveKitVideoGrant
                {
                    RoomJoin = true,
                    Room = room,
                    CanPublishSources = [LiveKitTrackSource.Microphone, LiveKitTrackSource.Camera, LiveKitTrackSource.ScreenShare]
                }
            });
        await rooms.JoinAsync(room, new LiveKitJoinOptions { Token = token, LeaveWhenEmpty = false });
        await using InteropParticipant alice = await JoinAsync(room);
        LiveKitCall call = await CallAsync(host, room, "alice");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(call.ScreenAudio.State.CanSend);

        await using var written = new Writer(call.ScreenAudio.Outbound, Left, Right);
        await InteropVideo.UntilAsync(() => !call.ScreenAudio.State.CanSend, "The server's refusal did not end the sending.");
        Assert.True(call.Audio.State.CanSend);
        Assert.Null(call.End);
        await host.StopAsync();
    }

    private async Task<string> CreateRoomAsync()
    {
        string room = "hpd-screen-sound-" + Guid.NewGuid().ToString("N")[..8];
        using var client = new LiveKitServerClient(new LiveKitServerOptions
        {
            Url = server.Url,
            ApiKey = LiveKitServerFixture.ApiKey,
            ApiSecret = LiveKitServerFixture.ApiSecret
        });
        await client.CreateRoomAsync(new LiveKitCreateRoom { Name = room, SyncStreams = true });
        return room;
    }

    private async Task<IHost> StartAgentAsync(string room, CallAudioOptions audio, bool join = true)
    {
        var log = new EventCapture(line => output.WriteLine($"agent {line}"));
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(log);
        builder.Services.AddCalls<Waiting>().AddLiveKit(_ => new LiveKitOptions
        {
            Url = server.Url,
            ApiKey = LiveKitServerFixture.ApiKey,
            ApiSecret = LiveKitServerFixture.ApiSecret,
            Rooms = join ? [room] : [],
            Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback, Video = RealtimeMediaDefaults.Video, Audio = audio }
        });
        IHost host = builder.Build();
        await host.StartAsync();
        return host;
    }

    // As InteropVideo joins, with the sound of a shared screen among what is subscribed.
    private async Task<InteropParticipant> JoinAsync(string room) => await InteropParticipant.JoinAsync(
        server.Url, room, "alice", output, options =>
        {
            var agent = new LiveKitTrackSubscription { Participants = p => p.Kind == LiveKitParticipantKind.Agent };
            return options with
            {
                PeerConnection = options.PeerConnection with
                {
                    FormatRules = options.PeerConnection.FormatRules.With(HPD.Media.Rtp.Video.Sdp.VideoSdpFormatRules.Default),
                    Codecs = new RtpCodecCapabilities
                    {
                        Audio = InteropParticipant.OpusOnly,
                        Video = LiveKitMedia.VideoCapabilities(RealtimeMediaDefaults.Video)
                    }
                },
                Subscriptions = new LiveKitSubscriptions
                {
                    Audio = agent with { Sources = [LiveKitTrackSource.Microphone, LiveKitTrackSource.ScreenShareAudio] },
                    Video = agent
                }
            };
        });

    private static async Task<LiveKitRemoteTrack> SubscribedAsync(InteropParticipant alice, LiveKitTrackSource source, string? not = null)
    {
        LiveKitRemoteTrack? track = null;
        await InteropVideo.UntilAsync(
            () => (track = alice.Room.RemoteTracks.FirstOrDefault(t => t.Info.Source == source && t.TrackSid != not)) is not null,
            $"No {source} track.");
        return track!;
    }

    private static async Task<LiveKitCall> CallAsync(IHost host, string room, string identity)
    {
        CallHost calls = host.Services.GetRequiredService<CallHost>();
        Call? call = null;
        await InteropVideo.UntilAsync(() => calls.TryGetCall($"lk:{room}:{identity}", out call), "No call.");
        return (LiveKitCall)call!;
    }

    private static AudioPipeline StartMusic(WebRtcTransceiver transceiver)
    {
        WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
        Assert.Equal(RtpAudioMediaMapStatus.Success, RtpAudioMediaMap.TryCreate(
            RtpAudioMediaMapSide.FromSdp(negotiated.LocalSection),
            RtpAudioMediaMapSide.FromSdp(negotiated.RemoteSection),
            negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
            negotiated.Direction,
            transceiver.Mid,
            negotiated.Generation,
            null,
            out RtpAudioMediaMap? map));
        return AudioPipeline.Start(new AudioPipelineOptions
        {
            Sender = transceiver.Sender,
            MediaMap = map!,
            Codecs = InteropAudio.Codecs,
            Encoding = new AudioEncodingOptions { Content = AudioContent.Music }
        });
    }

    private static VideoFrame[] Plain(byte luma)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 640, Height = 360 };
        byte[] data = new byte[format.ByteLength];
        data.AsSpan().Fill(128);
        data.AsSpan(0, 640 * 360).Fill(luma);
        return [VideoFrame.CreateContiguous(format, data)];
    }

    private static AudioFrame Tones(AudioFormat format, int left, int right, long first)
    {
        int samples = format.SampleRate / 50;
        byte[] pcm = new byte[samples * format.ChannelCount * 2];
        for (int i = 0; i < samples; i++)
        {
            for (int channel = 0; channel < format.ChannelCount; channel++)
            {
                double phase = 2 * Math.PI * (channel == 0 ? left : right) * (first + i) / format.SampleRate;
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), (short)(Math.Sin(phase) * 8000));
            }
        }

        return new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples };
    }

    private sealed class Waiting : ICallHandler
    {
        public Task HandleAsync(Call call, CancellationToken cancellationToken) => call.WaitForEndAsync(cancellationToken);
    }

    // Two tones written in real time until disposed.
    private sealed class Writer : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task writing;
        private volatile int left;
        private volatile int right;

        public Writer(IAudioSink sink, int leftTone, int rightTone)
        {
            left = leftTone;
            right = rightTone;
            AudioFormat format = sink.PreferredFormat!.Value;
            writing = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
                for (long first = 0; await timer.WaitForNextTickAsync(stop.Token); first += format.SampleRate / 50)
                {
                    sink.TryWrite(Tones(format, left, right, first));
                }
            });
        }

        public void Change(int leftTone, int rightTone)
        {
            left = leftTone;
            right = rightTone;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await writing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // A playback's sound: two tones, then another on both channels from the moment the picture turns.
    private sealed class Turning(TimeSpan length, TimeSpan turn) : IAudioSource
    {
        private long samples;

        public AudioFormat Format => Stereo;

        public bool CanChangeFormat => false;

        public AudioSourceState State => AudioSourceState.Open;

        public bool TryRead(out AudioFrame frame)
        {
            TimeSpan at = TimeSpan.FromSeconds(samples / (double)Stereo.SampleRate);
            if (at >= length)
            {
                frame = default;
                return false;
            }

            frame = at >= turn ? Tones(Stereo, Changed, Changed, samples) : Tones(Stereo, Left, Right, samples);
            samples += frame.SamplesPerChannel;
            return true;
        }

        public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            new(TryRead(out AudioFrame frame) ? new AudioReadResult { HasFrame = true, Frame = frame } : new AudioReadResult { HasFrame = false });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Its picture: 25 a second, dark and then bright.
    private sealed class Film(TimeSpan length, TimeSpan turn) : IVideoSource
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(40);
        private int read;

        public ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default)
        {
            TimeSpan at = Interval * read++;
            return at >= length
                ? new ValueTask<OwnedVideoFrame?>((OwnedVideoFrame?)null)
                : new ValueTask<OwnedVideoFrame?>(new OwnedVideoFrame
                {
                    Frame = Plain(at >= turn ? Bright : Dark)[0] with { CaptureTime = at },
                    Lease = new NoLease()
                });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoLease : HPD.Buffers.IByteBufferLease
    {
        public Memory<byte> Memory => Memory<byte>.Empty;

        public void Dispose()
        {
        }
    }

    // The capture time of the first bright picture that has one.
    private sealed class Seen : IOwnedVideoFrameSink
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public TimeSpan? Turned { get; private set; }

        public bool Timed { get; private set; }

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            using (frame)
            {
                Timed |= frame.Frame.CaptureTime is not null;
                if (Turned is null && frame.Frame.Y.Data.Span[0] > (Dark + Bright) / 2)
                {
                    Turned = frame.Frame.CaptureTime;
                }

                Interlocked.Increment(ref count);
            }

            return true;
        }
    }

    // What was decoded of one audio, and where the third tone began.
    private sealed class Heard : IAudioFrameViewSink
    {
        private readonly List<short>[] channels = [[], []];
        private int frames;

        public int Frames => Volatile.Read(ref frames);

        public TimeSpan? Turned { get; private set; }

        public bool Timed { get; private set; }

        public bool TryWrite(in AudioFrameView frame)
        {
            Keep(frame.Data, frame.Format, frame.CaptureTime);
            return true;
        }

        public void Keep(ReadOnlySpan<byte> data, AudioFormat format, TimeSpan? captureTime)
        {
            Assert.Equal(48000, format.SampleRate);
            Timed |= captureTime is not null;
            lock (channels)
            {
                int count = data.Length / 2 / format.ChannelCount;
                int from = channels[0].Count;
                for (int i = 0; i < count; i++)
                {
                    for (int channel = 0; channel < 2; channel++)
                    {
                        int at = ((i * format.ChannelCount) + Math.Min(channel, format.ChannelCount - 1)) * 2;
                        channels[channel].Add(BinaryPrimitives.ReadInt16LittleEndian(data[at..]));
                    }
                }

                if (Turned is null && Amplitude(channels[0], from, count, Changed) > 4000)
                {
                    Turned = captureTime;
                }
            }

            Interlocked.Increment(ref frames);
        }

        // The amplitude of one frequency over the last half second.
        public double Level(int channel, int frequency)
        {
            lock (channels)
            {
                int count = Math.Min(channels[channel].Count, 24000);
                return count == 0 ? 0 : Amplitude(channels[channel], channels[channel].Count - count, count, frequency);
            }
        }

        public void AssertStereo(ITestOutputHelper log, string path)
        {
            short[] left;
            short[] right;
            lock (channels)
            {
                left = [.. channels[0]];
                right = [.. channels[1]];
            }

            double leftSnr = InteropAudio.Snr(left, LiveKitScreenAudioInteropTests.Left);
            double rightSnr = InteropAudio.Snr(right, LiveKitScreenAudioInteropTests.Right);
            double crossed = Math.Max(Level(0, LiveKitScreenAudioInteropTests.Right), Level(1, LiveKitScreenAudioInteropTests.Left));
            log.WriteLine($"{path}: SNR left {leftSnr:F1} dB, right {rightSnr:F1} dB; the other channel's tone at {crossed:F0} of 8000");
            Assert.True(leftSnr >= 25, $"{path}: the left channel is at {leftSnr:F1} dB.");
            Assert.True(rightSnr >= 25, $"{path}: the right channel is at {rightSnr:F1} dB.");
            Assert.True(crossed < 400, $"{path}: left and right are not apart ({crossed:F0}).");
        }

        private static double Amplitude(List<short> samples, int from, int count, int frequency)
        {
            double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / 48000), one = 0, two = 0;
            for (int i = from; i < from + count; i++)
            {
                (one, two) = (samples[i] + (coefficient * one) - two, one);
            }

            return 2 * Math.Sqrt(Math.Max(0, (one * one) + (two * two) - (coefficient * one * two))) / count;
        }
    }
}
