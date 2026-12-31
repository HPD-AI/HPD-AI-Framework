#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtcp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// A hand-built RTP sender on a loopback UDP socket: it writes every packet itself (audio, RFC 4733 events, comfort
/// noise, unknown payload types) with one SSRC and one sequence space, optionally SRTP-protected, and records what it
/// receives. The real RFC 4733 sender of the session arrives in a later slice; this peer behaves like pjmedia's.
/// </summary>
internal sealed class RawRtpPeer : IAsyncDisposable
{
    private readonly Socket socket;
    private readonly IPacketProtector? protector;
    private readonly CancellationTokenSource stop = new();
    private readonly Task receiveLoop;
    private readonly object gate = new();
    private readonly List<(byte[] Datagram, IPEndPoint Source)> received = [];
    private IPEndPoint? cachedTarget;
    private SocketAddress? cachedAddress;

    public RawRtpPeer(uint ssrc = 0x5EED0001, SrtpProtectionMaterial? srtp = null, Socket? existing = null)
    {
        socket = existing ?? new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (existing is null)
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        }

        Ssrc = ssrc;
        Sequence = (ushort)RandomNumberGenerator.GetInt32(0, 60000);
        Timestamp = (uint)RandomNumberGenerator.GetInt32(0, int.MaxValue);
        if (srtp is not null)
        {
            protector = new SrtpPacketProtectorFactoryBuilder()
                .Create(srtp.Value, new SrtpPacketProtectionOptions { AllowMki = true })
                .Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, ssrc);
        }

        receiveLoop = ReceiveLoopAsync();
    }

    public IPEndPoint LocalEndPoint => (IPEndPoint)socket.LocalEndPoint!;

    public uint Ssrc { get; set; }

    public ushort Sequence { get; set; }

    /// <summary>Gets or sets the RTP timestamp of the next audio packet.</summary>
    public uint Timestamp { get; set; }

    public IPEndPoint? Destination { get; set; }

    public int ReceivedCount
    {
        get
        {
            lock (gate)
            {
                return received.Count;
            }
        }
    }

    public (byte[] Datagram, IPEndPoint Source)[] Received()
    {
        lock (gate)
        {
            return [.. received];
        }
    }

    /// <summary>Builds, protects, and sends one packet with the next sequence number; returns the bytes sent.</summary>
    public byte[] Send(byte payloadType, uint timestamp, ReadOnlySpan<byte> payload, bool marker = false)
    {
        byte[] packet = Build(payloadType, Sequence, timestamp, payload, marker);
        Sequence++;
        SendRaw(packet);
        return packet;
    }

    /// <summary>Sends one audio packet at the current timestamp and advances it by <paramref name="units"/>.</summary>
    public byte[] SendAudio(byte payloadType, ReadOnlySpan<byte> payload, uint units, bool marker = false)
    {
        byte[] sent = Send(payloadType, Timestamp, payload, marker);
        Timestamp += units;
        return sent;
    }

    public byte[] Build(byte payloadType, ushort sequence, uint timestamp, ReadOnlySpan<byte> payload, bool marker = false)
    {
        byte[] buffer = new byte[1500];
        Assert.Equal(
            RtpPacketStatus.Success,
            RtpPacketWriter.TryWrite(
                new RtpHeader { PayloadType = payloadType, SequenceNumber = sequence, Timestamp = timestamp, Ssrc = Ssrc, Marker = marker },
                ReadOnlySpan<uint>.Empty,
                payload,
                ReadOnlySpan<byte>.Empty,
                buffer,
                out int length));
        if (protector is not null)
        {
            Assert.Equal(PacketProtectionStatus.Success, protector.Protect(buffer, length, out length));
        }

        return buffer.AsSpan(0, length).ToArray();
    }

    public void SendRaw(byte[] datagram, IPEndPoint? to = null)
    {
        IPEndPoint target = to ?? Destination ?? throw new InvalidOperationException("No destination.");
        if (!target.Equals(cachedTarget))
        {
            cachedTarget = target;
            cachedAddress = target.Serialize();
        }

        // A serialized address reused across sends, so the sender itself allocates nothing per packet.
        socket.SendTo(datagram, SocketFlags.None, cachedAddress!);
    }

    public async Task WaitForReceivedAsync(int count, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (ReceivedCount < count)
        {
            Assert.True(clock.Elapsed < timeout, $"Received {ReceivedCount} of {count} datagrams.");
            await Task.Delay(10);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        socket.Dispose();
        try
        {
            await receiveLoop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        stop.Dispose();
    }

    private async Task ReceiveLoopAsync()
    {
        byte[] buffer = new byte[2048];
        while (!stop.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            lock (gate)
            {
                received.Add((buffer.AsSpan(0, result.ReceivedBytes).ToArray(), (IPEndPoint)result.RemoteEndPoint));
            }
        }
    }
}

/// <summary>Builders and checks shared by the inbound session tests.</summary>
internal static class InboundKit
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static SdpRtpMap Map(byte payloadType, string name, int clockRate, int? channels = null) =>
        new() { PayloadType = payloadType, EncodingName = name, ClockRate = clockRate, ChannelCount = channels };

    public static SdpMediaSection Section(byte[] payloadTypes, SdpRtpMap[] rtpMaps, SdpFmtp[]? fmtps = null, SdpMediaDirection direction = SdpMediaDirection.SendRecv) => new()
    {
        Kind = SdpMediaKind.Audio,
        Protocol = "RTP/AVP",
        Port = 4000,
        Direction = direction,
        PayloadTypes = payloadTypes,
        RtpMaps = rtpMaps,
        Fmtps = fmtps ?? []
    };

    /// <summary>PCMU with telephone-event/8000 on 101 (0-15), as SIP equipment offers it.</summary>
    public static SdpMediaSection PcmuWithEvents(params byte[] extra) => Section(
        [0, .. extra, 101],
        [Map(0, "PCMU", 8000), Map(8, "PCMA", 8000), Map(101, "telephone-event", 8000)],
        [new SdpFmtp { PayloadType = 101, Parameters = "0-15" }]);

    public static RtpAudioMediaMap MapOf(in SdpMediaSection local, in SdpMediaSection remote, RtpAudioNegotiationRole role = RtpAudioNegotiationRole.Answerer, SdpMediaDirection direction = SdpMediaDirection.SendRecv, RtpAudioMediaMap? previous = null)
    {
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(local), RtpAudioMediaMapSide.FromSdp(remote), role, direction, null, (previous?.MediaGeneration ?? 0) + 1, previous, out RtpAudioMediaMap? map));
        return map!;
    }

    public static SrtpProtectionMaterial Material(SrtpProtectionProfile profile = SrtpProtectionProfile.Aes128CmHmacSha1_80)
    {
        Assert.True(SrtpPacketProtectorFactoryBuilder.TryGetMasterLengths(profile, out int keyLength, out int saltLength));
        return new SrtpProtectionMaterial
        {
            Profile = profile,
            OutboundMasterKey = RandomNumberGenerator.GetBytes(keyLength),
            OutboundMasterSalt = RandomNumberGenerator.GetBytes(saltLength),
            InboundMasterKey = RandomNumberGenerator.GetBytes(keyLength),
            InboundMasterSalt = RandomNumberGenerator.GetBytes(saltLength)
        };
    }

    /// <summary>The same keys seen from the other side: its outbound is this inbound.</summary>
    public static SrtpProtectionMaterial Swap(SrtpProtectionMaterial material) => material with
    {
        OutboundMasterKey = material.InboundMasterKey,
        OutboundMasterSalt = material.InboundMasterSalt,
        OutboundMki = material.InboundMki,
        InboundMasterKey = material.OutboundMasterKey,
        InboundMasterSalt = material.OutboundMasterSalt,
        InboundMki = material.OutboundMki
    };

    /// <summary>Encodes 20 ms frames of a continuous tone with a codec, one payload per frame.</summary>
    public static List<byte[]> EncodeTone(IAudioCodecFactory codecs, in EncodedAudioFormat format, double frequency, int frames, double amplitude = 10000)
    {
        var pcmFormat = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = format.SampleRate, ChannelCount = format.ChannelCount };
        Assert.True(codecs.TryCreateEncoder(pcmFormat, format, new AudioEncodingOptions(), out IAudioEncoder encoder));
        var sink = new CollectingEncodedSink();
        try
        {
            for (int frame = 0; frame < frames; frame++)
            {
                Assert.Equal(AudioCodecStatus.Success, encoder.Encode(Tone.Frame(pcmFormat, frequency, frame, amplitude), sink));
            }
        }
        finally
        {
            _ = encoder.DisposeAsync();
        }

        Assert.Equal(frames, sink.Payloads.Count);
        return sink.Payloads;
    }

    public static byte[] Event(byte code, bool end, ushort duration, byte volume = 10)
    {
        byte[] payload = new byte[RtpTelephoneEvent.Size];
        Assert.True(new RtpTelephoneEvent(code, end, volume, duration).TryWrite(payload));
        return payload;
    }

    /// <summary>Sends one packet per call on a real-time 20 ms clock.</summary>
    /// <summary>
    /// Releases one frame every 20 ms of the clock, as a sender's sound device does: a frame that is due already is released at once, so
    /// a stall is caught up. (A periodic timer coalesces the ticks it misses, so a sender on one falls behind its own RTP timestamps for
    /// good; after enough late timers the jitter buffer rightly takes its timestamps to have jumped and resynchronizes.)
    /// </summary>
    public sealed class Pacer : IDisposable
    {
        private long started;
        private long frames;

        public async ValueTask<bool> NextAsync()
        {
            if (frames == 0)
            {
                started = Stopwatch.GetTimestamp();
            }

            TimeSpan wait = TimeSpan.FromMilliseconds(20 * ++frames) - Stopwatch.GetElapsedTime(started);
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }

            return true;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Sends <paramref name="digits"/> mid-stream the way pjmedia does (stream.c:863-933): audio suppressed while a
    /// digit plays; per digit a start packet with the marker and one packet time of duration, one packet per packet
    /// time until the tone duration (the last with E), two more end packets, all at the digit's start timestamp; the
    /// audio timeline then continues after the slots the digit used.
    /// </summary>
    /// <returns>The number of audio frames sent.</returns>
    public static async Task<int> StreamWithDigitsAsync(
        RawRtpPeer peer,
        byte audioPayloadType,
        List<byte[]> audio,
        uint audioUnitsPerFrame,
        byte eventPayloadType,
        int eventClockRate,
        string digits,
        TimeSpan tone,
        int leadFrames,
        int gapFrames,
        int tailFrames)
    {
        using var pacer = new Pacer();
        int frame = 0;
        bool marker = true;
        async Task AudioAsync(int count)
        {
            for (int i = 0; i < count; i++)
            {
                await pacer.NextAsync();
                peer.SendAudio(audioPayloadType, audio[frame++ % audio.Count], audioUnitsPerFrame, marker);
                marker = false;
            }
        }

        await AudioAsync(leadFrames);
        uint eventStep = (uint)(eventClockRate / 50);
        ushort toneUnits = (ushort)Math.Round(tone.TotalSeconds * eventClockRate);
        foreach (char digit in digits)
        {
            byte code = digit switch { '*' => 10, '#' => 11, _ => (byte)(digit - '0') };
            uint start = peer.Timestamp;
            int slots = 0;
            uint duration = eventStep;
            while (true)
            {
                await pacer.NextAsync();
                bool end = duration >= toneUnits;
                peer.Send(eventPayloadType, start, Event(code, end, (ushort)Math.Min(duration, toneUnits)), marker: slots == 0);
                slots++;
                if (end)
                {
                    break;
                }

                duration += eventStep;
            }

            for (int i = 0; i < 2; i++)
            {
                await pacer.NextAsync();
                peer.Send(eventPayloadType, start, Event(code, true, toneUnits));
                slots++;
            }

            peer.Timestamp = start + (uint)(slots * audioUnitsPerFrame);
            await AudioAsync(gapFrames);
        }

        await AudioAsync(tailFrames);
        return frame;
    }

    /// <summary>Counts runs of near-silence (|x| below the threshold) longer than <paramref name="minimumRun"/> samples, merging runs closer than <paramref name="mergeWithin"/>.</summary>
    public static int CountSilentRuns(ReadOnlySpan<short> samples, int threshold, int minimumRun, int mergeWithin)
    {
        int runs = 0;
        int run = 0;
        int lastRunEnd = int.MinValue;
        for (int i = 0; i <= samples.Length; i++)
        {
            if (i < samples.Length && Math.Abs((int)samples[i]) < threshold)
            {
                run++;
                continue;
            }

            if (run > minimumRun)
            {
                int start = i - run;
                if (start - lastRunEnd > mergeWithin)
                {
                    runs++;
                }

                lastRunEnd = i;
            }

            run = 0;
        }

        return runs;
    }

    public static double Rms(ReadOnlySpan<short> samples)
    {
        double sum = 0;
        foreach (short sample in samples)
        {
            sum += (double)sample * sample;
        }

        return samples.IsEmpty ? 0 : Math.Sqrt(sum / samples.Length);
    }

    public static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0;
        double previous2 = 0;
        foreach (short sample in samples)
        {
            double current = sample + (coefficient * previous) - previous2;
            previous2 = previous;
            previous = current;
        }

        return (previous2 * previous2) + (previous * previous) - (coefficient * previous * previous2);
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string because, TimeSpan? timeout = null)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < (timeout ?? Timeout), because);
            await Task.Delay(10);
        }
    }

    /// <summary>A plain RTCP receiver report from <paramref name="ssrc"/>.</summary>
    public static byte[] ReceiverReport(uint ssrc)
    {
        byte[] buffer = new byte[64];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteReceiverReport(new RtcpReceiverReport { ReporterSsrc = ssrc, Reports = ReadOnlyMemory<RtcpReceptionReportBlock>.Empty }, buffer, out int length));
        return buffer.AsSpan(0, length).ToArray();
    }

    /// <summary>Whether an RTCP compound packet contains a BYE (packet type 203).</summary>
    public static bool ContainsBye(ReadOnlySpan<byte> compound)
    {
        int cursor = 0;
        while (compound.Length - cursor >= 4)
        {
            if (compound[cursor + 1] == 203)
            {
                return true;
            }

            cursor += (BinaryPrimitives.ReadUInt16BigEndian(compound[(cursor + 2)..]) + 1) * 4;
        }

        return false;
    }

    private sealed class CollectingEncodedSink : IEncodedAudioFrameSink
    {
        public List<byte[]> Payloads { get; } = [];

        public bool TryWrite(in EncodedAudioFrame frame)
        {
            Payloads.Add(frame.Data.ToArray());
            return true;
        }
    }
}

