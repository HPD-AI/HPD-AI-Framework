#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Xunit.Abstractions;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Nothing is allocated for a frame in steady state: the send half, the real packetiser, sender, pacer and send loop.</summary>
[Collection(nameof(AllocationCollection))]
public sealed class SendAllocationTests(ITestOutputHelper output)
{
    // The retransmission store keeps one buffer for each of its 2,048 slots and grows a slot's buffer the first time a longer
    // packet lands in it: the warm-up is long enough for every slot to have held a full one.
    private const int Warmup = 30_000;
    private const int Measured = 9_000;
    private const int KeyFrameEvery = 30;

    // The test host serializes a batch of results about 1.5 s after the first result of the batch.
    private static readonly TimeSpan HostResultBatchSettle = TimeSpan.FromSeconds(2);

    /// <summary>An encoder that allocates nothing: a keyframe of many packets every half a second or so, small frames between.</summary>
    internal sealed class Encoder(int keySize = 40_000, int deltaSize = 1_500, Encoder? counter = null) : IVideoEncoder, IVideoCodecFactory
    {
        private int sizes;
        private readonly byte[] key = TestCodec.Vp8(1, [], keyFrame: true, keySize);
        private readonly byte[] delta = TestCodec.Vp8(2, [1], keyFrame: false, deltaSize);
        private VideoEncoderConfiguration configuration;
        private int count;

        public long KeyFrames { get; private set; }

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

        public IReadOnlyList<VideoCodecCapability> Capabilities { get; } = [];

        public bool TryCreateEncoder(in EncodedVideoFormat format, in VideoEncoderConfiguration wanted, [NotNullWhen(true)] out IVideoEncoder? encoder, [NotNullWhen(false)] out string? reason)
        {
            // An encoder for each size, all counted here.
            encoder = sizes++ == 0 ? this : new Encoder(keySize, deltaSize, this);
            ((Encoder)encoder).configuration = wanted;
            reason = null;
            return true;
        }

        public bool TryCreateDecoder(in EncodedVideoFormat format, [NotNullWhen(true)] out IVideoDecoder? decoder, [NotNullWhen(false)] out string? reason)
        {
            decoder = null;
            reason = "not here";
            return false;
        }

        public VideoCodecStatus Configure(in VideoEncoderConfiguration next)
        {
            configuration = next;
            return VideoCodecStatus.Success;
        }

        public void SetRates(in VideoEncoderRates rates)
        {
        }

        public void RequestKeyFrame() => count = 0;

        public VideoCodecStatus Encode(in VideoFrame frame, IEncodedVideoFrameSink sink)
        {
            bool isKey = count++ % KeyFrameEvery == 0;
            (counter ?? this).KeyFrames += isKey ? 1 : 0;
            sink.TryWrite(new EncodedVideoFrame
            {
                Format = configuration.Format,
                Data = isKey ? key : delta,
                IsKeyFrame = isKey,
                Width = frame.Format.Width,
                Height = frame.Format.Height,
                RtpTimestamp = frame.RtpTimestamp,
            });
            return VideoCodecStatus.Success;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [ReleaseOnlyFact]
    public Task AFrameAllocatesNothing() => MeasureAsync(new RigOptions(), 640, 360, VideoRotation.None);

    [ReleaseOnlyFact]
    public Task AFrameThatIsScaledAndTurned_AllocatesNothing() =>
        MeasureAsync(new RigOptions { Orientation = false }, 640, 360, VideoRotation.Clockwise90, scale: 2);

    [ReleaseOnlyFact]
    public Task AFrameInThreeSizes_AllocatesNothing() =>
        MeasureAsync(new RigOptions { Encodings = 3 }, 960, 540, VideoRotation.None, sizes: 3);

    private async Task MeasureAsync(RigOptions options, int width, int height, VideoRotation rotation, double? scale = null, int sizes = 1)
    {
        var encoder = new Encoder(sizes == 1 ? 40_000 : 12_000);
        await using SendRig rig = await SendRig.CreateAsync(options with { Factory = encoder });
        rig.Path.Records = false;
        if (scale is not null)
        {
            rig.Encoding(e => e with { ScaleResolutionDownBy = scale });
        }

        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                rig.Write(width, height, rotation: rotation);
                for (int step = 0; step < 4; step++)
                {
                    rig.PumpQuietly(1000.0 / 120);
                }
            }
        }

        Frames(Warmup);
        await Task.Delay(HostResultBatchSettle);
        GC.Collect();
        long Sent() => rig.Half.Statistics.Encodings.Sum(static encoding => encoding.FramesSent);
        long sent = Sent();
        long datagrams = rig.Path.Datagrams;
        long keys = encoder.KeyFrames;
        long before = GC.GetTotalAllocatedBytes(precise: true);
        Frames(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        sent = Sent() - sent;
        datagrams = rig.Path.Datagrams - datagrams;
        keys = encoder.KeyFrames - keys;

        output.WriteLine($"{allocated} bytes over {sent} frames ({keys} keyframes, {datagrams} packets).");
        Assert.InRange(sent, sizes * (Measured - 5), sizes * Measured);
        Assert.True(keys >= 290 && datagrams > 27000, $"{keys} keyframes, {datagrams} packets.");

        // One object of the smallest size per source frame would be 216 KB. A run also has a few tens of KB of one-off allocations
        // (RTCP, the test host): they do not grow with the frames. The test host also makes about 2 KB a second even when nothing is
        // sent, so the case of three sizes, which takes several times as long, has a higher bound.
        long bound = sizes == 1 ? 64 * 1024 : 150 * 1024;
        Assert.True(allocated <= bound, $"{allocated} bytes were allocated over {sent} frames.");
    }
}
