#nullable enable

using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>The receive loop and the decode thread for real, on the system's time.</summary>
public sealed class ThreadTests
{
    private sealed class Live : IAsyncDisposable
    {
        private readonly byte[] datagram = new byte[1600];
        private long sequence = 100;

        public Live(IOwnedVideoFrameSink? sink, Action<Live>? configure = null)
        {
            Map = Maps.Create([Maps.Vp8()]);
            Transport = RtpTransport.Create(new RtpTransportOptions
            {
                Path = new SilentPath(),
                ReadPath = false,
                Keying = RtpKeying.None,
                CanonicalName = "hpd-video-test",
            });
            Receiver = Transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
            Transport.Apply(Map.CreateTransportParameters(null, Receiver));
            Codecs = new FakeCodecs(Decoder);
            configure?.Invoke(this);
            Pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Receiver = Receiver,
                MediaMap = Map,
                Codecs = Codecs,
                InboundSink = sink,
                LoggerFactory = Logs,
            });
        }

        public RtpVideoMediaMap Map { get; }

        public RtpTransport Transport { get; }

        public RtpReceiver Receiver { get; }

        public FakeDecoder Decoder { get; } = new();

        public FakeCodecs Codecs { get; }

        public LogRecorder Logs { get; } = new();

        public VideoPipeline Pipeline { get; }

        /// <summary>Puts one whole frame into the transport.</summary>
        public void Frame(bool key)
        {
            long number = sequence++;
            byte[] payload = Vp8Peer.Payload((int)(number & 0x7FFF), true, TestCodec.Vp8((int)number, [], key, 40));
            int length = PipelineKit.Write(datagram, number, (uint)number * 3000, true, payload, Maps.Ssrc, Maps.Vp8PayloadType, null, null);
            Transport.ProcessDatagram(datagram, length, null);
        }

        /// <summary>
        /// Sends a keyframe and then deltas, and a keyframe for every request, as a sender does: a machine that stalls the pipeline's
        /// threads for longer than its buffer lasts costs it the first one.
        /// </summary>
        public async Task SendUntilAsync(Func<bool> done, bool key = true)
        {
            long answered = Receiver.Statistics.PictureLossIndicationsSent;
            for (long from = Environment.TickCount64; !done();)
            {
                if (Environment.TickCount64 - from >= 20_000)
                {
                    Assert.Fail($"It did not happen. {Pipeline.Statistics.Receive} {Receiver.Statistics} {string.Join(" | ", Logs.Entries)}");
                }

                Frame(key);
                await Task.Delay(5);
                long asked = Receiver.Statistics.PictureLossIndicationsSent;
                key = asked != answered;
                answered = asked;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Pipeline.DisposeAsync();
            await Transport.DisposeAsync();
        }
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        for (long from = Environment.TickCount64; !done(); await Task.Delay(5))
        {
            Assert.True(Environment.TickCount64 - from < 20_000, "It did not happen.");
        }
    }

    private static RecordingSink Sink() => new(TimeProvider.System) { Records = false };

    [Fact]
    public async Task FramesAreDeliveredAndNoSinkIsCalledAfterDisposeReturns()
    {
        RecordingSink sink = Sink();
        await using var live = new Live(sink);
        await live.SendUntilAsync(() => sink.Count >= 20);

        await live.Pipeline.DisposeAsync();
        int delivered = sink.Count;
        Assert.True(live.Decoder.Disposed);
        for (int i = 0; i < 20; i++)
        {
            live.Frame(false);
        }

        await Task.Delay(50);
        Assert.Equal(delivered, sink.Count);
        Assert.Equal(1, live.Logs.Count(7201));
        Assert.Throws<ObjectDisposedException>(live.Pipeline.RequestKeyFrame);
        Assert.Throws<ObjectDisposedException>(() => live.Pipeline.Update(live.Map));
    }

    [Fact]
    public async Task TheFramesOfThePipelinesOwnSourceEndWhenItIsDisposed()
    {
        await using var live = new Live(null);
        IVideoSource source = live.Pipeline.InboundVideo!;
        int read = 0;
        Task reader = Task.Run(async () =>
        {
            while (await source.ReadAsync() is { } frame)
            {
                frame.Dispose();
                Interlocked.Increment(ref read);
            }
        });
        await live.SendUntilAsync(() => Volatile.Read(ref read) >= 5);

        await live.Pipeline.DisposeAsync();
        await reader.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task ABurstThatOverflowsTheBuffer_IsRecoveredFromByAKeyFrame()
    {
        RecordingSink sink = Sink();
        await using var live = new Live(sink);
        using var held = new ManualResetEventSlim();
        live.Decoder.OnDecode = (_, _, _) =>
        {
            held.Wait(TimeSpan.FromSeconds(20));
            return VideoCodecStatus.Success;
        };
        live.Frame(true);
        await WaitAsync(() => Volatile.Read(ref live.Decoder.Calls) == 1);
        for (int i = 0; i < 2 * VideoFrameAssembler.MaxWaitingFrames; i++)
        {
            live.Frame(false);
        }

        await WaitAsync(() => live.Pipeline.Statistics.Receive!.FramesDropped > 0);
        held.Set();
        await live.SendUntilAsync(() => live.Pipeline.Statistics.Receive!.KeyFramesDecoded >= 2, key: false);
        int delivered = sink.Count;
        await live.SendUntilAsync(() => sink.Count >= delivered + 5, key: false);
    }

    [Fact]
    public async Task SeveralThreadsMayDisposeAtOnce()
    {
        for (int round = 0; round < 20; round++)
        {
            RecordingSink sink = Sink();
            await using var live = new Live(sink);
            await live.SendUntilAsync(() => sink.Count >= 1);

            Task[] disposals = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await live.Pipeline.DisposeAsync();
                Assert.True(live.Decoder.Disposed);
            }))];
            live.Frame(false);
            await Task.WhenAll(disposals).WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [Fact]
    public async Task TheSinkMayDisposeThePipeline()
    {
        RecordingSink sink = Sink();
        await using var live = new Live(sink);
        bool returnedAtOnce = false;
        sink.OnWrite = () =>
        {
            ValueTask disposal = live.Pipeline.DisposeAsync();
            returnedAtOnce = disposal.IsCompletedSuccessfully;
            return true;
        };
        await live.SendUntilAsync(() => live.Logs.Count(7201) == 1);

        Assert.True(returnedAtOnce);
        await live.Pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, sink.Count);
        Assert.True(live.Decoder.Disposed);
    }

    [Fact]
    public async Task ASinkAndADecoderThatThrowDoNotEndTheThread()
    {
        RecordingSink sink = Sink();
        int writes = 0;
        sink.OnWrite = () => Interlocked.Increment(ref writes) % 2 == 0 ? throw new InvalidOperationException() : true;
        int calls = 0;
        await using var live = new Live(sink);
        live.Decoder.OnDecode = (_, _, _) => Interlocked.Increment(ref calls) == 3 ? throw new InvalidOperationException() : VideoCodecStatus.Success;

        // Every frame a keyframe: the one the decoder fails on costs one.
        long from = Environment.TickCount64;
        while (sink.Count < 10)
        {
            Assert.True(Environment.TickCount64 - from < 20_000, "It did not happen.");
            live.Frame(true);
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task TheMapMayChangeWhileFramesArrive()
    {
        RecordingSink sink = Sink();
        await using var live = new Live(sink);
        using var stop = new CancellationTokenSource();
        Task changes = Task.Run(async () =>
        {
            bool inactive = false;
            while (!stop.IsCancellationRequested)
            {
                inactive = !inactive;
                live.Pipeline.Update(Maps.Create([Maps.Vp8()], inactive ? HPD.Media.Sdp.SdpMediaDirection.Inactive : HPD.Media.Sdp.SdpMediaDirection.RecvOnly));
                _ = live.Pipeline.Statistics;
                live.Pipeline.RequestKeyFrame();
                await Task.Delay(1);
            }

            live.Pipeline.Update(live.Map);
        });
        for (int i = 0; i < 300; i++)
        {
            live.Frame(i % 10 == 0);
            await Task.Delay(1);
        }

        await stop.CancelAsync();
        await changes;
        int delivered = sink.Count;
        long from = Environment.TickCount64;
        while (sink.Count <= delivered + 3)
        {
            Assert.True(Environment.TickCount64 - from < 20_000, "It did not happen.");
            live.Frame(true);
            await Task.Delay(5);
        }

        Assert.Equal(0, live.Logs.Count(7212));
    }

    [Fact]
    public async Task TheThreadAsksAgainByItsTimerWithoutAnotherPacket()
    {
        RecordingSink sink = Sink();
        await using var live = new Live(sink);

        // One delta frame: the request at once, and the next ones with nothing else arriving.
        live.Frame(false);
        await WaitAsync(() => live.Receiver.Statistics.PictureLossIndicationsSent >= 3);
    }
}
