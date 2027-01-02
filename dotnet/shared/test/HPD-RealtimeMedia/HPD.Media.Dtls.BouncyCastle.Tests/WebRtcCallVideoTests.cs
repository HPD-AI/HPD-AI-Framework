#nullable enable

using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Video.Pipeline;
using HPD.Media.RtpTransport;
using HPD.Media.TestSupport;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.RealtimeMedia;
using HPD.Video.Primitives;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>Video in a WebRTC call, between two HPD peers on loopback.</summary>
public sealed class WebRtcCallVideoTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options(FakeVideoCodecs? codecs = null) => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200),
        Codecs = [RtpAudioCodec.Pcmu()],
        Video = codecs is null ? null : new RtpVideoOptions { Codecs = codecs }
    };

    [Fact]
    public async Task OfferAndAnswer_CameraAndScreenFlowBothWays_EachOnItsOwnMember()
    {
        var offererCodecs = new FakeVideoCodecs();
        var answererCodecs = new FakeVideoCodecs();
        await using (WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(offererCodecs)))
        await using (WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(answererCodecs)))
        {
            await offerer.AcceptAnswerAsync(answerer.LocalDescription);
            await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
            Assert.Equal(CallMediaKinds.Audio | CallMediaKinds.Video, offerer.Media);
            Assert.Equal(CallMediaKinds.Audio | CallMediaKinds.Video, answerer.Media);

            await using var fromOfferer = new Pictures(answerer.Video);
            await using var screenFromOfferer = new Pictures(answerer.Screen);
            await using var fromAnswerer = new Pictures(offerer.Video);
            await using var screenFromAnswerer = new Pictures(offerer.Screen);
            await SendUntilAsync(
                () => fromOfferer.Count >= 5 && screenFromOfferer.Count >= 5 && fromAnswerer.Count >= 5 && screenFromAnswerer.Count >= 5,
                (offerer.Video, 11), (offerer.Screen, 12), (answerer.Video, 13), (answerer.Screen, 14));

            Assert.Equal([11], fromOfferer.Marks);
            Assert.Equal([12], screenFromOfferer.Marks);
            Assert.Equal([13], fromAnswerer.Marks);
            Assert.Equal([14], screenFromAnswerer.Marks);
            Assert.Equal(320, fromOfferer.Width);

            await WaitUntilAsync(() => answerer.Video.Statistics.Inbound.Frames >= 5 && offerer.Video.Statistics.Outbound.Encodings[0].Frames >= 5);
            Assert.Equal("video/VP8", answerer.Video.Statistics.Inbound.Codec);
            Assert.Equal("video/VP8", offerer.Video.Statistics.Outbound.Encodings[0].Codec);
            await WaitUntilAsync(() => offerer.Statistics.RoundTripTime is not null);
        }

        await WaitUntilAsync(() => Released(offererCodecs) && Released(answererCodecs));
    }

    [Fact]
    public async Task VideoOnly_TheCallConnectsWithoutAudio()
    {
        var codecs = new FakeVideoCodecs();
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(codecs) with { OfferAudio = false });
        // No voice; the one audio section is the screen's sound, which video brings.
        Assert.DoesNotContain(WebRtcSectionKind.Voice, offerer.LocalDescription.Sections.Values);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(codecs));
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.Equal(CallMediaKinds.Video, answerer.Media);
        Assert.NotNull(answerer.Audio.Inbound);
        Assert.False(answerer.Audio.State.CanReceive);
        Assert.False(answerer.Audio.State.CanSend);
        Assert.False(answerer.Dtmf.CanSend);
        await Assert.ThrowsAsync<NotSupportedException>(async () => await answerer.Dtmf.SendAsync("1"));

        await using var pictures = new Pictures(answerer.Video);
        await SendUntilAsync(() => pictures.Count >= 3, (offerer.Video, 21));
        await WaitUntilAsync(() => offerer.Statistics.RoundTripTime is not null);
    }

    [Fact]
    public async Task OffByDefault_TheAnswerRejectsVideo()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(new FakeVideoCodecs()));
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options());
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.Equal(CallMediaKinds.Audio, answerer.Media);
        Assert.Equal(CallMediaKinds.Audio, offerer.Media);
        Assert.Equal(2, answerer.LocalDescription.Sdp.Split("\r\nm=video 0 ").Length - 1);
        Assert.False(answerer.Video.IsSupported);
        Assert.False(offerer.Video.State.CanSend);
    }

    [Fact]
    public async Task AudioOnlyCall_WithVideoConfigured_MakesNoCodec()
    {
        var codecs = new FakeVideoCodecs();
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options());
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(codecs));
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        // A picture written to a call whose peer offered no video starts nothing.
        answerer.Video.Outbound.TryWrite(Picture(1));
        Assert.Equal(CallMediaKinds.Audio, answerer.Media);
        Assert.Equal(0, codecs.EncodersMade + codecs.DecodersMade);
    }

    [Fact]
    public async Task ClosingAsPipelinesStart_DisposesEveryCodecAndFrame()
    {
        for (int round = 0; round < 8; round++)
        {
            var offererCodecs = new FakeVideoCodecs();
            var answererCodecs = new FakeVideoCodecs();
            await using (WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(offererCodecs)))
            await using (WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(answererCodecs)))
            {
                // Both are read, so that the offerer is asked for them and makes its encoders.
                await ReadOnceAsync(answerer.Video);
                await ReadOnceAsync(answerer.Screen);
                offerer.Video.Outbound.TryWrite(Picture(1));
                offerer.Screen.Outbound.TryWrite(Picture(2));
                await offerer.AcceptAnswerAsync(answerer.LocalDescription);
                if (round % 2 == 0)
                {
                    await answerer.WaitForConnectedAsync().WaitAsync(Timeout);
                }

                if (round % 4 == 0)
                {
                    await WaitUntilAsync(() => offererCodecs.EncodersMade > 0);
                }

                await Task.WhenAll(offerer.HangUpAsync().AsTask(), answerer.HangUpAsync().AsTask()).WaitAsync(Timeout);
            }

            await WaitUntilAsync(() => Released(offererCodecs) && Released(answererCodecs));
        }
    }

    [Fact]
    public async Task APipelineThatFails_EndsItsDirectionOnly()
    {
        var offererCodecs = new FakeVideoCodecs { RefuseEncoder = true };
        var answererCodecs = new FakeVideoCodecs();
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(offererCodecs));
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(answererCodecs));
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        await using var back = new Pictures(offerer.Video);
        await ReadOnceAsync(answerer.Video);
        await SendUntilAsync(() => !offerer.Video.State.CanSend, (offerer.Video, 31));
        Assert.True(offerer.Video.State.CanReceive);
        Assert.True(offerer.Screen.State.CanSend);
        Assert.True(offerer.Audio.State.CanSend);
        Assert.Equal(CallState.Connected, offerer.State);
        Assert.False(offerer.Video.Outbound.TryWrite(Picture(31)));
        await SendUntilAsync(() => back.Count >= 3, (answerer.Video, 32));
    }

    /// <summary>
    /// Sound goes ahead of the screen and the screen ahead of the camera, and the two videos share the maximum as their
    /// priorities weigh, once both are sent; a camera alone has all of it.
    /// </summary>
    [Fact]
    public async Task SoundAheadOfTheScreenAheadOfTheCamera_AndTheMaximumIsSharedBetweenTheVideos()
    {
        WebRtcCallOptions options = Options(new FakeVideoCodecs());
        options = options with { Video = options.Video! with { MaxBitrate = 900_000 } };
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(options);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(new FakeVideoCodecs()));
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        RtpSender Sender(int section) => offerer.PeerConnection.Transceivers[section].Sender;
        RtpEncodingParameters Encoding(int section) => Sender(section).CurrentEncoding(0);

        await SendUntilAsync(() => Sender(1).MaxTotalBitrate == 900_000, (offerer.Video, 1));
        await SendUntilAsync(() => Sender(2).MaxTotalBitrate == 600_000, (offerer.Video, 1), (offerer.Screen, 2));

        Assert.Equal(300_000, Sender(1).MaxTotalBitrate);
        Assert.Equal(
            (RtpPriority.High, RtpPriority.Low, RtpPriority.Medium),
            (Encoding(0).Priority, Encoding(1).Priority, Encoding(2).Priority));
    }

    [Fact]
    public async Task ACameraWithAPlayoutDelay_IsRefused_SayingWhy()
    {
        var video = new RtpVideoOptions { Codecs = new FakeVideoCodecs(), Send = new VideoSendOptions { PlayoutDelay = default(RtpPlayoutDelay) } };

        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(
            () => WebRtcCall.OfferAsync(Options() with { Video = video }));
        Assert.Contains("lip sync", refused.Message, StringComparison.Ordinal);
        (video with { Send = new VideoSendOptions(), ScreenSend = video.Send }).Validate();
    }

    /// <summary>
    /// The channel that joins a call to its pipelines is not on the path of a picture: a write goes from the call to the
    /// pipeline's sink, and allocates nothing once the pools are warm.
    /// </summary>
    [Fact]
    public async Task AWrittenPicture_AllocatesNothingOnItsWayToThePipeline()
    {
        var codecs = new FakeVideoCodecs();
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(codecs));
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(new FakeVideoCodecs()));
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        await ReadOnceAsync(answerer.Video);
        await SendUntilAsync(() => codecs.EncodersMade == 1 && offerer.Video.Statistics.Outbound.Encodings[0].Frames >= 10, (offerer.Video, 1));

        CallVideo video = offerer.Video;
        VideoFrame picture = Picture(1);

        // A write that finds the encoder busy replaces the picture that waits, on the same pooled buffers.
        for (int i = 0; i < 200; i++)
        {
            video.Outbound.TryWrite(picture);
        }

        // The pool takes a buffer more when a write meets the encoder holding one, and the runtime allocates a little of its
        // own now and then. So several windows are measured: one that allocated nothing shows that no picture does.
        long[] windows = new long[5];
        for (int window = 0; window < windows.Length; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                video.Outbound.TryWrite(picture);
            }

            windows[window] = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Contains(0L, windows);
    }

    /// <summary>
    /// A voice with its picture (<see cref="Call.PlayAsync"/>): a burst of sound and the frame that belongs to it arrive with
    /// capture times at most 40 ms apart (V-S5 design section 8). A picture is stamped when it leaves, so one that a stall of the
    /// machine held back after its sound had left is later by that stall, and by no more.
    /// </summary>
    [Fact]
    public async Task APlayedVoiceAndItsPicture_ArriveInStepByCaptureTime()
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
            await foreach (AudioFrame frame in answerer.Audio.ReadAsync(stop.Token))
            {
                bool now = MemoryMarshal.Cast<byte, short>(frame.Data.Span).ContainsAnyExceptInRange((short)-4000, (short)4000);
                if (now && !loud && frame.CaptureTime is { } at)
                {
                    heard.Add(at);
                    if (heard.Count == Voice.Bursts)
                    {
                        return;
                    }
                }

                loud = now;
            }
        });
        Task seeing = Task.Run(async () =>
        {
            await foreach (OwnedVideoFrame frame in answerer.Video.ReadAsync(stop.Token))
            {
                using (frame)
                {
                    if (frame.Frame.CaptureTime is { } at)
                    {
                        seen.TryAdd(frame.Frame.Y.Data.Span[0], (at, Stopwatch.GetTimestamp()));
                        if (seen.ContainsKey(Voice.MarkOfBurst(Voice.Bursts - 1)))
                        {
                            return;
                        }
                    }
                }
            }
        });

        await using var voice = new Voice();
        await using var picture = new Avatar();
        AudioPlaybackResult result = await offerer.PlayAsync(voice, picture).WaitAsync(Timeout);
        Assert.Equal(AudioPlaybackOutcome.Completed, result.Outcome);
        await Task.WhenAll(hearing, seeing).WaitAsync(Timeout);

        Assert.Equal(Voice.Bursts, heard.Count);
        for (int burst = 0; burst < Voice.Bursts; burst++)
        {
            (TimeSpan picturedAt, long arrivedAt) = seen[Voice.MarkOfBurst(burst)];
            TimeSpan apart = (picturedAt - heard[burst]).Duration();

            // From the sound's time to the picture's arrival, and the little that the way here takes.
            long since = arrivedAt - (long)((apart + TimeSpan.FromMilliseconds(40)).TotalSeconds * Stopwatch.Frequency);
            TimeSpan stalled = machine.During(since, arrivedAt);
            Assert.True(
                apart <= TimeSpan.FromMilliseconds(40) + stalled,
                $"Burst {burst}: sound at {heard[burst]}, picture at {picturedAt}; the machine stalled for {stalled.TotalMilliseconds:F0} ms then ({machine}).");
        }
    }

    /// <summary>A call with video only plays an avatar by the machine's clock: every picture in its time, and nothing heard.</summary>
    [Fact]
    public async Task APlayedVoiceAndItsPicture_InAVideoOnlyCall_ShowsThePictureInItsTime()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(new FakeVideoCodecs()) with { OfferAudio = false });
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(new FakeVideoCodecs()));
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.False(offerer.Audio.State.CanSend);

        var marks = new HashSet<byte>();
        using var stop = new CancellationTokenSource(Timeout);
        Task seeing = Task.Run(async () =>
        {
            await foreach (OwnedVideoFrame frame in answerer.Video.ReadAsync(stop.Token))
            {
                using (frame)
                {
                    marks.Add(frame.Frame.Y.Data.Span[0]);
                    if (marks.Contains(40))
                    {
                        return;
                    }
                }
            }
        });

        await using var voice = new Voice();
        await using var picture = new Avatar();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        AudioPlaybackResult result = await offerer.PlayAsync(voice, picture).WaitAsync(Timeout);
        Assert.Equal(AudioPlaybackOutcome.Completed, result.Outcome);
        Assert.Equal(TimeSpan.Zero, result.Played);

        // Four seconds of voice, which nobody hears, still take four seconds.
        Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(3.9), $"{elapsed.Elapsed}");
        await seeing.WaitAsync(Timeout);
        Assert.True(marks.Count >= 20, $"{marks.Count} of 40 pictures arrived.");
    }

    // Four seconds of 20 ms frames, silent but for a 100 ms burst at 2, 2.5 and 3 s: by then the sender reports of both streams
    // (RTCP every 200 ms) have long tied their timestamps to one clock.
    internal sealed class Voice : IAudioSource
    {
        public const int Bursts = 3;

        private readonly byte[] frame = new byte[320];
        private int read;

        /// <summary>The mark of the picture whose capture time is the burst's: pictures come every 100 ms, marked from 1.</summary>
        public static byte MarkOfBurst(int burst) => (byte)(21 + (burst * 5));

        public AudioFormat Format => new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };

        public bool CanChangeFormat => false;

        public AudioSourceState State => AudioSourceState.Open;

        public bool TryRead(out AudioFrame next)
        {
            next = default;
            return false;
        }

        public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (read == 200)
            {
                return new(new AudioReadResult { HasFrame = false });
            }

            bool loud = read is >= 100 and < 175 && read % 25 < 5;
            MemoryMarshal.Cast<byte, short>(frame.AsSpan()).Fill(loud ? (short)16000 : (short)0);
            read++;
            return new(new AudioReadResult { HasFrame = true, Frame = new AudioFrame { Data = frame, Format = Format, SamplesPerChannel = 160 } });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Forty pictures, 100 ms apart, ready at once.
    internal sealed class Avatar : IVideoSource
    {
        private readonly RecyclingVideoFramePool pool = new();
        private int read;

        public ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (read == 40)
            {
                return new((OwnedVideoFrame?)null);
            }

            var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 320, Height = 240 };
            OwnedVideoFrame picture = pool.Rent(format);
            VideoFrame frame = picture.Frame;
            frame.Y.Data.Span.Fill((byte)(read + 1));
            var timed = new OwnedVideoFrame
            {
                Frame = frame with { CaptureTime = TimeSpan.FromMilliseconds(100 * read) },
                Lease = picture.Lease
            };
            read++;
            return new(timed);
        }

        public ValueTask DisposeAsync()
        {
            pool.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    // Makes one read that ends without a frame: from then on the video counts as read.
    internal static async Task ReadOnceAsync(CallVideo video)
    {
        using var cancel = new CancellationTokenSource();
        ValueTask<OwnedVideoFrame?> read = video.Inbound.ReadAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read);
    }

    private static bool Released(FakeVideoCodecs codecs) =>
        codecs.EncodersMade == codecs.EncodersDisposed && codecs.DecodersMade == codecs.DecodersDisposed && codecs.FramesRented == codecs.FramesReturned;

    internal static VideoFrame Picture(byte mark, int width = 320, int height = 240)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = width, Height = height };
        byte[] data = new byte[format.ByteLength];
        data.AsSpan().Fill(mark);
        return VideoFrame.CreateContiguous(format, data);
    }

    private static async Task SendUntilAsync(Func<bool> done, params (CallVideo Video, byte Mark)[] sources)
    {
        VideoFrame[] pictures = [.. sources.Select(source => Picture(source.Mark))];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        while (!done())
        {
            Assert.True(clock.Elapsed < Timeout, "The video did not arrive.");
            for (int i = 0; i < sources.Length; i++)
            {
                sources[i].Video.Outbound.TryWrite(pictures[i]);
            }

            await timer.WaitForNextTickAsync();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "The condition did not hold within 10 s.");
            await Task.Delay(20);
        }
    }

    // Reads one video of a call until disposed.
    internal sealed class Pictures : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly HashSet<byte> marks = [];
        private readonly Task reading;
        private int count;

        public Pictures(CallVideo video) => reading = Task.Run(async () =>
        {
            await foreach (OwnedVideoFrame frame in video.ReadAsync(stop.Token))
            {
                using (frame)
                {
                    if (count == 0)
                    {
                        FirstWasDiscontinuity = (frame.Frame.Flags & VideoFrameFlags.Discontinuity) != 0;
                    }

                    lock (marks)
                    {
                        marks.Add(frame.Frame.Y.Data.Span[0]);
                    }

                    Width = frame.Frame.Format.Width;
                    CaptureTime = frame.Frame.CaptureTime;
                    Interlocked.Increment(ref count);
                }
            }
        });

        public int Count => Volatile.Read(ref count);

        public int Width { get; private set; }

        public TimeSpan? CaptureTime { get; private set; }

        public bool FirstWasDiscontinuity { get; private set; }

        public byte[] Marks
        {
            get
            {
                lock (marks)
                {
                    return [.. marks];
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            try
            {
                await reading;
            }
            catch (OperationCanceledException)
            {
            }

            stop.Dispose();
        }
    }
}
