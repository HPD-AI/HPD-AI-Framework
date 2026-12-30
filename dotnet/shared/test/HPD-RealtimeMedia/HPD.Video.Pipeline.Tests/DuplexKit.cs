#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Net;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>A path that holds what one transport sends, in buffers of its own, until the test carries it to the other.</summary>
internal sealed class QueuePath : IDatagramPath
{
    private const int Slots = 1024;

    private readonly byte[][] buffers = [.. Enumerable.Range(0, Slots).Select(static _ => new byte[1600])];
    private readonly int[] lengths = new int[Slots];
    private readonly object gate = new();
    private int head;
    private int count;

    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 20000);

    public PathState State => PathState.Ready;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<PathStateChange?>(null);

    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new DatagramReceiveResult { HasDatagram = false });

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (count == Slots)
            {
                throw new InvalidOperationException("The test does not carry datagrams fast enough.");
            }

            int at = (head + count) % Slots;
            payload.Span.CopyTo(buffers[at]);
            lengths[at] = payload.Length;
            count++;
        }

        return ValueTask.CompletedTask;
    }

    public bool TryTake(byte[] into, out int length)
    {
        lock (gate)
        {
            if (count == 0)
            {
                length = 0;
                return false;
            }

            length = lengths[head];
            buffers[head].AsSpan(0, length).CopyTo(into);
            head = (head + 1) % Slots;
            count--;
            return true;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>The encoders of one side and the decoder of the other.</summary>
internal sealed class DuplexCodecs(IVideoCodecFactory encoders, IVideoDecoder decoder) : IVideoCodecFactory
{
    public IReadOnlyList<VideoCodecCapability> Capabilities { get; } = [];

    public bool TryCreateEncoder(in EncodedVideoFormat format, in VideoEncoderConfiguration configuration, [NotNullWhen(true)] out IVideoEncoder? encoder, [NotNullWhen(false)] out string? reason) =>
        encoders.TryCreateEncoder(format, configuration, out encoder, out reason);

    public bool TryCreateDecoder(in EncodedVideoFormat format, [NotNullWhen(true)] out IVideoDecoder? created, [NotNullWhen(false)] out string? reason)
    {
        created = decoder;
        reason = null;
        return true;
    }
}

/// <summary>One side of a call: a transport with a sender and a receiver, and what a test gives its pipeline.</summary>
internal sealed class DuplexEnd
{
    public DuplexEnd(uint ssrc, TimeProvider time, IDatagramPath path, bool readPath, bool nack, IRtpSenderClock? clock = null)
    {
        var codec = new RtpCodecParameters
        {
            PayloadType = Maps.Vp8PayloadType,
            MimeType = "video/VP8",
            ClockRate = 90000,
            RtcpFeedback = nack
                ? [RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication]
                : [RtpRtcpFeedback.PictureLossIndication],
        };
        Map = Maps.Create([codec], SdpMediaDirection.SendRecv);
        Transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = readPath,
            Keying = RtpKeying.None,
            TimeProvider = time,
            CanonicalName = "hpd-video-test",
            Congestion = new RtpCongestionOptions { FixedRate = 20_000_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } },
        });
        Sender = Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = ssrc });
        Receiver = Transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
        Transport.Apply(Map.CreateTransportParameters(Sender, Receiver));
    }

    public RtpVideoMediaMap Map { get; }

    public RtpTransport Transport { get; }

    public RtpSender Sender { get; }

    public RtpReceiver Receiver { get; }

    public VideoPipeline Pipeline { get; set; } = null!;
}

/// <summary>Two stepped pipelines over two real transports on fake time, joined by paths the test carries.</summary>
internal sealed class DuplexKit : IAsyncDisposable
{
    private readonly byte[] datagram = new byte[1600];
    private readonly QueuePath[] paths = [new(), new()];
    private readonly long?[] sendDue = new long?[2];
    private readonly long?[] receiveDue = new long?[2];

