#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Threading.Channels;
using HPD.Buffers;
using HPD.Media.Transport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>One direction of a wire: what one transport sends, the other reads.</summary>
internal sealed class WirePath(Channel<byte[]> outbound, Channel<byte[]> inbound) : IDatagramPath
{
    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 20000);

    public PathState State => PathState.Ready;

    public static (WirePath, WirePath) Pair()
    {
        Channel<byte[]> there = Channel.CreateUnbounded<byte[]>();
        Channel<byte[]> back = Channel.CreateUnbounded<byte[]>();
        return (new WirePath(there, back), new WirePath(back, there));
    }

    public async ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return null;
    }

    public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        byte[] next = await inbound.Reader.ReadAsync(cancellationToken);
        next.CopyTo(destination);
        return new DatagramReceiveResult { HasDatagram = true, BytesWritten = next.Length, Hint = DatagramProtocolHint.SrtpOrSrtcp };
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        outbound.Writer.TryWrite(payload.ToArray());
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A thread-safe encoder that counts, and does what a test says in the middle of a frame.</summary>
internal sealed class LiveEncoders : IVideoCodecFactory
{
    public int Created;
    public int Disposed;
    public int Encodes;

    public Action? OnEncode { get; set; }

    public Action? OnCreate { get; set; }

    public ConcurrentDictionary<string, bool> Threads { get; } = new();

    public IReadOnlyList<VideoCodecCapability> Capabilities { get; } = [];

    public bool TryCreateEncoder(in EncodedVideoFormat format, in VideoEncoderConfiguration configuration, [NotNullWhen(true)] out IVideoEncoder? encoder, [NotNullWhen(false)] out string? reason)
    {
        OnCreate?.Invoke();
        Interlocked.Increment(ref Created);
        encoder = new Encoder(this) { Configuration = configuration };
        reason = null;
        return true;
    }

    public bool TryCreateDecoder(in EncodedVideoFormat format, [NotNullWhen(true)] out IVideoDecoder? decoder, [NotNullWhen(false)] out string? reason)
    {
        decoder = null;
        reason = "not here";
        return false;
    }

    private sealed class Encoder(LiveEncoders owner) : IVideoEncoder
    {
        private bool disposed;
        private bool key = true;
        private int id;

        public VideoEncoderConfiguration Configuration;

        public VideoEncoderInfo Info { get; } = new()
        {
            Encoding = VideoEncoding.Vp8,
            Implementation = "test",
            ScalabilityModes = [VideoScalabilityMode.L1T1],
            MinWidth = 1,
            MinHeight = 1,
            MaxWidth = 16384,
            MaxHeight = 16384,
            MinBitrate = 30_000,
            MaxBitrate = 100_000_000,
        };

        public VideoCodecStatus Configure(in VideoEncoderConfiguration next)
        {
            Configuration = next;
            key = true;
            return VideoCodecStatus.Success;
        }

        public void SetRates(in VideoEncoderRates rates)
        {
        }

        public void RequestKeyFrame() => key = true;

        public VideoCodecStatus Encode(in VideoFrame frame, IEncodedVideoFrameSink sink)
        {
            Assert.False(disposed, "A disposed encoder was called.");
            owner.Threads[Thread.CurrentThread.Name ?? ""] = true;
            Interlocked.Increment(ref owner.Encodes);
            owner.OnEncode?.Invoke();
            Assert.False(disposed, "An encoder was disposed inside its call.");
            sink.TryWrite(new EncodedVideoFrame
            {
                Format = Configuration.Format,
                Data = TestCodec.Vp8(id++, [], key, 1500),
                IsKeyFrame = key,
                Width = frame.Format.Width,
                Height = frame.Format.Height,
                RtpTimestamp = frame.RtpTimestamp,
            });
            key = false;
            return VideoCodecStatus.Success;
        }

        public ValueTask DisposeAsync()
        {
            Assert.False(disposed, "An encoder was disposed twice.");
            disposed = true;
            Interlocked.Increment(ref owner.Disposed);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Frames whose leases count their releases.</summary>
internal sealed class CountedFrames
{
    private readonly ConcurrentQueue<Lease> leases = new();

    public OwnedVideoFrame Rent()
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 320, Height = 180 };
        var lease = new Lease(new byte[format.ByteLength]);
        leases.Enqueue(lease);
        return new OwnedVideoFrame { Frame = VideoFrame.CreateContiguous(format, lease.Memory), Lease = lease };
    }

    public void AssertEachReleasedOnce()
    {
        int[] releases = [.. leases.Select(static lease => lease.Releases)];
        Assert.True(releases.All(static count => count == 1), $"{releases.Count(static c => c == 0)} never released, {releases.Count(static c => c > 1)} more than once.");
    }

    private sealed class Lease(byte[] memory) : IByteBufferLease
    {
        public int Releases;

        public Memory<byte> Memory => memory;

        public void Dispose() => Interlocked.Increment(ref Releases);
    }
}

/// <summary>A sink that a test fills in after the pipeline exists.</summary>
internal sealed class HookSink : IOwnedVideoFrameSink
{
    public int Count;

