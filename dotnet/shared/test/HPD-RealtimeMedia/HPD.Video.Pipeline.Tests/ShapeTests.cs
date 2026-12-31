#nullable enable

using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>What a pipeline of one direction, or of two, is made of; its options; and a start that fails.</summary>
public sealed class ShapeTests
{
    /// <summary>The system's time, counting the timers asked of it: a pipeline's thread has one each.</summary>
    private sealed class Timers : TimeProvider
    {
        public int Created;

        public int FailsAt { get; init; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            Interlocked.Increment(ref Created) == FailsAt
                ? throw new InvalidOperationException("no timer")
                : base.CreateTimer(callback, state, dueTime, period);
    }

    private static DuplexEnd End() => new(0x1111, TimeProvider.System, new QueuePath(), readPath: false, nack: true);

    private static VideoPipelineOptions Options(
        DuplexEnd end,
        bool send,
        bool receive,
        RtpSender? sender = null,
        RtpReceiver? receiver = null,
        VideoSendOptions? options = null,
        VideoPlayout? playout = null,
        int capacity = 3,
        TimeProvider? time = null,
        LogRecorder? logs = null,
        OwnMeters? meters = null) => new()
    {
        Sender = sender ?? (send ? end.Sender : null),
        Receiver = receiver ?? (receive ? end.Receiver : null),
        MediaMap = end.Map,
        Codecs = new DuplexCodecs(new LiveEncoders(), new FakeDecoder()),
        Send = options ?? new VideoSendOptions(),
        Playout = playout ?? VideoPlayout.Immediate,
        InboundFrameCapacity = capacity,
        TimeProvider = time ?? TimeProvider.System,
        LoggerFactory = logs,
        MeterFactory = meters,
    };

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OnlyTheDirectionsInUseExist(bool send, bool receive)
    {
        DuplexEnd end = End();
        await using RtpTransport transport = end.Transport;
        var timers = new Timers();
        await using VideoPipeline pipeline = VideoPipeline.Start(Options(end, send, receive, time: timers));

        Assert.Equal((send ? 1 : 0) + (receive ? 1 : 0), timers.Created);
        Assert.Equal(send, pipeline.OutboundVideo is not null);
        Assert.Equal(send, pipeline.Send is not null);
        Assert.Equal(send, pipeline.Statistics.Send is not null);
        Assert.Equal(receive, pipeline.InboundVideo is not null);
        Assert.Equal(receive, pipeline.Receive is not null);
        Assert.Equal(receive, pipeline.Statistics.Receive is not null);
        Assert.False(pipeline.IsSendPaused);
        if (receive)
        {
            pipeline.RequestKeyFrame();
        }
        else
        {
            Assert.Throws<InvalidOperationException>(pipeline.RequestKeyFrame);
        }

        await pipeline.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(pipeline.RequestKeyFrame);
        Assert.Throws<ObjectDisposedException>(() => pipeline.Update(end.Map));
    }

    [Fact]
    public async Task OptionsAreCheckedForTheDirectionsInUse()
    {
        DuplexEnd end = End();
        await using RtpTransport transport = end.Transport;
        RtpSender audioSender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio });
        RtpReceiver audioReceiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        static string? Refused(VideoPipelineOptions options) =>
            Assert.ThrowsAny<ArgumentException>(() => VideoPipeline.Start(options)).ParamName;
        var bad = new VideoSendOptions { MaxFrameRate = 0 };
        var backwards = VideoPlayout.Smoothed with { MinDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromSeconds(1) };

        Assert.Equal("options.Sender", Refused(Options(end, send: false, receive: false)));
        Assert.Equal("options.Sender", Refused(Options(end, send: true, receive: false, sender: audioSender)));
        Assert.Equal("options.Receiver", Refused(Options(end, send: false, receive: true, receiver: audioReceiver)));
        Assert.Equal("options.Send.MaxFrameRate", Refused(Options(end, send: true, receive: true, options: bad)));
        Assert.Equal(
            "options.Send.MaxSendQueue",
            Refused(Options(end, send: true, receive: false, options: new VideoSendOptions { MaxSendQueue = TimeSpan.Zero })));

        // What belongs to the other direction is not read.
        await using (VideoPipeline.Start(Options(end, send: true, receive: false, playout: backwards, capacity: 0)))
        {
        }

        await using (VideoPipeline.Start(Options(end, send: false, receive: true, options: bad)))
        {
        }
    }

    [Fact]
    public async Task BeforeTheFirstAllocation_SendingIsNotPaused()
    {
        // The transport allocates on its timer, so its clock stands still.
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            TimeProvider = new HPD.Media.Tests.Shared.ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero)),
            Path = new QueuePath(),
            ReadPath = false,
            Keying = RtpKeying.None,
            CanonicalName = "hpd-video-test",
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video });
        await using VideoPipeline pipeline = VideoPipeline.Start(Options(End(), send: true, receive: false, sender: sender));

        Assert.Null(sender.Allocation);
        Assert.False(pipeline.IsSendPaused);
    }

    [Fact]
    public async Task AStartThatFailsHalfway_LeavesNothingAttached()
    {
        DuplexEnd end = End();
        await using RtpTransport transport = end.Transport;
        using var meters = new OwnMeters();
        var logs = new LogRecorder();
        TimeSpan horizon = end.Receiver.RepairHorizon;
        var timers = new Timers { FailsAt = 2 };

        // The decode thread and the receive loop are running when the encode thread cannot be made.
        Assert.Throws<InvalidOperationException>(() => VideoPipeline.Start(
            Options(end, send: true, receive: true, time: timers, logs: logs, meters: meters)));

        Assert.Equal(2, timers.Created);
        Assert.Equal(horizon, end.Receiver.RepairHorizon);
        Assert.Equal((1, 1), (logs.Count(7201), logs.Count(7259)));

        // The sender tells nobody of a request.
        byte[] pli = [0x81, 206, 0, 2, 0, 0, 0, 1, 0, 0, 0x11, 0x11];
        transport.ProcessDatagram(pli, pli.Length, null);
        Assert.Equal(1, end.Sender.GetStatistics(0).KeyFrameRequestsServed);
        await Task.Delay(100);
        Assert.Equal(0, meters.Count("hpd.video.keyframe.requests"));

        // And nothing else reads the receiver, so the next pipeline has it to itself.
        await using VideoPipeline again = VideoPipeline.Start(Options(end, send: true, receive: true));
    }
}
