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

    public double RoundTrip { get; init; } = 50;
}

/// <summary>Frames sent and decoded, and of those the base layer's: all of them, without temporal layers.</summary>
internal readonly record struct RunResult(int Sent, int Decoded, int Requests, int Bursts, int BaseSent, int BaseDecoded);

/// <summary>A sender, a bad network and the receiving parts, on fake time. It depends on the seed alone.</summary>
internal static class LossHarness
{
    private const double FrameInterval = 1000.0 / 30;
    private const double PacketInterval = 8;

    public static RunResult Run(StreamShape shape, Impairment impairment, int seed, double seconds = 30)
    {
        var random = new Random(seed);
        var sender = new TestSender(shape, random);
        var assembler = new VideoFrameAssembler(TestSender.Format(shape));
        var decoder = new CheckingDecoder(shape.Encoding, sender.Frames);
        var network = new PriorityQueue<SentPacket, (double, long)>();
        var keyFrames = new Dictionary<int, HashSet<long>>();
        var arrived = new Dictionary<int, HashSet<long>>();
        var start = DateTimeOffset.UnixEpoch;
        long order = 0;
        int sent = 0;
        int baseSent = 0;
        int baseDecoded = 0;
        int requests = 0;
        int bursts = 0;
        double burstEnd = -1;
        double requestAt = double.PositiveInfinity;
        double nextPli = 0;
        double blockedSince = -1;
        long blocked = 0;
        double lastDecodedAt = 0;
        bool needed = false;
        int lastSentId = -1;
        double end = seconds * 1000;
        // The last seconds are clean: whatever happened before, the picture must be back.
        double clean = end - 4000;
        double nextFrame = 0;
        long highest = long.MinValue;
        Span<long> blocking = stackalloc long[64];
        double now = 0;
        try
        {
            while (true)
            {
                bool more = network.TryPeek(out _, out (double Time, long) head);
                if (nextFrame < end && (!more || nextFrame <= head.Time))
                {
                    now = nextFrame;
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
                SentPacket next = network.Dequeue();
                highest = Math.Max(highest, next.Sequence);
                assembler.Insert(new VideoRtpPacket
                {
                    SequenceNumber = next.Sequence,
                    Timestamp = next.Timestamp,
                    Marker = next.Marker,
                    Payload = next.Payload,
                    Arrival = start + TimeSpan.FromMilliseconds(now),
                });
                if (next.Frame is { IsKeyFrame: true } key && highest - next.Sequence < VideoFrameAssembler.MaxSlots)
                {
                    if (!arrived.TryGetValue(key.Id, out HashSet<long>? have))
                    {
                        arrived[key.Id] = have = [];
                    }

                    have.Add(next.Sequence);
                }

                while (assembler.TryTakeDecodable(out VideoAssembledFrame taken))
                {
                    int id = decoder.Decode(taken);
                    baseDecoded += sender.Frames[id].TemporalId == 0 ? 1 : 0;
                    lastDecodedAt = now;
                    if (taken.IsKeyFrame)
                    {
                        needed = false;
                    }

                    assembler.Tracker.Decoded(taken);
                    assembler.Recycle(taken);
                }

                // It must also decode: a keyframe that arrived whole is decoded, unless a later frame already was.
                // A sender of sets that change only promises no recovery: a keyframe behind a loss waits for its repair.
                if (!shape.SetsOnChange && next.Frame is { IsKeyFrame: true } whole && arrived.TryGetValue(whole.Id, out HashSet<long>? got) &&
                    keyFrames.TryGetValue(whole.Id, out HashSet<long>? all) && all.IsSubsetOf(got))
                {
                    Assert.True(decoder.LastId >= whole.Id, $"Keyframe {whole.Id} arrived whole and was not decoded; the last was {decoder.LastId}.");
                    keyFrames.Remove(whole.Id);
                }

                // The requester of the design, in short: at once for a reason, after a wait for missing packets, and when
                // nothing is decoded for a while.
                bool reason = assembler.TakeKeyFrameNeeds() != VideoKeyFrameNeeds.None;
                if (assembler.CopyBlockingSequenceNumbers(blocking) == 0)
                {
                    blockedSince = -1;
                }
                else if (blockedSince < 0 || blocking[0] != blocked)
                {
                    // The wait is for one packet: another one that is missing starts another wait.
                    blocked = blocking[0];
                    blockedSince = now;
                }

                reason |= blockedSince >= 0 && now - blockedSince > Math.Clamp(3 * impairment.RoundTrip, 100, 1000);
                reason |= now - lastDecodedAt > 1000;
                needed |= reason;
                if (needed && now >= nextPli)
                {
                    requests++;
                    nextPli = now + Math.Max(200, impairment.RoundTrip);
                    requestAt = Math.Min(requestAt, now + impairment.RoundTrip / 2);
                }

                Assert.True(assembler.WaitingFrames <= VideoFrameAssembler.MaxWaitingFrames);
                Assert.True(assembler.BufferedBytes <= VideoFrameAssembler.MaxWaitingBytes);
            }

            Assert.True(shape.SetsOnChange || lastSentId - decoder.LastId <= 8, $"Stuck: the last frame sent is {lastSentId}, the last decoded {decoder.LastId}.");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Seed {seed}, {shape}, {impairment}, at {now:F0} ms: {exception.Message}", exception);
        }

        return new RunResult(sent, decoder.Count, requests, bursts, baseSent, baseDecoded);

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
                if (random.NextDouble() >= impairment.Repair || again < burstEnd || random.NextDouble() < impairment.Loss)
                {
                    return;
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
