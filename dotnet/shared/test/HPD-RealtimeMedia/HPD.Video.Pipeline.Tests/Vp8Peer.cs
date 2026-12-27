#nullable enable

using HPD.Media.Rtp.Video;

namespace HPD.Video.Pipeline.Tests;

/// <summary>
/// A VP8 sender at 30 frames a second behind a network of its own, on the kit's time: it answers a picture loss
/// indication with a keyframe, as the peer of the pipeline would.
/// </summary>
internal sealed class Vp8Peer(PipelineKit kit)
{
    public const double Interval = 1000.0 / 30;

    private readonly PriorityQueue<(long Sequence, uint Timestamp, bool Marker, byte[] Payload, uint Ssrc), (double, long)> network = new();
    private long order;
    private long seen;
    private double requestAt = double.PositiveInfinity;
    private double nextFrame;
    private double lastArrival;
    private int frames;

    public long NextSequence { get; set; } = 1000;

    public int PictureId { get; set; } = 1;

    public uint Timestamp { get; set; } = 90_000;

    public uint Ssrc { get; set; } = Maps.Ssrc;

    /// <summary>Gets or sets one way of the network, in milliseconds.</summary>
    public double Delay { get; set; } = 20;

    /// <summary>Gets or sets what is added to <see cref="Delay"/> for each packet.</summary>
    public Func<double>? Jitter { get; set; }

    /// <summary>Gets or sets whether a packet keeps its place behind the one before it, however late that one is.</summary>
    public bool Ordered { get; set; } = true;

    public int PacketsPerFrame { get; set; } = 1;

    public int KeyFramePackets { get; set; } = 1;

    /// <summary>Gets or sets the time between two packets of one frame.</summary>
    public double PacketSpacing { get; set; }

    public bool Answers { get; set; } = true;

    /// <summary>Gets or sets whether a frame of this number (from 0) is sent as a keyframe unasked.</summary>
    public Func<int, bool>? KeyFrameAt { get; set; } = static number => number == 0;

    /// <summary>Gets or sets which packets never arrive, by sequence number.</summary>
    public Func<long, bool>? Lost { get; set; }

    /// <summary>Gets or sets which requests never arrive, by their count from 1.</summary>
    public Func<long, bool>? RequestLost { get; set; }

    /// <summary>Gets when each keyframe request left the receiver.</summary>
    public List<double> Requests { get; } = [];

    public int Sent => frames;

    /// <summary>Sends frames, delivers what arrives and lets the pipeline work until a time.</summary>
    public void RunUntil(double milliseconds, bool sending = true)
    {
        for (double now = Math.Floor(kit.Now) + 1; now <= milliseconds; now++)
        {
            while (nextFrame <= now)
            {
                if (sending)
                {
                    bool key = KeyFrameAt?.Invoke(frames) == true || requestAt <= nextFrame;
                    if (requestAt <= nextFrame)
                    {
                        requestAt = double.PositiveInfinity;
                    }

                    Send(nextFrame, key);
                }

                nextFrame += Interval;
            }

            while (network.TryPeek(out var packet, out (double At, long) head) && head.At <= now)
            {
                network.Dequeue();
                kit.Deliver(head.At, packet.Sequence, packet.Timestamp, packet.Marker, packet.Payload, packet.Ssrc);
                Observe(kit.Now);
            }

            kit.RunUntil(now);
            Observe(now);
        }
    }

    /// <summary>Puts one frame on the network at a time.</summary>
    public void Send(double at, bool key)
    {
        frames++;
        int count = key ? KeyFramePackets : PacketsPerFrame;
        byte[] body = TestCodec.Vp8(frames, [], key, 40 * count);
        int chunk = body.Length / count;
        for (int i = 0; i < count; i++)
        {
            byte[] part = body[(i * chunk)..(i == count - 1 ? body.Length : (i + 1) * chunk)];
            byte[] payload = Payload(PictureId, i == 0, part);
            double arrival = at + (i * PacketSpacing) + Delay + (Jitter?.Invoke() ?? 0);
            if (Ordered)
            {
                arrival = lastArrival = Math.Max(arrival, lastArrival);
            }

            long sequence = NextSequence++;
            if (Lost?.Invoke(sequence) != true)
            {
                network.Enqueue((sequence, Timestamp, i == count - 1, payload, Ssrc), (arrival, order++));
            }
        }

        PictureId = (PictureId + 1) & 0x7FFF;
        Timestamp += 3000;
    }

    public static byte[] Payload(int pictureId, bool start, byte[] body)
    {
        var descriptor = new Vp8RtpDescriptor { StartOfPartition = start, PictureId = (ushort)pictureId, HasLongPictureId = true };
        byte[] payload = new byte[descriptor.Length + body.Length];
        Assert.True(descriptor.TryWrite(payload, out int length));
        body.CopyTo(payload.AsSpan(length));
        return payload;
    }

    private void Observe(double now)
    {
        long asked = kit.PictureLossIndications;
        for (; seen < asked; seen++)
        {
            Requests.Add(now);
            if (Answers && RequestLost?.Invoke(seen + 1) != true)
            {
                requestAt = Math.Min(requestAt, now + Delay);
            }
        }
    }
}