    public Func<OwnedVideoFrame, bool>? Take { get; set; }

    public ConcurrentDictionary<string, bool> Threads { get; } = new();

    public bool TryWrite(in OwnedVideoFrame frame)
    {
        Threads[Thread.CurrentThread.Name ?? ""] = true;
        Interlocked.Increment(ref Count);
        if (Take is { } take)
        {
            return take(frame);
        }

        frame.Dispose();
        return true;
    }
}

/// <summary>Two pipelines that send to each other, with their own threads, on the system's time.</summary>
internal sealed class LiveDuplex : IAsyncDisposable
{
    public LiveDuplex()
    {
        (WirePath first, WirePath second) = WirePath.Pair();
        Ends = [new DuplexEnd(0x1111, TimeProvider.System, first, readPath: true, nack: true),
            new DuplexEnd(0x2222, TimeProvider.System, second, readPath: true, nack: true)];
        for (int i = 0; i < 2; i++)
        {
            Ends[i].Pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Sender = Ends[i].Sender,
                Receiver = Ends[i].Receiver,
                MediaMap = Ends[i].Map,
                Codecs = new DuplexCodecs(Encoders[i], Decoders[i]),
                InboundSink = Sinks[i],
                LoggerFactory = Logs,
            });
        }
    }

    public DuplexEnd[] Ends { get; }

    public LiveEncoders[] Encoders { get; } = [new(), new()];

    public FakeDecoder[] Decoders { get; } = [new(), new()];

    public HookSink[] Sinks { get; } = [new(), new()];

    public LogRecorder Logs { get; } = new();

    public CountedFrames Frames { get; } = new();

    public VideoPipeline this[int side] => Ends[side].Pipeline;

    public void Write(int side)
    {
        OwnedVideoFrame frame = Frames.Rent();
        if (this[side].OutboundVideo?.TryWrite(frame) != true)
        {
            frame.Dispose();
        }
    }

    /// <summary>Writes on the given sides, at a source's pace, until something happened.</summary>
    public async Task WriteUntilAsync(Func<bool> done, params int[] sides)
    {
        for (long from = Environment.TickCount64; !done(); await Task.Delay(10))
        {
            Assert.True(Environment.TickCount64 - from < 20_000, "It did not happen.");
            foreach (int side in sides)
            {
                Write(side);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (DuplexEnd end in Ends)
        {
            await end.Pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            await end.Transport.DisposeAsync();
        }
    }
}

/// <summary>Both directions at once on real threads.</summary>
public sealed class LiveDuplexTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private static void NothingFailed(LiveDuplex live)
    {
        Assert.Equal(0, live.Logs.Count(7212));
        Assert.Equal(0, live.Logs.Count(7260));
        Assert.Equal(0, live.Logs.Count(7257));
    }

    [Fact]
    public async Task BothSidesSendAndReceive_EachDirectionOnItsOwnThread_WhileTheMapChanges()
    {
        await using var live = new LiveDuplex();
        await live.WriteUntilAsync(() => live.Sinks[0].Count >= 20 && live.Sinks[1].Count >= 20, 0, 1);
        Assert.Equal(["HPD video encode"], live.Encoders[0].Threads.Keys);
        Assert.Equal(["HPD video decode"], live.Sinks[0].Threads.Keys);

        using var stop = new CancellationTokenSource();
        Task changes = Task.Run(async () =>
        {
            for (bool inactive = true; !stop.IsCancellationRequested; inactive = !inactive)
            {
                live[0].Update(inactive ? Maps.Create([Maps.Vp8()], HPD.Media.Sdp.SdpMediaDirection.Inactive) : live.Ends[0].Map);
                _ = live[0].Statistics;
                _ = live[0].IsSendPaused;
                live[0].RequestKeyFrame();
                await Task.Delay(3);
            }

            live[0].Update(live.Ends[0].Map);
        });
        int until = live.Encoders[0].Encodes + 40;
        await live.WriteUntilAsync(() => live.Encoders[0].Encodes >= until, 0, 1);
        await stop.CancelAsync();
        await changes.WaitAsync(Limit);
        int there = live.Sinks[1].Count;
        int back = live.Sinks[0].Count;
        await live.WriteUntilAsync(() => live.Sinks[0].Count >= back + 10 && live.Sinks[1].Count >= there + 10, 0, 1);

        VideoPipelineStatistics statistics = live[0].Statistics;
        Assert.True(statistics.Send!.Encodings[0].FramesSent > 0 && statistics.Receive!.FramesDecoded > 0);
        NothingFailed(live);
    }

    [Fact]
    public async Task AStepThatThrows_IsTriedAgainWithoutAnotherFrame()
    {
        await using var live = new LiveDuplex();
        int attempts = 0;
        live.Encoders[0].OnCreate = () =>
        {
            if (Interlocked.Increment(ref attempts) <= 4)
            {
                throw new InvalidOperationException("no encoder yet");
            }
        };

        // Frames until the first attempt, and then none: the one that waits is what is sent.
        await live.WriteUntilAsync(() => Volatile.Read(ref attempts) >= 1, 0);
        for (long from = Environment.TickCount64; live.Sinks[1].Count == 0; await Task.Delay(10))
        {
            Assert.True(Environment.TickCount64 - from < 20_000, "It was not tried again.");
        }

        Assert.Equal(1, live.Logs.Count(7260));
    }

    [Fact]
    public async Task ASinkMayWriteWhatItReceivesBack()
    {
        await using var live = new LiveDuplex();
        live.Sinks[1].Take = frame =>
        {
            if (!live[1].OutboundVideo!.TryWrite(frame))
            {
                frame.Dispose();
            }

            return true;
        };

        // Only one side has a source: whatever it receives is its own, come back.
        await live.WriteUntilAsync(() => live.Sinks[0].Count >= 20, 0);
        NothingFailed(live);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASinkMayDisposeThePipelineThatSends(bool block)
    {
        await using var live = new LiveDuplex();
        var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        live.Sinks[1].Take = frame =>
        {
            frame.Dispose();
            Task disposal = live[1].DisposeAsync().AsTask();

            // A sink that waits for it must not wait for its own thread.
            bool ended = !block || disposal.Wait(Limit);
            disposed.TrySetResult(ended && (!block || live.Encoders[1].Disposed == live.Encoders[1].Created));
            return true;
        };

        await live.WriteUntilAsync(() => disposed.Task.IsCompleted, 0, 1);

        Assert.True(await disposed.Task);
        await live[1].DisposeAsync().AsTask().WaitAsync(Limit);
        Assert.Equal(live.Encoders[1].Created, live.Encoders[1].Disposed);
        NothingFailed(live);
    }

    [Fact]
    public async Task ASecondDisposalWaitsForTheEncodeThatRuns()
    {
        await using var live = new LiveDuplex();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        live.Encoders[0].OnEncode = () =>
        {
            entered.Set();
            Assert.True(release.Wait(Limit));
        };
        await live.WriteUntilAsync(() => entered.IsSet, 0);
        uint packets = live.Ends[0].Sender.GetStatistics(0).PacketCount;

        Task sink = live[0].OutboundVideo!.DisposeAsync().AsTask();
        Task sinkAgain = live[0].OutboundVideo!.DisposeAsync().AsTask();
        Task first = live[0].DisposeAsync().AsTask();
        Task second = live[0].DisposeAsync().AsTask();
        await Task.Delay(50);

        Assert.False(sink.IsCompleted || sinkAgain.IsCompleted || first.IsCompleted || second.IsCompleted);
        Assert.Equal(0, live.Encoders[0].Disposed);
        release.Set();
        await Task.WhenAll(sink, sinkAgain, first, second).WaitAsync(Limit);
        Assert.Equal(1, live.Encoders[0].Disposed);
        Assert.Equal(packets, live.Ends[0].Sender.GetStatistics(0).PacketCount);
    }

    [Fact]
    public async Task DisposalsFromEveryPlaceAtOnce_ReleaseEverythingOnce()
    {
        for (int round = 0; round < 60; round++)
        {
            var live = new LiveDuplex();
            await using (live)
            {
                await live.WriteUntilAsync(() => live.Sinks[0].Count >= 1 && live.Encoders[0].Encodes >= 1, 0, 1);
                VideoPipeline pipeline = live[0];
                var random = new Random(round);

                // From the encoder's call and from the sink, on some rounds, while other threads write and dispose.
                if (round % 3 == 0)
                {
                    live.Encoders[0].OnEncode = () => _ = pipeline.DisposeAsync();
                }

                if (round % 4 == 0)
                {
                    live.Sinks[0].Take = frame =>
                    {
                        frame.Dispose();
                        _ = pipeline.DisposeAsync();
                        return true;
                    };
                }

                using var stop = new CancellationTokenSource();
                Task[] writers = [.. Enumerable.Range(0, 2).Select(side => Task.Run(() =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        live.Write(side);
                        Thread.SpinWait(2000);
                    }
                }))];
                int pause = random.Next(0, 5);
                await Task.Delay(pause);
                Task[] disposals = [.. Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
                {
                    if (i == 0)
                    {
                        await pipeline.OutboundVideo!.DisposeAsync();
                    }
                    else
                    {
                        await pipeline.DisposeAsync();
                    }

                    // Whoever waited sees an encoder that is wholly gone.
                    Assert.Equal(live.Encoders[0].Created, Volatile.Read(ref live.Encoders[0].Disposed));
                }))];
                await Task.WhenAll(disposals).WaitAsync(Limit);
                int encodes = live.Encoders[0].Encodes;
                await stop.CancelAsync();
                await Task.WhenAll(writers).WaitAsync(Limit);
                Assert.Equal(encodes, live.Encoders[0].Encodes);
            }

            live.Frames.AssertEachReleasedOnce();
            NothingFailed(live);
        }
    }
}
