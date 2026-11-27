#nullable enable

using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using Xunit;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationCollection
{
    public const string Name = "Process-wide allocation measurements";
}

/// <summary>
/// Steady-state allocation of a running session, measured process-wide, so this collection runs
/// alone. Meaningful in Release builds only: Debug compiles async state machines as classes.
/// </summary>
[Collection(AllocationCollection.Name)]
public sealed class WebRtcAudioMediaSessionAllocationTests(ITestOutputHelper output)
{
    private const int WarmupFrames = 50;
    private const int MeasuredFrames = 500;

    [ReleaseOnlyFact]
    public async Task SteadyStateMedia_WithADirectInboundSink_AllocatesNothingPerFrame()
    {
        var codec = WebRtcAudioMediaSessionTests.Pcmu();
        var atOfferer = new CountingSink();
        var atAnswerer = new CountingSink();
        await using WebRtcAudioMediaSessionTests.Peers peers = await WebRtcAudioMediaSessionTests.Peers.ConnectAsync(
            codec,
            rtcpInterval: TimeSpan.FromMilliseconds(200),
            offererInboundSink: atOfferer,
            answererInboundSink: atAnswerer,
            serverLinger: TimeSpan.Zero);
        (WebRtcAudioMediaSession offerer, WebRtcAudioMediaSession answerer) = await WebRtcAudioMediaSessionTests.StartBothAsync(peers);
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

            // Copying each 20 ms PCMU frame costs over 500 bytes per frame (a 320-byte PCM copy
            // plus a packet copy for the send queue, with array headers). What remains here is
            // background work spread over the window: RTCP and ICE consent timers, thread-pool
            // and JIT one-offs, and the test host, about 65 bytes per frame over long runs.
            Assert.True(perFrame < 160, $"{perFrame:F1} bytes per frame.");
            Assert.Equal(0, offerer.DroppedRtpPackets);
            Assert.Equal(0, answerer.DroppedRtpPackets);
        }
    }

    private static Task StreamBothAsync(WebRtcAudioMediaSession offerer, WebRtcAudioMediaSession answerer, WebRtcAudioMediaSessionTests.Codec codec, int frames) =>
        Task.WhenAll(StreamAsync(offerer.OutboundAudio!, codec, frames), StreamAsync(answerer.OutboundAudio!, codec, frames));

    private static async Task StreamAsync(IAudioSink sink, WebRtcAudioMediaSessionTests.Codec codec, int frames)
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

/// <summary>Runs only in Release builds, where async state machines are structs as they are in production.</summary>
public sealed class ReleaseOnlyFactAttribute : FactAttribute
{
    public ReleaseOnlyFactAttribute()
    {
#if DEBUG
        Skip = "Allocation measurements need a Release build; run dotnet test -c Release.";
#endif
    }
}