    public DuplexKit(
        Func<int, IVideoCodecFactory> codecs,
        IOwnedVideoFrameSink[] sinks,
        bool nack = true,
        System.Diagnostics.Metrics.IMeterFactory? meters = null)
    {
        for (int i = 0; i < 2; i++)
        {
            Ends[i] = new DuplexEnd((uint)(0x1111 * (i + 1)), Time, paths[i], readPath: false, nack);
        }

        for (int i = 0; i < 2; i++)
        {
            DuplexEnd end = Ends[i];
            end.Pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Sender = end.Sender,
                Receiver = end.Receiver,
                MediaMap = end.Map,
                Codecs = codecs(i),
                InboundSink = sinks[i],
                TimeProvider = Time,
                LoggerFactory = Logs,
                MeterFactory = meters,
                Stepped = true,
            });
        }
    }

    public ManualTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));

    public DuplexEnd[] Ends { get; } = new DuplexEnd[2];

    public LogRecorder Logs { get; } = new();

    /// <summary>Gets or sets which RTP packets are lost, asked with the side that sent it.</summary>
    public Func<int, bool>? Lose { get; set; }

    public int Lost { get; private set; }

    public void Run(double milliseconds, double tick = 5)
    {
        for (double left = milliseconds; left > 0; left -= tick)
        {
            Time.Advance(TimeSpan.FromMilliseconds(Math.Min(tick, left)));
            Pump();
        }
    }

    public void Pump()
    {
        for (int round = 0; ; round++)
        {
            Assert.True(round < 100, "The two sides never come to rest.");
            bool worked = false;
            for (int i = 0; i < 2; i++)
            {
                VideoPipeline pipeline = Ends[i].Pipeline;
                if (pipeline.TakeSendWake() || sendDue[i] <= Time.GetTimestamp())
                {
                    sendDue[i] = pipeline.Send!.Step();
                    worked = true;
                }

                Settle(i);
                worked |= Carry(i);
                if (pipeline.TakeReceiveWake() || receiveDue[i] <= Time.GetTimestamp())
                {
                    receiveDue[i] = pipeline.Receive!.Step();
                    worked = true;
                }

                Settle(i);
            }

            if (!worked)
            {
                return;
            }
        }
    }

    // The transport sends from a loop on the thread pool.
    private void Settle(int i)
    {
        RtpTransport transport = Ends[i].Transport;
        for (long from = Environment.TickCount64; !transport.EgressIdle || !transport.AllocationsDelivered || transport.FeedbackBuffersOutstanding != 0; Thread.Yield())
        {
            Assert.True(Environment.TickCount64 - from < 20_000, "The send loop did not go idle.");
        }
    }

    private bool Carry(int from)
    {
        bool any = false;
        DuplexEnd to = Ends[1 - from];
        while (paths[from].TryTake(datagram, out int length))
        {
            any = true;

            // RFC 5761: the second octet of RTCP is 192 to 223.
            bool rtcp = datagram[1] is >= 192 and <= 223;
            if (!rtcp && Lose?.Invoke(from) == true)
            {
                Lost++;
                continue;
            }

            to.Transport.ProcessDatagram(datagram, length, null);
            if (rtcp)
            {
                // The sender tells of a request it serves on the thread pool; the step that follows has to know of it.
                for (long started = Environment.TickCount64;
                    to.Pipeline.Send!.KeyFrameRequestsReceived < to.Sender.GetStatistics(0).KeyFrameRequestsServed;
                    Thread.Yield())
                {
                    Assert.True(Environment.TickCount64 - started < 20_000, "A request did not reach the sending side.");
                }

                continue;
            }

            ValueTask<RtpIncomingPacket?> read = to.Receiver.ReadAsync();
            Assert.True(read.IsCompleted, "The receiver did not take the packet.");
            using RtpIncomingPacket packet = read.Result!.Value;
            to.Pipeline.Receive!.OnPacket(packet);
        }

        return any;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (DuplexEnd end in Ends)
        {
            await end.Pipeline.DisposeAsync();
            await end.Transport.DisposeAsync();
        }
    }
}
