#nullable enable

using System.Collections.Concurrent;
using System.Net;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.Rtp;
using HPD.Media.RtpTransport;
using HPD.RealtimeMedia;
using HPD.Video.Primitives;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// What is wanted of a video, between two HPD peers on loopback and through <see cref="RtpVideoChannel"/> (V-S6 design
/// section 2.1).
/// </summary>
public sealed class WebRtcCallVideoReceiveTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options(VideoReceiveRequest? receive = null) => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200),
        Codecs = [RtpAudioCodec.Pcmu()],
        Video = new RtpVideoOptions { Codecs = new FakeVideoCodecs(), Receive = receive ?? VideoReceiveRequest.Full }
    };

    [Fact]
    public async Task APictureThatNobodyReadIsNotDecoded_AndComesWithTheFirstRead_AndAfterAPause()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options());
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options());
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        await using var sending = new Sending(offerer.Video);

        await UntilAsync(() => offerer.Video.Statistics.Outbound.Encodings[0].Frames >= 25);
        Assert.Equal(VideoPause.NotRead, answerer.Video.State.ReceivePause);
        Assert.Equal(0, answerer.Video.Statistics.Inbound.Frames);

        // The first read: a keyframe is asked for and comes, and pictures follow.
        await using IAsyncEnumerator<OwnedVideoFrame> reader = answerer.Video.ReadAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(Timeout));
        reader.Current.Dispose();
        Assert.Equal(VideoPause.None, answerer.Video.State.ReceivePause);
        Assert.Equal(1, answerer.Video.Statistics.Inbound.KeyFrames);

        // Paused by this side, the peer still sends, and nothing is made of it.
        answerer.Video.ReceiveRequest = VideoReceiveRequest.Paused;
        Assert.Equal(VideoPause.Requested, answerer.Video.State.ReceivePause);
        long sent = offerer.Video.Statistics.Outbound.Encodings[0].Frames;
        await UntilAsync(() => offerer.Video.Statistics.Outbound.Encodings[0].Frames >= sent + 10);
        VideoInboundStatistics before = answerer.Video.Statistics.Inbound;
        await UntilAsync(() => offerer.Video.Statistics.Outbound.Encodings[0].Frames >= sent + 50);
        VideoInboundStatistics after = answerer.Video.Statistics.Inbound;
        Assert.Equal(
            (before.Frames, before.DroppedFrames, before.KeyFrames, before.FreezeCount),
            (after.Frames, after.DroppedFrames, after.KeyFrames, after.FreezeCount));

        answerer.Video.ReceiveRequest = VideoReceiveRequest.Full;
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.True((reader.Current.Frame.Flags & VideoFrameFlags.Discontinuity) != 0);
        reader.Current.Dispose();
        Assert.Equal(before.KeyFrames + 1, answerer.Video.Statistics.Inbound.KeyFrames);
        Assert.Equal(0, answerer.Video.Statistics.Inbound.FreezeCount);
    }

    [Fact]
    public async Task ARequestOfTheOptionsOrSetWhileConnecting_HoldsWhenThePictureComes_AndItsFrameRateIsKept()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options(new VideoReceiveRequest { MaxFrameRate = 5 }));
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options(VideoReceiveRequest.Paused));
        Assert.Equal(VideoReceiveRequest.Paused, answerer.Video.ReceiveRequest);
        answerer.Video.ReceiveRequest = VideoReceiveRequest.Paused;
        answerer.Screen.ReceiveRequest = new VideoReceiveRequest { MaxWidth = 160 };
        await using var seen = new WebRtcCallVideoTests.Pictures(answerer.Video);
        await using var back = new WebRtcCallVideoTests.Pictures(offerer.Video);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        await using var sending = new Sending(offerer.Video);
        await using var returning = new Sending(answerer.Video);

        await UntilAsync(() => offerer.Video.Statistics.Outbound.Encodings[0].Frames >= 25 && back.Count >= 2);
        Assert.Equal(0, seen.Count);

        // Twenty-five pictures a second are sent; five a second are shown.
        int from = back.Count;
        long sent = answerer.Video.Statistics.Outbound.Encodings[0].Frames;
        await UntilAsync(() => answerer.Video.Statistics.Outbound.Encodings[0].Frames >= sent + 75);
        long encoded = answerer.Video.Statistics.Outbound.Encodings[0].Frames - sent;
        Assert.InRange(back.Count - from, 5, (int)(encoded / 3));

        answerer.Video.ReceiveRequest = VideoReceiveRequest.Full;
        await UntilAsync(() => seen.Count >= 3);
    }

    /// <summary>
    /// Requests from one thread and reads that come and go on others, at once: the call kind is told newer values only, and the
    /// last one is the one in force.
    /// </summary>
    [Fact]
    public async Task TheChannelFollowsRequestsAndReadsFromManyThreads_AndTheLastOneWins()
    {
        for (int round = 0; round < 20; round++)
        {
            await using var call = new ChannelCall();
            var asked = new ConcurrentQueue<VideoReceiveWanted>();
            await using var channel = new RtpVideoChannel(
                call.Camera,
                new RtpVideoOptions { Codecs = new FakeVideoCodecs(), UnreadTimeout = TimeSpan.FromMilliseconds(1) },
                RtpVideoRole.Camera,
                new RtpVideoBudget(null),
                new RtpCaptureTimeline(TimeProvider.System),
                TimeProvider.System,
                askPeer: asked.Enqueue);
            const int Requests = 300;
            using var stop = new CancellationTokenSource();
            Task reading = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await WebRtcCallVideoTests.ReadOnceAsync(call.Video);
                    await Task.Delay(1);
                }
            });
            await Task.Run(() =>
            {
                for (int i = 1; i <= Requests; i++)
                {
                    call.Video.ReceiveRequest = new VideoReceiveRequest { MaxWidth = 16 + i, IsPaused = i % 3 == 0 && i != Requests };
                    if (i % 16 == 0)
                    {
                        Thread.Yield();
                    }
                }
            });
            await stop.CancelAsync();
            await reading;

            // Nobody reads any more: the last value is the last request, unread.
            await UntilAsync(() => asked.LastOrDefault() is { IsRead: false } last && last.Request is { MaxWidth: 16 + Requests });
            Assert.Equal(call.Camera.ReceiveWanted, asked.Last());
            int[] widths = [.. asked.Select(static wanted => wanted.Request.MaxWidth ?? 0)];
            Assert.Equal(widths.Order(), widths);
        }
    }

    [Theory]
    [InlineData(RtpVideoRole.Camera, 100)]
    [InlineData(RtpVideoRole.Screen, 200)]
    public async Task TheChannelTellsTheValueItFindsAsItAttaches_OfItsOwnRole(RtpVideoRole role, int width)
    {
        await using var call = new ChannelCall();
        var asked = new ConcurrentQueue<VideoReceiveWanted>();
        await using var channel = new RtpVideoChannel(
            call.Camera,
            new RtpVideoOptions
            {
                Codecs = new FakeVideoCodecs(),
                Receive = new VideoReceiveRequest { MaxWidth = 100 },
                ScreenReceive = new VideoReceiveRequest { MaxWidth = 200 },
            },
            role,
            new RtpVideoBudget(null),
            new RtpCaptureTimeline(TimeProvider.System),
            TimeProvider.System,
            askPeer: asked.Enqueue);

        await UntilAsync(() => !asked.IsEmpty);

        Assert.Equal(new VideoReceiveWanted(new VideoReceiveRequest { MaxWidth = width }, IsRead: false), Assert.Single(asked));
    }

    /// <summary>
    /// A call kind that publishes is told when the source has, for 2 s, been one the publication does not serve: another number of
    /// sizes, or under half or over twice the long side.
    /// </summary>
    [Fact]
    public async Task TheChannelSaysWhenTheSourceOutgrewItsPublication()
    {
        await using var call = new ChannelCall();
        var time = new HPD.Media.Tests.Shared.ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var published = new ConcurrentQueue<(int, int)>();
        var outgrown = new ConcurrentQueue<(int, int)>();
        await using var channel = new RtpVideoChannel(
            call.Camera,
            new RtpVideoOptions { Codecs = new FakeVideoCodecs() },
            RtpVideoRole.Camera,
            new RtpVideoBudget(null),
            new RtpCaptureTimeline(time),
            time,
            publish: (width, height, _) =>
            {
                published.Enqueue((width, height));
                return Task.CompletedTask;
            },
            outgrown: (width, height) => outgrown.Enqueue((width, height)));
        channel.Start();

        void Write(int width, int height)
        {
            var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = width, Height = height };
            Assert.True(call.Video.Outbound.TryWrite(VideoFrame.CreateContiguous(format, new byte[format.ByteLength])));
        }

        Write(640, 360);
        await UntilAsync(() => !published.IsEmpty);
        Assert.Equal((640, 360), Assert.Single(published));
        Assert.Equal(["q", "h"], channel.SizesFor(640, 360).Select(static size => size.Rid));

        // Two sizes still: no matter how long.
        Write(900, 506);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(outgrown);

        // Three sizes, but not for 2 s on end.
        Write(1280, 720);
        time.Advance(TimeSpan.FromSeconds(1.9));
        Write(640, 360);
        Write(1280, 720);
        time.Advance(TimeSpan.FromSeconds(1.9));
        Assert.Empty(outgrown);
        time.Advance(TimeSpan.FromSeconds(0.1));
        Assert.Equal((1280, 720), Assert.Single(outgrown));

        // That is the published size now. Twice the long side is within it, more is not; less than half is not either.
        outgrown.Clear();
        Write(2560, 1440);
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Empty(outgrown);
        Write(2562, 1440);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal((2562, 1440), Assert.Single(outgrown));

        outgrown.Clear();
        Write(1280, 720);       // under half of 2562
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal((1280, 720), Assert.Single(outgrown));
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Timeout, "The condition did not hold.");
            await Task.Delay(20);
        }
    }

    // Writes a picture every 40 ms until disposed.
    private sealed class Sending : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task writing;

        public Sending(CallVideo video) => writing = Task.Run(async () =>
        {
            VideoFrame picture = WebRtcCallVideoTests.Picture(1);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
            while (!stop.IsCancellationRequested)
            {
                video.Outbound.TryWrite(picture);
                await timer.WaitForNextTickAsync();
            }
        });

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await writing;
            stop.Dispose();
        }
    }

    private sealed record ChannelOptions : CallOptions;

    // A call that is nothing but a camera, for a channel to drive.
    internal sealed class ChannelCall : Call
    {
        public ChannelCall()
            : base("channel", CallDirection.Inbound, new CallIdentity("test"), new ChannelOptions()) =>
            Camera = SupportVideo(Video);

        public CallVideoRoute Camera { get; }

        public override CallStatistics Statistics => default;

        protected override AudioStatistics ReadAudioStatistics() => new();

        protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;
    }
}