/// <summary>A clock that moves only when told to, with timers that fire in due order as it moves.</summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly object gate = new();
    private readonly List<ManualTimer> timers = [];
    private long elapsedTicks;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(Interlocked.Read(ref elapsedTicks));

    public override long GetTimestamp() => Interlocked.Read(ref elapsedTicks);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (gate)
        {
            timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        long target = Interlocked.Read(ref elapsedTicks) + by.Ticks;
        while (true)
        {
            ManualTimer? next = null;
            lock (gate)
            {
                foreach (ManualTimer timer in timers)
                {
                    if (timer.Due is { } due && due <= target && (next is null || due < next.Due))
                    {
                        next = timer;
                    }
                }
            }

            if (next is null)
            {
                break;
            }

            Interlocked.Exchange(ref elapsedTicks, Math.Max(next.Due!.Value, Interlocked.Read(ref elapsedTicks)));
            next.Fire();
        }

        Interlocked.Exchange(ref elapsedTicks, target);
    }

    private sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state) : ITimer
    {
        private long period;

        public long? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                Due = dueTime == global::System.Threading.Timeout.InfiniteTimeSpan ? null : owner.GetTimestamp() + dueTime.Ticks;
                this.period = period == global::System.Threading.Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
            }

            return true;
        }

        public void Fire()
        {
            lock (owner.gate)
            {
                Due = period > 0 ? Due + period : null;
            }

            callback(state);
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                Due = null;
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
