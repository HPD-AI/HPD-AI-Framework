#nullable enable

using HPD.Video.Codecs;

namespace HPD.Video.Pipeline.Tests;

/// <summary>What the network does to one run.</summary>
internal sealed record Impairment
{
    public double Loss { get; init; }

    /// <summary>Outages of up to 20 seconds.</summary>
    public bool Bursts { get; init; }

    /// <summary>The most packets a packet may fall behind.</summary>
    public int Reorder { get; init; }

    public double Duplicates { get; init; }

    /// <summary>The chance that a lost packet is sent again, a round trip later.</summary>
    public double Repair { get; init; }

    /// <summary>How often a lost packet may be sent again, a round trip apart, for three seconds as NACK goes on.</summary>
    public int Retries { get; init; } = 1;

    public double RoundTrip { get; init; } = 50;
}

/// <summary>Frames sent and decoded, and of those the base layer's: all of them, without temporal layers.</summary>
internal readonly record struct RunResult(int Sent, int Decoded, int Requests, int Bursts, int BaseSent, int BaseDecoded);

/// <summary>
/// A sender, a bad network and the whole receive half behind a real transport, on fake time: the pipeline asks for
/// keyframes itself, over a path with a round trip that loses its requests too. It depends on the seed alone.
/// </summary>
internal static class LossHarness
{
    private const double FrameInterval = 1000.0 / 30;
    private const double PacketInterval = 8;

