#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using Xunit;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Steady-state allocation of a running session with the jitter buffer and scheduling on, measured
/// process-wide, so this collection runs alone. Meaningful in Release builds only: Debug compiles
/// async state machines as classes.
/// </summary>
[Collection(AllocationCollection.Name)]
public sealed class MediaSessionJitterAndSchedulingAllocationTests(ITestOutputHelper output)
{
    private const int WarmupFrames = 50;
    private const int MeasuredFrames = 500;

    [ReleaseOnlyFact]
    public async Task SteadyStateMedia_WithJitterBufferAndScheduling_AllocatesNothingPerFrame()
    {
        var codec = MediaSessionTests.Pcmu();
        var atOfferer = new CountingSink();
        var atAnswerer = new CountingSink();
        await using MediaSessionTests.Peers peers = await MediaSessionTests.Peers.ConnectAsync(
            codec,
            rtcpInterval: TimeSpan.FromMilliseconds(200),
            offererInboundSink: atOfferer,
            answererInboundSink: atAnswerer,
            serverLinger: TimeSpan.Zero);
        MediaSession[] started = await Task.WhenAll(
            MediaSession.StartAsync(WithJitterBufferAndScheduling(peers.OffererOptions)).AsTask(),
            MediaSession.StartAsync(WithJitterBufferAndScheduling(peers.AnswererOptions)).AsTask()).WaitAsync(TimeSpan.FromSeconds(30));
        MediaSession offerer = started[0];
        MediaSession answerer = started[1];
        await using (offerer)
        await using (answerer)
        {
            Assert.Null(offerer.InboundAudio);
            await StreamBothAsync(offerer, answerer, codec, WarmupFrames);
            await WaitForAsync(atOfferer, atAnswerer, WarmupFrames);

            // Each side's first SRTCP report creates its inbound protector once per call; reports
            // keep flowing during the measurement, so building and applying them is counted.
            Assert.True(offerer.ReceivedRtcpPackets > 0 && answerer.ReceivedRtcpPackets > 0);

            long before = GC.GetTotalAllocatedBytes(precise: true);
            await StreamBothAsync(offerer, answerer, codec, MeasuredFrames);
            await WaitForAsync(atOfferer, atAnswerer, WarmupFrames + MeasuredFrames);
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

            double perFrame = allocated / (2.0 * MeasuredFrames);
            output.WriteLine($"{allocated} bytes over {2 * MeasuredFrames} frames: {perFrame:F1} bytes per frame.");

            // The same bound as without the jitter buffer and scheduling: packets are copied into
            // preallocated slots on both sides and the playout and pacer loops reuse their timers.
            Assert.True(perFrame < 160, $"{perFrame:F1} bytes per frame.");
            Assert.Equal(0, offerer.DroppedRtpPackets);
            Assert.Equal(0, answerer.DroppedRtpPackets);
            Assert.True(offerer.JitterBufferStatistics!.Value.PlayedPackets >= WarmupFrames + MeasuredFrames - 5);
        }
    }

    private static MediaSessionOptions WithJitterBufferAndScheduling(MediaSessionOptions options) =>
        PlainRtpPair.With(options, jitterBuffer: new RtpJitterBufferOptions(), scheduling: new AudioSendScheduling());

    private static Task StreamBothAsync(MediaSession offerer, MediaSession answerer, MediaSessionTests.Codec codec, int frames) =>
        Task.WhenAll(StreamAsync(offerer.OutboundAudio!, codec, frames), StreamAsync(answerer.OutboundAudio!, codec, frames));

    private static async Task StreamAsync(IAudioSink sink, MediaSessionTests.Codec codec, int frames)
    {
        // One reused buffer, so the producer itself allocates nothing per frame.
        int samples = codec.SampleRate / 50;
        byte[] pcm = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * 440 * i / codec.SampleRate) * 10000));
        }

        var frame = new AudioFrame { Data = pcm, Format = sink.PreferredFormat!.Value, SamplesPerChannel = samples };
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int i = 0; i < frames; i++)
        {
            await timer.WaitForNextTickAsync();
            Assert.True(sink.TryWrite(frame));
        }
    }

    private static async Task WaitForAsync(CountingSink first, CountingSink second, long frames)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (first.Frames < frames || second.Frames < frames)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Frames received: {first.Frames} and {second.Frames} of {frames}.");
            await Task.Delay(20);
        }
    }

    private sealed class CountingSink : IAudioFrameViewSink
    {
        private long frames;

        public long Frames => Interlocked.Read(ref frames);

        public bool TryWrite(in AudioFrameView frame)
        {
            if (frame.Data.IsEmpty)
            {
                return false;
            }

            Interlocked.Increment(ref frames);
            return true;
        }
    }
}