    public static RunResult Run(StreamShape shape, Impairment impairment, int seed, double seconds = 30)
    {
        var random = new Random(seed);
        var sender = new TestSender(shape, random);
        var decoder = new CheckingDecoder(shape.Encoding, sender.Frames);
        bool h264 = shape.Encoding == VideoEncoding.H264;
        byte payloadType = h264 ? Maps.H264PayloadType : Maps.Vp8PayloadType;
        using PipelineKit kit = PipelineKit.Create(
            [h264 ? Maps.H264(shape.Mode == H264PacketizationMode.SingleNal ? 0 : 1) : Maps.Vp8()],
            roundTrip: impairment.RoundTrip,
            random: new Random(~seed).NextDouble);
        int baseDecoded = 0;
        // The pipeline takes a decoder that throws for a decoder that failed, so what the check found is kept here.
        Exception? wrong = null;
        kit.Decoder.OnDecode = (data, isKeyFrame, width) =>
        {
            try
            {
                int id = decoder.Decode(data.ToArray(), isKeyFrame, width);
                baseDecoded += sender.Frames[id].TemporalId == 0 ? 1 : 0;
                return VideoCodecStatus.Success;
            }
            catch (Exception exception)
            {
                wrong ??= exception;
                throw;
            }
        };
        var network = new PriorityQueue<SentPacket, (double, long)>();
        var keyFrames = new Dictionary<int, HashSet<long>>();
        var arrived = new Dictionary<int, HashSet<long>>();
        long order = 0;
        int sent = 0;
        int baseSent = 0;
        long requests = 0;
        int bursts = 0;
        double burstEnd = -1;
        double requestAt = double.PositiveInfinity;
        int lastSentId = -1;
        double end = seconds * 1000;
        // The last seconds are clean: whatever happened before, the picture must be back.
        double clean = end - 4000;
        double nextFrame = 0;
        long highest = long.MinValue;
        double now = 0;
        try
        {
            while (true)
            {
                bool more = network.TryPeek(out _, out (double Time, long) head);
                if (nextFrame < end && (!more || nextFrame <= head.Time))
                {
                    now = nextFrame;
                    Run(now);
                    nextFrame += FrameInterval;
                    if (requestAt <= now)
                    {
                        sender.KeyFrameRequested = true;
                        requestAt = double.PositiveInfinity;
                    }

                    if (impairment.Bursts && now > burstEnd && now < clean && random.Next(150) == 0)
                    {
                        burstEnd = Math.Min(clean, now + Math.Pow(10, 2 + random.NextDouble() * 2.3));
                        bursts++;
                    }

                    List<SentPacket> packets = sender.Next(out TestFrame frame);
                    if (packets.Any(packet => packet.Frame == frame && packet.Payload.Length > 0))
                    {
                        sent++;
                        baseSent += frame.TemporalId == 0 ? 1 : 0;
                        lastSentId = frame.Id;
                        if (frame.IsKeyFrame)
                        {
                            // Padding inside a frame is part of it: without its number the frame has a hole.
                            long first = packets.First(static packet => packet.Payload.Length > 0).Sequence;
                            long last = packets.Single(static packet => packet.Marker).Sequence;
                            keyFrames[frame.Id] = [.. Enumerable.Range(0, (int)(last - first) + 1).Select(offset => first + offset)];
                        }
                    }

                    for (int i = 0; i < packets.Count; i++)
                    {
                        Send(packets[i], now + i * (FrameInterval / 2 / packets.Count));
                    }

                    continue;
                }

                if (!more)
                {
                    break;
                }

                now = head.Time;
                Run(now);
                SentPacket next = network.Dequeue();
                highest = Math.Max(highest, next.Sequence);
                kit.Deliver(now, next.Sequence, next.Timestamp, next.Marker, next.Payload, payloadType: payloadType);
                Observe(now);
                if (wrong is not null)
                {
                    throw wrong;
                }
                if (next.Frame is { IsKeyFrame: true } key && highest - next.Sequence < VideoFrameAssembler.MaxSlots)
                {
                    if (!arrived.TryGetValue(key.Id, out HashSet<long>? have))
                    {
                        arrived[key.Id] = have = [];
                    }

                    have.Add(next.Sequence);
                }

                // It must also decode: a keyframe that arrived whole is decoded, unless a later frame already was.
                // A sender of sets that change only promises no recovery: a keyframe behind a loss waits for its repair.
                if (!shape.SetsOnChange && next.Frame is { IsKeyFrame: true } whole && arrived.TryGetValue(whole.Id, out HashSet<long>? got) &&
                    keyFrames.TryGetValue(whole.Id, out HashSet<long>? all) && all.IsSubsetOf(got))
                {
                    Assert.True(decoder.LastId >= whole.Id, $"Keyframe {whole.Id} arrived whole and was not decoded; the last was {decoder.LastId}.");
                    keyFrames.Remove(whole.Id);
                }

                if (kit.Pipeline.Receive!.Assembler is { } assembler)
                {
                    Assert.True(assembler.WaitingFrames <= VideoFrameAssembler.MaxWaitingFrames);
                    Assert.True(assembler.BufferedBytes <= VideoFrameAssembler.MaxWaitingBytes);
                }
            }

            Run(end + 1000);
            Assert.True(shape.SetsOnChange || lastSentId - decoder.LastId <= 8, $"Stuck: the last frame sent is {lastSentId}, the last decoded {decoder.LastId}.");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Seed {seed}, {shape}, {impairment}, at {now:F0} ms: {exception.Message}", exception);
        }

        return new RunResult(sent, decoder.Count, (int)requests, bursts, baseSent, baseDecoded);

        // The decode thread up to a time, and what it asked for meanwhile.
        void Run(double time)
        {
            kit.RunUntil(time);
            Observe(time);
            if (wrong is not null)
            {
                throw wrong;
            }
        }

        void Observe(double time)
        {
            long asked = kit.PictureLossIndications;
            if (asked == requests)
            {
                return;
            }

            requests = asked;

            // The request is lost as often as a packet is; else it reaches the sender half a round trip later.
            if (time >= clean || (time >= burstEnd && random.NextDouble() >= impairment.Loss))
            {
                requestAt = Math.Min(requestAt, time + impairment.RoundTrip / 2);
            }
        }

        void Send(SentPacket packet, double at)
        {
            double arrival = at + impairment.RoundTrip / 2;
            bool impaired = at < clean;
            if (impaired && impairment.Reorder > 0 && at > 500 && random.Next(20) == 0)
            {
                arrival += random.Next(1, impairment.Reorder + 1) * PacketInterval;
            }

            if (impaired && (at < burstEnd || random.NextDouble() < impairment.Loss))
            {
                // NACK-like repair: the packet comes a round trip later, unless that is lost too.
                double again = arrival + impairment.RoundTrip + 10 + random.Next(40);
                int attempt = 1;
                while (random.NextDouble() >= impairment.Repair || again < burstEnd || random.NextDouble() < impairment.Loss)
                {
                    again += Math.Max(impairment.RoundTrip, 20) + 10;
                    if (++attempt > impairment.Retries || again - arrival > 3000)
                    {
                        return;
                    }
                }

                arrival = again;
            }

            network.Enqueue(packet, (arrival, order++));
            if (impaired && random.NextDouble() < impairment.Duplicates)
            {
                network.Enqueue(packet, (arrival + random.Next(60), order++));
            }
        }
    }
}
